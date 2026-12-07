// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// jz 命令行：formats / probe / list / extract。手写参数解析，不引用 NuGet。
using System.Globalization;
using System.Text;
using JustZip.Core;
using JustZip.Core.Engine;
using JustZip.Core.Interop;
using JustZip.Core.Passwords;
using Microsoft.Win32;

namespace JustZip.Cli;

internal static class Program
{
    private const int ExitOk = 0, ExitPartial = 1, ExitFailure = 2, ExitWrongPassword = 3, ExitCancelled = 4;

    /// <summary>需要取值的选项（其余 --xxx 一律当作开关）。</summary>
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "-o", "--output", "-p", "--password", "--cp", "--mode", "--overwrite",
        "-f", "--format", "-l", "--level", "--solid", "--split",
    };

    private static int Main(string[] args)
    {
        TrySetUtf8Console();
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (args.Length == 0)
        {
            PrintUsage();
            return ExitFailure;
        }

        if (IsHelp(args[0]))
        {
            PrintUsage();
            return ExitOk;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // 不让运行时直接杀进程，走取消流程
            cts.Cancel();
        };

        try
        {
            return command switch
            {
                "formats" => RunFormats(rest),
                "probe" => RunProbe(rest),
                "list" or "l" => RunList(rest, cts.Token),
                "preview" => RunPreview(rest, cts.Token),
                "extract" or "x" => RunExtract(rest, cts.Token),
                "create" or "c" or "a" => RunCreate(rest, cts.Token),
                _ => Fail($"未知命令：{args[0]}"),
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return ExitCancelled;
        }
        catch (WrongPasswordException ex)
        {
            Console.Error.WriteLine($"密码错误：{ex.Message}");
            return ExitWrongPassword;
        }
        catch (JustZipException ex)
        {
            Console.Error.WriteLine($"错误：{ex.Message}");
            return ExitFailure;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"错误：{ex.Message}");
            return ExitFailure;
        }
    }

    // ---- 命令 ----

    private static int RunFormats(string[] args)
    {
        if (args.Length > 0)
            return Fail("用法：jz formats");

        using var library = SevenZipLibrary.Load();
        Console.WriteLine($"7z.dll：{library.DllPath}");
        Console.WriteLine($"格式数：{library.Formats.Count}");
        Console.WriteLine();
        Console.WriteLine($"{"Idx",-5}{"Name",-16}{"Extensions",-44}Signature");
        foreach (FormatInfo f in library.Formats)
        {
            string ext = string.Join(" ", f.Extensions);
            string sig = f.Signature == null
                ? "-"
                : Convert.ToHexString(f.Signature) + (f.SigOffset != 0 ? $" @{f.SigOffset}" : string.Empty);
            Console.WriteLine($"{f.Index,-5}{f.Name,-16}{ext,-44}{sig}");
        }
        return ExitOk;
    }

    private static int RunProbe(string[] args)
    {
        (List<string> positional, Dictionary<string, string> options) = ParseArgs(args);
        if (positional.Count < 1)
            return Fail("用法：jz probe <file> [--no-deep]");

        bool deepScan = GetOption(options, "--no-deep") == null;
        var openOptions = new OpenOptions
        {
            PolyglotScan = true,
            ScanOptions = new PolyglotScanOptions { DeepScan = deepScan },
        };

        ProbeReport report = ArchiveProbe.Probe(positional[0], openOptions);

        Console.WriteLine($"文件：{report.Path}");
        Console.WriteLine($"大小：{report.FileLength:N0} 字节");
        Console.WriteLine($"文件头格式：{report.HeadKind}");
        Console.WriteLine();
        Console.WriteLine($"候选（{report.Candidates.Count}）：");
        if (report.Candidates.Count == 0)
        {
            Console.WriteLine("  （无）");
        }
        else
        {
            Console.WriteLine($"  {"格式",-10}{"偏移",14}{"长度",14}{"置信度",8}  来源");
            foreach (ArchiveCandidate c in report.Candidates)
            {
                string length = c.Length is { } len ? len.ToString("N0") : "到文件尾";
                Console.WriteLine($"  {c.Kind,-10}{c.Offset,14:N0}{length,14}{c.Confidence,8:F2}  {c.Source}");
            }
        }

        Console.WriteLine();
        if (report.ZipInfo is { } zip)
        {
            Console.WriteLine("ZIP 中央目录：");
            Console.WriteLine($"  EOCD 位置：{zip.EocdPosition:N0}");
            Console.WriteLine($"  ZipBase：{zip.ZipBase:N0}");
            Console.WriteLine($"  中央目录：{zip.CentralDirectoryPosition:N0}（{zip.CentralDirectorySize:N0} 字节）");
            Console.WriteLine($"  条目数：{zip.EntryCount:N0}{(zip.IsZip64 ? "（ZIP64）" : string.Empty)}");
            Console.WriteLine($"  归档结束：{zip.ArchiveEnd:N0}");
        }
        else
        {
            Console.WriteLine("ZIP 中央目录：未发现");
        }

        Console.WriteLine();
        Console.WriteLine($"编码检测（原始文件名 {report.RawNameCount} 条）：");
        if (report.Encoding is { } guess)
        {
            Console.WriteLine($"  结果：{guess.DisplayName}（CP {guess.CodePage}），置信度 {guess.Confidence:F2}");
            Console.WriteLine("  排名：");
            foreach ((int codePage, double score) in guess.Ranking)
                Console.WriteLine($"    CP {codePage,-6} {score:F4}");
        }
        else
        {
            Console.WriteLine("  无需检测或无法检测");
        }

        if (!string.IsNullOrEmpty(report.Note))
            Console.WriteLine($"  提示：{report.Note}");

        return ExitOk;
    }

    private static int RunList(string[] args, CancellationToken ct)
    {
        (List<string> positional, Dictionary<string, string> options) = ParseArgs(args);
        if (positional.Count < 1)
            return Fail("用法：jz list <file> [--cp auto|936|932|949|950|65001] [-p 密码]");

        int? codePage = ParseCodePage(GetOption(options, "--cp"));
        string? password = GetOption(options, "-p", "--password");
        string file = positional[0];

        password ??= TryPasswordBook(file, codePage, ct);
        using ArchiveSession session = OpenWithPasswordRetry(file, codePage, password, ct);

        foreach (string d in session.Diagnostics)
            Console.Error.WriteLine($"提示：{d}");

        Console.WriteLine($"格式：{session.FormatName}（{session.Kind}）");
        Console.WriteLine($"偏移：{session.Offset:N0}    图种：{(session.IsPolyglot ? "是" : "否")}");
        if (session.Encoding is { } guess)
        {
            Console.WriteLine($"编码：{guess.DisplayName}（CP {guess.CodePage}，置信度 {guess.Confidence:F2}），" +
                              $"已应用：{(session.AppliedCodePage?.ToString(CultureInfo.InvariantCulture) ?? "否")}");
        }
        else if (session.AppliedCodePage is { } applied)
        {
            Console.WriteLine($"编码：指定 CP {applied}");
        }

        Console.WriteLine();
        Console.WriteLine($"{"Idx",-6}{"大小",14}{"压缩后",14}  {"加密",-4}{"修改时间",-20}名称");
        foreach (ArchiveEntry e in session.Entries)
        {
            string size = e.IsDirectory ? "<DIR>" : e.Size.ToString("N0");
            string packed = e.PackedSize is { } p ? p.ToString("N0") : "-";
            string enc = e.IsEncrypted ? "是" : "";
            string time = e.LastWriteTimeUtc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "-";
            string name = e.Path + (e.IsDirectory ? "/" : string.Empty);
            Console.WriteLine($"{e.Index,-6}{size,14}{packed,14}  {enc,-4}{time,-20}{name}");
        }

        Console.WriteLine();
        Console.WriteLine($"共 {session.Entries.Count} 项");
        return ExitOk;
    }

    private static int RunExtract(string[] args, CancellationToken ct)
    {
        (List<string> positional, Dictionary<string, string> options) = ParseArgs(args);
        if (positional.Count < 1)
            return Fail("用法：jz extract <file> [-o 父目录] [--mode smart|folder|here] [--overwrite rename|overwrite|skip] [--cp ...] [-p 密码] [--test]");

        string file = positional[0];
        string? outDir = GetOption(options, "-o", "--output");
        string destinationParent = !string.IsNullOrWhiteSpace(outDir)
            ? Path.GetFullPath(outDir)
            : Path.GetDirectoryName(Path.GetFullPath(file)) ?? Directory.GetCurrentDirectory();

        SmartExtractMode mode = ParseMode(GetOption(options, "--mode"));
        OverwriteMode overwrite = ParseOverwrite(GetOption(options, "--overwrite"));
        int? codePage = ParseCodePage(GetOption(options, "--cp"));
        string? password = GetOption(options, "-p", "--password");
        bool testOnly = GetOption(options, "--test") != null;
        password ??= TryPasswordBook(file, codePage, ct);

        var extractOptions = new ExtractOptions
        {
            DestinationParent = destinationParent,
            Smart = new SmartExtractOptions { Mode = mode },
            Overwrite = overwrite,
            AskOverwrite = overwrite == OverwriteMode.Ask ? Prompts.AskOverwrite : null,
            TestOnly = testOnly,
        };

        const int maxAttempts = 3;
        ExtractResult? result = null;
        int entryCount = 0;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using ArchiveSession session = OpenSession(file, codePage, password, out _);
                entryCount = session.Entries.Count;
                foreach (string d in session.Diagnostics)
                    Console.Error.WriteLine($"提示：{d}");

                var progress = new ConsoleProgress();
                try
                {
                    result = session.Extract(extractOptions, progress, ct);
                }
                finally
                {
                    progress.Finish();
                }
                break;
            }
            catch (WrongPasswordException) when (CanReprompt(password, attempt, maxAttempts))
            {
                Console.Error.WriteLine("密码错误，请重试。");
            }
        }

        if (testOnly)
        {
            Console.WriteLine($"测试完成：{entryCount} 项，错误 {result!.Errors} 项");
        }
        else
        {
            Console.WriteLine($"目标目录：{result!.TargetDirectory}");
            Console.WriteLine($"文件 {result.FilesWritten} 个，跳过 {result.ItemsSkipped} 项，错误 {result.Errors} 项");
        }

        foreach (string m in result!.Messages)
            Console.Error.WriteLine($"  {m}");

        return result.Errors > 0 ? ExitPartial : ExitOk;
    }

    // ---- 密码本 ----

    /// <summary>未用 -p 指定密码时，从密码本里找一个能用的；找不到返回 null（之后照常交互询问）。</summary>
    private static string? TryPasswordBook(string file, int? codePage, CancellationToken ct)
    {
        try
        {
            using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\JustZip"))
            {
                if (key?.GetValue("AutoTryPasswords") is int enabled && enabled == 0)
                    return null;
            }

            PasswordBook book = PasswordBook.Load();
            if (book.Entries.Count == 0)
                return null;

            PasswordFindResult found = PasswordFinder.Find(
                file, book.Entries.Select(e => e.Password), new OpenOptions { CodePage = codePage }, ct);
            if (found.Status != PasswordFindStatus.Found)
                return null;

            Console.Error.WriteLine("提示：已使用密码本中的密码。");
            try
            {
                PasswordBook.Update(b => b.MarkUsed(found.Password!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 记录使用时间失败不影响解压
            }
            return found.Password;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 密码本只是辅助，出错时退回正常流程，由后续打开步骤报告真正的错误
            return null;
        }
    }

    // ---- 打开（含交互式密码重试） ----

    private static ArchiveSession OpenWithPasswordRetry(string file, int? codePage, string? password, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return OpenSession(file, codePage, password, out _);
            }
            catch (WrongPasswordException) when (CanReprompt(password, attempt, maxAttempts))
            {
                Console.Error.WriteLine("密码错误，请重试。");
            }
        }
    }

    private static ArchiveSession OpenSession(string file, int? codePage, string? password, out int promptCount)
    {
        int prompts = 0;
        bool userCancelled = false;

        var options = new OpenOptions
        {
            CodePage = codePage,
            Password = password,
            PasswordProvider = password == null
                ? () =>
                {
                    prompts++;
                    string? pw = Prompts.ReadPassword("请输入密码（Esc 取消）：");
                    if (pw == null)
                        userCancelled = true;
                    return pw;
                }
                : null,
        };

        promptCount = prompts;
        try
        {
            return ArchiveSession.Open(file, options);
        }
        catch (WrongPasswordException) when (userCancelled)
        {
            // 用户在密码提示里按了 Esc：按“取消”处理（退出码 4）。
            throw new OperationCanceledException("已取消密码输入。");
        }
    }

    private static bool CanReprompt(string? password, int attempt, int maxAttempts)
        => password == null && attempt < maxAttempts && !Console.IsInputRedirected;

    // ---- 参数解析 ----

    private static (List<string> Positional, Dictionary<string, string> Options) ParseArgs(string[] args)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            bool isOption = arg.Length > 1 && arg[0] == '-' && !char.IsDigit(arg[1]);
            if (!isOption)
            {
                positional.Add(arg);
                continue;
            }

            string name = arg;
            string? value = null;
            int eq = arg.IndexOf('=');
            if (eq > 0)
            {
                name = arg[..eq];
                value = arg[(eq + 1)..];
            }

            if (value == null && ValueOptions.Contains(name))
            {
                if (i + 1 >= args.Length)
                    throw new JustZipException($"选项 {name} 需要取值");
                value = args[++i];
            }

            options[name] = value ?? "true";
        }

        return (positional, options);
    }

    private static string? GetOption(Dictionary<string, string> options, params string[] names)
    {
        foreach (string name in names)
        {
            if (options.TryGetValue(name, out string? value))
                return value;
        }
        return null;
    }

    private static int? ParseCodePage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int codePage) || codePage <= 0)
            throw new JustZipException($"无效的代码页：{value}");

        return codePage;
    }

    private static SmartExtractMode ParseMode(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" or "smart" => SmartExtractMode.Smart,
        "folder" => SmartExtractMode.AlwaysCreateFolder,
        "here" => SmartExtractMode.NeverCreateFolder,
        _ => throw new JustZipException($"无效的 --mode：{value}（可选 smart|folder|here）"),
    };

    private static OverwriteMode ParseOverwrite(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" or "rename" => OverwriteMode.Rename,
        "overwrite" => OverwriteMode.Overwrite,
        "skip" => OverwriteMode.Skip,
        "ask" => OverwriteMode.Ask,
        _ => throw new JustZipException($"无效的 --overwrite：{value}（可选 rename|overwrite|skip|ask）"),
    };

    private static bool IsHelp(string arg)
        => arg is "-h" or "--help" or "help" or "/?" or "-?";

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return ExitFailure;
    }

    /// <summary>供右键菜单扩展调用的极速机读预览：jz preview &lt;file&gt; [--max 12]</summary>
    private static int RunPreview(string[] args, CancellationToken ct)
    {
        if (args.Length < 1)
            return ExitFailure;

        string filePath = args[0];
        int maxItems = 12;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].Equals("--max", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) && m > 0)
            {
                maxItems = Math.Min(m, 50);
                i++;
            }
        }

        var openOptions = new OpenOptions
        {
            PasswordProvider = () => null,
            PolyglotScan = false,
        };

        try
        {
            using ArchiveSession session = ArchiveSession.Open(filePath, openOptions, ct);
            Console.WriteLine($"TOTAL|{session.Entries.Count}");
            int shown = 0;
            foreach (ArchiveEntry e in session.Entries)
            {
                if (shown >= maxItems)
                    break;
                string cleanPath = e.Path.Replace('\r', ' ').Replace('\n', ' ').Replace('|', ' ');
                if (e.IsDirectory)
                    Console.WriteLine($"D|{cleanPath}");
                else
                    Console.WriteLine($"F|{cleanPath}|{e.Size}");
                shown++;
            }
            return ExitOk;
        }
        catch (WrongPasswordException)
        {
            Console.WriteLine("ENCRYPTED");
            return ExitOk;
        }
        catch
        {
            return ExitFailure;
        }
    }

    private static int RunCreate(string[] args, CancellationToken ct)
    {
        (List<string> positional, Dictionary<string, string> options) = ParseArgs(args);
        if (positional.Count < 2)
            return Fail("用法：jz create <输出压缩包> <文件或目录...> [-f zip|7z|tar|targz|tarzst] [-l 0..9] [-p 密码] [--encrypt-names] [--zip-crypto] [--solid on|off] [--split 大小] [--overwrite]");

        string outputPath = Path.GetFullPath(positional[0]);
        List<string> sources = positional.Skip(1).ToList();

        CompressFormat format = ParseCreateFormat(GetOption(options, "-f", "--format"), outputPath);
        int level = ParseLevel(GetOption(options, "-l", "--level"));
        string? password = GetOption(options, "-p", "--password");
        bool encryptNames = options.ContainsKey("--encrypt-names");
        bool zipCrypto = options.ContainsKey("--zip-crypto");
        bool solid = ParseSolid(GetOption(options, "--solid"));
        long? volumeSize = ParseSplitSize(GetOption(options, "--split"));
        OverwriteMode overwrite = ParseCreateOverwrite(options);

        var createOptions = new CreateOptions
        {
            SourcePaths = sources,
            OutputPath = outputPath,
            Format = format,
            Level = level,
            Password = password,
            EncryptFileNames = encryptNames,
            ZipEncryption = zipCrypto ? ZipEncryptionMethod.ZipCrypto : ZipEncryptionMethod.Aes256,
            Solid = solid,
            VolumeSizeBytes = volumeSize,
            Overwrite = overwrite,
        };

        var progress = new ConsoleProgress();
        CreateResult result;
        try
        {
            result = ArchiveCreator.Create(createOptions, progress, ct);
        }
        finally
        {
            progress.Finish();
        }

        double ratio = result.TotalInputBytes > 0
            ? result.TotalOutputBytes * 100.0 / result.TotalInputBytes
            : 100.0;

        if (result.OutputPaths.Count == 1)
            Console.WriteLine($"输出：{result.OutputPaths[0]}");
        else
            Console.WriteLine($"输出：{result.OutputPaths[0]}（共 {result.OutputPaths.Count} 个分卷）");

        Console.WriteLine($"完成：添加 {result.FilesAdded} 个文件、{result.DirectoriesAdded} 个目录，原始 {result.TotalInputBytes:N0} 字节 → 压缩后 {result.TotalOutputBytes:N0} 字节（{ratio:F1}%）");
        return ExitOk;
    }

    private static CompressFormat ParseCreateFormat(string? value, string outputPath)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value.Trim().ToLowerInvariant() switch
            {
                "zip" => CompressFormat.Zip,
                "7z" or "7zip" or "sevenzip" => CompressFormat.SevenZip,
                "tar" => CompressFormat.Tar,
                "targz" or "tar.gz" or "tgz" => CompressFormat.TarGz,
                "tarzst" or "tar.zst" or "tzst" => CompressFormat.TarZst,
                "rar" => throw new JustZipException("JustZip 永远不支持创建 RAR 压缩包。"),
                _ => throw new JustZipException($"不支持的压缩格式：{value}（可选 zip|7z|tar|targz|tarzst）"),
            };
        }

        string lower = outputPath.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
            return CompressFormat.TarGz;
        if (lower.EndsWith(".tar.zst", StringComparison.Ordinal) || lower.EndsWith(".tzst", StringComparison.Ordinal))
            return CompressFormat.TarZst;
        if (lower.EndsWith(".7z", StringComparison.Ordinal))
            return CompressFormat.SevenZip;
        if (lower.EndsWith(".tar", StringComparison.Ordinal))
            return CompressFormat.Tar;
        if (lower.EndsWith(".rar", StringComparison.Ordinal))
            throw new JustZipException("JustZip 永远不支持创建 RAR 压缩包。");
        return CompressFormat.Zip;
    }

    private static int ParseLevel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 5;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int level) || level < 0 || level > 9)
            throw new JustZipException($"无效的压缩级别：{value}（可选 0..9）");
        return level;
    }

    private static bool ParseSolid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;
        return value.Trim().ToLowerInvariant() switch
        {
            "on" or "true" or "1" or "yes" => true,
            "off" or "false" or "0" or "no" => false,
            _ => throw new JustZipException($"无效的 --solid：{value}（可选 on|off）"),
        };
    }

    private static long? ParseSplitSize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        string s = value.Trim().ToLowerInvariant();
        long multiplier = 1;
        if (s.EndsWith("gb", StringComparison.Ordinal)) { multiplier = 1024L * 1024 * 1024; s = s[..^2]; }
        else if (s.EndsWith("g", StringComparison.Ordinal)) { multiplier = 1024L * 1024 * 1024; s = s[..^1]; }
        else if (s.EndsWith("mb", StringComparison.Ordinal)) { multiplier = 1024L * 1024; s = s[..^2]; }
        else if (s.EndsWith("m", StringComparison.Ordinal)) { multiplier = 1024L * 1024; s = s[..^1]; }
        else if (s.EndsWith("kb", StringComparison.Ordinal)) { multiplier = 1024L; s = s[..^2]; }
        else if (s.EndsWith("k", StringComparison.Ordinal)) { multiplier = 1024L; s = s[..^1]; }
        else if (s.EndsWith("b", StringComparison.Ordinal)) { s = s[..^1]; }

        if (!long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) || number <= 0)
            throw new JustZipException($"无效的分卷大小：{value}（示例：100m、700m、4g、65536）");

        try
        {
            long bytes = checked(number * multiplier);
            if (bytes < 65536)
                throw new JustZipException("分卷大小不能小于 64 KB（65536 字节）。");
            return bytes;
        }
        catch (OverflowException)
        {
            throw new JustZipException($"分卷大小超出范围：{value}");
        }
    }

    private static OverwriteMode ParseCreateOverwrite(Dictionary<string, string> options)
    {
        if (options.ContainsKey("-y") || options.ContainsKey("--yes"))
            return OverwriteMode.Overwrite;
        if (!options.TryGetValue("--overwrite", out string? value))
            return OverwriteMode.Rename;
        return value.ToLowerInvariant() switch
        {
            "overwrite" or "yes" or "true" => OverwriteMode.Overwrite,
            "rename" => OverwriteMode.Rename,
            "skip" or "no" or "false" => OverwriteMode.Skip,
            _ => throw new JustZipException($"无效的 --overwrite：{value}（可选 overwrite|rename|skip）"),
        };
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            jz —— JustZip 命令行

            用法：
              jz formats                                   列出 7z.dll 支持的格式
              jz probe   <file> [--no-deep]                打印候选（格式/偏移/置信度/来源）和编码检测结果
              jz list    <file> [--cp auto|936|932|949|950|65001] [-p 密码]
              jz extract <file> [-o 父目录] [--mode smart|folder|here] [--overwrite rename|overwrite|skip]
                                    [--cp auto|936|932|949|950|65001] [-p 密码] [--test]
              jz create  <输出包> <文件或目录...> [-f zip|7z|tar|targz|tarzst] [-l 0..9] [-p 密码]
                                    [--encrypt-names] [--zip-crypto] [--solid on|off] [--split 100m] [-y|--overwrite overwrite|rename|skip]

            退出码：0 成功、1 部分错误、2 失败、3 密码错误、4 取消
            """);
    }

    private static void TrySetUtf8Console()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch (Exception)
        {
            // 输出被重定向或控制台不支持时忽略
        }
    }
}
