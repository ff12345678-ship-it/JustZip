// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;

namespace JustZip.Quick;

/// <summary>
/// 列表文件读写（Shell 扩展与程序之间传递文件清单）。
/// 约定：%TEMP%\JustZip\sel-&lt;guid&gt;.txt，UTF-8（无 BOM），每行一个完整路径，\r\n 分隔；接收方读完后删除。
/// </summary>
internal static class PathListFile
{
    /// <summary>列表文件大小上限（16 MB），超过视为非法输入。</summary>
    private const long MaxListFileBytes = 16L * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>把路径写入新的列表文件，返回文件完整路径。</summary>
    public static string Write(IReadOnlyList<string> paths)
    {
        string dir = Path.Combine(Path.GetTempPath(), "JustZip");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, $"sel-{Guid.NewGuid():N}.txt");

        using var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var sw = new StreamWriter(fs, Utf8NoBom);
        foreach (string p in paths)
        {
            sw.Write(p);
            sw.Write("\r\n");
        }
        return file;
    }

    /// <summary>
    /// 读取列表文件。只有本程序自己创建的临时清单（%TEMP%\JustZip\sel-*.txt，且目录与文件都不是重解析点）
    /// 才会在读完后删除；其他路径只读取不删除，避免被外部伪造的 --list 参数诱导删除任意文件。
    /// </summary>
    /// <exception cref="InvalidDataException">列表文件超过 16 MB。</exception>
    public static List<string> Read(string file)
    {
        var result = new List<string>();
        bool owned = false;
        bool completed = false;
        try
        {
            if (File.Exists(file))
            {
                owned = IsOwnedTempListFile(file);

                long length = new FileInfo(file).Length;
                if (length > MaxListFileBytes)
                    throw new InvalidDataException($"列表文件过大（上限 {MaxListFileBytes / (1024 * 1024)} MB）：{file}");

                string text = File.ReadAllText(file, Utf8NoBom);
                foreach (string line in text.Split('\n'))
                {
                    string t = line.Trim();
                    if (t.Length > 0)
                        result.Add(t);
                }
                completed = true;
            }
        }
        finally
        {
            // 仅删除属于本程序的临时清单，且必须完整读完。
            if (owned && completed)
            {
                try { File.Delete(file); } catch { }
            }
        }
        return result;
    }

    /// <summary>
    /// 判断路径是否是本程序自己创建的临时清单文件：必须位于 %TEMP%\JustZip\ 目录下，
    /// 文件名以 sel- 开头且以 .txt 结尾，并且目录与文件本身都不是重解析点（符号链接 / 联接）。
    /// </summary>
    private static bool IsOwnedTempListFile(string fullPath)
    {
        try
        {
            string full;
            try { full = Path.GetFullPath(fullPath); }
            catch { return false; }

            string? parent = Path.GetDirectoryName(full);
            if (parent is null) return false;

            string expectedDir = Path.TrimEndingDirectorySeparator(Path.Combine(Path.GetTempPath(), "JustZip"));
            if (!string.Equals(Path.TrimEndingDirectorySeparator(parent), expectedDir, StringComparison.OrdinalIgnoreCase))
                return false;

            string name = Path.GetFileName(full);
            if (!name.StartsWith("sel-", StringComparison.OrdinalIgnoreCase)) return false;
            if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return false;

            var dirInfo = new DirectoryInfo(parent);
            if (dirInfo.Exists && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return false;

            var fileInfo = new FileInfo(full);
            if (!fileInfo.Exists) return false;
            if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0) return false;

            return true;
        }
        catch
        {
            return false;
        }
    }
}
