// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace JustZip.Core.Engine;

/// <summary>ArchiveKind 与 7z.dll 格式名之间的映射。</summary>
internal static class FormatNames
{
    /// <summary>kind → 7z.dll handler 名；Unknown/Other 返回 null。</summary>
    public static string? ForKind(ArchiveKind kind) => kind switch
    {
        ArchiveKind.Zip => "zip",
        ArchiveKind.Rar4 => "Rar",
        ArchiveKind.Rar5 => "Rar5",
        ArchiveKind.SevenZip => "7z",
        ArchiveKind.Gzip => "gzip",
        ArchiveKind.Bzip2 => "bzip2",
        ArchiveKind.Xz => "xz",
        ArchiveKind.Zstd => "zstd",
        ArchiveKind.Tar => "tar",
        ArchiveKind.Iso => "Iso",
        _ => null,
    };

    /// <summary>7z.dll handler 名 → kind（不区分大小写）；无法对应时返回 Other。</summary>
    public static ArchiveKind KindForFormatName(string? name) => name?.ToLowerInvariant() switch
    {
        "zip" => ArchiveKind.Zip,
        "rar" => ArchiveKind.Rar4,
        "rar5" => ArchiveKind.Rar5,
        "7z" => ArchiveKind.SevenZip,
        "gzip" => ArchiveKind.Gzip,
        "bzip2" => ArchiveKind.Bzip2,
        "xz" => ArchiveKind.Xz,
        "zstd" => ArchiveKind.Zstd,
        "tar" => ArchiveKind.Tar,
        "iso" => ArchiveKind.Iso,
        _ => ArchiveKind.Other,
    };
}
