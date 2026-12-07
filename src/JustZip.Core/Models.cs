// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// 跨模块共享的数据模型（接口约定）。修改前须经主控同意，各模块不得私自改动字段。
namespace JustZip.Core;

public enum ArchiveKind { Unknown, Zip, Rar4, Rar5, SevenZip, Gzip, Bzip2, Xz, Zstd, Tar, Iso, Other }

/// <summary>在文件中发现的一个压缩包候选位置。</summary>
/// <param name="Offset">压缩包在宿主文件中的起始字节偏移（ZIP 为基址 ZipBase）</param>
/// <param name="Length">已知长度；未知则为 null（表示到文件尾）</param>
/// <param name="Confidence">0..1，签名+校验通过约 0.9 以上</param>
/// <param name="Source">"head" | "zip-eocd-tail" | "carrier-end:jpeg|png|gif|isobmff|riff" | "scan"</param>
public sealed record ArchiveCandidate(ArchiveKind Kind, long Offset, long? Length, double Confidence, string Source, string? Note = null);

public sealed class PolyglotScanOptions
{
    /// <summary>是否允许 L3 全文扫描（大文件较慢，可取消）。</summary>
    public bool DeepScan { get; init; } = true;
    public int MaxCandidates { get; init; } = 16;
    public int ChunkSize { get; init; } = 4 * 1024 * 1024;
}

/// <summary>ZIP 中央目录定位结果。所有位置均为宿主文件内的绝对偏移。</summary>
public sealed record ZipCentralDirectoryInfo(
    long EocdPosition,
    long ZipBase,
    long CentralDirectoryPosition,
    long CentralDirectorySize,
    long EntryCount,
    bool IsZip64,
    long ArchiveEnd);

/// <summary>中央目录中的原始文件名字节（未解码）。</summary>
public sealed record ZipRawName(byte[] NameBytes, bool Utf8Flag, bool HasUnicodePathExtra, byte HostOs);

/// <summary>文件名编码检测结果。</summary>
/// <param name="CodePage">如 65001/936/950/932/949/437</param>
/// <param name="Ranking">所有候选按得分降序</param>
public sealed record EncodingGuess(int CodePage, string DisplayName, double Confidence, IReadOnlyList<(int CodePage, double Score)> Ranking);

public enum SmartExtractMode { Smart, AlwaysCreateFolder, NeverCreateFolder }

public sealed class SmartExtractOptions
{
    public SmartExtractMode Mode { get; init; } = SmartExtractMode.Smart;
    /// <summary>判断根结构时忽略 __MACOSX、.DS_Store、Thumbs.db、desktop.ini。</summary>
    public bool IgnoreJunk { get; init; } = true;
}

/// <summary>智能解压规划结果。</summary>
/// <param name="TargetDirectory">条目相对路径以此为根</param>
/// <param name="CreatedFolder">是否新建了同名文件夹</param>
/// <param name="RootRenameFrom">单根且与现有文件冲突时，原根名称（否则 null）</param>
/// <param name="RootRenameTo">改名后的根名称，如 "photo (2).jpg"</param>
public sealed record ExtractPlan(string TargetDirectory, bool CreatedFolder, string? RootRenameFrom = null, string? RootRenameTo = null);

public enum OverwriteMode { Ask, Overwrite, Skip, Rename }
public enum OverwriteDecision { Overwrite, Skip, Rename, Cancel }

public sealed record ArchiveEntry(
    uint Index,
    string Path,
    bool IsDirectory,
    ulong Size,
    ulong? PackedSize,
    DateTime? LastWriteTimeUtc,
    DateTime? CreationTimeUtc,
    uint? Attributes,
    bool IsEncrypted,
    uint? Crc,
    bool IsLink);

public sealed class OpenOptions
{
    public string? Password { get; init; }
    /// <summary>需要密码且未提供 Password 时调用；返回 null 表示放弃。</summary>
    public Func<string?>? PasswordProvider { get; init; }
    /// <summary>null = 自动检测；仅对 ZIP 生效。</summary>
    public int? CodePage { get; init; }
    public bool PolyglotScan { get; init; } = true;
    public PolyglotScanOptions ScanOptions { get; init; } = new();
    /// <summary>7z.dll 路径；null = 程序目录下的 7z.dll。</summary>
    public string? SevenZipDllPath { get; init; }
}

public sealed class ExtractOptions
{
    /// <summary>智能解压时的父目录（通常是压缩包所在目录）。</summary>
    public required string DestinationParent { get; init; }
    public SmartExtractOptions Smart { get; init; } = new();
    public OverwriteMode Overwrite { get; init; } = OverwriteMode.Rename;
    /// <summary>
    /// OverwriteMode.Ask 时调用，参数为将被覆盖的完整路径。
    /// 路径以目录分隔符结尾表示该处的普通文件挡住了要创建的目录：此时只应提供改名 / 跳过 / 取消（返回覆盖按改名处理）。
    /// </summary>
    public Func<string, OverwriteDecision>? AskOverwrite { get; init; }
    public bool PropagateMarkOfTheWeb { get; init; } = true;
    public bool TestOnly { get; init; }
    /// <summary>单个文件允许写出的最大字节数（用于预览，防解压炸弹）；声明大小超限的条目跳过，实际写出超限则中止解压。null = 不限。</summary>
    public long? MaxFileBytes { get; init; }
    /// <summary>只解压这些条目（ArchiveEntry.Index）；null = 全部。选中目录时调用方需自行展开为其下所有条目。智能解压规划也只基于这些条目。</summary>
    public IReadOnlyList<uint>? Indices { get; init; }
    /// <summary>
    /// 写盘前从每个条目路径开头去掉该前缀（按路径段、不区分大小写比较，'/' 与 '\' 等价），用于“从主窗口拖出子文件夹 a/b 时只保留 b 及以下”。
    /// 例：前缀 "a/" 时 "a/b/c.txt" → "b/c.txt"。不以该前缀开头的条目跳过。null = 不处理。
    /// </summary>
    public string? StripPathPrefix { get; init; }
}

public readonly record struct ExtractProgress(ulong CompletedBytes, ulong TotalBytes, string? CurrentItem, int ItemsDone);

public sealed record ExtractResult(string TargetDirectory, int FilesWritten, int ItemsSkipped, int Errors, IReadOnlyList<string> Messages);

public sealed class JustZipException(string message, int hresult = 0, Exception? inner = null) : Exception(message, inner)
{
    public int NativeHResult { get; } = hresult;
}

public sealed class WrongPasswordException(string message) : Exception(message);

// ---- 第三阶段：压缩 / 打包模型 ----

/// <summary>支持创建的压缩包格式（永远不包含 RAR）。</summary>
public enum CompressFormat
{
    Zip,
    SevenZip,
    Tar,
    TarGz,
    TarZst,
}

/// <summary>ZIP 加密算法。</summary>
public enum ZipEncryptionMethod
{
    Aes256,
    ZipCrypto,
}

/// <summary>创建压缩包选项。</summary>
public sealed class CreateOptions
{
    /// <summary>待压缩的文件或目录路径列表（至少 1 项）。</summary>
    public required IReadOnlyList<string> SourcePaths { get; init; }

    /// <summary>目标压缩包完整路径（分卷模式下自动生成 &lt;OutputPath&gt;.001、.002...）。</summary>
    public required string OutputPath { get; init; }

    public CompressFormat Format { get; init; } = CompressFormat.Zip;

    /// <summary>压缩级别 0（仅存储）~ 9（极限），默认 5（标准）。</summary>
    public int Level { get; init; } = 5;

    /// <summary>可选加密密码（仅 Zip / SevenZip 支持）。</summary>
    public string? Password { get; init; }

    /// <summary>是否加密文件名（仅 SevenZip 且设置了 Password 时生效）。</summary>
    public bool EncryptFileNames { get; init; }

    /// <summary>ZIP 加密算法（默认 AES-256）。</summary>
    public ZipEncryptionMethod ZipEncryption { get; init; } = ZipEncryptionMethod.Aes256;

    /// <summary>是否固实压缩（仅 SevenZip 生效，默认 true）。</summary>
    public bool Solid { get; init; } = true;

    /// <summary>可选分卷大小（字节，最小 65536；null 表示不分卷）。</summary>
    public long? VolumeSizeBytes { get; init; }

    /// <summary>目标已存在时的策略：Overwrite（覆盖）/ Rename（自动编号）/ Skip（抛异常放弃）。</summary>
    public OverwriteMode Overwrite { get; init; } = OverwriteMode.Overwrite;

    /// <summary>是否跟随符号链接/目录联接点（默认 false，防止死循环）。</summary>
    public bool FollowSymlinks { get; init; }

    /// <summary>7z.dll 路径；null = 程序目录下的 7z.dll。</summary>
    public string? SevenZipDllPath { get; init; }
}

public readonly record struct CreateProgress(
    ulong CompletedBytes,
    ulong TotalBytes,
    string? CurrentItem,
    int ItemsDone,
    int TotalItems);

public sealed record CreateResult(
    IReadOnlyList<string> OutputPaths,
    int FilesAdded,
    int DirectoriesAdded,
    ulong TotalInputBytes,
    ulong TotalOutputBytes);
