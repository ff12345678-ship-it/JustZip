// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using JustZip.Core;
using JustZip.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace JustZip.App.Services;

public enum PreviewContentKind
{
    Image,
    Text,
    Unsupported
}

public sealed record PreviewContentResult(
    PreviewContentKind Kind,
    ImageSource? Image = null,
    int ImagePixelWidth = 0,
    int ImagePixelHeight = 0,
    string? Text = null,
    string? EncodingName = null,
    bool IsTruncated = false,
    string? UnsupportedReason = null);

/// <summary>
/// 预览内容加载服务：
/// - 图片（jpg/png/gif/bmp/webp/ico，上限 20 MB）：按面板宽度设置 DecodePixelWidth 并 OnLoad 加载、Freeze 后释放文件句柄；
/// - 文本（仅读前 256 KB，超长标注已截断）：识别 BOM、UTF-8，否则按 GBK/Big5/Shift-JIS/EUC-KR 回退；含大量 NUL 视为二进制；
/// - 仅显示纯文本内容，绝不执行或渲染 HTML/SVG。
/// </summary>
public static class PreviewContentService
{
    public const long MaxPreviewFileBytes = 20L * 1024 * 1024;
    public const long MaxImageBytes = MaxPreviewFileBytes;
    public const int MaxImageDimension = 12_000;
    public const long MaxImageTotalPixels = 50_000_000L;
    public const int MaxTextBytes = 256 * 1024;

    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".ico"
    };

    private static readonly HashSet<string> KnownBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".ocx", ".msi", ".msp", ".com", ".scr", ".cpl", ".drv", ".bin", ".obj", ".lib", ".pdb",
        ".zip", ".zipx", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".zst", ".tzst", ".lz4", ".cab", ".iso", ".wim", ".dmg", ".pkg", ".apk", ".jar", ".war", ".ear", ".001",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".epub", ".chm",
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".ts", ".rmvb",
        ".ttf", ".otf", ".woff", ".woff2", ".eot",
        ".psd", ".ai", ".eps", ".tiff", ".tif", ".heic", ".avif", ".raw", ".cr2", ".nef",
        ".db", ".sqlite", ".sqlite3", ".mdb", ".accdb", ".class", ".pyc", ".pyo", ".so", ".dylib", ".lnk"
    };

    public static bool IsImageExtension(string fileName)
        => ImageExtensions.Contains(Path.GetExtension(fileName));

    /// <summary>在解出文件前做快速预检：已知二进制类型与超过 20 MB 的文件直接提示、不解压。</summary>
    public static bool TryPrecheckUnsupported(ArchiveEntry entry, out string reason)
    {
        string ext = Path.GetExtension(entry.Path);

        if (!string.IsNullOrEmpty(ext) && KnownBinaryExtensions.Contains(ext))
        {
            reason = $"不支持预览 {ext.ToUpperInvariant()} 类型的文件。";
            return true;
        }

        if (entry.Size > (ulong)MaxPreviewFileBytes)
        {
            string kindLabel = ImageExtensions.Contains(ext) ? "图片" : "文件";
            reason = $"{kindLabel}大小 {FormatHelper.FormatSize(entry.Size)} 超过 20 MB 预览上限。";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    /// <summary>在后台线程加载已解出到临时目录的单个文件用于预览。</summary>
    public static PreviewContentResult LoadFromExtractedFile(
        string filePath,
        int targetDecodePixelWidth,
        int targetDecodePixelHeight,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(filePath))
            return new PreviewContentResult(PreviewContentKind.Unsupported, UnsupportedReason: "预览文件不存在。");

        if (IsImageExtension(filePath))
            return LoadImage(filePath, targetDecodePixelWidth, targetDecodePixelHeight, ct);

        return LoadText(filePath, ct);
    }

    private static PreviewContentResult LoadImage(
        string filePath,
        int targetDecodePixelWidth,
        int targetDecodePixelHeight,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length > MaxImageBytes)
        {
            return new PreviewContentResult(
                PreviewContentKind.Unsupported,
                UnsupportedReason: $"图片大小 {FormatHelper.FormatSize((ulong)fileInfo.Length)} 超过 20 MB 预览上限。");
        }

        if (fileInfo.Length == 0)
        {
            return new PreviewContentResult(
                PreviewContentKind.Unsupported,
                UnsupportedReason: "图片文件为空。");
        }

        int decodeWidth = Math.Clamp(targetDecodePixelWidth, 320, 2048);
        int decodeHeight = Math.Clamp(targetDecodePixelHeight, 320, 2048);

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // 解码像素前必须先读源宽高，超过单边 12000 或总像素 5000 万直接拒绝解码
            BitmapDecoder decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
            {
                return new PreviewContentResult(
                    PreviewContentKind.Unsupported,
                    UnsupportedReason: "无法读取图片尺寸信息。");
            }

            int origWidth = decoder.Frames[0].PixelWidth;
            int origHeight = decoder.Frames[0].PixelHeight;
            if (origWidth <= 0 || origHeight <= 0)
            {
                return new PreviewContentResult(
                    PreviewContentKind.Unsupported,
                    UnsupportedReason: "图片尺寸无效，无法预览。");
            }

            long totalPixels = (long)origWidth * origHeight;
            if (origWidth > MaxImageDimension || origHeight > MaxImageDimension || totalPixels > MaxImageTotalPixels)
            {
                return new PreviewContentResult(
                    PreviewContentKind.Unsupported,
                    UnsupportedReason: $"图片分辨率过高（{origWidth} × {origHeight}），超过安全预览上限（单边 ≤ 12000 且总像素 ≤ 5000 万）。");
            }

            ct.ThrowIfCancellationRequested();
            fs.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;

            // 同时约束解码目标宽高（按比例取较紧的一边，防止窄而极高的图撑爆内存）
            double scaleW = (double)decodeWidth / origWidth;
            double scaleH = (double)decodeHeight / origHeight;
            if (scaleW < 1.0 || scaleH < 1.0)
            {
                if (scaleW <= scaleH)
                    bmp.DecodePixelWidth = decodeWidth;
                else
                    bmp.DecodePixelHeight = decodeHeight;
            }

            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();

            return new PreviewContentResult(
                PreviewContentKind.Image,
                Image: bmp,
                ImagePixelWidth: origWidth,
                ImagePixelHeight: origHeight);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new PreviewContentResult(
                PreviewContentKind.Unsupported,
                UnsupportedReason: "无法解码此图片（可能是损坏文件或当前系统缺少对应编解码器）。");
        }
    }

    private static PreviewContentResult LoadText(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        byte[] rented = ArrayPool<byte>.Shared.Rent(MaxTextBytes + 1);
        try
        {
            int totalRead = 0;
            using (SafeFileHandle handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                while (totalRead < MaxTextBytes + 1)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = RandomAccess.Read(handle, rented.AsSpan(totalRead, (MaxTextBytes + 1) - totalRead), totalRead);
                    if (n <= 0)
                        break;
                    totalRead += n;
                }
            }

            bool isTruncated = totalRead > MaxTextBytes;
            int length = isTruncated ? MaxTextBytes : totalRead;

            if (length == 0)
            {
                return new PreviewContentResult(
                    PreviewContentKind.Text,
                    Text: string.Empty,
                    EncodingName: "UTF-8",
                    IsTruncated: false);
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, length);

            // 1. 先检查 BOM（UTF-16/UTF-32 天然含 NUL 字节，必须先于 NUL 二进制检测）
            if (TryDetectBom(span, out Encoding? bomEncoding, out string bomName, out int bomLength))
            {
                ReadOnlySpan<byte> body = span.Slice(bomLength);
                string decoded = bomEncoding!.GetString(body);
                return new PreviewContentResult(
                    PreviewContentKind.Text,
                    Text: SanitizeForTextBox(decoded),
                    EncodingName: bomName,
                    IsTruncated: isTruncated);
            }

            // 2. 无 UTF-16/32 BOM 时，检测 NUL 字节判断是否为二进制文件
            if (LooksLikeBinary(span))
            {
                return new PreviewContentResult(
                    PreviewContentKind.Unsupported,
                    UnsupportedReason: "检测到二进制内容，不支持文本预览。");
            }

            // 3. 识别纯 ASCII / 严格 UTF-8
            if (IsAsciiOnly(span))
            {
                string decoded = Encoding.ASCII.GetString(span);
                return new PreviewContentResult(
                    PreviewContentKind.Text,
                    Text: SanitizeForTextBox(decoded),
                    EncodingName: "UTF-8",
                    IsTruncated: isTruncated);
            }

            if (TryDecodeStrictUtf8(span, isTruncated, out string? utf8Text))
            {
                return new PreviewContentResult(
                    PreviewContentKind.Text,
                    Text: SanitizeForTextBox(utf8Text!),
                    EncodingName: "UTF-8",
                    IsTruncated: isTruncated);
            }

            // 4. 回退到 JustZip.Core.Text 编码检测（GBK / Big5 / Shift-JIS / EUC-KR / 437 / 1252）
            EncodingGuess guess = DetectLegacyEncoding(span, isTruncated);
            byte[] exactCopy = span.ToArray();
            string text = FilenameEncodingDetector.Decode(exactCopy, guess.CodePage);

            return new PreviewContentResult(
                PreviewContentKind.Text,
                Text: SanitizeForTextBox(text),
                EncodingName: guess.DisplayName,
                IsTruncated: isTruncated);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryDetectBom(ReadOnlySpan<byte> span, out Encoding? encoding, out string name, out int bomLength)
    {
        if (span.Length >= 4 && span[0] == 0xFF && span[1] == 0xFE && span[2] == 0x00 && span[3] == 0x00)
        {
            encoding = Encoding.UTF32;
            name = "UTF-32 LE";
            bomLength = 4;
            return true;
        }
        if (span.Length >= 4 && span[0] == 0x00 && span[1] == 0x00 && span[2] == 0xFE && span[3] == 0xFF)
        {
            encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            name = "UTF-32 BE";
            bomLength = 4;
            return true;
        }
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            encoding = Encoding.UTF8;
            name = "UTF-8 (BOM)";
            bomLength = 3;
            return true;
        }
        if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xFE)
        {
            encoding = Encoding.Unicode;
            name = "UTF-16 LE";
            bomLength = 2;
            return true;
        }
        if (span.Length >= 2 && span[0] == 0xFE && span[1] == 0xFF)
        {
            encoding = Encoding.BigEndianUnicode;
            name = "UTF-16 BE";
            bomLength = 2;
            return true;
        }

        encoding = null;
        name = string.Empty;
        bomLength = 0;
        return false;
    }

    private static bool LooksLikeBinary(ReadOnlySpan<byte> span)
    {
        int sampleLen = Math.Min(span.Length, 16 * 1024);
        int nulCount = 0;
        for (int i = 0; i < sampleLen; i++)
        {
            if (span[i] == 0)
                nulCount++;
        }

        // 含大量 NUL 字节视为二进制（>= 4 个或占比 >= 0.5%）
        return nulCount >= 4 || (nulCount > 0 && nulCount * 200 >= sampleLen);
    }

    private static bool IsAsciiOnly(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b >= 0x80)
                return false;
        }
        return true;
    }

    private static bool TryDecodeStrictUtf8(ReadOnlySpan<byte> span, bool isTruncated, out string? text)
    {
        ReadOnlySpan<byte> slice = span;
        if (isTruncated && slice.Length > 3)
        {
            // 截断在 256 KB 边界时，末尾 1~3 字节可能切在多字节 UTF-8 字符中间
            int trim = 0;
            int idx = slice.Length - 1;
            while (trim < 3 && idx >= 0 && (slice[idx] & 0xC0) == 0x80)
            {
                trim++;
                idx--;
            }
            if (idx >= 0 && (slice[idx] & 0xC0) == 0xC0)
            {
                trim++;
                slice = slice.Slice(0, slice.Length - trim);
            }
        }

        try
        {
            text = Utf8Strict.GetString(slice);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = null;
            return false;
        }
    }

    private static EncodingGuess DetectLegacyEncoding(ReadOnlySpan<byte> span, bool isTruncated)
    {
        // 取前 8 KB 按行切分样本交给 FilenameEncodingDetector，避免单行截断导致整块淘汰
        int sampleLimit = Math.Min(span.Length, 8 * 1024);
        var samples = new List<byte[]>();
        int start = 0;
        for (int i = 0; i < sampleLimit; i++)
        {
            if (span[i] == (byte)'\n')
            {
                int len = i - start;
                if (len > 0 && span[i - 1] == (byte)'\r')
                    len--;
                if (len > 0)
                    samples.Add(span.Slice(start, len).ToArray());
                start = i + 1;
            }
        }

        if (samples.Count == 0)
        {
            // 无换行符的单行长文本：截断时去掉最后一个高位字节以防切在双字节中间
            int len = sampleLimit;
            if ((isTruncated || sampleLimit < span.Length) && len > 1 && span[len - 1] >= 0x80)
                len--;
            if (len > 0)
                samples.Add(span.Slice(0, len).ToArray());
        }

        return FilenameEncodingDetector.Detect(samples);
    }

    private static string SanitizeForTextBox(string text)
        => text.IndexOf('\0') >= 0 ? text.Replace('\0', '\uFFFD') : text;
}
