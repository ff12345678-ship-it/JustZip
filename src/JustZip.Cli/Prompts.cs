// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using JustZip.Core;

namespace JustZip.Cli;

/// <summary>交互式输入（不回显）。输入被重定向时一律返回 null（视为放弃）。</summary>
internal static class Prompts
{
    /// <summary>提示输入密码；Esc 取消返回 null。</summary>
    public static string? ReadPassword(string prompt)
    {
        if (Console.IsInputRedirected)
            return null;

        try
        {
            Console.Error.Write(prompt);
            var sb = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        Console.Error.WriteLine();
                        return sb.ToString();

                    case ConsoleKey.Escape:
                        Console.Error.WriteLine();
                        return null;

                    case ConsoleKey.Backspace:
                        if (sb.Length > 0)
                            sb.Length--;
                        continue;

                    default:
                        if (!char.IsControl(key.KeyChar))
                            sb.Append(key.KeyChar);
                        continue;
                }
            }
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>覆盖确认；输入被重定向时默认跳过。</summary>
    public static OverwriteDecision AskOverwrite(string path)
    {
        if (Console.IsInputRedirected)
            return OverwriteDecision.Skip;

        try
        {
            bool blocksFolder = Path.EndsInDirectorySeparator(path);
            Console.Error.Write(blocksFolder
                ? $"同名文件挡住了要解压的文件夹：{Path.TrimEndingDirectorySeparator(path)}\n  [n]跳过 [r]改名 [c]取消 > "
                : $"文件已存在：{path}\n  [y]覆盖 [n]跳过 [r]改名 [c]取消 > ");
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                switch (char.ToLowerInvariant(key.KeyChar))
                {
                    case 'y' when !blocksFolder:
                        Console.Error.WriteLine();
                        return OverwriteDecision.Overwrite;
                    case 'n':
                        Console.Error.WriteLine();
                        return OverwriteDecision.Skip;
                    case 'r':
                        Console.Error.WriteLine();
                        return OverwriteDecision.Rename;
                    case 'c':
                        Console.Error.WriteLine();
                        return OverwriteDecision.Cancel;
                }
            }
        }
        catch (InvalidOperationException)
        {
            return OverwriteDecision.Skip;
        }
    }
}
