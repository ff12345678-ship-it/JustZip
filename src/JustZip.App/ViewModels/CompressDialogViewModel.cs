// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using JustZip.Core;
using JustZip.Core.Engine;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace JustZip.App.ViewModels;

public sealed record FormatChoice(CompressFormat Value, string Label);
public sealed record LevelChoice(int Value, string Label);
public sealed record ZipEncryptionChoice(ZipEncryptionMethod Value, string Label);
public sealed record VolumePresetChoice(long? Bytes, string Label, bool IsCustom = false);

/// <summary>新建 / 添加到压缩包对话框 ViewModel。</summary>
public sealed partial class CompressDialogViewModel : ObservableObject
{
    private static readonly string[] KnownArchiveSuffixes =
    [
        ".tar.gz", ".tar.zst", ".tgz", ".tzst", ".zip", ".7z", ".tar"
    ];

    [ObservableProperty] private string _outputPath = string.Empty;
    [ObservableProperty] private CompressFormat _selectedFormat = CompressFormat.Zip;
    [ObservableProperty] private int _selectedLevel = 5;
    [ObservableProperty] private string _password = string.Empty;
    [ObservableProperty] private bool _showPassword;
    [ObservableProperty] private bool _savePasswordToBook;
    [ObservableProperty] private string _passwordBookNote = string.Empty;
    [ObservableProperty] private bool _encryptFileNames;
    [ObservableProperty] private ZipEncryptionMethod _zipEncryption = ZipEncryptionMethod.Aes256;
    [ObservableProperty] private bool _solid = true;
    [ObservableProperty] private VolumePresetChoice _selectedVolumePreset;
    [ObservableProperty] private string _customVolumeMb = "100";
    [ObservableProperty] private bool _openFolderAfterCompress = true;
    [ObservableProperty] private string? _selectedSourcePath;

    private bool _passwordBookNoteEditedByUser;
    private bool _syncingPasswordBookNote;

    public ObservableCollection<string> SourcePaths { get; } = new();

    public IReadOnlyList<FormatChoice> FormatChoices { get; } =
    [
        new(CompressFormat.Zip, "ZIP (.zip) — 通用兼容"),
        new(CompressFormat.SevenZip, "7z (.7z) — 高压缩率"),
        new(CompressFormat.Tar, "TAR (.tar) — 仅打包不压缩"),
        new(CompressFormat.TarGz, "TAR.GZ (.tar.gz) — Linux 常用"),
    ];

    public IReadOnlyList<LevelChoice> LevelChoices { get; } =
    [
        new(0, "仅存储 (0)"),
        new(1, "最快 (1)"),
        new(3, "快速 (3)"),
        new(5, "标准 (5)"),
        new(7, "较强 (7)"),
        new(9, "极限 (9)"),
    ];

    public IReadOnlyList<ZipEncryptionChoice> ZipEncryptionChoices { get; } =
    [
        new(ZipEncryptionMethod.Aes256, "AES-256（推荐）"),
        new(ZipEncryptionMethod.ZipCrypto, "ZipCrypto（兼容旧系统）"),
    ];

    public IReadOnlyList<VolumePresetChoice> VolumePresets { get; } =
    [
        new(null, "不分卷"),
        new(10L * 1024 * 1024, "10 MB"),
        new(100L * 1024 * 1024, "100 MB"),
        new(700L * 1024 * 1024, "700 MB (CD)"),
        new(1024L * 1024 * 1024, "1 GB"),
        new(4096L * 1024 * 1024, "4 GB (FAT32)"),
        new(null, "自定义 (MB)", IsCustom: true),
    ];

    public CompressDialogViewModel(IReadOnlyList<string>? initialSources = null)
    {
        _selectedVolumePreset = VolumePresets[0];
        if (initialSources is not null)
        {
            foreach (string p in initialSources)
                AddSourceInternal(p);
        }
        RefreshSuggestedOutputPathIfEmpty();
    }

    public string HeaderText => SourcePaths.Count switch
    {
        0 => "新建压缩包（请添加要压缩的文件或文件夹）",
        1 => $"添加到压缩包：{Path.GetFileName(SourcePaths[0].TrimEnd('\\', '/'))}",
        _ => $"添加到压缩包（共 {SourcePaths.Count} 项）",
    };

    public bool SupportsCompressionLevel => SelectedFormat != CompressFormat.Tar;
    public bool SupportsEncryption => SelectedFormat is CompressFormat.Zip or CompressFormat.SevenZip;
    public bool IsSevenZipFormat => SelectedFormat == CompressFormat.SevenZip;
    public bool IsZipFormat => SelectedFormat == CompressFormat.Zip;
    public bool HasPassword => SupportsEncryption && !string.IsNullOrEmpty(Password);
    public bool CanEditPasswordBookNote => HasPassword && SavePasswordToBook;
    public bool CanEncryptFileNames => IsSevenZipFormat && !string.IsNullOrEmpty(Password);
    public bool IsCustomVolumeSelected => SelectedVolumePreset.IsCustom;

    partial void OnOutputPathChanged(string value)
    {
        SyncDefaultPasswordBookNote(value);
    }

    partial void OnSelectedFormatChanged(CompressFormat value)
    {
        OnPropertyChanged(nameof(SupportsCompressionLevel));
        OnPropertyChanged(nameof(SupportsEncryption));
        OnPropertyChanged(nameof(IsSevenZipFormat));
        OnPropertyChanged(nameof(IsZipFormat));
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(CanEditPasswordBookNote));
        OnPropertyChanged(nameof(CanEncryptFileNames));

        if (!SupportsEncryption)
            SavePasswordToBook = false;

        if (!string.IsNullOrWhiteSpace(OutputPath))
        {
            OutputPath = ReplaceArchiveExtension(OutputPath, ArchiveCreator.GetDefaultExtension(value));
        }
        else
        {
            RefreshSuggestedOutputPathIfEmpty();
        }
    }

    partial void OnPasswordChanged(string value)
    {
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(CanEditPasswordBookNote));
        OnPropertyChanged(nameof(CanEncryptFileNames));
        if (string.IsNullOrEmpty(value))
        {
            EncryptFileNames = false;
            SavePasswordToBook = false;
        }
    }

    partial void OnSavePasswordToBookChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditPasswordBookNote));
        if (value && !_passwordBookNoteEditedByUser)
            SyncDefaultPasswordBookNote(OutputPath);
    }

    partial void OnPasswordBookNoteChanged(string value)
    {
        if (!_syncingPasswordBookNote)
            _passwordBookNoteEditedByUser = true;
    }

    private void SyncDefaultPasswordBookNote(string outputPath)
    {
        if (_passwordBookNoteEditedByUser)
            return;

        string fileName = string.IsNullOrWhiteSpace(outputPath)
            ? string.Empty
            : Path.GetFileName(outputPath.Trim());

        _syncingPasswordBookNote = true;
        try
        {
            PasswordBookNote = fileName;
        }
        finally
        {
            _syncingPasswordBookNote = false;
        }
    }

    partial void OnSelectedVolumePresetChanged(VolumePresetChoice value)
    {
        OnPropertyChanged(nameof(IsCustomVolumeSelected));
    }

    [RelayCommand]
    private void AddFiles()
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要添加到压缩包的文件",
            Multiselect = true,
            Filter = "所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            foreach (string f in dlg.FileNames)
                AddSourceInternal(f);
            RefreshSuggestedOutputPathIfEmpty();
        }
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择要添加到压缩包的文件夹",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            foreach (string folder in dlg.FolderNames)
                AddSourceInternal(folder);
            RefreshSuggestedOutputPathIfEmpty();
        }
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (string.IsNullOrEmpty(SelectedSourcePath))
            return;
        SourcePaths.Remove(SelectedSourcePath);
        SelectedSourcePath = null;
        OnPropertyChanged(nameof(HeaderText));
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        string ext = ArchiveCreator.GetDefaultExtension(SelectedFormat);
        var dlg = new SaveFileDialog
        {
            Title = "选择压缩包保存位置",
            FileName = string.IsNullOrWhiteSpace(OutputPath) ? $"archive{ext}" : Path.GetFileName(OutputPath),
            InitialDirectory = !string.IsNullOrWhiteSpace(OutputPath) && Path.GetDirectoryName(OutputPath) is { } d && Directory.Exists(d)
                ? d
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Filter = "ZIP 压缩包 (*.zip)|*.zip|7z 压缩包 (*.7z)|*.7z|TAR 归档 (*.tar)|*.tar|TAR.GZ 压缩包 (*.tar.gz)|*.tar.gz|TAR.ZST 压缩包 (*.tar.zst)|*.tar.zst|所有文件 (*.*)|*.*",
            FilterIndex = SelectedFormat switch
            {
                CompressFormat.Zip => 1,
                CompressFormat.SevenZip => 2,
                CompressFormat.Tar => 3,
                CompressFormat.TarGz => 4,
                CompressFormat.TarZst => 5,
                _ => 1,
            }
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            OutputPath = dlg.FileName;
    }

    public bool TryBuildOptions(out CreateOptions? options, out string? errorMessage)
    {
        options = null;
        errorMessage = null;

        if (SourcePaths.Count == 0)
        {
            errorMessage = "请至少添加一个要压缩的文件或文件夹。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            errorMessage = "请指定输出压缩包路径。";
            return false;
        }

        long? volumeBytes = SelectedVolumePreset.Bytes;
        if (SelectedVolumePreset.IsCustom)
        {
            if (!double.TryParse(CustomVolumeMb.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) || mb <= 0)
            {
                errorMessage = "请输入有效的自定义分卷大小（单位 MB，例如 50）。";
                return false;
            }
            long computed = (long)(mb * 1024 * 1024);
            if (computed < 65536)
            {
                errorMessage = "分卷大小不能小于 64 KB。";
                return false;
            }
            volumeBytes = computed;
        }

        string? pwd = SupportsEncryption && !string.IsNullOrEmpty(Password) ? Password : null;

        options = new CreateOptions
        {
            SourcePaths = SourcePaths.ToArray(),
            OutputPath = Path.GetFullPath(OutputPath.Trim()),
            Format = SelectedFormat,
            Level = SupportsCompressionLevel ? SelectedLevel : 0,
            Password = pwd,
            EncryptFileNames = IsSevenZipFormat && !string.IsNullOrEmpty(pwd) && EncryptFileNames,
            ZipEncryption = ZipEncryption,
            Solid = Solid,
            VolumeSizeBytes = volumeBytes,
            Overwrite = OverwriteMode.Overwrite,
        };
        return true;
    }

    private void AddSourceInternal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        string full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full))
            return;
        if (!SourcePaths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
        {
            SourcePaths.Add(full);
            OnPropertyChanged(nameof(HeaderText));
        }
    }

    private void RefreshSuggestedOutputPathIfEmpty()
    {
        if (!string.IsNullOrWhiteSpace(OutputPath) || SourcePaths.Count == 0)
            return;
        OutputPath = ArchiveCreator.SuggestOutputPath(SourcePaths, SelectedFormat, avoidCollision: true);
    }

    private static string ReplaceArchiveExtension(string path, string newExt)
    {
        foreach (string suffix in KnownArchiveSuffixes)
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return path[..^suffix.Length] + newExt;
        }
        return path + newExt;
    }
}
