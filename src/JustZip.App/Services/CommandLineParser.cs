// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO;
using System.Text;
using JustZip.App.Models;

namespace JustZip.App.Services;

/// <summary>
/// 解析命令行参数：
///   JustZip.exe &lt;压缩包&gt;
///   JustZip.exe --extract-dialog --list &lt;列表文件&gt;
///   JustZip.exe --scan &lt;文件&gt;
///   无参数 -> 空白主窗口
/// </summary>
public static class CommandLineParser
{
    public static CommandLineRequest Parse(string[] args)
    {
        if (args.Length == 0)
            return new CommandLineRequest(AppCommandMode.Empty, Array.Empty<string>());

        string? themeOverride = null;
        bool skipPasswordBook = false;
        var filtered = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--theme", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                themeOverride = args[++i];
                continue;
            }
            // Quick 已经用密码本试过且没命中：主程序不必再把同一批密码重试一遍（大包每次要几秒）
            if (string.Equals(args[i], "--skip-book", StringComparison.OrdinalIgnoreCase))
            {
                skipPasswordBook = true;
                continue;
            }
            filtered.Add(args[i]);
        }

        if (filtered.Count == 0)
            return new CommandLineRequest(AppCommandMode.Empty, Array.Empty<string>(), themeOverride);

        if (string.Equals(filtered[0], "--extract-dialog", StringComparison.OrdinalIgnoreCase))
        {
            var files = ParseFileArgs(filtered, 1);
            return new CommandLineRequest(AppCommandMode.ExtractDialog, files, themeOverride);
        }

        if (string.Equals(filtered[0], "--quick-handoff", StringComparison.OrdinalIgnoreCase))
        {
            var mode = JustZip.Core.SmartExtractMode.Smart;
            int startIdx = 1;
            if (filtered.Count > 1 && !filtered[1].StartsWith("--", StringComparison.Ordinal))
            {
                mode = filtered[1].ToLowerInvariant() switch
                {
                    "here" => JustZip.Core.SmartExtractMode.NeverCreateFolder,
                    "folder" => JustZip.Core.SmartExtractMode.AlwaysCreateFolder,
                    _ => JustZip.Core.SmartExtractMode.Smart,
                };
                startIdx = 2;
            }
            var files = ParseFileArgs(filtered, startIdx);
            return new CommandLineRequest(AppCommandMode.QuickHandoff, files, themeOverride, mode, skipPasswordBook);
        }

        if (string.Equals(filtered[0], "--compress-dialog", StringComparison.OrdinalIgnoreCase))
        {
            var files = ParseFileArgs(filtered, 1);
            return new CommandLineRequest(AppCommandMode.CompressDialog, files, themeOverride);
        }

        if (string.Equals(filtered[0], "--scan", StringComparison.OrdinalIgnoreCase))
        {
            var files = ParseFileArgs(filtered, 1);
            return new CommandLineRequest(AppCommandMode.Scan, files, themeOverride);
        }

        return new CommandLineRequest(AppCommandMode.OpenArchive, new[] { filtered[0] }, themeOverride);
    }

    private static List<string> ParseFileArgs(List<string> args, int startIndex)
    {
        var result = new List<string>();
        for (int i = startIndex; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--list", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                string listPath = args[++i];
                ReadListFileAndDelete(listPath, result);
            }
            else if (!string.IsNullOrWhiteSpace(args[i]))
            {
                result.Add(args[i]);
            }
        }
        return result;
    }

    private const long MaxListFileBytes = 16 * 1024 * 1024;

    private static void ReadListFileAndDelete(string listPath, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(listPath) || !File.Exists(listPath))
            return;

        string fullPath = Path.GetFullPath(listPath);
        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaxListFileBytes)
                return;

            foreach (string line in File.ReadLines(fullPath, Encoding.UTF8))
            {
                string trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    target.Add(trimmed);
            }
        }
        finally
        {
            // 仅自动删除位于 %TEMP%\JustZip\sel-*.txt 且非重解析点的临时清单，防止误删任意外部文件。
            if (IsOwnedTempListFile(fullPath))
            {
                try
                {
                    File.Delete(fullPath);
                }
                catch
                {
                }
            }
        }
    }

    private static bool IsOwnedTempListFile(string fullPath)
    {
        try
        {
            string expectedDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "JustZip"));
            // 清单必须直接位于该目录：子目录可能是联接点，前缀匹配会绕过下面的重解析点检查
            string? parent = Path.GetDirectoryName(Path.GetFullPath(fullPath));
            if (parent is null || !string.Equals(
                    Path.TrimEndingDirectorySeparator(parent),
                    Path.TrimEndingDirectorySeparator(expectedDir),
                    StringComparison.OrdinalIgnoreCase))
                return false;

            string fileName = Path.GetFileName(fullPath);
            if (!fileName.StartsWith("sel-", StringComparison.OrdinalIgnoreCase) ||
                !fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!Directory.Exists(expectedDir) || (File.GetAttributes(expectedDir) & FileAttributes.ReparsePoint) != 0)
                return false;

            if (!File.Exists(fullPath) || (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }
}
