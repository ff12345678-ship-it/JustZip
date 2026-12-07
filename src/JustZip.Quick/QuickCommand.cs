// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;

namespace JustZip.Quick;

/// <summary>右键菜单的三种解压模式与两种快速压缩模式。</summary>
internal enum QuickMode
{
    /// <summary>智能解压：单根解压到父目录，多根则建同名文件夹。</summary>
    Smart,
    /// <summary>解压到此处：一律解压到压缩包所在目录。</summary>
    Here,
    /// <summary>解压到同名文件夹：一律新建同名文件夹。</summary>
    Folder,
    /// <summary>快速压缩为 ZIP。</summary>
    Zip,
    /// <summary>快速压缩为 7z（固实）。</summary>
    SevenZip,
}

/// <summary>命令行参数解析结果。</summary>
internal sealed class QuickCommand
{
    public QuickMode Mode { get; private init; }

    /// <summary>待处理的完整路径：解压模式为压缩包，压缩模式为待压缩的文件/目录。</summary>
    public IReadOnlyList<string> Paths { get; private init; } = Array.Empty<string>();

    /// <summary>进度窗标题。</summary>
    public string Title => Mode switch
    {
        QuickMode.Here => "JustZip — 解压到此处",
        QuickMode.Folder => "JustZip — 解压到同名文件夹",
        QuickMode.Zip => "JustZip — 压缩为 ZIP",
        QuickMode.SevenZip => "JustZip — 压缩为 7z",
        _ => "JustZip — 智能解压",
    };

    /// <summary>压缩模式下的目标格式；解压模式为 null。</summary>
    public CompressFormat? Format => Mode switch
    {
        QuickMode.Zip => CompressFormat.Zip,
        QuickMode.SevenZip => CompressFormat.SevenZip,
        _ => null,
    };

    /// <summary>是否为快速压缩命令（否则为解压命令）。</summary>
    public bool IsCompression => Format is not null;

    /// <summary>对应的智能解压模式。</summary>
    public SmartExtractMode SmartMode => Mode switch
    {
        QuickMode.Here => SmartExtractMode.NeverCreateFolder,
        QuickMode.Folder => SmartExtractMode.AlwaysCreateFolder,
        _ => SmartExtractMode.Smart,
    };

    /// <summary>
    /// 解析命令行：<c>smart|here|folder|zip|7z [--list &lt;文件&gt;] [路径...]</c>。
    /// --list 指向的列表文件会在读取后删除；--list 之后仍可跟直接给的路径。
    /// </summary>
    public static QuickCommand Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            throw new ArgumentException("缺少命令参数。用法：JustZip.Quick.exe smart|here|folder|zip|7z [--list <列表文件>] [路径...]");

        QuickMode mode = args[0].Trim().ToLowerInvariant() switch
        {
            "smart" => QuickMode.Smart,
            "here" => QuickMode.Here,
            "folder" => QuickMode.Folder,
            "zip" => QuickMode.Zip,
            "7z" => QuickMode.SevenZip,
            var other => throw new ArgumentException($"未知命令：{other}（可用：smart / here / folder / zip / 7z）"),
        };

        var paths = new List<string>();
        for (int i = 1; i < args.Count; i++)
        {
            string a = args[i];
            if (a.Equals("--list", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Count)
                    throw new ArgumentException("--list 后缺少列表文件路径。");
                paths.AddRange(PathListFile.Read(args[++i]));
            }
            else if (a.StartsWith("--list=", StringComparison.OrdinalIgnoreCase))
            {
                paths.AddRange(PathListFile.Read(a["--list=".Length..]));
            }
            else
            {
                paths.Add(a);
            }
        }

        // 去重（忽略大小写），保持原顺序
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>(paths.Count);
        foreach (string p in paths)
        {
            string full;
            try { full = Path.GetFullPath(p); }
            catch { full = p; }
            if (seen.Add(full))
                unique.Add(full);
        }

        return new QuickCommand { Mode = mode, Paths = unique };
    }
}
