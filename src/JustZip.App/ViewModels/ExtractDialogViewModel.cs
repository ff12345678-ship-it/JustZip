// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.IO;
using JustZip.App.Services;
using JustZip.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace JustZip.App.ViewModels;

/// <summary>“解压到…”对话框 ViewModel。</summary>
public sealed partial class ExtractDialogViewModel : ObservableObject
{
    private readonly SettingsService _settingsService;

    [ObservableProperty] private string _headerText = string.Empty;
    [ObservableProperty] private string _targetDirectory = string.Empty;
    [ObservableProperty] private SmartExtractMode _extractMode;
    [ObservableProperty] private OverwriteMode _overwriteMode;
    [ObservableProperty] private bool _openFolderAfterExtract;

    public ObservableCollection<string> RecentDirectories { get; } = new();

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

    public ExtractDialogViewModel(SettingsService settingsService, IReadOnlyList<string> archivePaths, string? customSelectionNote = null)
    {
        _settingsService = settingsService;
        var settings = settingsService.Current;

        ExtractMode = settings.DefaultExtractMode;
        OverwriteMode = settings.DefaultOverwriteMode;
        OpenFolderAfterExtract = settings.OpenFolderAfterExtract;

        if (!string.IsNullOrEmpty(customSelectionNote))
        {
            HeaderText = customSelectionNote;
        }
        else if (archivePaths.Count == 1)
        {
            HeaderText = $"解压：{Path.GetFileName(archivePaths[0])}";
        }
        else
        {
            HeaderText = $"批量解压 {archivePaths.Count} 个压缩包";
        }

        string defaultDir = archivePaths.Count > 0
            ? Path.GetDirectoryName(Path.GetFullPath(archivePaths[0])) ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        TargetDirectory = defaultDir;

        // 组装历史列表（默认目录置顶 + 最近 10 条去重）
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (seen.Add(defaultDir))
            RecentDirectories.Add(defaultDir);

        foreach (string path in settings.RecentExtractPaths)
        {
            if (seen.Add(path))
                RecentDirectories.Add(path);
        }
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择解压目标文件夹",
            InitialDirectory = Directory.Exists(TargetDirectory) ? TargetDirectory : null
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            TargetDirectory = dialog.FolderName;
        }
    }

    public bool ValidateAndSaveHistory(out string? error)
    {
        if (string.IsNullOrWhiteSpace(TargetDirectory))
        {
            error = "请输入或选择有效的目标文件夹。";
            return false;
        }

        try
        {
            TargetDirectory = Path.GetFullPath(TargetDirectory.Trim());
        }
        catch (Exception ex)
        {
            error = $"目标路径无效：{ex.Message}";
            return false;
        }

        _settingsService.AddRecentPath(TargetDirectory);
        error = null;
        return true;
    }
}

public sealed record EnumChoice<T>(T Value, string Label) where T : struct, Enum
{
    public override string ToString() => Label;
}
