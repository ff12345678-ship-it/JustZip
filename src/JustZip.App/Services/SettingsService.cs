// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO;
using System.Text.Json;
using JustZip.App.Models;

namespace JustZip.App.Services;

/// <summary>读写 %APPDATA%\JustZip\settings.json（使用 System.Text.Json 源生成）。</summary>
public sealed class SettingsService
{
    private const int MaxRecentPaths = 10;

    public static string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "JustZip",
        "settings.json");

    public AppSettings Current { get; private set; } = new();

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                AppSettings? loaded = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
                if (loaded is not null)
                {
                    loaded.RecentExtractPaths ??= new List<string>();
                    Current = loaded;
                    return Current;
                }
            }
        }
        catch
        {
            // 损坏时退回默认设置
        }

        Current = new AppSettings();
        return Current;
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(Current, AppSettingsJsonContext.Default.AppSettings);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // 忽略磁盘只读或权限异常
        }
    }

    /// <summary>记录最近使用的解压目标目录（置顶去重，最多保留 10 条）。</summary>
    public void AddRecentPath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return;

        string normalized = directory.Trim().TrimEnd('\\', '/');
        if (normalized.Length == 2 && normalized[1] == ':')
            normalized += "\\";

        Current.RecentExtractPaths.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
        Current.RecentExtractPaths.Insert(0, normalized);

        if (Current.RecentExtractPaths.Count > MaxRecentPaths)
            Current.RecentExtractPaths.RemoveRange(MaxRecentPaths, Current.RecentExtractPaths.Count - MaxRecentPaths);

        Save();
    }
}
