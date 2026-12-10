// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;
using JustZip.Core.Engine;
using JustZip.Core.Passwords;

namespace JustZip.Quick;

/// <summary>
/// 后台线程执行的解压任务：逐个处理压缩包，记录成功/失败/需交接的文件。
/// <para>
/// 遇到需要密码的压缩包时，先用密码本（%APPDATA%\JustZip\passwords.dat）自动试密码：
/// 命中就继续走快速解压并记录一次使用；没命中或密码本不可用时，仍按原样交接给主程序。
/// </para>
/// </summary>
internal sealed class ExtractionJob
{
    private readonly QuickCommand _command;
    private readonly ProgressState _state;
    private readonly CancellationToken _ct;
    private readonly object _gate = new();
    private readonly List<string> _handoff = new();
    private readonly List<string> _errors = new();
    private int _succeeded;
    private Exception? _fatal;

    /// <summary>密码本（按需加载，任务内缓存，避免每个包都解密一次 DPAPI 文件）。</summary>
    private PasswordBook? _book;

    /// <summary>密码本是否已尝试加载过。</summary>
    private bool _bookLoaded;

    /// <summary>是否已用密码本试过密码却没有命中（交接给主程序时据此让它别再重试一遍）。</summary>
    private bool _bookTriedWithoutHit;

    public ExtractionJob(QuickCommand command, ProgressState state, CancellationToken ct)
    {
        _command = command;
        _state = state;
        _ct = ct;
    }

    /// <summary>需要交给 JustZip.exe 处理的文件（需要密码 / 无法识别）。</summary>
    public IReadOnlyList<string> Handoff
    {
        get { lock (_gate) return _handoff.ToArray(); }
    }

    /// <summary>错误信息（中文，面向用户）。</summary>
    public IReadOnlyList<string> Errors
    {
        get { lock (_gate) return _errors.ToArray(); }
    }

    /// <summary>密码本已经试过但没命中：交接时告诉主程序跳过密码本。</summary>
    public bool BookTriedWithoutHit => _bookTriedWithoutHit;

    /// <summary>成功处理的压缩包数量。</summary>
    public int SucceededCount
    {
        get { lock (_gate) return _succeeded; }
    }

    /// <summary>任务级致命错误。</summary>
    public Exception? FatalError
    {
        get { lock (_gate) return _fatal; }
    }

    /// <summary>执行全部压缩包的解压。</summary>
    public void Run()
    {
        IReadOnlyList<string> paths = _command.Paths;
        for (int i = 0; i < paths.Count; i++)
        {
            if (_ct.IsCancellationRequested)
                break;

            string path = paths[i];
            _state.BeginFile(i, paths.Count, Path.GetFileName(path));

            // session 一定被赋值：所有不赋值的分支都以 continue / return 结束。
            ArchiveSession session;
            bool openedWithPassword = false;
            try
            {
                session = ArchiveSession.Open(path, new OpenOptions
                {
                    // Quick 不询问密码：返回 null 表示放弃，Core 会抛 WrongPasswordException
                    PasswordProvider = static () => null,
                }, _ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (WrongPasswordException)
            {
                // 需要密码（压缩包头已加密）：先用密码本自动试，命中就继续快速解压，否则交接给主程序。
                ArchiveSession? withPassword = null;
                bool ok;
                try
                {
                    ok = TryFindAndOpenFromBook(path, headerEncrypted: true, out withPassword);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (!ok || withPassword is null)
                {
                    // 交接给主程序处理，不算失败（主程序会自己弹密码框）
                    AddHandoff(path);
                    continue;
                }

                session = withPassword;
                openedWithPassword = true;
            }
            catch (JustZipException ex) when (IsUnrecognized(ex))
            {
                AddHandoff(path);
                continue;
            }
            catch (Exception ex)
            {
                AddError($"{Path.GetFileName(path)}：{ex.Message}");
                continue;
            }

            try
            {
                // 仅内容加密（文件名可见，如加密的 ZIP）：同样先用密码本自动试；
                // 没有可用密码才交接给主程序，不提前建目录。
                if (!openedWithPassword && session.Entries.Any(e => e.IsEncrypted))
                {
                    ArchiveSession? withPassword = null;
                    bool ok;
                    try
                    {
                        ok = TryFindAndOpenFromBook(path, headerEncrypted: false, out withPassword);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (!ok || withPassword is null)
                    {
                        AddHandoff(path);
                        continue;
                    }

                    session.Dispose();
                    session = withPassword;
                }

                ExtractOne(session);
                lock (_gate)
                {
                    _succeeded++;
                }
            }
            catch (OperationCanceledException)
            {
                session.Dispose();
                return;
            }
            catch (WrongPasswordException)
            {
                AddHandoff(path);
            }
            catch (JustZipException ex) when (IsUnrecognized(ex))
            {
                AddHandoff(path);
            }
            catch (Exception ex)
            {
                AddError($"{Path.GetFileName(path)}：{ex.Message}");
            }
            finally
            {
                session.Dispose();
            }
        }
    }

    /// <summary>
    /// 在密码本里找一个能打开该压缩包的密码并直接返回已打开的会话；命中则记录一次使用（保存失败忽略）。
    /// </summary>
    private bool TryFindAndOpenFromBook(string path, bool headerEncrypted, out ArchiveSession? session)
    {
        session = null;
        try
        {
            if (!_bookLoaded)
            {
                _bookLoaded = true;
                _book = PasswordBook.Load();
            }

            PasswordBook? book = _book;
            if (book is null || book.Entries.Count == 0)
                return false;

            _state.Update(0, 0, "正在尝试密码本中的密码…");

            var progress = new Progress<(int Tried, int Total)>(p =>
                _state.Update(0, 0, $"正在尝试密码 {p.Tried}/{p.Total}…"));

            if (!PasswordAutoTry.TryFindAndOpen(
                    path,
                    book.Entries.Select(e => e.Password),
                    headerEncrypted,
                    progress,
                    _ct,
                    out string? password,
                    out session)
                || password is null
                || session is null)
            {
                session?.Dispose();
                session = null;
                _bookTriedWithoutHit = true;
                return false;
            }

            // 记录使用时间：失败不影响本次解压。
            try
            {
                string used = password;
                PasswordBook.Update(b => b.MarkUsed(used));
            }
            catch (Exception)
            {
                // 忽略：密码本写回失败（如只读目录）不影响解压。
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            session?.Dispose();
            session = null;
            throw;
        }
        catch (Exception)
        {
            // 密码本不可用（文件损坏、接口未实现等）：退回交接给主程序。
            session?.Dispose();
            session = null;
            return false;
        }
    }

    /// <summary>执行单个压缩包的解压。</summary>
    private void ExtractOne(ArchiveSession session)
    {
        string parent = Path.GetDirectoryName(session.ArchivePath) ?? Environment.CurrentDirectory;
        var smart = new SmartExtractOptions { Mode = _command.SmartMode };

        var reporter = new ExtractProgressReporter(_state);
        session.Extract(new ExtractOptions
        {
            DestinationParent = parent,
            Smart = smart,
            // 快速路径不询问覆盖策略，固定改名。
            Overwrite = OverwriteMode.Rename,
        }, reporter, _ct);
    }

    /// <summary>是否为“无法识别的压缩包”（需要主程序接手，而不是解压失败）。</summary>
    private static bool IsUnrecognized(JustZipException ex)
        => ex.Message.StartsWith("无法识别的压缩包", StringComparison.Ordinal);

    private void AddHandoff(string path)
    {
        lock (_gate) _handoff.Add(path);
    }

    private void AddError(string message)
    {
        lock (_gate) _errors.Add(message);
    }

    public void SetFatalError(Exception ex)
    {
        lock (_gate) _fatal = ex;
    }
}

/// <summary>把 Core 的解压进度转发到共享状态。</summary>
internal sealed class ExtractProgressReporter : IProgress<ExtractProgress>
{
    private readonly ProgressState _state;

    public ExtractProgressReporter(ProgressState state) => _state = state;

    public void Report(ExtractProgress value)
        => _state.Update(value.CompletedBytes, value.TotalBytes, value.CurrentItem);
}
