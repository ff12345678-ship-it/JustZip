// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.IO;
using System.Windows;
using JustZip.App.Models;
using JustZip.App.ViewModels;
using JustZip.App.Views;
using JustZip.Core;
using JustZip.Core.Detection;
using JustZip.Core.Engine;

namespace JustZip.App.Services;

/// <summary>
/// 封装所有 7z 引擎与扫描后台任务：
/// - 全部在 Task.Run 后台执行，严禁阻塞 UI 线程；
/// - 每次解压/测试/预览/拖出都创建独立 ArchiveSession，与浏览会话彻底隔离；
/// - 密码询问与覆盖询问通过 Dispatcher.Invoke 同步弹出对应对话框。
/// </summary>
public sealed class ArchiveOperationService
{
    private readonly SettingsService _settingsService;
    private readonly TempWorkspaceService _tempWorkspace;

    public ArchiveOperationService(SettingsService settingsService, TempWorkspaceService tempWorkspace)
    {
        _settingsService = settingsService;
        _tempWorkspace = tempWorkspace;
    }

    public void DeleteTempDirectoryBestEffort(string? directoryPath)
        => _tempWorkspace.DeleteDirectoryBestEffort(directoryPath);

    public Func<string?> CreatePasswordProvider(string archivePath, Window? owner)
    {
        var context = CreatePasswordContext(archivePath, codePage: null, owner, CancellationToken.None, entryIndex: null);
        return context.CreateProvider();
    }

    private PasswordPromptContext CreatePasswordContext(
        string archivePath,
        int? codePage,
        Window? owner,
        CancellationToken ct,
        uint? entryIndex = null,
        bool skipPasswordBook = false)
    {
        var findOptions = new OpenOptions
        {
            CodePage = codePage,
            PolyglotScan = true,
            ScanOptions = new PolyglotScanOptions { DeepScan = false }
        };
        return new PasswordPromptContext(
            archivePath,
            findOptions,
            owner,
            !skipPasswordBook && SystemIntegrationService.GetAutoTryPasswords(),
            ct,
            entryIndex);
    }

    /// <summary>主动弹出密码对话框（供预览窗格“输入密码并预览”按钮使用）。</summary>
    public (string Password, bool Remember)? PromptPassword(string archivePath, Window? owner)
    {
        string fileName = Path.GetFileName(archivePath);
        return Application.Current.Dispatcher.Invoke<(string Password, bool Remember)?>(() =>
        {
            var dlg = new PasswordDialog(fileName);
            AttachOwnerIfVisible(dlg, owner);
            return dlg.ShowDialog() == true ? (dlg.Password, dlg.RememberPassword) : null;
        });
    }

    private Func<string, OverwriteDecision> CreateOverwritePrompter(Window? owner)
    {
        OverwriteDecision? remembered = null;
        return targetPath =>
        {
            if (remembered is { } decision)
                return decision;

            return Application.Current.Dispatcher.Invoke(() =>
            {
                var dlg = new OverwriteDialog(targetPath);
                AttachOwnerIfVisible(dlg, owner);
                dlg.ShowDialog();

                if (dlg.ApplyToAll && dlg.Decision != OverwriteDecision.Cancel)
                    remembered = dlg.Decision;

                return dlg.Decision;
            });
        };
    }

    /// <summary>后台打开压缩包用于主窗口浏览。</summary>
    public Task<ArchiveSession> OpenForBrowseAsync(
        string archivePath,
        int? codePage,
        string? knownPassword,
        Window? owner,
        CancellationToken ct = default)
    {
        var pwdContext = CreatePasswordContext(archivePath, codePage, owner, ct);
        var openOptions = new OpenOptions
        {
            Password = knownPassword,
            PasswordProvider = pwdContext.CreateProvider(),
            CodePage = codePage,
            PolyglotScan = true,
            ScanOptions = new PolyglotScanOptions { DeepScan = false }
        };

        return Task.Run(() =>
        {
            ArchiveSession session = ArchiveSession.Open(archivePath, openOptions, ct);
            pwdContext.CommitIfVerified();
            return session;
        }, ct);
    }

    /// <summary>
    /// 使用独立会话执行解压或测试，并弹出带 33ms 轮询与任务栏进度的 ProgressWindow。
    /// 返回最后一次 ExtractResult（取消或失败时返回 null，错误已弹窗提示）。
    /// </summary>
    public ExtractResult? RunExtractWithProgress(
        IReadOnlyList<string> archivePaths,
        string destinationParent,
        SmartExtractMode mode,
        OverwriteMode overwriteMode,
        bool openFolderAfter,
        int? codePage = null,
        string? knownPassword = null,
        IReadOnlyList<uint>? indices = null,
        string? stripPathPrefix = null,
        bool testOnly = false,
        string? customTitle = null,
        Window? owner = null,
        Action<string>? onPasswordResolved = null,
        bool skipPasswordBook = false)
    {
        if (archivePaths.Count == 0)
            return null;

        string title = customTitle ?? (testOnly
            ? "正在测试压缩包…"
            : archivePaths.Count == 1
                ? $"正在解压 {Path.GetFileName(archivePaths[0])}"
                : $"正在批量解压（共 {archivePaths.Count} 个）");

        string subtitle = testOnly
            ? Path.GetFileName(archivePaths[0])
            : $"目标位置：{destinationParent}";

        using var vm = new ProgressViewModel(title, subtitle, isScanMode: false);
        var progressWindow = new ProgressWindow(vm);
        AttachOwnerIfVisible(progressWindow, owner);

        ExtractResult? lastResult = null;
        Exception? failure = null;
        bool cancelled = false;
        bool ignoreJunk = _settingsService.Current.IgnoreJunkFiles;

        var overwritePrompter = overwriteMode == OverwriteMode.Ask
            ? CreateOverwritePrompter(progressWindow)
            : null;

        progressWindow.Loaded += (_, _) =>
        {
            vm.Start();
            _ = Task.Run(() =>
            {
                try
                {
                    var progressAdapter = new DirectProgress<ExtractProgress>(vm.ReportExtractProgress);
                    for (int i = 0; i < archivePaths.Count; i++)
                    {
                        vm.CancellationToken.ThrowIfCancellationRequested();
                        string archivePath = archivePaths[i];
                        if (archivePaths.Count > 1)
                            vm.UpdateSubtitle($"({i + 1}/{archivePaths.Count}) {Path.GetFileName(archivePath)}");

                        int? itemCodePage = i == 0 ? codePage : null;
                        uint? singleEntryIndex = i == 0 && indices is { Count: 1 } ? indices[0] : null;
                        var pwdContext = CreatePasswordContext(archivePath, itemCodePage, progressWindow, vm.CancellationToken, singleEntryIndex, skipPasswordBook);
                        var openOptions = new OpenOptions
                        {
                            Password = i == 0 ? knownPassword : null,
                            PasswordProvider = pwdContext.CreateProvider(),
                            CodePage = itemCodePage,
                            PolyglotScan = true,
                            ScanOptions = new PolyglotScanOptions { DeepScan = false }
                        };

                        using ArchiveSession session = ArchiveSession.Open(archivePath, openOptions, vm.CancellationToken);

                        var extractOptions = new ExtractOptions
                        {
                            DestinationParent = destinationParent,
                            Smart = new SmartExtractOptions
                            {
                                Mode = mode,
                                IgnoreJunk = ignoreJunk
                            },
                            Overwrite = overwriteMode,
                            AskOverwrite = overwritePrompter,
                            PropagateMarkOfTheWeb = !testOnly,
                            TestOnly = testOnly,
                            Indices = indices,
                            StripPathPrefix = stripPathPrefix
                        };

                        lastResult = session.Extract(extractOptions, progressAdapter, vm.CancellationToken);

                        if (lastResult.Errors == 0)
                        {
                            pwdContext.CommitIfVerified();
                            if (i == 0 && !string.IsNullOrEmpty(pwdContext.ResolvedPassword))
                                onPasswordResolved?.Invoke(pwdContext.ResolvedPassword);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        vm.Stop();
                        progressWindow.AllowClose = true;
                        progressWindow.Close();
                    });
                }
            });
        };

        progressWindow.ShowDialog();

        if (cancelled)
            return null;

        if (failure is not null)
        {
            string msg = failure switch
            {
                WrongPasswordException wp => wp.Message,
                JustZipException az => az.Message,
                _ => $"操作失败：{failure.Message}"
            };
            ShowMessage(owner, msg, "JustZip", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        if (testOnly && lastResult is not null)
        {
            string summary = lastResult.Errors == 0
                ? $"测试完成，压缩包完好无损（共校验 {lastResult.FilesWritten} 个文件）。"
                : $"测试完成，发现 {lastResult.Errors} 处错误：\n{string.Join("\n", lastResult.Messages.Take(5))}";
            ShowMessage(owner, summary,
                "测试结果",
                MessageBoxButton.OK,
                lastResult.Errors == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        else if (!testOnly && openFolderAfter && lastResult is not null && Directory.Exists(lastResult.TargetDirectory))
        {
            OpenInExplorer(lastResult.TargetDirectory);
        }

        return lastResult;
    }

    /// <summary>双击文件预览：用 ExtractOptions.Indices 解压到 %TEMP%\JustZip\preview\&lt;guid&gt;\ 并返回文件路径。</summary>
    public string? ExtractSingleForPreview(
        string archivePath,
        ArchiveEntry entry,
        string? stripPrefix,
        int? codePage,
        string? knownPassword,
        Window? owner,
        Action<string>? onPasswordResolved = null)
    {
        string previewDir = _tempWorkspace.CreatePreviewDirectory();

        ExtractResult? result = RunExtractWithProgress(
            [archivePath],
            previewDir,
            SmartExtractMode.NeverCreateFolder,
            OverwriteMode.Overwrite,
            openFolderAfter: false,
            codePage: codePage,
            knownPassword: knownPassword,
            indices: [entry.Index],
            stripPathPrefix: stripPrefix,
            testOnly: false,
            customTitle: $"正在准备预览 {Path.GetFileName(entry.Path)}",
            owner: owner,
            onPasswordResolved: onPasswordResolved);

        if (result is null || result.FilesWritten <= 0)
            return null;

        return FindSingleExtractedFileSafely(previewDir);
    }

    /// <summary>
    /// 右侧预览窗格专用：后台静默解压单个条目到独立临时目录（可取消，不弹进度窗，也不自动弹密码框）。
    /// - 传播 MOTW，并传 ExtractOptions.MaxFileBytes 作为防解压炸弹兜底；
    /// - 取消/失败/超限时在 finally 内立即删除本次临时目录；
    /// - 自动试密码时传 entry.Index 精准验证目标条目。
    /// </summary>
    public Task<InlinePreviewExtractResult> ExtractSingleForInlinePreviewAsync(
        string archivePath,
        ArchiveEntry entry,
        string? stripPrefix,
        int? codePage,
        string? knownPassword,
        bool allowPasswordBook,
        Action<string>? onStatusChanged,
        CancellationToken ct)
    {
        bool autoTryBook = allowPasswordBook && SystemIntegrationService.GetAutoTryPasswords();

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var findOptions = new OpenOptions
            {
                CodePage = codePage,
                PolyglotScan = true,
                ScanOptions = new PolyglotScanOptions { DeepScan = false }
            };

            string? effectivePassword = knownPassword;
            string? discoveredPassword = null;
            bool triedBook = false;

            if (string.IsNullOrEmpty(effectivePassword) && entry.IsEncrypted)
            {
                if (autoTryBook)
                {
                    triedBook = true;
                    string? found = TryFindPasswordForEntry(archivePath, findOptions, entry.Index, onStatusChanged, ct);
                    if (!string.IsNullOrEmpty(found))
                    {
                        effectivePassword = found;
                        discoveredPassword = found;
                    }
                }

                if (string.IsNullOrEmpty(effectivePassword))
                    return InlinePreviewExtractResult.PasswordRequired();
            }

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                onStatusChanged?.Invoke("正在解出预览文件…");

                string previewDir = _tempWorkspace.CreatePreviewDirectory();
                bool keepPreviewDir = false;
                try
                {
                    var openOptions = new OpenOptions
                    {
                        Password = effectivePassword,
                        PasswordProvider = static () => null,
                        CodePage = codePage,
                        PolyglotScan = true,
                        ScanOptions = new PolyglotScanOptions { DeepScan = false }
                    };

                    using ArchiveSession session = ArchiveSession.Open(archivePath, openOptions, ct);

                    var extractOptions = new ExtractOptions
                    {
                        DestinationParent = previewDir,
                        Smart = new SmartExtractOptions
                        {
                            Mode = SmartExtractMode.NeverCreateFolder,
                            IgnoreJunk = false
                        },
                        Overwrite = OverwriteMode.Overwrite,
                        PropagateMarkOfTheWeb = true,
                        MaxFileBytes = PreviewContentService.MaxPreviewFileBytes,
                        TestOnly = false,
                        Indices = [entry.Index],
                        StripPathPrefix = stripPrefix
                    };

                    ExtractResult result = session.Extract(extractOptions, progress: null, ct);
                    ct.ThrowIfCancellationRequested();

                    if (result.FilesWritten <= 0)
                    {
                        if (result.ItemsSkipped > 0)
                            return InlinePreviewExtractResult.SizeLimitExceeded("文件超过 20 MB 预览上限。");

                        return result.Errors > 0
                            ? InlinePreviewExtractResult.Failed(result.Messages.FirstOrDefault() ?? "解出预览文件失败。")
                            : InlinePreviewExtractResult.Failed("未能解出目标文件。");
                    }

                    string? file = FindSingleExtractedFileSafely(previewDir);
                    if (file is null)
                        return InlinePreviewExtractResult.Failed("未能定位已解出的预览文件。");

                    keepPreviewDir = true;
                    return InlinePreviewExtractResult.Success(file, previewDir, discoveredPassword);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (WrongPasswordException)
                {
                    // 若刚才是用开包/缓存密码失败（非本次手动输入），且尚未试过密码本，则按当前条目再试一次密码本
                    if (autoTryBook && !triedBook)
                    {
                        triedBook = true;
                        string? found = TryFindPasswordForEntry(archivePath, findOptions, entry.Index, onStatusChanged, ct);
                        if (!string.IsNullOrEmpty(found) && !string.Equals(found, effectivePassword, StringComparison.Ordinal))
                        {
                            effectivePassword = found;
                            discoveredPassword = found;
                            continue;
                        }
                    }

                    return string.IsNullOrEmpty(effectivePassword) || allowPasswordBook
                        ? InlinePreviewExtractResult.PasswordRequired()
                        : InlinePreviewExtractResult.WrongPasswordError();
                }
                catch (JustZipException ex) when (ex.Message.Contains("上限", StringComparison.Ordinal) ||
                                                  ex.Message.Contains("MaxFileBytes", StringComparison.OrdinalIgnoreCase) ||
                                                  ex.Message.Contains("超过", StringComparison.Ordinal))
                {
                    return InlinePreviewExtractResult.SizeLimitExceeded("文件实际解压大小超过 20 MB 预览上限。");
                }
                catch (Exception ex)
                {
                    return InlinePreviewExtractResult.Failed(ex.Message);
                }
                finally
                {
                    if (!keepPreviewDir)
                        _tempWorkspace.DeleteDirectoryBestEffort(previewDir);
                }
            }
        }, ct);
    }

    private static string? TryFindPasswordForEntry(
        string archivePath,
        OpenOptions findOptions,
        uint entryIndex,
        Action<string>? onStatusChanged,
        CancellationToken ct)
    {
        string[] candidates = PasswordBookService.GetCandidatePasswords();
        if (candidates.Length == 0)
            return null;

        onStatusChanged?.Invoke("正在尝试密码本…");
        return PasswordBookService.TryFindPassword(archivePath, findOptions, ct, entryIndex);
    }

    private static string? FindSingleExtractedFileSafely(string previewDir)
    {
        // 严禁使用压缩包原始 entry.Path 拼接路径（防止带盘符或 ../ 绕过 previewDir 打开外部本地文件）。
        // previewDir 为本次新建的唯一空目录，仅从该目录内枚举真实落盘且非重解析点的文件并复核路径边界。
        string normalizedRoot = Path.GetFullPath(previewDir);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
            normalizedRoot += Path.DirectorySeparatorChar;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };

        foreach (string candidate in Directory.EnumerateFiles(previewDir, "*", enumOptions))
        {
            string full = Path.GetFullPath(candidate);
            if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                continue;
            return full;
        }

        return null;
    }

    /// <summary>拖出选中项：展开文件夹为全部子条目索引，带 StripPathPrefix 解压到临时目录，返回顶层路径数组。</summary>
    public string[]? ExtractSelectionForDragOut(
        string archivePath,
        IReadOnlyList<ArchiveTreeNode> selectedNodes,
        string? currentFolderPrefix,
        int? codePage,
        string? knownPassword,
        Window? owner,
        Action<string>? onPasswordResolved = null)
    {
        var indexSet = new HashSet<uint>();
        foreach (ArchiveTreeNode node in selectedNodes)
            node.CollectEntryIndices(indexSet);

        if (indexSet.Count == 0)
            return null;

        uint[] indices = indexSet.OrderBy(i => i).ToArray();
        string dragDir = _tempWorkspace.CreateDragDirectory();

        ExtractResult? result = RunExtractWithProgress(
            [archivePath],
            dragDir,
            SmartExtractMode.NeverCreateFolder,
            OverwriteMode.Overwrite,
            openFolderAfter: false,
            codePage: codePage,
            knownPassword: knownPassword,
            indices: indices,
            stripPathPrefix: currentFolderPrefix,
            testOnly: false,
            customTitle: $"正在准备拖出（{selectedNodes.Count} 项）…",
            owner: owner,
            onPasswordResolved: onPasswordResolved);

        if (result is null)
            return null;

        // 收集拖出目录的顶层文件/文件夹路径
        var topPaths = Directory.EnumerateFileSystemEntries(result.TargetDirectory).ToArray();
        return topPaths.Length > 0 ? topPaths : null;
    }

    /// <summary>--scan：深度扫描隐藏压缩包（图种/视频种），带进度与取消。</summary>
    public IReadOnlyList<ArchiveCandidate>? ScanHiddenArchiveWithProgress(string filePath, Window? owner)
    {
        using var vm = new ProgressViewModel(
            "正在扫描隐藏压缩包…",
            Path.GetFileName(filePath),
            isScanMode: true);

        var progressWindow = new ProgressWindow(vm);
        AttachOwnerIfVisible(progressWindow, owner);

        IReadOnlyList<ArchiveCandidate>? candidates = null;
        Exception? failure = null;
        bool cancelled = false;

        progressWindow.Loaded += (_, _) =>
        {
            vm.Start();
            _ = Task.Run(() =>
            {
                try
                {
                    var progressAdapter = new DirectProgress<double>(vm.ReportScanProgress);
                    candidates = PolyglotScanner.Scan(
                        filePath,
                        new PolyglotScanOptions { DeepScan = true },
                        progressAdapter,
                        vm.CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        vm.Stop();
                        progressWindow.AllowClose = true;
                        progressWindow.Close();
                    });
                }
            });
        };

        progressWindow.ShowDialog();

        if (cancelled)
            return null;

        if (failure is not null)
        {
            ShowMessage(owner, $"扫描失败：{failure.Message}", "JustZip", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        return candidates ?? Array.Empty<ArchiveCandidate>();
    }

    /// <summary>在后台执行压缩任务并弹出进度窗口。</summary>
    public CreateResult? RunCompressWithProgress(
        CreateOptions options,
        bool openFolderAfter,
        Window? owner = null,
        bool savePasswordToBook = false,
        string? passwordBookNote = null)
    {
        string title = $"正在创建 {Path.GetFileName(options.OutputPath)}";
        string subtitle = $"输出位置：{Path.GetDirectoryName(options.OutputPath) ?? options.OutputPath}";

        using var vm = new ProgressViewModel(title, subtitle, isScanMode: false);
        var progressWindow = new ProgressWindow(vm);
        AttachOwnerIfVisible(progressWindow, owner);

        CreateResult? result = null;
        Exception? failure = null;
        bool cancelled = false;

        progressWindow.Loaded += (_, _) =>
        {
            vm.Start();
            _ = Task.Run(() =>
            {
                try
                {
                    var progressAdapter = new DirectProgress<CreateProgress>(vm.ReportCreateProgress);
                    result = ArchiveCreator.Create(options, progressAdapter, vm.CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        vm.Stop();
                        progressWindow.AllowClose = true;
                        progressWindow.Close();
                    });
                }
            });
        };

        progressWindow.ShowDialog();

        if (cancelled)
            return null;

        if (failure is not null)
        {
            string msg = failure is JustZipException az ? az.Message : $"压缩失败：{failure.Message}";
            ShowMessage(owner, msg, "JustZip", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        if (result is not null && savePasswordToBook && !string.IsNullOrEmpty(options.Password))
        {
            try
            {
                string? note = string.IsNullOrWhiteSpace(passwordBookNote) ? null : passwordBookNote.Trim();
                PasswordBookService.AddAndSave(options.Password, note);
            }
            catch (Exception ex)
            {
                ShowMessage(owner, $"压缩包已成功创建，但保存密码到密码本失败：{ex.Message}",
                    "JustZip",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        if (openFolderAfter && result is not null && result.OutputPaths.Count > 0)
        {
            SelectInExplorer(result.OutputPaths[0]);
        }

        return result;
    }

    public static void OpenInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public static void SelectInExplorer(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(filePath) is { } dir && Directory.Exists(dir))
                OpenInExplorer(dir);
        }
        catch
        {
        }
    }

    private static void AttachOwnerIfVisible(Window dialog, Window? owner)
    {
        if (owner is not null && owner.IsVisible)
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private static Window? GetMessageOwner(Window? owner)
        => owner is not null && owner.IsVisible ? owner : null;

    /// <summary>
    /// 弹消息框。没有可用的所有者窗口（如右键快速解压交接进来、此时还没有主窗口）时不带所有者——
    /// 直接把 null 传给 MessageBox.Show(Window, ...) 会抛 ArgumentNullException 导致崩溃。
    /// </summary>
    private static MessageBoxResult ShowMessage(
        Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon)
    {
        Window? visibleOwner = GetMessageOwner(owner);
        return visibleOwner is null
            ? MessageBox.Show(text, caption, button, icon)
            : MessageBox.Show(visibleOwner, text, caption, button, icon);
    }

    /// <summary>零开销直通 IProgress，不在每次回调时捕获 SynchronizationContext。</summary>
    private sealed class DirectProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>单次打开/解压操作的密码解析上下文：支持自动试密码本与验证成功后写入密码本。</summary>
    private sealed class PasswordPromptContext
    {
        private readonly string _archivePath;
        private readonly OpenOptions _findOptions;
        private readonly Window? _owner;
        private readonly bool _autoTryBook;
        private readonly CancellationToken _ct;
        private readonly uint? _entryIndex;
        private bool _triedBook;

        public string? ResolvedPassword { get; private set; }
        private string? _manualPassword;
        private bool _rememberManualPassword;

        public PasswordPromptContext(
            string archivePath,
            OpenOptions findOptions,
            Window? owner,
            bool autoTryBook,
            CancellationToken ct,
            uint? entryIndex = null)
        {
            _archivePath = archivePath;
            _findOptions = findOptions;
            _owner = owner;
            _autoTryBook = autoTryBook;
            _ct = ct;
            _entryIndex = entryIndex;
        }

        public Func<string?> CreateProvider() => ProvidePassword;

        private string? ProvidePassword()
        {
            if (_ct.IsCancellationRequested)
                return null;

            if (_autoTryBook && !_triedBook)
            {
                _triedBook = true;
                try
                {
                    string? found = PasswordBookService.TryFindPassword(_archivePath, _findOptions, _ct, _entryIndex);
                    if (!string.IsNullOrEmpty(found))
                    {
                        ResolvedPassword = found;
                        return found;
                    }
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }

            if (_ct.IsCancellationRequested)
                return null;

            string fileName = Path.GetFileName(_archivePath);
            (string Password, bool Remember)? entered = Application.Current.Dispatcher.Invoke<(string Password, bool Remember)?>(() =>
            {
                var dlg = new PasswordDialog(fileName);
                AttachOwnerIfVisible(dlg, _owner);
                return dlg.ShowDialog() == true ? (dlg.Password, dlg.RememberPassword) : null;
            });

            if (entered is null)
                return null;

            _manualPassword = entered.Value.Password;
            _rememberManualPassword = entered.Value.Remember;
            ResolvedPassword = entered.Value.Password;
            return entered.Value.Password;
        }

        /// <summary>仅在操作验证密码成功后调用：若用户勾选了“记住此密码”，写入密码本。</summary>
        public void CommitIfVerified()
        {
            if (_rememberManualPassword && !string.IsNullOrEmpty(_manualPassword))
            {
                PasswordBookService.RememberVerifiedPassword(_manualPassword);
                _rememberManualPassword = false;
            }
        }
    }
}

/// <summary>右侧预览窗格后台单条目解出结果。</summary>
public sealed record InlinePreviewExtractResult(
    string? ExtractedFilePath,
    string? PreviewDirectory,
    bool NeedsPassword,
    bool WrongPassword,
    bool IsSizeLimitExceeded,
    string? DiscoveredPassword,
    string? ErrorMessage)
{
    public static InlinePreviewExtractResult Success(string filePath, string previewDir, string? discoveredPassword)
        => new(filePath, previewDir, false, false, false, discoveredPassword, null);

    public static InlinePreviewExtractResult PasswordRequired()
        => new(null, null, true, false, false, null, null);

    public static InlinePreviewExtractResult WrongPasswordError()
        => new(null, null, true, true, false, null, null);

    public static InlinePreviewExtractResult SizeLimitExceeded(string reason)
        => new(null, null, false, false, true, null, reason);

    public static InlinePreviewExtractResult Failed(string errorMessage)
        => new(null, null, false, false, false, null, errorMessage);
}
