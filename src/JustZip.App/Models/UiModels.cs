// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace JustZip.App.Models;

/// <summary>状态栏 ZIP 编码下拉框选项。</summary>
public sealed record EncodingOption(int? CodePage, string Label)
{
    public override string ToString() => Label;
}

/// <summary>路径面包屑分段。</summary>
public sealed record BreadcrumbItem(string Name, ArchiveTreeNode Node, bool IsLast);

/// <summary>命令行启动模式。</summary>
public enum AppCommandMode
{
    Empty,
    OpenArchive,
    ExtractDialog,
    QuickHandoff,
    CompressDialog,
    Scan
}

/// <summary>解析后的命令行请求。</summary>
public sealed record CommandLineRequest(
    AppCommandMode Mode,
    IReadOnlyList<string> Files,
    string? ThemeOverride = null,
    JustZip.Core.SmartExtractMode? HandoffMode = null,
    bool SkipPasswordBook = false);
