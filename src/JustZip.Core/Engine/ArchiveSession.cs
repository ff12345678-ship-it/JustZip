// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using JustZip.Core.Detection;
using JustZip.Core.Extraction;
using JustZip.Core.Interop;
using JustZip.Core.Streams;
using JustZip.Core.Text;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Engine;

/// <summary>
/// 一个已打开的压缩包会话：持有文件句柄、7z.dll 实例与 IInArchive，贯穿“打开 → 列表 → 解压”全过程。
/// </summary>
public sealed unsafe partial class ArchiveSession : IDisposable
{
    private const int HeadReadBytes = 64 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly List<SafeFileHandle> _extraHandles = new();
    private readonly List<object> _comObjects = new();
    private readonly List<IInArchive> _openedArchives = new();
    private readonly List<string> _diagnostics = new();
    private readonly PasswordBox _passwordBox;

    private SevenZipLibrary? _library;
    private IInArchive? _archive;
    private object? _nestedStream; // 内层 tar 的解压流包装对象，必须保活
    private Stream? _nestedBuffer; // 内存/临时文件兜底时承载内层 tar 字节
    private MultiVolumeInStream? _multiVolumeStream; // .001/.002/... 数字分卷零拷贝拼接流
    private bool _archiveOpened;
    private bool _disposed;

    private ArchiveSession(string fullPath, SafeFileHandle handle, OpenOptions options)
    {
        ArchivePath = fullPath;
        _handle = handle;
        _passwordBox = new PasswordBox(options.Password, options.PasswordProvider);
    }

    /// <summary>压缩包完整路径。</summary>
    public string ArchivePath { get; }

    /// <summary>7z.dll 中实际使用的格式名。</summary>
    public string FormatName { get; private set; } = string.Empty;

    /// <summary>识别出的格式。</summary>
    public ArchiveKind Kind { get; private set; }

    /// <summary>压缩包在宿主文件中的起始偏移（&gt;0 表示图种/拼接包）。</summary>
    public long Offset { get; private set; }

    /// <summary>是否为拼接在其它文件里的图种。</summary>
    public bool IsPolyglot { get; private set; }

    /// <summary>条目列表。</summary>
    public IReadOnlyList<ArchiveEntry> Entries { get; private set; } = Array.Empty<ArchiveEntry>();

    /// <summary>ZIP 文件名编码检测结果（仅在需要检测时有值）。</summary>
    public EncodingGuess? Encoding { get; private set; }

    /// <summary>实际通过 ISetProperties 应用到 ZIP handler 的代码页。</summary>
    public int? AppliedCodePage { get; private set; }

    /// <summary>打开时得到的全部候选（按尝试顺序）。</summary>
    public IReadOnlyList<ArchiveCandidate> Candidates { get; private set; } = Array.Empty<ArchiveCandidate>();

    /// <summary>是否为压缩流内嵌 tar（.tar.gz/.tar.zst 等），此时 Entries 是内层 tar 的内容。</summary>
    public bool HasNestedTar { get; private set; }

    /// <summary>打开过程中的提示信息（不支持的格式、编码检测失败等）。</summary>
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    /// <summary>会话期间已知的密码（打开阶段从 PasswordProvider 拿到的）。</summary>
    public string? Password => _passwordBox.Password;

    /// <summary>覆盖当前会话的密码（用于自动试密码复用同一会话）。</summary>
    internal void SetPassword(string? password) => _passwordBox.OverridePassword(password);

    /// <summary>打开压缩包：扫描候选 → 逐个尝试 handler → 读取条目。</summary>
    /// <exception cref="JustZipException">无法识别或 7z.dll 不支持</exception>
    /// <exception cref="WrongPasswordException">需要密码但未提供，或密码错误</exception>
    public static ArchiveSession Open(string path, OpenOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        options ??= new OpenOptions();

        string fullPath = Path.GetFullPath(path);
        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new JustZipException($"无法打开文件：{fullPath}（{ex.Message}）", 0, ex);
        }

        var session = new ArchiveSession(fullPath, handle, options);
        try
        {
            session.OpenCore(options, ct);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>解压（或测试）全部条目。</summary>
    /// <exception cref="OperationCanceledException">已取消</exception>
    /// <exception cref="WrongPasswordException">全部条目都是密码错误</exception>
    /// <exception cref="JustZipException">7z.dll 返回失败 HRESULT</exception>
    public ExtractResult Extract(ExtractOptions options, IProgress<ExtractProgress>? progress = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(options);

        IInArchive archive = _archive ?? throw new JustZipException("压缩包未打开");
        ct.ThrowIfCancellationRequested();

        uint[]? sortedIndices = null;
        IEnumerable<string> planPaths;
        if (options.Indices is not null)
        {
            sortedIndices = options.Indices.Distinct().OrderBy(x => x).ToArray();
            var selected = new List<string>(sortedIndices.Length);
            foreach (uint idx in sortedIndices)
            {
                if (idx < (uint)Entries.Count)
                    selected.Add(Entries[(int)idx].Path);
            }
            planPaths = selected;
        }
        else
        {
            planPaths = Entries.Select(e => e.Path);
        }

        ExtractPlan plan = SmartExtractPlanner.Plan(
            ArchivePath,
            planPaths,
            options.DestinationParent,
            options.Smart,
            IsPolyglot);

        if (sortedIndices is { Length: 0 })
            return new ExtractResult(plan.TargetDirectory, 0, 0, 0, Array.Empty<string>());

        // 测试模式不创建任何文件和目录。记录是否由本次新建，若取消/密码错误且未写出任何文件则清理空目录。
        bool createdTargetDir = false;
        if (!options.TestOnly)
        {
            createdTargetDir = plan.CreatedFolder && !Directory.Exists(plan.TargetDirectory);
            Directory.CreateDirectory(plan.TargetDirectory);
        }

        string? motw = options.PropagateMarkOfTheWeb && !options.TestOnly
            ? MarkOfTheWeb.ReadZoneIdentifier(ArchivePath)
            : null;

        _passwordBox.ResetOperation();
        var callback = new ExtractCallback(Entries, plan, options, _passwordBox, motw, progress, ct);
        int hr;
        bool succeeded = false;
        try
        {
            if (sortedIndices is not null)
            {
                fixed (uint* pIndices = sortedIndices)
                {
                    hr = archive.Extract(pIndices, (uint)sortedIndices.Length, options.TestOnly ? 1 : 0, callback);
                }
            }
            else
            {
                hr = archive.Extract(null, 0xFFFFFFFF, options.TestOnly ? 1 : 0, callback);
            }
        }
        finally
        {
            // 7z.dll 中途返回时不会调用 SetOperationResult，这里收尾关闭残留句柄、删除半截文件。
            callback.Cleanup();
        }

        try
        {
            if (ct.IsCancellationRequested || (hr == HResult.E_ABORT && callback.UserCancelled))
                throw new OperationCanceledException(ct);

            if (_passwordBox.ProviderException is not null)
                throw new JustZipException($"密码提供器异常：{_passwordBox.ProviderException.Message}", HResult.E_ABORT, _passwordBox.ProviderException);

            if (hr != HResult.S_OK)
            {
                if (_passwordBox.Aborted || callback.PasswordAborted)
                    throw new WrongPasswordException("需要密码，但未提供。");
                if (callback.WrongPasswordCount > 0 || (callback.EncryptedFailureCount > 0 && callback.EncryptedSuccessCount == 0))
                    throw new WrongPasswordException("密码错误：所有加密条目都解密失败。");
                throw new JustZipException($"解压失败（0x{hr:X8}，CRC={callback.CrcErrorCount}，数据错误={callback.DataErrorCount}，密码错误={callback.WrongPasswordCount}）", hr);
            }

            if (!options.TestOnly)
                callback.ApplyDirectoryTimestamps();

            // 结束时补报一次 100%（小文件可能只报告过 0.0%）。
            callback.ReportFinal();

            if (callback.WrongPasswordCount > 0 || (callback.EncryptedFailureCount > 0 && callback.EncryptedSuccessCount == 0))
                throw new WrongPasswordException("密码错误：所有加密条目都解密失败。");

            succeeded = true;
            return new ExtractResult(plan.TargetDirectory, callback.FilesWritten, callback.ItemsSkipped, callback.Errors, callback.Messages);
        }
        finally
        {
            if (!succeeded && createdTargetDir && callback.FilesWritten == 0)
            {
                TryDeleteEmptyDirectory(plan.TargetDirectory);
            }
        }
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_archive != null && _archiveOpened)
        {
            // 先关内层（tar）再关外层（gz…）
            for (int i = _openedArchives.Count - 1; i >= 0; i--)
            {
                try
                {
                    _openedArchives[i].Close();
                }
                catch
                {
                    // 忽略：关闭失败不应影响句柄释放
                }
            }
        }
        _openedArchives.Clear();
        _nestedStream = null;
        _nestedBuffer?.Dispose();
        _nestedBuffer = null;
        _multiVolumeStream?.Dispose();
        _multiVolumeStream = null;

        foreach (object obj in _comObjects)
        {
            try
            {
                SevenZipLibrary.ReleaseComObject(obj);
            }
            catch
            {
            }
        }
        _comObjects.Clear();
        _archive = null;
        _archiveOpened = false;

        lock (_extraHandles)
        {
            foreach (SafeFileHandle h in _extraHandles)
            {
                try
                {
                    h.Dispose();
                }
                catch
                {
                }
            }
            _extraHandles.Clear();
        }

        _handle.Dispose();
        _library?.Dispose();
        _library = null;
    }

    // ---- 打开流程 ----

    private void OpenCore(OpenOptions options, CancellationToken ct)
    {
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        _multiVolumeStream = TryBuildMultiVolumeStream();
        long fileLength = _multiVolumeStream != null
            ? _multiVolumeStream.Length
            : RandomAccess.GetLength(_handle);
        var attempts = new List<CandidateAttempt>();
        // 只加载一次，随会话一起释放
        _library = SevenZipLibrary.Load(options.SevenZipDllPath);

        if (_multiVolumeStream != null)
        {
            byte[] head = ReadHeadFromMultiVolume(_multiVolumeStream, HeadReadBytes);
            ArchiveKind kind = ArchiveSignatures.DetectAt(head);
            if (kind != ArchiveKind.Unknown)
                attempts.Add(new CandidateAttempt(new ArchiveCandidate(kind, 0, null, 0.99, "multivolume-head"), null));

            // 若内层不是压缩包（纯二进制切割），回退到 7z.dll 的 Split handler
            FormatInfo? splitFormat = _library.FindByName("Split");
            if (splitFormat != null)
                attempts.Add(new CandidateAttempt(new ArchiveCandidate(ArchiveKind.Other, 0, null, 0.1, "multivolume-split-fallback"), splitFormat));
        }
        else if (options.PolyglotScan)
        {
            foreach (ArchiveCandidate c in PolyglotScanner.Scan(_handle, fileLength, options.ScanOptions, null, ct))
                attempts.Add(new CandidateAttempt(c, null));
        }
        else
        {
            byte[] head = ReadHead(fileLength, HeadReadBytes);
            ArchiveKind kind = ArchiveSignatures.DetectAt(head);
            if (kind != ArchiveKind.Unknown && ArchiveSignatures.Validate(_handle, fileLength, 0, kind))
                attempts.Add(new CandidateAttempt(new ArchiveCandidate(kind, 0, null, 0.99, "head"), null));
        }

        if (attempts.Count == 0)
            AddFallbackCandidates(attempts, fileLength);

        Candidates = attempts.Select(a => a.Candidate).ToArray();

        var failures = new List<string>();
        foreach (CandidateAttempt attempt in attempts)
        {
            ct.ThrowIfCancellationRequested();

            string? formatName = FormatNames.ForKind(attempt.Candidate.Kind);
            FormatInfo? format = attempt.Format ?? (formatName != null ? _library.FindByName(formatName) : null);
            if (format == null)
            {
                string msg = $"当前 7z.dll 不支持该格式：{(formatName ?? attempt.Candidate.Kind.ToString())}";
                _diagnostics.Add(msg);
                failures.Add(msg);
                continue;
            }

            if (TryOpen(attempt, format, fileLength, options, ct, out string? failure))
                return;

            if (failure != null)
            {
                _diagnostics.Add(failure);
                failures.Add(failure);
            }
        }

        ct.ThrowIfCancellationRequested();

        if (_passwordBox.ProviderException is not null)
            throw new JustZipException($"密码提供器异常：{_passwordBox.ProviderException.Message}", HResult.E_ABORT, _passwordBox.ProviderException);
        if (_passwordBox.Aborted)
            throw new WrongPasswordException("需要密码，但未提供。");
        if (_passwordBox.Asked)
            throw new WrongPasswordException("密码错误，或压缩包头已加密。");

        throw new JustZipException(failures.Count > 0
            ? "无法识别的压缩包：" + string.Join("；", failures)
            : "无法识别的压缩包");
    }

    private bool TryOpen(CandidateAttempt attempt, FormatInfo format, long fileLength, OpenOptions options,
        CancellationToken ct, out string? failure)
    {
        failure = null;
        long offset = attempt.Candidate.Offset;
        if (offset < 0 || offset >= fileLength)
        {
            failure = $"{format.Name} @ 偏移 {offset}：偏移越界";
            return false;
        }

        long length = attempt.Candidate.Length ?? fileLength - offset;
        if (length <= 0)
        {
            failure = $"{format.Name} @ 偏移 {offset}：长度无效";
            return false;
        }

        IInArchive archive;
        try
        {
            archive = _library!.CreateInArchive(format.ClassId);
        }
        catch (JustZipException ex)
        {
            failure = ex.Message;
            return false;
        }

        object comObject = archive;
        bool opened = false;
        var candidateHandles = new List<SafeFileHandle>();
        var openCallback = new OpenCallback(
            Path.GetFileName(ArchivePath),
            Path.GetDirectoryName(ArchivePath) ?? string.Empty,
            _passwordBox,
            candidateHandles,
            ct);

        try
        {
            bool isZip = attempt.Candidate.Kind == ArchiveKind.Zip ||
                         string.Equals(format.Name, "zip", StringComparison.OrdinalIgnoreCase);
            if (isZip)
            {
                (EncodingGuess? guess, int? codePage) = DetermineZipCodePage(options);
                Encoding = guess;
                if (codePage is { } cp)
                {
                    if (TrySetCodePage(comObject, cp, out int setHr))
                    {
                        AppliedCodePage = cp;
                    }
                    else
                    {
                        _diagnostics.Add($"设置代码页 {cp} 失败（0x{setHr:X8}），改用 7z.dll 默认解码");
                    }
                }
            }

            IInStream stream;
            if (_multiVolumeStream != null && !string.Equals(format.Name, "Split", StringComparison.OrdinalIgnoreCase))
            {
                _multiVolumeStream.Seek(0, 0, null);
                stream = _multiVolumeStream;
            }
            else
            {
                stream = new OffsetInStream(_handle, offset, length);
            }
            int hr = archive.Open(stream, null, openCallback);
            ct.ThrowIfCancellationRequested();
            if (hr != HResult.S_OK)
            {
                failure = $"{format.Name} @ 偏移 {offset}：打开失败（0x{hr:X8}）";
                return false;
            }

            opened = true;
            _archive = archive;
            _archiveOpened = true;
            _comObjects.Add(comObject);
            _openedArchives.Add(archive);

            FormatName = format.Name;
            Kind = attempt.Candidate.Kind is ArchiveKind.Unknown or ArchiveKind.Other
                ? FormatNames.KindForFormatName(format.Name)
                : attempt.Candidate.Kind;
            Offset = offset;
            IsPolyglot = offset > 0 || Candidates.Count > 1;
            Entries = ReadEntries(archive, Path.GetFileNameWithoutExtension(ArchivePath));
            TryOpenNestedTar(format, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = $"{format.Name} @ 偏移 {offset}：{ex.Message}";
            return false;
        }
        finally
        {
            if (!opened)
            {
                try
                {
                    archive.Close();
                }
                catch
                {
                }
                SevenZipLibrary.ReleaseComObject(comObject);

                lock (candidateHandles)
                {
                    foreach (SafeFileHandle h in candidateHandles)
                    {
                        try { h.Dispose(); } catch { }
                    }
                    candidateHandles.Clear();
                }
            }
            else
            {
                lock (_extraHandles)
                {
                    _extraHandles.AddRange(candidateHandles);
                }
            }
        }
    }

    /// <summary>内层 tar 走内存解压时的体积上限（解压后）。</summary>
    private const ulong MaxNestedTarMemoryBytes = 64UL * 1024 * 1024;

    /// <summary>
    /// 附加目标：gz/bz2/xz/zstd 里只有一个条目且看起来是 tar 时，把它解压到内存再用 tar handler 打开，
    /// 实现 .tar.gz / .tar.zst 一步解压（Entries 直接显示 tar 内容）。失败则保持外层归档不变。
    /// <para>
    /// 实测 7-Zip 26.06：gzip/bzip2/zstd handler 根本没有实现 IInArchiveGetStream（只有 xz/tar 实现了，
    /// 且其 IID 是组 06 / 0x40），而 tar handler 的 OpenSeq 返回 S_OK 后 GetNumberOfItems 给出 0xFFFFFFFF，
    /// 所以唯一可行路径是“解压到内存 + 标准 Open”。解压后超过 <see cref="MaxNestedTarMemoryBytes"/> 时不展开。
    /// </para>
    /// </summary>
    private void TryOpenNestedTar(FormatInfo outerFormat, CancellationToken ct)
    {
        if (_archive == null || _library == null || Entries.Count != 1)
            return;

        if (Kind is not (ArchiveKind.Gzip or ArchiveKind.Bzip2 or ArchiveKind.Xz or ArchiveKind.Zstd))
            return;

        if (!LooksLikeTar(Entries[0].Path, ArchivePath))
            return;

        FormatInfo? tarFormat = _library.FindByName("tar");
        if (tarFormat == null)
            return;

        IInArchive outer = _archive;
        var buffer = new SpillToTempStream();
        bool bufferTransferred = false;
        try
        {
            var memoryCallback = new MemoryExtractCallback(buffer, ct);
            try
            {
                uint index = 0;
                int extractHr = outer.Extract(&index, 1, 0, memoryCallback);
                ct.ThrowIfCancellationRequested();
                if (extractHr != HResult.S_OK || !memoryCallback.Success)
                {
                    _diagnostics.Add($"内层 tar 未展开：取出条目失败（0x{extractHr:X8}）");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _diagnostics.Add($"内层 tar 未展开：{ex.Message}");
                return;
            }

            buffer.Position = 0;

            IInArchive tarArchive;
            try
            {
                tarArchive = _library.CreateInArchive(tarFormat.ClassId);
            }
            catch (JustZipException ex)
            {
                _diagnostics.Add(ex.Message);
                return;
            }

            object tarObject = tarArchive;
            bool opened = false;
            try
            {
                // 实测 7-Zip 26.06：tar handler 的 OpenSeq 返回 S_OK，但 GetNumberOfItems 给出 0xFFFFFFFF，
                // 无法枚举条目；所以这里用标准 Open（内存/临时文件流可 seek）。
                var tarStream = new ManagedInStream(buffer);
                int hr = tarArchive.Open(tarStream, null, null);
                if (hr != HResult.S_OK)
                {
                    _diagnostics.Add($"内层 tar 未展开：tar 打开失败（0x{hr:X8}，不是 tar）");
                    return;
                }

                List<ArchiveEntry> tarEntries = ReadEntries(tarArchive, Path.GetFileNameWithoutExtension(ArchivePath));

                opened = true;
                bufferTransferred = true;
                _nestedStream = tarStream;
                _nestedBuffer = buffer;
                _comObjects.Add(tarObject);
                _openedArchives.Add(tarArchive);
                _archive = tarArchive;
                Entries = tarEntries;
                HasNestedTar = true;
                _diagnostics.Add($"已展开内层 tar（{outerFormat.Name} → tar，{tarEntries.Count} 项）");
            }
            catch (Exception ex)
            {
                _diagnostics.Add($"展开内层 tar 失败：{ex.Message}");
            }
            finally
            {
                if (!opened)
                {
                    try
                    {
                        tarArchive.Close();
                    }
                    catch
                    {
                    }
                    SevenZipLibrary.ReleaseComObject(tarObject);
                }
            }
        }
        finally
        {
            if (!bufferTransferred)
                buffer.Dispose();
        }
    }

    /// <summary>条目名以 .tar 结尾，或压缩包文件名是常见的 tar 复合扩展名。</summary>
    private static bool LooksLikeTar(string entryPath, string archivePath)
    {
        if (entryPath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            return true;

        string name = Path.GetFileName(archivePath);
        foreach (string suffix in TarSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static readonly string[] TarSuffixes =
    [
        ".tar.gz", ".tgz", ".tar.bz2", ".tbz2", ".tbz", ".tar.xz", ".txz", ".tar.zst", ".tzst", ".tar.lzma",
    ];

    /// <summary>候选为空时的兜底：按扩展名、按各 handler 的签名匹配文件头，全部在偏移 0 尝试。</summary>
    private void AddFallbackCandidates(List<CandidateAttempt> attempts, long fileLength)
    {
        var used = new HashSet<int>();

        string ext = Path.GetExtension(ArchivePath);
        FormatInfo? byExtension = _library!.FindByExtension(ext);
        if (byExtension != null)
        {
            used.Add(byExtension.Index);
            attempts.Add(new CandidateAttempt(
                new ArchiveCandidate(FormatNames.KindForFormatName(byExtension.Name), 0, null, 0.5, "ext"), byExtension));
        }

        byte[] head = ReadHead(fileLength, HeadReadBytes);
        if (head.Length == 0)
            return;

        var bySignature = new List<FormatInfo>();
        foreach (FormatInfo f in _library.Formats)
        {
            if (f.Signature == null || used.Contains(f.Index))
                continue;
            if (f.SigOffset + (long)f.Signature.Length > head.Length)
                continue;
            if (head.AsSpan((int)f.SigOffset, f.Signature.Length).SequenceEqual(f.Signature))
                bySignature.Add(f);
        }

        bySignature.Sort((a, b) => a.SigOffset != b.SigOffset ? a.SigOffset.CompareTo(b.SigOffset) : a.Index.CompareTo(b.Index));
        foreach (FormatInfo f in bySignature)
        {
            attempts.Add(new CandidateAttempt(
                new ArchiveCandidate(FormatNames.KindForFormatName(f.Name), 0, null, 0.4, "signature"), f));
        }
    }

    /// <summary>ZIP 代码页：显式指定优先，否则读中央目录原始文件名做检测。</summary>
    private (EncodingGuess? Guess, int? CodePage) DetermineZipCodePage(OpenOptions options)
    {
        if (options.CodePage is { } explicitCodePage)
            return (null, explicitCodePage);

        try
        {
            long length = RandomAccess.GetLength(_handle);
            ZipCentralDirectoryInfo? info = ZipCentralDirectory.FindFromTail(_handle, length);
            if (info == null)
                return (null, null);

            IReadOnlyList<ZipRawName> names = ZipCentralDirectory.ReadRawNames(_handle, info);
            if (names.Count == 0)
                return (null, null);

            EncodingGuess? guess = FilenameEncodingDetector.DetectForZip(names);
            return guess == null ? (null, null) : (guess, guess.CodePage);
        }
        catch (NotImplementedException)
        {
            // 编码检测模块尚未就绪：当作“未检测”，交给 7z.dll 默认处理。
            _diagnostics.Add("文件名编码检测不可用，使用 7z.dll 默认解码");
            return (null, null);
        }
        catch (Exception ex)
        {
            _diagnostics.Add($"编码检测失败：{ex.Message}");
            return (null, null);
        }
    }

    private static bool TrySetCodePage(object comObject, int codePage, out int hr)
    {
        hr = HResult.E_NOTIMPL;
        if (comObject is not ISetProperties setProperties)
            return false;

        nint name = Marshal.StringToHGlobalUni("cp");
        try
        {
            nint* names = stackalloc nint[1];
            names[0] = name;
            PropVariant value = PropVariant.FromUInt32((uint)codePage);
            hr = setProperties.SetProperties(names, &value, 1);
            return hr == HResult.S_OK;
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }

    // ---- 条目读取 ----

    private static List<ArchiveEntry> ReadEntries(IInArchive archive, string fallbackName)
    {
        uint count = 0;
        int hr = archive.GetNumberOfItems(&count);
        if (hr != HResult.S_OK)
            throw new JustZipException($"GetNumberOfItems 失败（0x{hr:X8}）", hr);

        var list = new List<ArchiveEntry>((int)Math.Min(count, 1_000_000u));
        for (uint i = 0; i < count; i++)
            list.Add(ReadEntry(archive, i, fallbackName));
        return list;
    }

    private static ArchiveEntry ReadEntry(IInArchive archive, uint index, string fallbackName)
    {
        string? path = GetString(archive, index, PropId.Path);
        bool isDir = GetBool(archive, index, PropId.IsDir);
        ulong size = GetUInt64(archive, index, PropId.Size) ?? 0;
        ulong? packSize = GetUInt64(archive, index, PropId.PackSize);
        DateTime? mtime = GetFileTime(archive, index, PropId.MTime);
        DateTime? ctime = GetFileTime(archive, index, PropId.CTime);
        uint? attrib = GetUInt32(archive, index, PropId.Attrib);
        bool encrypted = GetBool(archive, index, PropId.Encrypted);
        uint? crc = GetUInt32(archive, index, PropId.Crc);
        bool symLink = IsLinkProperty(archive, index, PropId.SymLink) || IsLinkProperty(archive, index, PropId.HardLink);

        // gz/xz 等单文件流没有条目名：用压缩包文件名去掉最后一个扩展名代替。
        if (string.IsNullOrEmpty(path))
            path = fallbackName;

        return new ArchiveEntry(index, path, isDir, size, packSize, mtime, ctime, attrib, encrypted, crc, symLink);
    }

    private static bool IsLinkProperty(IInArchive archive, uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (archive.GetProperty(index, propId, &pv) != HResult.S_OK)
                return false;
            return pv.AsBool() || !string.IsNullOrEmpty(pv.AsString());
        }
        finally
        {
            pv.Clear();
        }
    }

    private static string? GetString(IInArchive archive, uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (archive.GetProperty(index, propId, &pv) != HResult.S_OK)
                return null;
            return pv.AsString();
        }
        finally
        {
            pv.Clear();
        }
    }

    private static bool GetBool(IInArchive archive, uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (archive.GetProperty(index, propId, &pv) != HResult.S_OK)
                return false;
            return pv.AsBool();
        }
        finally
        {
            pv.Clear();
        }
    }

    private static ulong? GetUInt64(IInArchive archive, uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (archive.GetProperty(index, propId, &pv) != HResult.S_OK)
                return null;
            return pv.AsUInt64();
        }
        finally
        {
            pv.Clear();
        }
    }

    private static uint? GetUInt32(IInArchive archive, uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (archive.GetProperty(index, propId, &pv) != HResult.S_OK)
                return null;
            return pv.AsUInt32();
        }
        finally
        {
            pv.Clear();
        }
    }

    private static DateTime? GetFileTime(IInArchive archive, uint index, uint propId)
    {
        PropVariant pv = default;
        try
        {
            if (archive.GetProperty(index, propId, &pv) != HResult.S_OK)
                return null;
            return pv.AsFileTime();
        }
        finally
        {
            pv.Clear();
        }
    }

    // ---- 工具 ----

    private byte[] ReadHead(long fileLength, int maxBytes)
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
                int read = RandomAccess.Read(_handle, buffer.AsSpan(total, len - total), total);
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

    [GeneratedRegex(@"^(.+)\.(\d{3,})$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericVolumeRegex();

    private MultiVolumeInStream? TryBuildMultiVolumeStream()
    {
        string fileName = Path.GetFileName(ArchivePath);
        Match m = NumericVolumeRegex().Match(fileName);
        if (!m.Success)
            return null;

        string dir = Path.GetDirectoryName(ArchivePath) ?? string.Empty;
        if (string.IsNullOrEmpty(dir))
            return null;

        string baseName = m.Groups[1].Value;
        int digits = m.Groups[2].Value.Length;
        string firstVolName = $"{baseName}.{1.ToString().PadLeft(digits, '0')}";
        string firstVolPath = Path.Combine(dir, firstVolName);
        if (!File.Exists(firstVolPath))
            return null;

        string? realBase = OpenCallback.GetFinalDirectoryPath(dir);
        if (realBase == null)
            return null;

        var volHandles = new List<SafeFileHandle>();
        var volLengths = new List<long>();

        for (int idx = 1; ; idx++)
        {
            string volPath = Path.Combine(dir, $"{baseName}.{idx.ToString().PadLeft(digits, '0')}");
            if (!File.Exists(volPath))
                break;

            SafeFileHandle h;
            try
            {
                h = File.OpenHandle(volPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            string? realPath = OpenCallback.GetFinalPath(h);
            if (realPath == null || !realPath.StartsWith(realBase, StringComparison.OrdinalIgnoreCase))
            {
                h.Dispose();
                break;
            }

            lock (_extraHandles)
            {
                _extraHandles.Add(h);
            }
            volHandles.Add(h);
            volLengths.Add(RandomAccess.GetLength(h));
        }

        return volHandles.Count > 0 ? new MultiVolumeInStream(volHandles, volLengths) : null;
    }

    private static byte[] ReadHeadFromMultiVolume(MultiVolumeInStream stream, int maxBytes)
    {
        int len = (int)Math.Min(maxBytes, stream.Length);
        if (len <= 0)
            return Array.Empty<byte>();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            stream.Seek(0, 0, null);
            uint read = 0;
            fixed (byte* p = buffer)
            {
                stream.Read(p, (uint)len, &read);
            }
            stream.Seek(0, 0, null);
            return buffer.AsSpan(0, (int)read).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed record CandidateAttempt(ArchiveCandidate Candidate, FormatInfo? Format);
}
