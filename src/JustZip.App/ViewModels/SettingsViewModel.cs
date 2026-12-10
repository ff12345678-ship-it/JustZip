// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using JustZip.App.Services;
using JustZip.Core;
using JustZip.Core.Passwords;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace JustZip.App.ViewModels;

public sealed partial class FileAssociationItem : ObservableObject
{
    public string Extension { get; }
    [ObservableProperty] private bool _isAssociated;

    public FileAssociationItem(string extension, bool isAssociated)
    {
        Extension = extension;
        _isAssociated = isAssociated;
    }
}

public sealed partial class ContextMenuItemOption : ObservableObject
{
    public string RegistryValueName { get; }
    public string DisplayName { get; }
    public string Group { get; }
    [ObservableProperty] private bool _isEnabled;

    public ContextMenuItemOption(string registryValueName, string displayName, string group, bool isEnabled)
    {
        RegistryValueName = registryValueName;
        DisplayName = displayName;
        Group = group;
        _isEnabled = isEnabled;
    }
}

public sealed partial class PasswordEntryItem : ObservableObject
{
    private readonly Action<PasswordEntryItem>? _onNoteChanged;

    public string Password { get; }
    [ObservableProperty] private string _note;
    public DateTime? LastUsedUtc { get; }
    [ObservableProperty] private bool _showPlaintext;

    public PasswordEntryItem(
        string password,
        string? note,
        DateTime? lastUsedUtc,
        bool showPlaintext,
        Action<PasswordEntryItem>? onNoteChanged = null)
    {
        Password = password;
        _note = note ?? string.Empty;
        LastUsedUtc = lastUsedUtc;
        _showPlaintext = showPlaintext;
        _onNoteChanged = onNoteChanged;
    }

    public string DisplayPassword => ShowPlaintext ? Password : "••••••••";

    public string LastUsedText => LastUsedUtc is { } utc
        ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : "未使用";

    partial void OnShowPlaintextChanged(bool value) => OnPropertyChanged(nameof(DisplayPassword));

    partial void OnNoteChanged(string value) => _onNoteChanged?.Invoke(this);
}

/// <summary>设置窗口 ViewModel：管理常规解压选项、密码本、右键菜单开关（含预览与逐项显示）、文件关联与关于页。</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    /// <summary>项目主页地址（确定后填入；留空时“关于”页不显示该行）。</summary>
    public const string ProjectHomepageUrl = "https://github.com/ff12345678-ship-it/JustZip";

    private readonly SettingsService _settingsService;
    private readonly bool _initialAutoTryPasswords;
    private readonly bool _initialClassicMenuEnabled;
    private readonly bool _initialPreviewEnabled;
    private readonly Dictionary<string, bool> _initialContextMenuOptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _initialAssociations;

    private readonly HashSet<string> _removedPasswords = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _addedOrUpdatedPasswords = new(StringComparer.Ordinal);
    private bool _passwordBookDirty;

    [ObservableProperty] private SmartExtractMode _defaultExtractMode;
    [ObservableProperty] private OverwriteMode _defaultOverwriteMode;
    [ObservableProperty] private bool _openFolderAfterExtract;
    [ObservableProperty] private bool _ignoreJunkFiles;

    // ---- 密码本 ----
    [ObservableProperty] private bool _autoTryPasswordBook;
    [ObservableProperty] private bool _showPasswords;
    [ObservableProperty] private string _newPasswordText = string.Empty;
    [ObservableProperty] private string _newPasswordNote = string.Empty;
    [ObservableProperty] private PasswordEntryItem? _selectedPasswordEntry;

    // ---- 右键菜单 ----
    [ObservableProperty] private bool _classicContextMenuEnabled;
    [ObservableProperty] private bool _previewInContextMenu;
    [ObservableProperty] private string _shellExtStatusText = string.Empty;

    public ObservableCollection<PasswordEntryItem> PasswordEntries { get; } = new();
    public ObservableCollection<ContextMenuItemOption> ContextMenuItems { get; } = new();
    public ObservableCollection<FileAssociationItem> FileAssociations { get; } = new();

    // ---- 关于页信息 ----
    public string AppVersionText { get; } = ResolveAppVersionText();
    public string HomepageUrl => ProjectHomepageUrl;
    public bool HasHomepageUrl => !string.IsNullOrWhiteSpace(ProjectHomepageUrl);
    public string LicenseFilePath { get; } = Path.Combine(AppContext.BaseDirectory, "LICENSE");
    public string ThirdPartyNoticesFilePath { get; } = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
    public bool HasLicenseFile => File.Exists(LicenseFilePath);
    public bool HasThirdPartyNoticesFile => File.Exists(ThirdPartyNoticesFilePath);
    public bool HasAnyNoticeFile => HasLicenseFile || HasThirdPartyNoticesFile;

    public IReadOnlyList<EnumChoice<SmartExtractMode>> ExtractModeChoices { get; } =
    [
        new(SmartExtractMode.Smart, "智能解压（自动判断是否需要新建文件夹）"),
        new(SmartExtractMode.AlwaysCreateFolder, "总是新建同名文件夹"),
        new(SmartExtractMode.NeverCreateFolder, "直接解压到目标文件夹")
    ];

    public IReadOnlyList<EnumChoice<OverwriteMode>> OverwriteModeChoices { get; } =
    [
        new(OverwriteMode.Ask, "询问"),
        new(OverwriteMode.Overwrite, "覆盖现有文件"),
        new(OverwriteMode.Skip, "跳过现有文件"),
        new(OverwriteMode.Rename, "自动重命名")
    ];

    public SettingsViewModel(SettingsService settingsService)
    {
        _settingsService = settingsService;
        var s = settingsService.Current;
        DefaultExtractMode = s.DefaultExtractMode;
        DefaultOverwriteMode = s.DefaultOverwriteMode;
        OpenFolderAfterExtract = s.OpenFolderAfterExtract;
        IgnoreJunkFiles = s.IgnoreJunkFiles;

        _initialAutoTryPasswords = SystemIntegrationService.GetAutoTryPasswords();
        AutoTryPasswordBook = _initialAutoTryPasswords;

        foreach (PasswordEntry entry in PasswordBookService.LoadEntriesSnapshot())
        {
            PasswordEntries.Add(new PasswordEntryItem(
                entry.Password,
                entry.Note,
                entry.LastUsedUtc,
                showPlaintext: false,
                onNoteChanged: OnPasswordEntryNoteChanged));
        }

        _initialClassicMenuEnabled = SystemIntegrationService.IsClassicContextMenuEnabled();
        _initialPreviewEnabled = SystemIntegrationService.GetPreviewInContextMenu();
        ClassicContextMenuEnabled = _initialClassicMenuEnabled;
        PreviewInContextMenu = _initialPreviewEnabled;

        foreach (ContextMenuOptionDefinition def in SystemIntegrationService.ContextMenuItemOptions)
        {
            bool enabled = SystemIntegrationService.GetContextMenuOption(def.RegistryValueName);
            _initialContextMenuOptions[def.RegistryValueName] = enabled;
            ContextMenuItems.Add(new ContextMenuItemOption(def.RegistryValueName, def.DisplayName, def.Group, enabled));
        }

        UpdateShellExtStatusText();

        _initialAssociations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string ext in SystemIntegrationService.SupportedExtensions)
        {
            bool assoc = SystemIntegrationService.IsExtensionAssociated(ext);
            if (assoc)
                _initialAssociations.Add(ext);
            FileAssociations.Add(new FileAssociationItem(ext, assoc));
        }
    }

    partial void OnClassicContextMenuEnabledChanged(bool value) => UpdateShellExtStatusText();

    partial void OnShowPasswordsChanged(bool value)
    {
        foreach (PasswordEntryItem item in PasswordEntries)
            item.ShowPlaintext = value;
    }

    partial void OnSelectedPasswordEntryChanged(PasswordEntryItem? value)
        => RemoveSelectedPasswordCommand.NotifyCanExecuteChanged();

    private bool CanRemoveSelectedPassword() => SelectedPasswordEntry is not null;

    private void OnPasswordEntryNoteChanged(PasswordEntryItem item)
    {
        if (_removedPasswords.Contains(item.Password))
            return;

        // 传入非 null 字符串（空串表示清空备注），确保 PasswordBook.Add 更新备注而非保留旧值
        _addedOrUpdatedPasswords[item.Password] = item.Note.Trim();
        _passwordBookDirty = true;
    }

    [RelayCommand]
    private void AddPassword()
    {
        string pwd = NewPasswordText;
        if (string.IsNullOrEmpty(pwd))
            return;

        string? note = string.IsNullOrWhiteSpace(NewPasswordNote) ? null : NewPasswordNote.Trim();
        PasswordEntryItem? existing = PasswordEntries.FirstOrDefault(x => string.Equals(x.Password, pwd, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (note is not null)
                existing.Note = note;
        }
        else
        {
            PasswordEntries.Add(new PasswordEntryItem(
                pwd,
                note,
                null,
                ShowPasswords,
                onNoteChanged: OnPasswordEntryNoteChanged));
        }

        _removedPasswords.Remove(pwd);
        _addedOrUpdatedPasswords[pwd] = note;
        _passwordBookDirty = true;

        NewPasswordText = string.Empty;
        NewPasswordNote = string.Empty;
    }

    [RelayCommand]
    private void RemovePassword(PasswordEntryItem? item)
    {
        if (item is null)
            return;

        if (PasswordEntries.Remove(item))
        {
            if (ReferenceEquals(SelectedPasswordEntry, item))
                SelectedPasswordEntry = null;

            _addedOrUpdatedPasswords.Remove(item.Password);
            _removedPasswords.Add(item.Password);
            _passwordBookDirty = true;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedPassword))]
    private void RemoveSelectedPassword()
    {
        RemovePassword(SelectedPasswordEntry);
    }

    private void UpdateShellExtStatusText()
    {
        if (!SystemIntegrationService.HasShellExtDll)
        {
            ShellExtStatusText = "未在程序目录找到 JustZip.ShellExt.dll，请使用完整发布版。";
            return;
        }
        ShellExtStatusText = ClassicContextMenuEnabled
            ? "已开启：在资源管理器中右键文件/文件夹（Win11 按 Shift+右键 或“显示更多选项”）即可看到 JustZip 子菜单。"
            : "未开启：勾选上方选项并保存即可一键注册（无需管理员权限）。";
    }

    [RelayCommand]
    private void SelectAllAssociations()
    {
        foreach (var item in FileAssociations)
            item.IsAssociated = true;
    }

    [RelayCommand]
    private void SelectRecommendedAssociations()
    {
        foreach (var item in FileAssociations)
            item.IsAssociated = SystemIntegrationService.RecommendedExtensions.Contains(item.Extension);
    }

    [RelayCommand]
    private void ClearAllAssociations()
    {
        foreach (var item in FileAssociations)
            item.IsAssociated = false;
    }

    [RelayCommand]
    private void OpenWindowsDefaultApps() => SystemIntegrationService.OpenWindowsDefaultAppsSettings();

    [RelayCommand]
    private void OpenLicenseFile() => OpenPathIfExists(LicenseFilePath);

    [RelayCommand]
    private void OpenThirdPartyNoticesFile() => OpenPathIfExists(ThirdPartyNoticesFilePath);

    [RelayCommand]
    private void OpenHomepage()
    {
        if (!HasHomepageUrl)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(ProjectHomepageUrl) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static void OpenPathIfExists(string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static string ResolveAppVersionText()
    {
        Assembly asm = typeof(SettingsViewModel).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            string clean = plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
            if (!string.IsNullOrWhiteSpace(clean))
                return "版本 " + clean;
        }

        Version? ver = asm.GetName().Version;
        if (ver is not null)
            return $"版本 {ver.Major}.{ver.Minor}.{Math.Max(ver.Build, 0)}";

        return "版本 0.1.1";
    }

    public void Save()
    {
        var s = _settingsService.Current;
        s.DefaultExtractMode = DefaultExtractMode;
        s.DefaultOverwriteMode = DefaultOverwriteMode;
        s.OpenFolderAfterExtract = OpenFolderAfterExtract;
        s.IgnoreJunkFiles = IgnoreJunkFiles;
        _settingsService.Save();

        if (AutoTryPasswordBook != _initialAutoTryPasswords)
        {
            SystemIntegrationService.SetAutoTryPasswords(AutoTryPasswordBook);
        }

        if (_passwordBookDirty)
        {
            PasswordBookService.ApplyEdits(
                _removedPasswords,
                _addedOrUpdatedPasswords.Select(kv => (kv.Key, kv.Value)).ToArray());
            _removedPasswords.Clear();
            _addedOrUpdatedPasswords.Clear();
            _passwordBookDirty = false;
        }

        if (ClassicContextMenuEnabled != _initialClassicMenuEnabled)
        {
            SystemIntegrationService.SetClassicContextMenuEnabled(ClassicContextMenuEnabled);
        }

        if (PreviewInContextMenu != _initialPreviewEnabled)
        {
            SystemIntegrationService.SetPreviewInContextMenu(PreviewInContextMenu);
        }

        foreach (ContextMenuItemOption item in ContextMenuItems)
        {
            if (_initialContextMenuOptions.TryGetValue(item.RegistryValueName, out bool initial) &&
                item.IsEnabled != initial)
            {
                SystemIntegrationService.SetContextMenuOption(item.RegistryValueName, item.IsEnabled);
            }
        }

        var selected = new HashSet<string>(
            FileAssociations.Where(x => x.IsAssociated).Select(x => x.Extension),
            StringComparer.OrdinalIgnoreCase);

        if (!selected.SetEquals(_initialAssociations))
        {
            SystemIntegrationService.ApplyFileAssociations(selected);
        }
    }
}
