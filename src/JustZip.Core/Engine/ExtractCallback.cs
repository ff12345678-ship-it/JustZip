// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Extraction;
using JustZip.Core.Interop;
using JustZip.Core.Streams;

namespace JustZip.Core.Engine;

/// <summary>
/// 解压阶段的回调：路径安全化、冲突处理、写盘、时间戳/属性/MOTW、进度与取消。
/// 所有方法 try/catch 全包，绝不让异常穿越 COM 边界。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class ExtractCallback : IArchiveExtractCallback, ICryptoGetTextPassword
{
    private const int StateNone = 0, StateFile = 1, StateDirectory = 2, StateSkipped = 3;

    /// <summary>只保留 ReadOnly/Hidden/System/Archive 四个属性位。</summary>
    private const uint AttributeMask = 0x1 | 0x2 | 0x4 | 0x20;

    private static readonly long MinReportIntervalTicks = Stopwatch.Frequency / 20; // 50ms

    private readonly IReadOnlyList<ArchiveEntry> _entries;
    private readonly ExtractPlan _plan;
    private readonly ExtractOptions _options;
    private readonly PasswordBox _password;
    private readonly string? _motw;
    private readonly IProgress<ExtractProgress>? _progress;
    private readonly CancellationToken _ct;

    private readonly List<string> _messages = new();
    private readonly List<(string Path, ArchiveEntry Entry)> _pendingDirs = new();
    private readonly CommitQueue _commits = new();

    private long _total;
    private long _completed;
    private long _lastReportTicks;
    private int _itemsDone;

    // 当前条目状态（GetStream 写入，SetOperationResult 清空）
    private FileOutStream? _currentStream;
    private string? _currentFullPath;
    private string? _currentOriginalFullPath;
    private string? _currentTempPath;
    private bool _currentAllowOverwrite;
    private bool _currentIsRename;
    private ArchiveEntry? _currentEntry;
    private int _currentState;
    private readonly List<(string FromRel, string ToRel)> _dirRenames = new();
    private readonly HashSet<string> _blockedDirs = new(StringComparer.OrdinalIgnoreCase);

    public ExtractCallback(IReadOnlyList<ArchiveEntry> entries, ExtractPlan plan, ExtractOptions options,
        PasswordBox password, string? motw, IProgress<ExtractProgress>? progress, CancellationToken ct)
    {
        _entries = entries;
        _plan = plan;
        _options = options;
        _password = password;
        _motw = motw;
        _progress = progress;
        _ct = ct;
    }

    /// <summary>成功写出的文件数。</summary>
    public int FilesWritten { get; private set; }

    /// <summary>被跳过的条目数（不安全路径、符号链接、冲突跳过）。</summary>
    public int ItemsSkipped { get; private set; }

    /// <summary>出错条目数。</summary>
    public int Errors { get; private set; }

    /// <summary>其中属于密码错误的条目数。</summary>
    public int PasswordErrors { get; private set; }
    public int DecodedOkCount { get; private set; }
    public int WrongPasswordCount { get; private set; }
    public int CrcErrorCount { get; private set; }
    public int DataErrorCount { get; private set; }
    public int EncryptedSuccessCount { get; private set; }
    public int EncryptedFailureCount { get; private set; }

    /// <summary>用户在覆盖确认里选择了取消。</summary>
    public bool UserCancelled { get; private set; }

    /// <summary>7z.dll 要密码但我们拿不到。</summary>
    public bool PasswordAborted => _password.Aborted;

    /// <summary>过程消息。</summary>
    public IReadOnlyList<string> Messages => _messages;

    // ---- IProgress ----

    public int SetTotal(ulong total)
    {
        try
        {
            Interlocked.Exchange(ref _total, (long)total);
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    public int SetCompleted(ulong* completeValue)
    {
        try
        {
            if (completeValue != null)
                Interlocked.Exchange(ref _completed, (long)*completeValue);

            MaybeReport();

            return _ct.IsCancellationRequested ? HResult.E_ABORT : HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    // ---- IArchiveExtractCallback ----

    public int GetStream(uint index, out ISequentialOutStream? outStream, int askExtractMode)
    {
        outStream = null;
        try
        {
            if (_ct.IsCancellationRequested)
                return HResult.E_ABORT;

            _currentStream = null;
            _currentFullPath = null;
            _currentState = StateNone;

            if (index >= (uint)_entries.Count)
                return HResult.E_INVALIDARG;

            ArchiveEntry entry = _entries[(int)index];
            _currentEntry = entry;

            // 测试/跳过等模式不落盘（--test 走的就是 AskMode.Test）。
            if (askExtractMode != AskMode.Extract)
                return HResult.S_OK;

            string entryPath = entry.Path;
            if (!string.IsNullOrEmpty(_options.StripPathPrefix))
            {
                if (!TryStripPrefix(entryPath, _options.StripPathPrefix, out string? stripped) || string.IsNullOrEmpty(stripped))
                {
                    SkipEntry(entry, $"路径不匹配前缀或为空：{entry.Path}");
                    return HResult.S_OK;
                }
                entryPath = stripped;
            }

            string? rel = SafePathResolver.Sanitize(entryPath);
            if (rel == null)
            {
                SkipEntry(entry, $"已拦截不安全路径：{entry.Path}");
                return HResult.S_OK;
            }

            rel = ApplyDirRenames(ApplyRootRename(rel));

            string? full = SafePathResolver.ResolveUnder(_plan.TargetDirectory, rel);
            if (full == null)
            {
                SkipEntry(entry, $"路径越界，已跳过：{entry.Path}");
                return HResult.S_OK;
            }

            if (entry.IsLink)
            {
                SkipEntry(entry, $"符号链接未创建（MVP）：{entry.Path}");
                return HResult.S_OK;
            }

            if (SafePathResolver.HasReparsePointInPath(_plan.TargetDirectory, full))
            {
                SkipEntry(entry, $"检测到重解析点/符号链接，已跳过：{entry.Path}");
                return HResult.S_OK;
            }

            // 同一路径（或其父路径）还在后台提交中时先等它落盘
            _commits.DrainIfBlocks(full);

            if (entry.IsDirectory)
            {
                if (!TryEnsureDirectory(entry, ref rel, ref full, isDirectoryEntry: true))
                    return UserCancelled ? HResult.E_ABORT : HResult.S_OK;
                _currentState = StateDirectory;
                _currentFullPath = full;
                _pendingDirs.Add((full, entry));
                return HResult.S_OK;
            }

            if (_options.MaxFileBytes is { } maxBytes && entry.Size > (ulong)Math.Max(0, maxBytes))
            {
                SkipEntry(entry, $"超过大小上限，已跳过：{entry.Path}");
                return HResult.S_OK;
            }

            if (!TryEnsureDirectory(entry, ref rel, ref full, isDirectoryEntry: false))
                return UserCancelled ? HResult.E_ABORT : HResult.S_OK;
            string? parent = Path.GetDirectoryName(full);

            string originalFull = full;
            _currentOriginalFullPath = originalFull;
            _currentAllowOverwrite = false;
            _currentIsRename = false;
            if (File.Exists(full) || Directory.Exists(full))
            {
                if (!ResolveConflict(entry, ref full, out bool allowOverwrite, out bool isRename))
                    return UserCancelled ? HResult.E_ABORT : HResult.S_OK;
                _currentAllowOverwrite = allowOverwrite;
                _currentIsRename = isRename;
            }

            string dir = parent ?? _plan.TargetDirectory;
            string tempPath = Path.Combine(dir, $".~justzip-{Guid.NewGuid():N}.tmp");
            if (SafePathResolver.HasReparsePointInPath(_plan.TargetDirectory, tempPath))
            {
                SkipEntry(entry, $"检测到重解析点/符号链接，已跳过：{entry.Path}");
                return HResult.S_OK;
            }
            long prealloc = (entry.Size is > 0 and <= long.MaxValue) ? (long)entry.Size : 0;

            // 缓冲按文件大小取：小文件整个留在缓冲里，实际写盘也落到后台；避免每个小文件分配 1MB
            int bufferSize = prealloc is > 0 and < (1 << 20) ? (int)Math.Max(4096, prealloc + 1) : 1 << 20;

            FileStream fs;
            try
            {
                fs = new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = bufferSize,
                    PreallocationSize = prealloc,
                });
            }
            catch (IOException) when (prealloc > 0)
            {
                fs = new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = bufferSize,
                });
            }

            _currentTempPath = tempPath;
            _currentFullPath = full;
            _currentState = StateFile;
            try
            {
                _currentStream = new FileOutStream(fs, _options.MaxFileBytes ?? long.MaxValue);
            }
            catch
            {
                try { fs.Dispose(); } catch { }
                throw;
            }
            outStream = _currentStream;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            try { _currentStream?.Dispose(); } catch { }
            _currentStream = null;
            if (_currentTempPath != null)
            {
                TryDelete(_currentTempPath);
                _currentTempPath = null;
            }
            _currentState = StateNone;
            return Fail(ex);
        }
    }

    public int PrepareOperation(int askExtractMode)
    {
        try
        {
            return _ct.IsCancellationRequested ? HResult.E_ABORT : HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    public int SetOperationResult(int opRes)
    {
        try
        {
            if (_ct.IsCancellationRequested)
                return HResult.E_ABORT;

            ArchiveEntry? entry = _currentEntry;
            string? full = _currentFullPath;
            string? originalFull = _currentOriginalFullPath;
            string? tempPath = _currentTempPath;
            bool allowOverwrite = _currentAllowOverwrite;
            bool isRename = _currentIsRename;
            int state = _currentState;
            FileOutStream? stream = _currentStream;

            _currentStream = null;
            _currentFullPath = null;
            _currentOriginalFullPath = null;
            _currentEntry = null;
            _currentAllowOverwrite = false;
            _currentIsRename = false;
            _currentState = StateNone;
            Interlocked.Increment(ref _itemsDone);

            bool committed = false;
            try
            {
                // 解码失败的文件在这里关闭；成功的留给后台提交时关闭。
                bool flushError = false;
                if (stream != null && opRes != OperationResult.OK)
                {
                    try
                    {
                        stream.Dispose();
                    }
                    catch (Exception ex)
                    {
                        flushError = true;
                        AddMessage($"关闭/刷盘文件失败：{full}（{ex.Message}）");
                    }
                }

                if (state == StateSkipped)
                    return HResult.S_OK;

                if (opRes == OperationResult.OK)
                {
                    DecodedOkCount++;
                    if (entry?.IsEncrypted == true)
                        EncryptedSuccessCount++;

                    if (state == StateFile && stream != null && tempPath != null && full != null && entry != null)
                    {
                        // 关闭、改名、设属性交给后台；临时文件从此由 CommitFile 负责
                        committed = true;
                        string commitOriginalFull = originalFull ?? full;
                        _commits.Enqueue(full, () => CommitFile(stream, tempPath, full, commitOriginalFull, entry, allowOverwrite, isRename));
                    }
                    return HResult.S_OK;
                }

                AddError();
                if (opRes == OperationResult.WrongPassword)
                    WrongPasswordCount++;
                else if (opRes == OperationResult.CrcError)
                    CrcErrorCount++;
                else if (opRes == OperationResult.DataError)
                    DataErrorCount++;

                bool wrongPassword = entry != null &&
                    (opRes == OperationResult.WrongPassword ||
                     (entry.IsEncrypted && (opRes == OperationResult.CrcError || opRes == OperationResult.DataError)));

                if (wrongPassword)
                {
                    PasswordErrors++;
                    EncryptedFailureCount++;
                    AddMessage($"密码错误：{entry!.Path}（{Describe(opRes)}）");
                }
                else if (!flushError)
                {
                    AddMessage($"解压失败：{entry?.Path ?? "?"}（{Describe(opRes)}）");
                }

                return HResult.S_OK;
            }
            finally
            {
                if (!committed && state == StateFile && tempPath != null)
                    TryDelete(tempPath);
                _currentTempPath = null;
            }
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    // ---- ICryptoGetTextPassword ----

    public int CryptoGetTextPassword(nint* password)
    {
        try
        {
            if (password == null)
                return HResult.E_INVALIDARG;

            string? pw = _password.Get();
            if (pw == null)
                return HResult.E_ABORT;

            *password = Marshal.StringToBSTR(pw);
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    /// <summary>
    /// 解压调用结束后的收尾：7z.dll 中途返回（例如缺密码 E_ABORT）时不会调用 SetOperationResult，
    /// 这里关闭残留的输出流并删除没写完的文件，避免句柄泄漏和半截文件。
    /// </summary>
    public void Cleanup()
    {
        // 返回给调用方之前，后台提交必须全部完成，计数和消息才是最终值
        _commits.Drain();

        FileOutStream? stream = _currentStream;
        string? full = _currentFullPath;
        string? tempPath = _currentTempPath;
        int state = _currentState;

        _currentStream = null;
        _currentFullPath = null;
        _currentTempPath = null;
        _currentEntry = null;
        _currentState = StateNone;

        if (stream == null)
            return;

        try
        {
            stream.Dispose();
        }
        catch (Exception ex)
        {
            AddMessage($"关闭文件失败：{full}（{ex.Message}）");
        }

        if (state == StateFile && tempPath != null)
            TryDelete(tempPath);
    }

    /// <summary>解压结束后为目录设置时间戳（先深层后浅层，避免被后续写入覆盖）。</summary>
    public void ApplyDirectoryTimestamps()
    {
        if (_pendingDirs.Count == 0)
            return;

        var ordered = new List<(string Path, ArchiveEntry Entry)>(_pendingDirs);
        ordered.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
        foreach (var (path, entry) in ordered)
        {
            try
            {
                if (entry.LastWriteTimeUtc is { } mtime)
                    Directory.SetLastWriteTimeUtc(path, mtime);
                if (entry.CreationTimeUtc is { } ctime)
                    Directory.SetCreationTimeUtc(path, ctime);
            }
            catch (Exception ex)
            {
                AddMessage($"设置目录时间失败：{path}（{ex.Message}）");
            }
        }
    }

    // ---- 内部 ----

    /// <summary>处理已存在的目标；返回 false 表示该条目已跳过。</summary>
    private bool ResolveConflict(ArchiveEntry entry, ref string full, out bool allowOverwrite, out bool isRename)
    {
        allowOverwrite = false;
        isRename = false;
        OverwriteDecision decision = _options.Overwrite switch
        {
            OverwriteMode.Overwrite => OverwriteDecision.Overwrite,
            OverwriteMode.Skip => OverwriteDecision.Skip,
            OverwriteMode.Rename => OverwriteDecision.Rename,
            OverwriteMode.Ask => _options.AskOverwrite?.Invoke(full) ?? OverwriteDecision.Cancel,
            _ => OverwriteDecision.Skip,
        };

        switch (decision)
        {
            case OverwriteDecision.Cancel:
                UserCancelled = true;
                return false; // 调用方会返回 E_ABORT

            case OverwriteDecision.Skip:
                SkipEntry(entry, $"目标已存在，已跳过：{entry.Path}");
                return false;

            case OverwriteDecision.Rename:
                // 编号基于原始名称；先等之前的编号落盘。
                _commits.Drain();
                full = ConflictResolver.GetUniquePath(full);
                isRename = true;
                return true;

            default: // Overwrite
                if (Directory.Exists(full))
                {
                    SkipEntry(entry, $"目标是已存在的目录，已跳过：{entry.Path}");
                    return false;
                }
                allowOverwrite = true;
                return true;
        }
    }

    /// <summary>在后台线程执行：关闭文件 → 改名到目标 → 来源标记 → 时间与属性。失败则删除临时文件。</summary>
    private void CommitFile(FileOutStream stream, string tempPath, string full, string originalFull, ArchiveEntry entry,
        bool allowOverwrite, bool isRename)
    {
        bool moved = false;
        try
        {
            // 没有来源标记时趁句柄还开着设时间，省去再次打开文件
            bool timesSet = false;
            using (stream)
            {
                if (_motw == null)
                    timesSet = stream.TrySetTimes(entry.CreationTimeUtc, entry.LastWriteTimeUtc);
            }

            string destPath = full;
            if (SafePathResolver.HasReparsePointInPath(_plan.TargetDirectory, destPath))
            {
                AddError();
                AddMessage($"检测到重解析点/符号链接，拒绝提交：{destPath}");
                return;
            }

            const int maxRenameRetries = 32;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, destPath, overwrite: allowOverwrite);
                    break;
                }
                catch (IOException) when (isRename && attempt < maxRenameRetries)
                {
                    destPath = ConflictResolver.GetUniquePath(originalFull);
                    if (SafePathResolver.HasReparsePointInPath(_plan.TargetDirectory, destPath))
                    {
                        AddError();
                        AddMessage($"检测到重解析点/符号链接，拒绝提交：{destPath}");
                        return;
                    }
                }
            }

            moved = true;
            lock (_messages)
                FilesWritten++;
            ApplyMetadata(destPath, entry, timesSet);
        }
        catch (Exception ex)
        {
            AddError();
            AddMessage($"提交文件失败：{full}（{ex.Message}）");
        }
        finally
        {
            if (!moved)
                TryDelete(tempPath);
        }
    }

    private void AddError()
    {
        lock (_messages)
            Errors++;
    }

    /// <summary>套用解压规划给出的根目录改名。</summary>
    private string ApplyRootRename(string rel)
    {
        if (_plan.RootRenameFrom == null || _plan.RootRenameTo == null)
            return rel;
        int sep = rel.IndexOf('\\');
        string first = sep < 0 ? rel : rel[..sep];
        if (!string.Equals(first, _plan.RootRenameFrom, StringComparison.OrdinalIgnoreCase))
            return rel;
        return sep < 0 ? _plan.RootRenameTo : _plan.RootRenameTo + rel[sep..];
    }

    /// <summary>
    /// 给挡路文件对应的目录挑一个新名字：磁盘上不存在，也不是包内任何条目会用到的路径，
    /// 否则两个原本独立的目录会混在一起。只在发生冲突时调用。
    /// </summary>
    private string PickDirectoryName(string blocker)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ArchiveEntry e in _entries)
        {
            string path = e.Path;
            if (!string.IsNullOrEmpty(_options.StripPathPrefix))
            {
                if (!TryStripPrefix(path, _options.StripPathPrefix, out string? stripped) || string.IsNullOrEmpty(stripped))
                    continue;
                path = stripped;
            }
            string? rel = SafePathResolver.Sanitize(path);
            if (rel == null)
                continue;
            rel = ApplyDirRenames(ApplyRootRename(rel));
            for (int sep = rel.IndexOf('\\'); sep >= 0; sep = rel.IndexOf('\\', sep + 1))
                used.Add(rel[..sep]);
            used.Add(rel);
        }

        for (int n = 2; ; n++)
        {
            string candidate = $"{blocker} ({n})";
            if (!File.Exists(candidate) && !Directory.Exists(candidate) &&
                !used.Contains(Path.GetRelativePath(_plan.TargetDirectory, candidate)))
                return candidate;
        }
    }

    /// <summary>把已改名目录的映射依次套用到相对路径上。</summary>
    private string ApplyDirRenames(string rel)
    {
        foreach (var (fromRel, toRel) in _dirRenames)
        {
            if (string.Equals(rel, fromRel, StringComparison.OrdinalIgnoreCase))
                rel = toRel;
            else if (rel.Length > fromRel.Length && rel[fromRel.Length] == '\\' &&
                     rel.StartsWith(fromRel, StringComparison.OrdinalIgnoreCase))
                rel = toRel + rel[fromRel.Length..];
        }
        return rel;
    }

    /// <summary>
    /// 创建条目需要的目录。路径上有同名普通文件时从不删除它：跳过策略跳过该条目，
    /// 改名和覆盖策略都把整个目录换个新名字。正常情况下只是一次 CreateDirectory。
    /// </summary>
    private bool TryEnsureDirectory(ArchiveEntry entry, ref string rel, ref string full, bool isDirectoryEntry)
    {
        while (true)
        {
            string? dir = isDirectoryEntry ? full : Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir))
                return true;
            try
            {
                Directory.CreateDirectory(dir);
                return true;
            }
            catch (IOException ex)
            {
                _commits.Drain();
                string? blocker = FindBlockingFile(dir);
                if (blocker == null)
                {
                    SkipEntry(entry, $"无法创建目录，已跳过：{entry.Path}（{ex.Message}）");
                    return false;
                }

                string blockerRel = Path.GetRelativePath(_plan.TargetDirectory, blocker);
                OverwriteDecision decision = _blockedDirs.Contains(blockerRel) ? OverwriteDecision.Skip : _options.Overwrite switch
                {
                    OverwriteMode.Rename or OverwriteMode.Overwrite => OverwriteDecision.Rename,
                    // 末尾带分隔符：告诉界面这是文件挡住了目录，不提供“覆盖”
                    OverwriteMode.Ask => _options.AskOverwrite?.Invoke(blocker + Path.DirectorySeparatorChar) ?? OverwriteDecision.Cancel,
                    _ => OverwriteDecision.Skip,
                };

                if (decision == OverwriteDecision.Cancel)
                {
                    UserCancelled = true;
                    return false;
                }
                if (decision == OverwriteDecision.Skip)
                {
                    _blockedDirs.Add(blockerRel);
                    SkipEntry(entry, $"目标处存在同名文件，已跳过：{entry.Path}");
                    return false;
                }

                _dirRenames.Add((blockerRel, Path.GetRelativePath(_plan.TargetDirectory, PickDirectoryName(blocker))));
                rel = ApplyDirRenames(rel);
                string? renamed = SafePathResolver.ResolveUnder(_plan.TargetDirectory, rel);
                if (renamed == null || SafePathResolver.HasReparsePointInPath(_plan.TargetDirectory, renamed))
                {
                    SkipEntry(entry, $"改名后的路径不安全，已跳过：{entry.Path}");
                    return false;
                }
                full = renamed;
            }
        }
    }

    /// <summary>在目标根目录之下，找出挡住目录创建的那个普通文件。</summary>
    private string? FindBlockingFile(string dir)
    {
        int rootLength = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_plan.TargetDirectory)).Length;
        for (string? p = dir; p != null && p.Length > rootLength; p = Path.GetDirectoryName(p))
        {
            if (File.Exists(p))
                return p;
        }
        return null;
    }

    private void SkipEntry(ArchiveEntry entry, string message)
    {
        ItemsSkipped++;
        _currentState = StateSkipped;
        AddMessage(message);
    }

    private void ApplyMetadata(string full, ArchiveEntry entry, bool timesSet)
    {
        try
        {
            // 顺序固定：来源标记会改动修改时间，且只读文件无法再写入，所以先写标记、最后设属性
            if (_motw != null)
                MarkOfTheWeb.Write(full, _motw);

            if (!timesSet)
            {
                if (entry.LastWriteTimeUtc is { } mtime)
                    File.SetLastWriteTimeUtc(full, mtime);
                if (entry.CreationTimeUtc is { } ctime)
                    File.SetCreationTimeUtc(full, ctime);
            }

            if (entry.Attributes is { } attrib)
            {
                // 只取低 16 位；若带 0x8000 标志则高 16 位是 Unix 权限，忽略。
                var keep = (FileAttributes)(attrib & 0xFFFF & AttributeMask);
                // 新文件默认就带 Archive（备份软件靠它识别新文件）；只有只读/隐藏/系统才需要改
                if ((keep & ~FileAttributes.Archive) != 0)
                {
                    FileAttributes current = File.GetAttributes(full);
                    current &= ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive);
                    current |= keep;
                    File.SetAttributes(full, current);
                }
            }
        }
        catch (Exception ex)
        {
            AddMessage($"设置属性失败：{full}（{ex.Message}）");
        }
    }

    /// <summary>
    /// 解压正常结束后补报一次 100%：小文件在 50ms 节流下可能只报告过开头（0.0%），
    /// 这里用最终总量再报一次，保证 UI/CLI 结束时停在 100%。
    /// </summary>
    public void ReportFinal()
    {
        if (_progress == null)
            return;

        ulong total = (ulong)Math.Max(0, Interlocked.Read(ref _total));
        if (total == 0)
            total = (ulong)Math.Max(0, Interlocked.Read(ref _completed));
        if (total == 0)
            total = 1; // 空包：直接报 100%

        _progress.Report(new ExtractProgress(total, total, null, Volatile.Read(ref _itemsDone)));
    }

    private void MaybeReport()
    {
        if (_progress == null)
            return;

        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastReportTicks);
        if (last != 0 && now - last < MinReportIntervalTicks)
            return;
        if (Interlocked.CompareExchange(ref _lastReportTicks, now, last) != last)
            return;

        ulong completed = (ulong)Math.Max(0, Interlocked.Read(ref _completed));
        ulong total = (ulong)Math.Max(0, Interlocked.Read(ref _total));
        _progress.Report(new ExtractProgress(completed, total, _currentEntry?.Path, Volatile.Read(ref _itemsDone)));
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void AddMessage(string message)
    {
        lock (_messages)
            _messages.Add(message);
    }

    private static bool TryStripPrefix(string path, string prefix, out string? stripped)
    {
        stripped = null;
        string normPath = path.Replace('\\', '/').TrimStart('/');
        string normPrefix = prefix.Replace('\\', '/').Trim('/');
        if (normPrefix.Length == 0)
        {
            stripped = normPath;
            return true;
        }

        if (!normPath.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        if (normPath.Length == normPrefix.Length)
        {
            stripped = string.Empty;
            return true;
        }

        if (normPath[normPrefix.Length] != '/')
            return false;

        stripped = normPath[(normPrefix.Length + 1)..];
        return true;
    }

    private int Fail(Exception ex)
    {
        try
        {
            AddMessage($"内部错误：{ex.Message}");
        }
        catch
        {
        }
        return HResult.E_FAIL;
    }

    private static string Describe(int opRes) => opRes switch
    {
        OperationResult.OK => "成功",
        OperationResult.UnsupportedMethod => "不支持的压缩方法",
        OperationResult.DataError => "数据错误",
        OperationResult.CrcError => "CRC 校验失败",
        OperationResult.Unavailable => "数据不可用",
        OperationResult.UnexpectedEnd => "数据意外结束",
        OperationResult.DataAfterEnd => "末尾有多余数据",
        OperationResult.IsNotArc => "不是压缩包",
        OperationResult.HeadersError => "文件头错误",
        OperationResult.WrongPassword => "密码错误",
        _ => $"未知错误 {opRes}",
    };
}
