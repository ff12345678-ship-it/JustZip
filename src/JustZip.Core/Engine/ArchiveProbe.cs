// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Text;
using JustZip.Core.Detection;
using JustZip.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Engine;

/// <summary>探测报告：候选列表、文件头格式、ZIP 编码检测结果。全程不加载 7z.dll。</summary>
/// <param name="Path">文件完整路径</param>
/// <param name="FileLength">文件长度</param>
/// <param name="HeadKind">文件头识别出的格式</param>
/// <param name="Candidates">压缩包候选（按置信度降序）</param>
/// <param name="ZipInfo">尾部 ZIP 中央目录信息（存在时）</param>
/// <param name="RawNameCount">参与编码检测的原始文件名数量</param>
/// <param name="Encoding">ZIP 文件名编码检测结果</param>
/// <param name="Note">补充说明（如编码检测不可用）</param>
public sealed record ProbeReport(
    string Path,
    long FileLength,
    ArchiveKind HeadKind,
    IReadOnlyList<ArchiveCandidate> Candidates,
    ZipCentralDirectoryInfo? ZipInfo,
    int RawNameCount,
    EncodingGuess? Encoding,
    string? Note = null);

/// <summary>不依赖 7z.dll 的探测：给 CLI 的 probe 命令用。</summary>
public static class ArchiveProbe
{
    private const int HeadReadBytes = 64 * 1024;

    /// <summary>探测文件：候选列表 + 文件头格式 + ZIP 编码检测。</summary>
    public static ProbeReport Probe(string path, OpenOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        options ??= new OpenOptions();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        string fullPath = Path.GetFullPath(path);
        using SafeFileHandle handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        long fileLength = RandomAccess.GetLength(handle);

        byte[] head = ReadHead(handle, fileLength, HeadReadBytes);
        ArchiveKind headKind = ArchiveSignatures.DetectAt(head);

        List<ArchiveCandidate> candidates;
        if (options.PolyglotScan)
        {
            candidates = PolyglotScanner.Scan(handle, fileLength, options.ScanOptions).ToList();
        }
        else
        {
            candidates = new List<ArchiveCandidate>();
            if (headKind != ArchiveKind.Unknown && ArchiveSignatures.Validate(handle, fileLength, 0, headKind))
                candidates.Add(new ArchiveCandidate(headKind, 0, null, 0.99, "head"));
        }

        ZipCentralDirectoryInfo? zipInfo = null;
        int rawNameCount = 0;
        EncodingGuess? encoding = null;
        string? note = null;

        if (options.CodePage is { } explicitCodePage)
        {
            note = $"已指定代码页 {explicitCodePage}，跳过自动检测";
        }
        else
        {
            try
            {
                zipInfo = ZipCentralDirectory.FindFromTail(handle, fileLength);
                if (zipInfo != null)
                {
                    IReadOnlyList<ZipRawName> names = ZipCentralDirectory.ReadRawNames(handle, zipInfo);
                    rawNameCount = names.Count;
                    if (names.Count > 0)
                        encoding = FilenameEncodingDetector.DetectForZip(names);
                }
            }
            catch (NotImplementedException)
            {
                note = "文件名编码检测不可用";
            }
            catch (Exception ex)
            {
                note = $"编码检测失败：{ex.Message}";
            }
        }

        return new ProbeReport(fullPath, fileLength, headKind, candidates, zipInfo, rawNameCount, encoding, note);
    }

    private static byte[] ReadHead(SafeFileHandle handle, long fileLength, int maxBytes)
    {
        int len = (int)Math.Min(fileLength, maxBytes);
        if (len <= 0)
            return [];

        byte[] buffer = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            int total = 0;
            while (total < len)
            {
                int read = RandomAccess.Read(handle, buffer.AsSpan(total, len - total), total);
                if (read == 0)
                    break;
                total += read;
            }
            return buffer.AsSpan(0, total).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
