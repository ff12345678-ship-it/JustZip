// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core.Detection;
using JustZip.Core.Engine;

// 自动试密码接口约定（公开签名不得修改）。
namespace JustZip.Core.Passwords;

public enum PasswordFindStatus
{
    /// <summary>压缩包不需要密码。</summary>
    NotEncrypted,
    /// <summary>候选中找到了正确密码。</summary>
    Found,
    /// <summary>需要密码，但候选都不对。</summary>
    NotFound,
}

/// <param name="Password">仅 Status == Found 时有值。</param>
public sealed record PasswordFindResult(PasswordFindStatus Status, string? Password);

/// <summary>
/// 查找并打开压缩包的结果。
/// 当 <see cref="Session"/> 不为 null 时，调用方负责 Dispose。
/// </summary>
public sealed class PasswordOpenResult : IDisposable
{
    public PasswordOpenResult(PasswordFindStatus status, string? password, ArchiveSession? session)
    {
        Status = status;
        Password = password;
        Session = session;
    }

    /// <summary>查找状态。</summary>
    public PasswordFindStatus Status { get; }

    /// <summary>仅 Status == Found 时有值。</summary>
    public string? Password { get; }

    /// <summary>
    /// 已打开的会话（Status == Found 或 NotEncrypted 时有值；NotFound 时为 null）。
    /// </summary>
    public ArchiveSession? Session { get; }

    public void Dispose() => Session?.Dispose();
}

public static class PasswordFinder
{
    /// <summary>
    /// 依次尝试候选密码。文件名加密的包靠能否打开判断；仅内容加密的包用测试解压最小的非空加密条目验证（不写盘）。
    /// </summary>
    /// <param name="options">沿用其中的 CodePage / PolyglotScan / ScanOptions / SevenZipDllPath；忽略 Password 与 PasswordProvider。</param>
    /// <param name="entryIndex">只关心某个条目时传其 Index，用它来验证；null = 自动挑最小的加密条目。</param>
    /// <exception cref="JustZipException">无法识别的压缩包</exception>
    /// <exception cref="OperationCanceledException">已取消</exception>
    public static PasswordFindResult Find(
        string archivePath,
        IEnumerable<string> candidates,
        OpenOptions? options = null,
        CancellationToken ct = default,
        uint? entryIndex = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentNullException.ThrowIfNull(candidates);
        ct.ThrowIfCancellationRequested();

        var defaults = new OpenOptions();
        var baseOptions = new OpenOptions
        {
            CodePage = options?.CodePage,
            PolyglotScan = options?.PolyglotScan ?? defaults.PolyglotScan,
            ScanOptions = options?.ScanOptions ?? defaults.ScanOptions,
            SevenZipDllPath = options?.SevenZipDllPath,
            Password = null,
            PasswordProvider = null,
        };

        ArchiveSession? session = null;
        try
        {
            session = ArchiveSession.Open(archivePath, baseOptions, ct);
        }
        catch (WrongPasswordException)
        {
            // 文件名/包头加密：Open 阶段即需要密码
        }

        if (session is null)
            return FindWithHeaderEncryption(archivePath, candidates, baseOptions, ct);

        using (session)
        {
            return FindWithContentEncryption(session, candidates, entryIndex, ct);
        }
    }

    private static PasswordFindResult FindWithHeaderEncryption(
        string archivePath,
        IEnumerable<string> candidates,
        OpenOptions baseOptions,
        CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(candidate) || !seen.Add(candidate))
                continue;

            var attemptOptions = new OpenOptions
            {
                CodePage = baseOptions.CodePage,
                PolyglotScan = baseOptions.PolyglotScan,
                ScanOptions = baseOptions.ScanOptions,
                SevenZipDllPath = baseOptions.SevenZipDllPath,
                Password = candidate,
            };

            try
            {
                using var attemptSession = ArchiveSession.Open(archivePath, attemptOptions, ct);
                return new PasswordFindResult(PasswordFindStatus.Found, candidate);
            }
            catch (WrongPasswordException)
            {
                // 密码错误，继续下一个候选
            }
        }

        return new PasswordFindResult(PasswordFindStatus.NotFound, null);
    }

    private static PasswordFindResult FindWithContentEncryption(
        ArchiveSession session,
        IEnumerable<string> candidates,
        uint? entryIndex,
        CancellationToken ct)
    {
        ArchiveEntry? target = null;
        foreach (var entry in session.Entries)
        {
            // 指定了条目时只用它验证（同一 ZIP 内不同文件可能用不同密码）
            if (entryIndex is { } wanted && entry.Index != wanted)
                continue;

            if (!entry.IsDirectory && entry.IsEncrypted && entry.Size > 0)
            {
                if (target is null || entry.Size < target.Size)
                    target = entry;
            }
        }

        if (target is null)
            return new PasswordFindResult(PasswordFindStatus.NotEncrypted, null);

        var extractOptions = new ExtractOptions
        {
            DestinationParent = string.Empty,
            TestOnly = true,
            Indices = [target.Index],
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(candidate) || !seen.Add(candidate))
                continue;

            session.SetPassword(candidate);
            try
            {
                var result = session.Extract(extractOptions, ct: ct);
                if (result.Errors == 0)
                    return new PasswordFindResult(PasswordFindStatus.Found, candidate);
            }
            catch (WrongPasswordException)
            {
                // 密码错误，继续下一个候选
            }
        }

        return new PasswordFindResult(PasswordFindStatus.NotFound, null);
    }

    /// <summary>
    /// 依次或并行尝试候选密码，并返回已用正确密码打开的 <see cref="ArchiveSession"/>（调用方负责 Dispose）。
    /// </summary>
    /// <param name="archivePath">压缩包路径。</param>
    /// <param name="candidates">候选密码列表。</param>
    /// <param name="options">沿用其中的 CodePage / PolyglotScan / ScanOptions / SevenZipDllPath；忽略 Password 与 PasswordProvider。</param>
    /// <param name="headerEncrypted">已知是头部加密时传 true，可跳过内部多余的无密码 Open。</param>
    /// <param name="progress">进度回调：(已尝试数量, 候选总数)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="entryIndex">仅内容加密时指定用于验证的条目索引；null = 自动挑最小的加密条目。</param>
    /// <exception cref="JustZipException">无法识别的压缩包</exception>
    /// <exception cref="OperationCanceledException">已取消</exception>
    public static PasswordOpenResult FindAndOpen(
        string archivePath,
        IEnumerable<string> candidates,
        OpenOptions? options = null,
        bool headerEncrypted = false,
        IProgress<(int Tried, int Total)>? progress = null,
        CancellationToken ct = default,
        uint? entryIndex = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        ArgumentNullException.ThrowIfNull(candidates);
        ct.ThrowIfCancellationRequested();

        var defaults = new OpenOptions();
        var baseOptions = new OpenOptions
        {
            CodePage = options?.CodePage,
            PolyglotScan = options?.PolyglotScan ?? defaults.PolyglotScan,
            ScanOptions = options?.ScanOptions ?? defaults.ScanOptions,
            SevenZipDllPath = options?.SevenZipDllPath,
            Password = null,
            PasswordProvider = null,
        };

        if (headerEncrypted)
            return FindAndOpenWithHeaderEncryption(archivePath, candidates, baseOptions, progress, ct);

        ArchiveSession? session = null;
        try
        {
            session = ArchiveSession.Open(archivePath, baseOptions, ct);
        }
        catch (WrongPasswordException)
        {
            // 文件名/包头加密：Open 阶段即需要密码
        }

        if (session is null)
            return FindAndOpenWithHeaderEncryption(archivePath, candidates, baseOptions, progress, ct);

        try
        {
            return FindAndOpenWithContentEncryption(session, candidates, entryIndex, progress, ct);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static List<string> DeduplicateCandidates(IEnumerable<string> candidates)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) && seen.Add(candidate))
                list.Add(candidate);
        }
        return list;
    }

    private static PasswordOpenResult FindAndOpenWithHeaderEncryption(
        string archivePath,
        IEnumerable<string> candidates,
        OpenOptions baseOptions,
        IProgress<(int Tried, int Total)>? progress,
        CancellationToken ct)
    {
        List<string> list = DeduplicateCandidates(candidates);
        if (list.Count == 0)
            return new PasswordOpenResult(PasswordFindStatus.NotFound, null, null);

        int total = list.Count;
        int tried = 0;
        int bestIndex = int.MaxValue;
        ArchiveSession? bestSession = null;
        Exception? fatalError = null;
        var completed = new bool[total];
        object gate = new();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount),
            CancellationToken = linkedCts.Token,
        };

        bool AllEarlierCompletedLocked(int targetIndex)
        {
            for (int k = 0; k < targetIndex; k++)
            {
                if (!completed[k])
                    return false;
            }
            return true;
        }

        try
        {
            Parallel.For(0, total, parallelOptions, i =>
            {
                if (linkedCts.IsCancellationRequested || i > Volatile.Read(ref bestIndex))
                    return;

                var attemptOptions = new OpenOptions
                {
                    CodePage = baseOptions.CodePage,
                    PolyglotScan = baseOptions.PolyglotScan,
                    ScanOptions = baseOptions.ScanOptions,
                    SevenZipDllPath = baseOptions.SevenZipDllPath,
                    Password = list[i],
                };

                ArchiveSession? attemptSession = null;
                try
                {
                    attemptSession = ArchiveSession.Open(archivePath, attemptOptions, linkedCts.Token);
                }
                catch (WrongPasswordException)
                {
                    // 密码错误
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    lock (gate)
                    {
                        fatalError ??= ex;
                        linkedCts.Cancel();
                    }
                    return;
                }

                int done = Interlocked.Increment(ref tried);
                progress?.Report((done, total));

                lock (gate)
                {
                    completed[i] = true;
                    if (attemptSession is not null)
                    {
                        if (i < bestIndex)
                        {
                            bestSession?.Dispose();
                            bestIndex = i;
                            bestSession = attemptSession;
                        }
                        else
                        {
                            attemptSession.Dispose();
                        }
                    }

                    // 只有当比 bestIndex 更靠前的所有候选都已尝试完毕时，才取消剩余任务，保证结果确定性。
                    if (bestIndex < int.MaxValue && AllEarlierCompletedLocked(bestIndex))
                    {
                        linkedCts.Cancel();
                    }
                }
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 内部命中后主动取消其余任务，属于正常结束
        }
        catch (Exception)
        {
            bestSession?.Dispose();
            throw;
        }

        if (ct.IsCancellationRequested)
        {
            bestSession?.Dispose();
            ct.ThrowIfCancellationRequested();
        }

        if (fatalError is not null)
        {
            bestSession?.Dispose();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatalError).Throw();
        }

        if (bestSession is not null)
            return new PasswordOpenResult(PasswordFindStatus.Found, list[bestIndex], bestSession);

        return new PasswordOpenResult(PasswordFindStatus.NotFound, null, null);
    }

    private static PasswordOpenResult FindAndOpenWithContentEncryption(
        ArchiveSession session,
        IEnumerable<string> candidates,
        uint? entryIndex,
        IProgress<(int Tried, int Total)>? progress,
        CancellationToken ct)
    {
        ArchiveEntry? target = null;
        foreach (var entry in session.Entries)
        {
            if (entryIndex is { } wanted && entry.Index != wanted)
                continue;

            if (!entry.IsDirectory && entry.IsEncrypted && entry.Size > 0)
            {
                if (target is null || entry.Size < target.Size)
                    target = entry;
            }
        }

        if (target is null)
            return new PasswordOpenResult(PasswordFindStatus.NotEncrypted, null, session);

        List<string> list = DeduplicateCandidates(candidates);
        if (list.Count == 0)
        {
            session.Dispose();
            return new PasswordOpenResult(PasswordFindStatus.NotFound, null, null);
        }

        var extractOptions = new ExtractOptions
        {
            DestinationParent = string.Empty,
            TestOnly = true,
            Indices = [target.Index],
        };

        for (int i = 0; i < list.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string candidate = list[i];
            session.SetPassword(candidate);
            try
            {
                var result = session.Extract(extractOptions, ct: ct);
                progress?.Report((i + 1, list.Count));
                if (result.Errors == 0)
                    return new PasswordOpenResult(PasswordFindStatus.Found, candidate, session);
            }
            catch (WrongPasswordException)
            {
                progress?.Report((i + 1, list.Count));
            }
        }

        session.Dispose();
        return new PasswordOpenResult(PasswordFindStatus.NotFound, null, null);
    }
}
