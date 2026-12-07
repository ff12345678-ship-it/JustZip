// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json.Serialization;
using JustZip.Core;

namespace JustZip.App.Models;

/// <summary>用户持久化配置，保存在 %APPDATA%\JustZip\settings.json。</summary>
public sealed class AppSettings
{
    /// <summary>默认解压模式。</summary>
    public SmartExtractMode DefaultExtractMode { get; set; } = SmartExtractMode.Smart;

    /// <summary>默认覆盖策略。</summary>
    public OverwriteMode DefaultOverwriteMode { get; set; } = OverwriteMode.Ask;

    /// <summary>解压完成后是否自动打开目标文件夹。</summary>
    public bool OpenFolderAfterExtract { get; set; } = false;

    /// <summary>智能解压判断根结构时是否忽略 __MACOSX 等系统垃圾文件。</summary>
    public bool IgnoreJunkFiles { get; set; } = true;

    /// <summary>主窗口右侧预览面板是否展开。</summary>
    public bool ShowPreviewPane { get; set; } = true;

    /// <summary>最近使用的解压目标路径（最多保留 10 条）。</summary>
    public List<string> RecentExtractPaths { get; set; } = new();
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext
{
}
