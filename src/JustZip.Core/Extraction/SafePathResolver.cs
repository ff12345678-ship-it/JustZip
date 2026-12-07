// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Text;

namespace JustZip.Core.Extraction;

/// <summary>
/// 条目路径安全化（防 Zip Slip 等）。纯逻辑 + Path API，无磁盘写入。
/// </summary>
public static partial class SafePathResolver
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// 把压缩包内路径转成安全的相对路径（以 '\' 分隔）。规则：
    ///  * '/' 与 '\' 都是分隔符；去掉盘符（"C:"）、UNC/开头分隔符；丢弃空段和 "."；
    ///  * 出现 ".." 段 → 返回 null（拒绝该条目）；
    ///  * 每段：控制字符和 &lt;&gt;:"|?* 替换为 '_'（':' 也防 NTFS ADS）；去掉结尾的空格和点，若因此变空则为 "_"；
    ///  * 保留名 CON PRN AUX NUL COM0-9 LPT0-9（含带扩展名形式，如 "con.txt"，不区分大小写）→ 前加 '_'；
    ///  * 结果为空 → 返回 null。
    /// </summary>
    public static string? Sanitize(string entryPath)
    {
        if (string.IsNullOrEmpty(entryPath)) return null;

        string p = entryPath;
        // 去掉盘符 "C:\"（仅开头且后跟分隔符时；"a:b.txt" 这种当作普通名字，冒号后面会被替换）
        if (p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/') p = p[2..];

        var parts = p.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var result = new List<string>(parts.Length);
        foreach (var raw in parts)
        {
            if (raw == ".") continue;
            // Windows 会去掉段尾的空格和点，".. "、"..." 等都可能被解释为上级目录 → 一律拒绝
            if (raw.Contains("..") && raw.TrimEnd(' ', '.').Length == 0) return null;
            result.Add(SanitizeSegment(raw));
        }
        return result.Count == 0 ? null : string.Join('\\', result);
    }

    private static string SanitizeSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c < 0x20 || c == 0x7F || c is '<' or '>' or ':' or '"' or '|' or '?' or '*')
                sb.Append('_');
            else
                sb.Append(c);
        }
        string s = sb.ToString().TrimEnd(' ', '.');
        if (s.Length == 0) return "_";

        int dot = s.IndexOf('.');
        string stem = dot >= 0 ? s[..dot] : s;
        if (ReservedNames.Contains(stem.TrimEnd(' '))) s = "_" + s;
        return s;
    }

    /// <summary>root 与 relative 组合为完整路径，并确认结果仍在 root 之内（Path.GetFullPath 比较，大小写不敏感）；越界返回 null。</summary>
    public static string? ResolveUnder(string root, string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath) || Path.IsPathRooted(relativePath)) return null;
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string full;
        try { full = Path.GetFullPath(Path.Combine(fullRoot, relativePath)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

        string prefix = fullRoot + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && full.Length > prefix.Length ? full : null;
    }

    /// <summary>
    /// 从 <paramref name="rootDir"/> 开始逐段检查到 <paramref name="targetPath"/>（含 <paramref name="rootDir"/> 本身、父目录链及已存在目标），
    /// 若任意已存在路径段带有 <see cref="FileAttributes.ReparsePoint"/> 则返回 true。
    /// </summary>
    public static bool HasReparsePointInPath(string rootDir, string targetPath)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
        string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));

        if (IsReparsePoint(fullRoot))
            return true;

        if (string.Equals(fullRoot, fullTarget, StringComparison.OrdinalIgnoreCase))
            return false;

        string prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!fullTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return true;

        string relative = fullTarget[prefix.Length..];
        string current = fullRoot;
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsReparsePoint(current))
                return true;
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        // 直接调用 Win32 时超长路径必须带 \\?\ 前缀，否则会以“路径不存在”失败而被放行
        if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

        uint attributes = GetFileAttributes(path);
        if (attributes != uint.MaxValue)
            return (attributes & (uint)FileAttributes.ReparsePoint) != 0;

        // 仅文件或父目录不存在时放行；访问被拒等错误按不安全处理。
        return Marshal.GetLastPInvokeError() is not (2 or 3);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributes(string path);
}

/// <summary>冲突改名。</summary>
public static class ConflictResolver
{
    /// <summary>path 不存在则原样返回；否则返回 "name (2).ext"、"name (3).ext"… 第一个不存在的路径（文件和目录都算存在）。</summary>
    public static string GetUniquePath(string path)
    {
        if (!Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string fileName = Path.GetFileName(path);
        bool isDir = Directory.Exists(path);

        string stem = fileName, ext = "";
        int dot = fileName.LastIndexOf('.');
        if (!isDir && dot > 0) { stem = fileName[..dot]; ext = fileName[dot..]; }

        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!Exists(candidate)) return candidate;
        }
    }

    private static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
}

/// <summary>Mark-of-the-Web 传播。</summary>
public static class MarkOfTheWeb
{
    private const string StreamSuffix = ":Zone.Identifier";

    /// <summary>读取 path 的 Zone.Identifier 备用数据流；不存在或 ZoneId &lt; 3 时返回 null。</summary>
    public static string? ReadZoneIdentifier(string path)
    {
        try
        {
            string content = File.ReadAllText(path + StreamSuffix);
            foreach (var line in content.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(t.AsSpan(7), out int zone))
                    return zone >= 3 ? content : null;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>写入 Zone.Identifier；失败（如 FAT32/exFAT 不支持 ADS）静默忽略。</summary>
    public static void Write(string path, string zoneIdentifierContent)
    {
        try { File.WriteAllText(path + StreamSuffix, zoneIdentifierContent); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
    }
}
