// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;

namespace JustZip.App.Services;

/// <summary>字节大小、速度、时长、格式名的简体中文格式化工具。</summary>
public static class FormatHelper
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatSize(ulong bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";

        double value = bytes;
        int unit = 0;
        while (value >= 1024.0 && unit < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }
        return value >= 100 ? $"{value:F0} {SizeUnits[unit]}"
            : value >= 10 ? $"{value:F1} {SizeUnits[unit]}"
            : $"{value:F2} {SizeUnits[unit]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 1)
            return "—";
        return $"{FormatSize((ulong)bytesPerSecond)}/s";
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;

        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}";
        return $"{duration.Minutes:D2}:{duration.Seconds:D2}";
    }

    public static string FormatArchiveKind(ArchiveKind kind, string formatName, bool hasNestedTar)
    {
        string baseName = kind switch
        {
            ArchiveKind.Zip => "ZIP",
            ArchiveKind.Rar4 => "RAR4",
            ArchiveKind.Rar5 => "RAR5",
            ArchiveKind.SevenZip => "7z",
            ArchiveKind.Gzip => "GZIP",
            ArchiveKind.Bzip2 => "BZIP2",
            ArchiveKind.Xz => "XZ",
            ArchiveKind.Zstd => "ZSTD",
            ArchiveKind.Tar => "TAR",
            ArchiveKind.Iso => "ISO",
            _ => string.IsNullOrWhiteSpace(formatName) ? "未知" : formatName.ToUpperInvariant()
        };

        return hasNestedTar ? $"{baseName} → TAR" : baseName;
    }

    public static string FormatExtractMode(SmartExtractMode mode) => mode switch
    {
        SmartExtractMode.Smart => "智能解压",
        SmartExtractMode.AlwaysCreateFolder => "总是新建文件夹",
        SmartExtractMode.NeverCreateFolder => "直接解压到目标",
        _ => mode.ToString()
    };

    public static string FormatOverwriteMode(OverwriteMode mode) => mode switch
    {
        OverwriteMode.Ask => "询问",
        OverwriteMode.Overwrite => "覆盖",
        OverwriteMode.Skip => "跳过",
        OverwriteMode.Rename => "自动重命名",
        _ => mode.ToString()
    };
}
