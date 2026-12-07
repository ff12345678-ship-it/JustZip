// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using JustZip.App.Models;
using JustZip.App.Services;
using JustZip.App.Views;
using JustZip.Core;
using JustZip.Core.Engine;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace JustZip.App.ViewModels;

public enum SortColumn
{
    Name,
    Size,
    PackedSize,
    ModifiedTime,
    Encrypted
}

public enum PreviewPaneState
{
    None,
    Loading,
    Image,
    Text,
    PasswordRequired,
    Unsupported,
    Cancelled,
    Error
}

/// <summary>主窗口 ViewModel：管理压缩包浏览会话、目录树导航、编码切换、排序、右侧预览与各项操作命令。</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly ArchiveOperationService _operations;

    private ArchiveSession? _session;
    private string? _discoveredPassword;
    private readonly Dictionary<uint, string> _entryPasswords = new();
    private ArchiveTreeNode? _rootNode;
    private ArchiveTreeNode? _currentNode;
    private bool _suppressEncodingReload;
    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortDescending;

    private CancellationTokenSource? _previewCts;
    private int _previewRequestId;
    private ArchiveItemViewModel? _previewTargetItem;
    private string? _lastExtractedPreviewFile;
    private string? _activePreviewDir;
    private bool _activePreviewOpenedExternally;

    [ObservableProperty] private string _windowTitle = "JustZip";
    [ObservableProperty] private bool _hasArchive;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _loadingMessage = "正在打开压缩包…";
    [ObservableProperty] private bool _canGoUp;
    [ObservableProperty] private string _formatText = string.Empty;
    [ObservableProperty] private bool _isPolyglot;
    [ObservableProperty] private string _polyglotText = string.Empty;
    [ObservableProperty] private string _entryCountText = string.Empty;
    [ObservableProperty] private string _totalSizeText = string.Empty;
    [ObservableProperty] private bool _isZipArchive;
    [ObservableProperty] private EncodingOption? _selectedEncoding;
    [ObservableProperty] private bool _isDragOver;
    [ObservableProperty] private string _dragOverHint = "松开以打开压缩包";

    // ---- 右侧预览窗格状态 ----
    [ObservableProperty] private bool _isPreviewPaneOpen;
    [ObservableProperty] private PreviewPaneState _previewState = PreviewPaneState.None;
    [ObservableProperty] private string _previewFileName = string.Empty;
    [ObservableProperty] private string _previewMetaText = string.Empty;
    [ObservableProperty] private string _previewStatusText = "正在加载预览…";
    [ObservableProperty] private ImageSource? _previewImage;
    [ObservableProperty] private string _previewText = string.Empty;
    [ObservableProperty] private bool _isPreviewTextTruncated;
    [ObservableProperty] private bool _previewWordWrap = true;
    [ObservableProperty] private string _previewMessage = string.Empty;

    public bool IsPreviewNone => PreviewState == PreviewPaneState.None;
    public bool IsPreviewLoading => PreviewState == PreviewPaneState.Loading;
    public bool IsPreviewImage => PreviewState == PreviewPaneState.Image;
    public bool IsPreviewText => PreviewState == PreviewPaneState.Text;
    public bool IsPreviewPasswordRequired => PreviewState == PreviewPaneState.PasswordRequired;
    public bool IsPreviewUnsupported => PreviewState == PreviewPaneState.Unsupported;
    public bool IsPreviewCancelled => PreviewState == PreviewPaneState.Cancelled;
    public bool IsPreviewError => PreviewState == PreviewPaneState.Error;
    public bool HasPreviewTarget => _previewTargetItem is not null;

    /// <summary>由 MainWindow 同步的预览面板像素宽高（用于 Image DecodePixelWidth/Height）。</summary>
    public int PreviewPanePixelWidth { get; set; } = 640;
    public int PreviewPanePixelHeight { get; set; } = 640;

    public ObservableCollection<ArchiveItemViewModel> CurrentItems { get; } = new();
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = new();
    public ObservableCollection<EncodingOption> EncodingOptions { get; } = new();

    public Window? OwnerWindow { get; set; }

    public MainViewModel(SettingsService settingsService, ArchiveOperationService operations)
    {
        _settingsService = settingsService;
        _operations = operations;
        _isPreviewPaneOpen = settingsService.Current.ShowPreviewPane;
        RebuildEncodingOptions(null);
    }

    public string? CurrentArchivePath => _session?.ArchivePath;
    public int? CurrentCodePage => SelectedEncoding?.CodePage;
    /// <summary>已知密码：内容密码优先于开包密码。</summary>
    public string? CurrentKnownPassword => _discoveredPassword ?? _session?.Password;
    public string? CurrentFolderStripPrefix => _currentNode?.GetStripPrefix();

    private string? GetKnownPasswordForEntry(uint entryIndex)
    {
        if (_entryPasswords.TryGetValue(entryIndex, out string? entryPwd) && !string.IsNullOrEmpty(entryPwd))
            return entryPwd;
        return _discoveredPassword ?? _session?.Password;
    }

    private void CacheEntryPassword(uint entryIndex, string password)
    {
        if (string.IsNullOrEmpty(password))
            return;
        _entryPasswords[entryIndex] = password;
        _discoveredPassword = password;
    }

    partial void OnPreviewStateChanged(PreviewPaneState value)
    {
        OnPropertyChanged(nameof(IsPreviewNone));
        OnPropertyChanged(nameof(IsPreviewLoading));
        OnPropertyChanged(nameof(IsPreviewImage));
        OnPropertyChanged(nameof(IsPreviewText));
        OnPropertyChanged(nameof(IsPreviewPasswordRequired));
        OnPropertyChanged(nameof(IsPreviewUnsupported));
        OnPropertyChanged(nameof(IsPreviewCancelled));
        OnPropertyChanged(nameof(IsPreviewError));
    }

    partial void OnIsPreviewPaneOpenChanged(bool value)
    {
        _settingsService.Current.ShowPreviewPane = value;
        _settingsService.Save();

        if (!value)
        {
            CancelPreviewOperation();
            CleanupActivePreviewDirectory();
            return;
        }

        if (_previewTargetItem is not null && HasArchive)
        {
            _ = LoadPreviewAsync(_previewTargetItem, explicitPassword: null, rememberOnSuccess: false);
        }
    }

    private void CacheDiscoveredPassword(string password)
    {
        if (!string.IsNullOrEmpty(password))
            _discoveredPassword = password;
    }

    /// <summary>打开指定路径的压缩包并刷新界面。</summary>
    public async Task OpenArchiveAsync(string path, int? explicitCodePage = null, string? preserveFolderPath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (!File.Exists(path))
        {
            MessageBox.Show(OwnerWindow, $"文件不存在：{path}", "JustZip", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        LoadingMessage = $"正在打开 {Path.GetFileName(path)}…";
        try
        {
            bool sameArchive = _session is not null &&
                               string.Equals(_session.ArchivePath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
            string? knownPwd = sameArchive ? CurrentKnownPassword : null;

            ArchiveSession newSession = await _operations.OpenForBrowseAsync(path, explicitCodePage, knownPwd, OwnerWindow);

            ArchiveSession? oldSession = _session;
            _session = newSession;
            if (!sameArchive)
            {
                _discoveredPassword = null;
                _entryPasswords.Clear();
            }
            oldSession?.Dispose();
            ClearPreviewSelection();

            _rootNode = ArchiveTreeNode.BuildTree(newSession.Entries);
            ArchiveTreeNode targetDir = _rootNode.FindDirectory(preserveFolderPath) ?? _rootNode;

            HasArchive = true;
            WindowTitle = $"{Path.GetFileName(newSession.ArchivePath)} - JustZip";
            FormatText = FormatHelper.FormatArchiveKind(newSession.Kind, newSession.FormatName, newSession.HasNestedTar);
            IsPolyglot = newSession.IsPolyglot;
            PolyglotText = newSession.IsPolyglot ? $"图种：偏移 {newSession.Offset:N0}" : string.Empty;

            ulong totalBytes = 0;
            int fileCount = 0;
            foreach (ArchiveEntry entry in newSession.Entries)
            {
                if (!entry.IsDirectory)
                {
                    fileCount++;
                    totalBytes += entry.Size;
                }
            }
            EntryCountText = $"{fileCount} 个文件（共 {newSession.Entries.Count} 项）";
            TotalSizeText = $"总大小：{FormatHelper.FormatSize(totalBytes)}";

            IsZipArchive = newSession.Kind == ArchiveKind.Zip;
            _suppressEncodingReload = true;
            try
            {
                string? detectedName = newSession.Encoding?.DisplayName;
                RebuildEncodingOptions(detectedName);
                SelectedEncoding = explicitCodePage is null
                    ? EncodingOptions[0]
                    : EncodingOptions.FirstOrDefault(o => o.CodePage == explicitCodePage) ?? EncodingOptions[0];
            }
            finally
            {
                _suppressEncodingReload = false;
            }

            NavigateTo(targetDir);
            NotifyToolbarCommands();
        }
        catch (WrongPasswordException ex)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "需要密码", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (JustZipException ex)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "无法打开压缩包", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show(OwnerWindow, $"打开失败：{ex.Message}", "JustZip", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnSelectedEncodingChanged(EncodingOption? value)
    {
        if (_suppressEncodingReload || _session is null || !IsZipArchive || value is null)
            return;

        string archivePath = _session.ArchivePath;
        string? currentFolder = _currentNode?.FullPath;
        _ = OpenArchiveAsync(archivePath, value.CodePage, currentFolder);
    }

    public void NavigateTo(ArchiveTreeNode node)
    {
        _currentNode = node;
        CanGoUp = node.Parent is not null;
        GoUpCommand.NotifyCanExecuteChanged();

        ClearPreviewSelection();
        RebuildBreadcrumbs(node);
        RefreshCurrentItems();
    }

    public void SortBy(SortColumn column)
    {
        if (_sortColumn == column)
            _sortDescending = !_sortDescending;
        else
        {
            _sortColumn = column;
            _sortDescending = false;
        }
        RefreshCurrentItems();
    }

    private void RefreshCurrentItems()
    {
        CurrentItems.Clear();
        if (_currentNode is null)
            return;

        IEnumerable<ArchiveTreeNode> query = _currentNode.Children;

        // 文件夹始终置顶
        IOrderedEnumerable<ArchiveTreeNode> ordered = query.OrderByDescending(n => n.IsDirectory);
        ordered = (_sortColumn, _sortDescending) switch
        {
            (SortColumn.Name, false) => ordered.ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase),
            (SortColumn.Name, true) => ordered.ThenByDescending(n => n.Name, StringComparer.CurrentCultureIgnoreCase),
            (SortColumn.Size, false) => ordered.ThenBy(n => n.Size),
            (SortColumn.Size, true) => ordered.ThenByDescending(n => n.Size),
            (SortColumn.PackedSize, false) => ordered.ThenBy(n => n.PackedSize ?? 0),
            (SortColumn.PackedSize, true) => ordered.ThenByDescending(n => n.PackedSize ?? 0),
            (SortColumn.ModifiedTime, false) => ordered.ThenBy(n => n.LastWriteTimeLocal ?? DateTime.MinValue),
            (SortColumn.ModifiedTime, true) => ordered.ThenByDescending(n => n.LastWriteTimeLocal ?? DateTime.MinValue),
            (SortColumn.Encrypted, false) => ordered.ThenBy(n => n.IsEncrypted),
            (SortColumn.Encrypted, true) => ordered.ThenByDescending(n => n.IsEncrypted),
            _ => ordered.ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
        };

        foreach (ArchiveTreeNode child in ordered)
            CurrentItems.Add(new ArchiveItemViewModel(child));
    }

    private void RebuildBreadcrumbs(ArchiveTreeNode node)
    {
        Breadcrumbs.Clear();
        var stack = new Stack<ArchiveTreeNode>();
        for (ArchiveTreeNode? cur = node; cur is not null; cur = cur.Parent)
            stack.Push(cur);

        int count = stack.Count;
        int idx = 0;
        while (stack.Count > 0)
        {
            ArchiveTreeNode n = stack.Pop();
            Breadcrumbs.Add(new BreadcrumbItem(n.Name, n, idx == count - 1));
            idx++;
        }
    }

    private void RebuildEncodingOptions(string? detectedDisplayName)
    {
        EncodingOptions.Clear();
        string autoLabel = string.IsNullOrWhiteSpace(detectedDisplayName)
            ? "自动"
            : $"自动 ({detectedDisplayName})";

        EncodingOptions.Add(new EncodingOption(null, autoLabel));
        EncodingOptions.Add(new EncodingOption(936, "简体中文 (GBK)"));
        EncodingOptions.Add(new EncodingOption(950, "繁体中文 (Big5)"));
        EncodingOptions.Add(new EncodingOption(932, "日文 (Shift-JIS)"));
        EncodingOptions.Add(new EncodingOption(949, "韩文 (EUC-KR)"));
        EncodingOptions.Add(new EncodingOption(65001, "UTF-8"));
        EncodingOptions.Add(new EncodingOption(437, "西欧 (437)"));
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开压缩包",
            Filter = "压缩包 (*.zip;*.7z;*.rar;*.tar;*.gz;*.tgz;*.bz2;*.xz;*.zst;*.iso;*.cab;*.wim;*.001)|*.zip;*.zipx;*.7z;*.rar;*.tar;*.gz;*.tgz;*.bz2;*.tbz2;*.xz;*.txz;*.zst;*.tzst;*.iso;*.cab;*.wim;*.001|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog(OwnerWindow) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            await OpenArchiveAsync(dialog.FileName);
        }
    }

    [RelayCommand]
    private async Task CreateArchiveAsync()
    {
        var dlgVm = new CompressDialogViewModel();
        var dlg = new CompressDialog(dlgVm) { Owner = OwnerWindow };
        if (dlg.ShowDialog() != true || dlg.ResultOptions is not { } options)
            return;

        CreateResult? result = _operations.RunCompressWithProgress(
            options,
            dlgVm.OpenFolderAfterCompress,
            OwnerWindow,
            savePasswordToBook: dlgVm.SavePasswordToBook,
            passwordBookNote: dlgVm.PasswordBookNote);
        if (result is not null && result.OutputPaths.Count > 0 && !HasArchive)
        {
            await OpenArchiveAsync(result.OutputPaths[0]);
        }
    }

    [RelayCommand(CanExecute = nameof(HasArchive))]
    private void ExtractTo()
    {
        if (_session is null)
            return;

        var dlgVm = new ExtractDialogViewModel(_settingsService, [_session.ArchivePath]);
        var dlg = new ExtractDialog(dlgVm) { Owner = OwnerWindow };
        if (dlg.ShowDialog() != true)
            return;

        _operations.RunExtractWithProgress(
            [_session.ArchivePath],
            dlgVm.TargetDirectory,
            dlgVm.ExtractMode,
            dlgVm.OverwriteMode,
            dlgVm.OpenFolderAfterExtract,
            codePage: CurrentCodePage,
            knownPassword: CurrentKnownPassword,
            owner: OwnerWindow,
            onPasswordResolved: CacheDiscoveredPassword);
    }

    public void ExtractSelectedItems(IReadOnlyList<ArchiveTreeNode> selectedNodes)
    {
        if (_session is null || selectedNodes.Count == 0)
            return;

        var indexSet = new HashSet<uint>();
        foreach (ArchiveTreeNode node in selectedNodes)
            node.CollectEntryIndices(indexSet);

        if (indexSet.Count == 0)
            return;

        var dlgVm = new ExtractDialogViewModel(
            _settingsService,
            [_session.ArchivePath],
            $"解压选中项（{selectedNodes.Count} 项，共 {indexSet.Count} 个条目）");
        dlgVm.ExtractMode = SmartExtractMode.NeverCreateFolder;

        var dlg = new ExtractDialog(dlgVm) { Owner = OwnerWindow };
        if (dlg.ShowDialog() != true)
            return;

        _operations.RunExtractWithProgress(
            [_session.ArchivePath],
            dlgVm.TargetDirectory,
            dlgVm.ExtractMode,
            dlgVm.OverwriteMode,
            dlgVm.OpenFolderAfterExtract,
            codePage: CurrentCodePage,
            knownPassword: CurrentKnownPassword,
            indices: indexSet.OrderBy(i => i).ToArray(),
            stripPathPrefix: CurrentFolderStripPrefix,
            owner: OwnerWindow,
            onPasswordResolved: CacheDiscoveredPassword);
    }

    [RelayCommand(CanExecute = nameof(HasArchive))]
    private void SmartExtractHere()
    {
        if (_session is null)
            return;

        string parentDir = Path.GetDirectoryName(_session.ArchivePath) ?? Environment.CurrentDirectory;
        var s = _settingsService.Current;

        _operations.RunExtractWithProgress(
            [_session.ArchivePath],
            parentDir,
            SmartExtractMode.Smart,
            s.DefaultOverwriteMode,
            s.OpenFolderAfterExtract,
            codePage: CurrentCodePage,
            knownPassword: CurrentKnownPassword,
            owner: OwnerWindow,
            onPasswordResolved: CacheDiscoveredPassword);
    }

    [RelayCommand(CanExecute = nameof(HasArchive))]
    private void TestArchive()
    {
        if (_session is null)
            return;

        string parentDir = Path.GetDirectoryName(_session.ArchivePath) ?? Environment.CurrentDirectory;
        _operations.RunExtractWithProgress(
            [_session.ArchivePath],
            parentDir,
            SmartExtractMode.NeverCreateFolder,
            OverwriteMode.Skip,
            openFolderAfter: false,
            codePage: CurrentCodePage,
            knownPassword: CurrentKnownPassword,
            testOnly: true,
            owner: OwnerWindow,
            onPasswordResolved: CacheDiscoveredPassword);
    }

    [RelayCommand]
    private async Task ScanFileAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要扫描隐藏压缩包的文件",
            Filter = "媒体文件 (*.jpg;*.jpeg;*.png;*.gif;*.webp;*.mp4;*.mkv;*.mov;*.avi;*.flv;*.webm)|*.jpg;*.jpeg;*.png;*.gif;*.webp;*.mp4;*.mkv;*.mov;*.avi;*.flv;*.webm|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog(OwnerWindow) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        await ScanAndOpenAsync(dialog.FileName);
    }

    public async Task ScanAndOpenAsync(string filePath)
    {
        var candidates = _operations.ScanHiddenArchiveWithProgress(filePath, OwnerWindow);
        if (candidates is null)
            return; // 已取消或出错

        if (candidates.Count == 0)
        {
            MessageBox.Show(OwnerWindow, "未发现隐藏压缩包。", "扫描结果", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await OpenArchiveAsync(filePath);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var vm = new SettingsViewModel(_settingsService);
        var dlg = new SettingsWindow(vm) { Owner = OwnerWindow };
        dlg.ShowDialog();
    }

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void GoUp()
    {
        if (_currentNode?.Parent is { } parent)
            NavigateTo(parent);
    }

    [RelayCommand]
    private void NavigateBreadcrumb(BreadcrumbItem? item)
    {
        if (item is not null)
            NavigateTo(item.Node);
    }

    /// <summary>双击列表项：文件夹则进入，文件则解压到临时预览目录并用系统默认程序打开。</summary>
    public void ActivateItem(ArchiveItemViewModel? item)
    {
        if (item is null)
            return;

        if (item.IsDirectory)
        {
            NavigateTo(item.Node);
            return;
        }

        if (_session is null || item.Node.Entry is null)
            return;

        uint entryIndex = item.Node.Entry.Index;
        string? extractedFile = _operations.ExtractSingleForPreview(
            _session.ArchivePath,
            item.Node.Entry,
            CurrentFolderStripPrefix,
            CurrentCodePage,
            GetKnownPasswordForEntry(entryIndex),
            OwnerWindow,
            onPasswordResolved: pwd => CacheEntryPassword(entryIndex, pwd));

        if (extractedFile is not null && File.Exists(extractedFile))
        {
            OpenExtractedFileWithSafetyCheck(extractedFile);
        }
    }

    private bool OpenExtractedFileWithSafetyCheck(string extractedFile)
    {
        if (IsDangerousPreviewExtension(extractedFile))
        {
            string fileName = Path.GetFileName(extractedFile);
            MessageBoxResult confirm = MessageBox.Show(
                OwnerWindow,
                $"“{fileName}”属于可执行程序、脚本或快捷方式，直接运行可能存在安全风险。\n\n确定要打开它吗？",
                "安全警告 — JustZip",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(extractedFile) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(OwnerWindow, $"无法打开预览文件：{ex.Message}", "JustZip", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    // ---- 右侧包内预览窗格逻辑 ----

    [RelayCommand]
    private void TogglePreviewPane()
    {
        IsPreviewPaneOpen = !IsPreviewPaneOpen;
    }

    /// <summary>列表选中项变化时更新预览面板（切换选择时立即取消上一个后台任务并清理上一个预览临时目录）。</summary>
    public void OnSelectionChanged(IReadOnlyList<ArchiveItemViewModel> selectedItems)
    {
        CancelPreviewOperation();
        CleanupActivePreviewDirectory();

        if (selectedItems.Count == 1 && !selectedItems[0].IsDirectory && selectedItems[0].Node.Entry is not null)
        {
            _previewTargetItem = selectedItems[0];
            OnPropertyChanged(nameof(HasPreviewTarget));

            if (IsPreviewPaneOpen && HasArchive)
            {
                _ = LoadPreviewAsync(_previewTargetItem, explicitPassword: null, rememberOnSuccess: false);
            }
            else
            {
                PreviewFileName = _previewTargetItem.Name;
                PreviewMetaText = _previewTargetItem.SizeText;
            }
            return;
        }

        ClearPreviewSelection();
    }

    private void ClearPreviewSelection()
    {
        CancelPreviewOperation();
        CleanupActivePreviewDirectory();
        _previewTargetItem = null;
        OnPropertyChanged(nameof(HasPreviewTarget));
        PreviewFileName = string.Empty;
        PreviewMetaText = string.Empty;
        PreviewImage = null;
        PreviewText = string.Empty;
        IsPreviewTextTruncated = false;
        PreviewMessage = string.Empty;
        PreviewState = PreviewPaneState.None;
    }

    private void CleanupActivePreviewDirectory()
    {
        if (!string.IsNullOrEmpty(_activePreviewDir) && !_activePreviewOpenedExternally)
        {
            _operations.DeleteTempDirectoryBestEffort(_activePreviewDir);
        }
        _activePreviewDir = null;
        _activePreviewOpenedExternally = false;
        _lastExtractedPreviewFile = null;
    }

    private void CancelPreviewOperation()
    {
        _previewRequestId++;
        if (_previewCts is not null)
        {
            try { _previewCts.Cancel(); } catch { }
            _previewCts.Dispose();
            _previewCts = null;
        }
    }

    [RelayCommand]
    private void CancelPreview()
    {
        if (PreviewState != PreviewPaneState.Loading)
            return;

        CancelPreviewOperation();
        PreviewState = PreviewPaneState.Cancelled;
        PreviewMessage = "已取消预览加载。";
    }

    [RelayCommand]
    private void RetryPreview()
    {
        if (_previewTargetItem is not null && HasArchive)
        {
            _ = LoadPreviewAsync(_previewTargetItem, explicitPassword: null, rememberOnSuccess: false);
        }
    }

    [RelayCommand]
    private void EnterPasswordForPreview()
    {
        if (_session is null || _previewTargetItem is null)
            return;

        (string Password, bool Remember)? entered = _operations.PromptPassword(_session.ArchivePath, OwnerWindow);
        if (entered is null)
            return;

        _ = LoadPreviewAsync(_previewTargetItem, explicitPassword: entered.Value.Password, rememberOnSuccess: entered.Value.Remember);
    }

    [RelayCommand]
    private void OpenPreviewedExternally()
    {
        if (_previewTargetItem is null)
            return;

        if (!string.IsNullOrEmpty(_lastExtractedPreviewFile) && File.Exists(_lastExtractedPreviewFile))
        {
            if (OpenExtractedFileWithSafetyCheck(_lastExtractedPreviewFile))
            {
                // 已被外部默认程序打开：切换条目时不删除，留到应用退出时清理
                _activePreviewOpenedExternally = true;
            }
            return;
        }

        ActivateItem(_previewTargetItem);
    }

    private async Task LoadPreviewAsync(ArchiveItemViewModel item, string? explicitPassword, bool rememberOnSuccess)
    {
        if (_session is null || item.Node.Entry is not { } entry)
            return;

        CancelPreviewOperation();
        CleanupActivePreviewDirectory();
        int requestId = _previewRequestId;
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        CancellationToken ct = cts.Token;

        PreviewFileName = item.Name;
        PreviewMetaText = item.SizeText;
        PreviewImage = null;
        PreviewText = string.Empty;
        IsPreviewTextTruncated = false;
        PreviewMessage = string.Empty;

        // 1. 快速预检（已知二进制类型与超过 20MB 的文件直接提示、不解压）
        if (PreviewContentService.TryPrecheckUnsupported(entry, out string unsupportedReason))
        {
            PreviewMessage = unsupportedReason;
            PreviewState = PreviewPaneState.Unsupported;
            return;
        }

        PreviewStatusText = "正在解出预览文件…";
        PreviewState = PreviewPaneState.Loading;

        string archivePath = _session.ArchivePath;
        int? codePage = CurrentCodePage;
        string? stripPrefix = CurrentFolderStripPrefix;
        string? passwordToUse = explicitPassword ?? GetKnownPasswordForEntry(entry.Index);
        bool allowPasswordBook = explicitPassword is null;
        int decodeWidth = PreviewPanePixelWidth;
        int decodeHeight = PreviewPanePixelHeight;

        string? requestPreviewDir = null;
        bool ownershipTransferred = false;

        try
        {
            InlinePreviewExtractResult extractResult = await _operations.ExtractSingleForInlinePreviewAsync(
                archivePath,
                entry,
                stripPrefix,
                codePage,
                passwordToUse,
                allowPasswordBook,
                status =>
                {
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        if (requestId == _previewRequestId && PreviewState == PreviewPaneState.Loading)
                            PreviewStatusText = status;
                    });
                },
                ct);

            requestPreviewDir = extractResult.PreviewDirectory;

            if (requestId != _previewRequestId || ct.IsCancellationRequested)
                return;

            if (extractResult.NeedsPassword)
            {
                PreviewMessage = extractResult.WrongPassword
                    ? "密码错误，未能解密此文件，请重新输入密码。"
                    : "此文件已加密，需要密码才能预览。";
                PreviewState = PreviewPaneState.PasswordRequired;
                return;
            }

            if (extractResult.IsSizeLimitExceeded)
            {
                PreviewMessage = extractResult.ErrorMessage ?? "文件超过 20 MB 预览上限。";
                PreviewState = PreviewPaneState.Unsupported;
                return;
            }

            if (extractResult.ExtractedFilePath is null)
            {
                PreviewMessage = extractResult.ErrorMessage ?? "无法解出预览文件。";
                PreviewState = PreviewPaneState.Error;
                return;
            }

            // 密码验证成功：按条目缓存内容密码（优先于开包密码），并在用户勾选“记住此密码”时写入密码本
            if (!string.IsNullOrEmpty(extractResult.DiscoveredPassword))
            {
                CacheEntryPassword(entry.Index, extractResult.DiscoveredPassword);
            }
            else if (!string.IsNullOrEmpty(explicitPassword))
            {
                CacheEntryPassword(entry.Index, explicitPassword);
                if (rememberOnSuccess)
                {
                    _ = Task.Run(() => PasswordBookService.RememberVerifiedPassword(explicitPassword));
                }
            }

            PreviewStatusText = "正在解析文件内容…";
            PreviewContentResult content = await Task.Run(
                () => PreviewContentService.LoadFromExtractedFile(
                    extractResult.ExtractedFilePath,
                    decodeWidth,
                    decodeHeight,
                    ct),
                ct);

            if (requestId != _previewRequestId || ct.IsCancellationRequested)
                return;

            // 将临时目录所有权移交给当前活动预览（切换条目时自动删除；若用默认程序打开则留到退出）
            _activePreviewDir = requestPreviewDir;
            _activePreviewOpenedExternally = false;
            _lastExtractedPreviewFile = extractResult.ExtractedFilePath;
            ownershipTransferred = true;

            switch (content.Kind)
            {
                case PreviewContentKind.Image:
                    PreviewImage = content.Image;
                    PreviewMetaText = content.ImagePixelWidth > 0 && content.ImagePixelHeight > 0
                        ? $"{item.SizeText} · {content.ImagePixelWidth} × {content.ImagePixelHeight}"
                        : item.SizeText;
                    PreviewState = PreviewPaneState.Image;
                    break;

                case PreviewContentKind.Text:
                    PreviewText = content.Text ?? string.Empty;
                    IsPreviewTextTruncated = content.IsTruncated;
                    PreviewMetaText = string.IsNullOrEmpty(content.EncodingName)
                        ? item.SizeText
                        : $"{item.SizeText} · {content.EncodingName}";
                    PreviewState = PreviewPaneState.Text;
                    break;

                default:
                    PreviewMessage = content.UnsupportedReason ?? "不支持预览此文件。";
                    PreviewState = PreviewPaneState.Unsupported;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // 若是用户手动点取消，CancelPreview 已更新状态；若是切换选择取消，无需覆盖新请求状态
        }
        catch (Exception ex)
        {
            if (requestId == _previewRequestId)
            {
                PreviewMessage = $"预览失败：{ex.Message}";
                PreviewState = PreviewPaneState.Error;
            }
        }
        finally
        {
            if (!ownershipTransferred && !string.IsNullOrEmpty(requestPreviewDir))
            {
                _operations.DeleteTempDirectoryBestEffort(requestPreviewDir);
            }
        }
    }

    private static readonly HashSet<string> DangerousPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".bat", ".cmd", ".com", ".scr", ".pif",
        ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".ps1", ".psm1",
        ".lnk", ".hta", ".reg", ".cpl", ".jar", ".inf", ".msc", ".application",
        // 打开即可能访问远程路径、安装应用或执行脚本的类型
        ".url", ".scf", ".library-ms", ".search-ms", ".msix", ".msixbundle",
        ".appx", ".appxbundle", ".appinstaller", ".chm", ".py", ".pyw"
    };

    private static bool IsDangerousPreviewExtension(string path)
        => DangerousPreviewExtensions.Contains(Path.GetExtension(path));

    /// <summary>处理外部文件拖入：按住 Shift 直接智能解压，否则打开第一个文件浏览。</summary>
    public async Task HandleDroppedFilesAsync(string[] files, bool shiftPressed)
    {
        string[] validFiles = files.Where(File.Exists).ToArray();
        if (validFiles.Length == 0)
            return;

        if (shiftPressed)
        {
            var s = _settingsService.Current;
            foreach (string file in validFiles)
            {
                string parentDir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Environment.CurrentDirectory;
                _operations.RunExtractWithProgress(
                    [file],
                    parentDir,
                    SmartExtractMode.Smart,
                    s.DefaultOverwriteMode,
                    s.OpenFolderAfterExtract,
                    owner: OwnerWindow);
            }
        }
        else
        {
            await OpenArchiveAsync(validFiles[0]);
        }
    }

    /// <summary>拖出选中项到资源管理器前准备临时文件。</summary>
    public string[]? PrepareDragOutFiles(IReadOnlyList<ArchiveTreeNode> selectedNodes)
    {
        if (_session is null || selectedNodes.Count == 0)
            return null;

        return _operations.ExtractSelectionForDragOut(
            _session.ArchivePath,
            selectedNodes,
            CurrentFolderStripPrefix,
            CurrentCodePage,
            CurrentKnownPassword,
            OwnerWindow,
            onPasswordResolved: CacheDiscoveredPassword);
    }

    private void NotifyToolbarCommands()
    {
        ExtractToCommand.NotifyCanExecuteChanged();
        SmartExtractHereCommand.NotifyCanExecuteChanged();
        TestArchiveCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        CancelPreviewOperation();
        CleanupActivePreviewDirectory();
        _session?.Dispose();
        _session = null;
    }
}
