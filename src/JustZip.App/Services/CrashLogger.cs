// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO;
using System.Text;

namespace JustZip.App.Services;

/// <summary>全局未处理异常日志记录器，写入 %LOCALAPPDATA%\JustZip\logs\app-YYYY-MM-DD.log。</summary>
public static class CrashLogger
{
    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JustZip",
        "logs");

    public static string LogException(Exception? ex, string source)
    {
        string logFile = Path.Combine(LogDirectory, $"app-{DateTime.Now:yyyy-MM-dd}.log");
        try
        {
            Directory.CreateDirectory(LogDirectory);
            var sb = new StringBuilder();
            sb.AppendLine($"================ {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{source}] ================");
            if (ex is not null)
                sb.AppendLine(ex.ToString());
            else
                sb.AppendLine("(空异常对象)");
            sb.AppendLine();
            File.AppendAllText(logFile, sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // 日志写入失败不应再次抛出
        }
        return logFile;
    }
}
