// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.RegularExpressions;

namespace JustZip.Core.Extraction;

/// <summary>
/// 智能解压规划。纯逻辑，不做任何磁盘写入（只允许 File/Directory.Exists 检查冲突）。
/// 规则：roots = 所有条目规范化路径（'/' 与 '\' 统一、去掉开头的 "./" 和分隔符）的第一级名称集合（不区分大小写；IgnoreJunk 时忽略垃圾项）。
///   Smart 且 roots.Count == 1 → TargetDirectory = destinationParent；若该根名已存在则 RootRenameFrom/To 给出 "名称 (2)" 形式的新名字。
///   否则 → TargetDirectory = destinationParent\BaseName，已存在则 "BaseName (2)"。CreatedFolder = true。
///   roots 为空（空包）→ 同“否则”分支。
/// </summary>
public static partial class SmartExtractPlanner
{
    private static readonly string[] CompoundTarExtensions =
        [".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.lz", ".tar.lzma", ".tgz", ".tbz2", ".tbz", ".txz", ".tzst"];

    public static ExtractPlan Plan(string archivePath, IEnumerable<string> entryPaths, string destinationParent,
        SmartExtractOptions? options = null, bool isPolyglot = false)
    {
        options ??= new SmartExtractOptions();
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 根名 → 首次出现的原始大小写

        foreach (var path in entryPaths)
        {
            if (options.IgnoreJunk && IsJunkEntry(path)) continue;
            var safe = SafePathResolver.Sanitize(path);
            if (safe is null) continue;
            int sep = safe.IndexOf('\\');
            string root = sep < 0 ? safe : safe[..sep];
            roots.TryAdd(root, root);
        }

        bool singleRoot = roots.Count == 1;
        bool createFolder = options.Mode switch
        {
            SmartExtractMode.AlwaysCreateFolder => true,
            SmartExtractMode.NeverCreateFolder => false,
            _ => !singleRoot,
        };

        if (!createFolder)
        {
            if (singleRoot)
            {
                string root = roots.Values.First();
                string existing = Path.Combine(destinationParent, root);
                if (File.Exists(existing) || Directory.Exists(existing))
                {
                    string renamed = Path.GetFileName(ConflictResolver.GetUniquePath(existing));
                    return new ExtractPlan(destinationParent, false, root, renamed);
                }
            }
            return new ExtractPlan(destinationParent, false);
        }

        string folder = ConflictResolver.GetUniquePath(Path.Combine(destinationParent, GetArchiveBaseName(archivePath, isPolyglot)));
        return new ExtractPlan(folder, true);
    }

    /// <summary>
    /// 去掉复合扩展名：a.tar.gz/.tgz/.tar.bz2/.tbz2/.tar.xz/.txz/.tar.zst/.tzst → a；movie.part1.rar / movie.part01.rar → movie；
    /// a.7z.001 / a.zip.001 → a；a.z01 → a；isPolyglot 时 movie.mp4 → movie；结果为空或全是点时回退为 "archive"。
    /// </summary>
    public static string GetArchiveBaseName(string archivePath, bool isPolyglot = false)
    {
        string name = Path.GetFileName(archivePath);
        string result = name;

        var tarExt = CompoundTarExtensions.FirstOrDefault(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (tarExt is not null)
            result = name[..^tarExt.Length];
        else if (VolumeRegex().Match(name) is { Success: true } m)
            result = name[..m.Index];
        else
            result = Path.GetFileNameWithoutExtension(name); // 普通包去 .zip/.7z；图种去 .mp4/.jpg，规则相同

        result = result.Trim().TrimEnd('.');
        return result.Length == 0 ? "archive" : result;
    }

    /// <summary>__MACOSX/ 下任何内容、.DS_Store、Thumbs.db、desktop.ini（任意层级，不区分大小写）。</summary>
    public static bool IsJunkEntry(string entryPath)
    {
        var parts = entryPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (parts.Any(p => p.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))) return true;
        string last = parts[^1];
        return last.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
            || last.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || last.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"(\.part\d+\.rar|\.(7z|zip|rar)\.\d{3}|\.z\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeRegex();
}
