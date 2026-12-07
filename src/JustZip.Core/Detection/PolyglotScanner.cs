// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Buffers.Binary;
using JustZip.Core.Util;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Detection;

/// <summary>
/// 图种/视频种扫描：在宿主文件（JPG/PNG/GIF/MP4/AVI…）中定位拼接的压缩包。
/// 算法按代价由低到高：
///   L1 尾部 ZIP EOCD（ZipCentralDirectory.FindFromTail）
///   L2 载体终点（CarrierParsers.FindCarrierEnd）处检查签名
///   L3 分块全文扫描 RAR4/RAR5/7z 签名 + EOCD 签名，每个命中都必须经 ArchiveSignatures 校验
/// 所有偏移用 long；读文件一律用 RandomAccess.Read(SafeFileHandle, ...)，不得整文件映射。
/// </summary>
public static class PolyglotScanner
{
    private const int HeadReadSize = 64 * 1024;
    private const int ScanOverlap = 15;

    private static ReadOnlySpan<byte> RarPrefix => "Rar!\x1A\x07"u8;
    private static ReadOnlySpan<byte> SevenZipSig => [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private static ReadOnlySpan<byte> EocdSig => [0x50, 0x4B, 0x05, 0x06];

    /// <summary>扫描全部候选，按 Confidence 降序、Offset 升序返回，最多 MaxCandidates 个。offset 为 0 的候选也返回（Source="head"）。</summary>
    public static IReadOnlyList<ArchiveCandidate> Scan(SafeFileHandle file, long fileLength, PolyglotScanOptions? options = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        options ??= new PolyglotScanOptions();
        if (fileLength <= 0 || options.MaxCandidates <= 0)
            return Array.Empty<ArchiveCandidate>();

        var candidates = new List<ArchiveCandidate>();
        ArchiveKind headKind = ArchiveKind.Unknown;

        // 0. 检查文件头
        int headLen = (int)Math.Min(fileLength, HeadReadSize);
        byte[] headBuf = ArrayPool<byte>.Shared.Rent(headLen);
        try
        {
            int read = ZipCentralDirectory.ReadExact(file, 0, headBuf.AsSpan(0, headLen));
            if (read > 0)
            {
                headKind = ArchiveSignatures.DetectAt(headBuf.AsSpan(0, read));
                if (headKind != ArchiveKind.Unknown && ArchiveSignatures.Validate(file, fileLength, 0, headKind))
                {
                    candidates.Add(new ArchiveCandidate(headKind, 0, null, 0.99, "head"));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headBuf);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 1. L1：尾部 ZIP EOCD
        long? l1ZipBase = null;
        var cdInfo = ZipCentralDirectory.FindFromTail(file, fileLength);
        if (cdInfo is not null)
        {
            l1ZipBase = cdInfo.ZipBase;
            if (cdInfo.ZipBase > 0 || headKind != ArchiveKind.Zip)
            {
                candidates.Add(new ArchiveCandidate(
                    ArchiveKind.Zip,
                    cdInfo.ZipBase,
                    cdInfo.ArchiveEnd - cdInfo.ZipBase,
                    0.97,
                    "zip-eocd-tail"));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 2. L2：载体终点处检查签名
        var carrierEnd = CarrierParsers.FindCarrierEnd(file, fileLength);
        if (carrierEnd is { } ce && ce.End < fileLength)
        {
            int probeLen = (int)Math.Min(fileLength - ce.End, 512);
            byte[] probeBuf = ArrayPool<byte>.Shared.Rent(probeLen);
            try
            {
                int read = ZipCentralDirectory.ReadExact(file, ce.End, probeBuf.AsSpan(0, probeLen));
                if (read > 0)
                {
                    var endKind = ArchiveSignatures.DetectAt(probeBuf.AsSpan(0, read));
                    if (endKind != ArchiveKind.Unknown && ArchiveSignatures.Validate(file, fileLength, ce.End, endKind))
                    {
                        // 如果 End 处是 PK\3\4 而 L1 已得到相同基址，则合并（保留 L1）
                        if (!(endKind == ArchiveKind.Zip && l1ZipBase == ce.End))
                        {
                            candidates.Add(new ArchiveCandidate(
                                endKind,
                                ce.End,
                                null,
                                0.95,
                                $"carrier-end:{ce.CarrierType}"));
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(probeBuf);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 3. L3：DeepScan
        bool hasNonHeadCandidate = candidates.Any(c => c.Source != "head");
        if (options.DeepScan && (!hasNonHeadCandidate || headKind == ArchiveKind.Unknown))
        {
            RunDeepScan(file, fileLength, options, candidates, progress, cancellationToken);
        }

        // 按 Offset 去重（保留 Confidence 最高者），然后按 Confidence 降序、Offset 升序排序
        var deduped = candidates
            .GroupBy(c => c.Offset)
            .Select(g => g.OrderByDescending(c => c.Confidence).First())
            .OrderByDescending(c => c.Confidence)
            .ThenBy(c => c.Offset)
            .Take(options.MaxCandidates)
            .ToList();

        return deduped;
    }

    private static void RunDeepScan(
        SafeFileHandle file,
        long fileLength,
        PolyglotScanOptions options,
        List<ArchiveCandidate> candidates,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        int chunkSize = Math.Max(options.ChunkSize, 64 * 1024);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize + ScanOverlap);
        try
        {
            int rar4Count = 0, rar5Count = 0, sevenZipCount = 0, zipCount = 0;
            const int maxPerKind = 4;

            long offset = 0;
            while (offset < fileLength && candidates.Count < options.MaxCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int toRead = (int)Math.Min(chunkSize + ScanOverlap, fileLength - offset);
                int read = ZipCentralDirectory.ReadExact(file, offset, buffer.AsSpan(0, toRead));
                if (read <= 0)
                    break;

                ReadOnlySpan<byte> span = buffer.AsSpan(0, read);

                // 搜索 RAR4 / RAR5
                if (rar4Count < maxPerKind || rar5Count < maxPerKind)
                {
                    int idx = 0;
                    while (idx <= span.Length - 8)
                    {
                        int hit = span.Slice(idx).IndexOf(RarPrefix);
                        if (hit < 0)
                            break;
                        int pos = idx + hit;
                        long absPos = offset + pos;
                        if (pos + 7 < span.Length)
                        {
                            byte ver = span[pos + 6];
                            if (ver == 0x00 && rar4Count < maxPerKind)
                            {
                                if (ArchiveSignatures.Validate(file, fileLength, absPos, ArchiveKind.Rar4))
                                {
                                    candidates.Add(new ArchiveCandidate(ArchiveKind.Rar4, absPos, null, 0.9, "scan"));
                                    rar4Count++;
                                }
                            }
                            else if (ver == 0x01 && pos + 8 <= span.Length && span[pos + 7] == 0x00 && rar5Count < maxPerKind)
                            {
                                if (ArchiveSignatures.Validate(file, fileLength, absPos, ArchiveKind.Rar5))
                                {
                                    candidates.Add(new ArchiveCandidate(ArchiveKind.Rar5, absPos, null, 0.9, "scan"));
                                    rar5Count++;
                                }
                            }
                        }
                        idx = pos + 6;
                    }
                }

                // 搜索 7z
                if (sevenZipCount < maxPerKind)
                {
                    int idx = 0;
                    while (idx <= span.Length - 6 && sevenZipCount < maxPerKind)
                    {
                        int hit = span.Slice(idx).IndexOf(SevenZipSig);
                        if (hit < 0)
                            break;
                        int pos = idx + hit;
                        long absPos = offset + pos;
                        if (ArchiveSignatures.Validate(file, fileLength, absPos, ArchiveKind.SevenZip))
                        {
                            candidates.Add(new ArchiveCandidate(ArchiveKind.SevenZip, absPos, null, 0.9, "scan"));
                            sevenZipCount++;
                        }
                        idx = pos + 6;
                    }
                }

                // 搜索 ZIP EOCD
                if (zipCount < maxPerKind)
                {
                    int idx = 0;
                    while (idx <= span.Length - 4 && zipCount < maxPerKind)
                    {
                        int hit = span.Slice(idx).IndexOf(EocdSig);
                        if (hit < 0)
                            break;
                        int pos = idx + hit;
                        long absPos = offset + pos;
                        var cdInfo = ZipCentralDirectory.TryParseEocdAt(file, fileLength, absPos);
                        if (cdInfo is not null)
                        {
                            candidates.Add(new ArchiveCandidate(
                                ArchiveKind.Zip,
                                cdInfo.ZipBase,
                                cdInfo.ArchiveEnd - cdInfo.ZipBase,
                                0.9,
                                "scan"));
                            zipCount++;
                        }
                        idx = pos + 4;
                    }
                }

                long advance = Math.Min(chunkSize, read);
                offset += advance;
                progress?.Report((double)offset / fileLength);

                if (read < chunkSize + ScanOverlap)
                    break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static IReadOnlyList<ArchiveCandidate> Scan(string path, PolyglotScanOptions? options = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        return Scan(h, RandomAccess.GetLength(h), options, progress, cancellationToken);
    }
}

/// <summary>签名识别与校验。</summary>
public static class ArchiveSignatures
{
    /// <summary>根据文件头字节判断格式（ZIP PK\3\4 / PK\5\6 空包、RAR4、RAR5、7z、gz、bz2、xz、zstd；tar 看 257 处 "ustar"；ISO 看 0x8001 处 "CD001" 需 head 足够长）。</summary>
    public static ArchiveKind DetectAt(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4)
        {
            if (head[0] == 0x50 && head[1] == 0x4B &&
                ((head[2] == 0x03 && head[3] == 0x04) || (head[2] == 0x05 && head[3] == 0x06)))
                return ArchiveKind.Zip;

            if (head[0] == 0x28 && head[1] == 0xB5 && head[2] == 0x2F && head[3] == 0xFD)
                return ArchiveKind.Zstd;
        }

        if (head.Length >= 8 &&
            head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21 &&
            head[4] == 0x1A && head[5] == 0x07 && head[6] == 0x01 && head[7] == 0x00)
            return ArchiveKind.Rar5;

        if (head.Length >= 7 &&
            head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72 && head[3] == 0x21 &&
            head[4] == 0x1A && head[5] == 0x07 && head[6] == 0x00)
            return ArchiveKind.Rar4;

        if (head.Length >= 6)
        {
            if (head[0] == 0x37 && head[1] == 0x7A && head[2] == 0xBC &&
                head[3] == 0xAF && head[4] == 0x27 && head[5] == 0x1C)
                return ArchiveKind.SevenZip;

            if (head[0] == 0xFD && head[1] == 0x37 && head[2] == 0x7A &&
                head[3] == 0x58 && head[4] == 0x5A && head[5] == 0x00)
                return ArchiveKind.Xz;
        }

        if (head.Length >= 3 && head[0] == 0x42 && head[1] == 0x5A && head[2] == 0x68)
            return ArchiveKind.Bzip2;

        if (head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B)
            return ArchiveKind.Gzip;

        if (head.Length >= 262 && head.Slice(257, 5).SequenceEqual("ustar"u8))
            return ArchiveKind.Tar;

        if (head.Length >= 0x8006 && head.Slice(0x8001, 5).SequenceEqual("CD001"u8))
            return ArchiveKind.Iso;

        return ArchiveKind.Unknown;
    }

    /// <summary>校验 offset 处是否为结构合法的压缩包头（RAR4 主头 CRC16 / RAR5 主头 CRC32 / 7z StartHeaderCRC / ZIP 本地头字段合理性）。</summary>
    public static bool Validate(SafeFileHandle file, long fileLength, long offset, ArchiveKind kind)
    {
        if (offset < 0 || offset >= fileLength)
            return false;

        return kind switch
        {
            ArchiveKind.SevenZip => ValidateSevenZip(file, fileLength, offset),
            ArchiveKind.Rar5 => ValidateRar5(file, fileLength, offset),
            ArchiveKind.Rar4 => ValidateRar4(file, fileLength, offset),
            ArchiveKind.Zip => ValidateZip(file, fileLength, offset),
            ArchiveKind.Unknown => false,
            _ => true
        };
    }

    private static bool ValidateSevenZip(SafeFileHandle file, long fileLength, long offset)
    {
        if (offset + 32 > fileLength)
            return false;

        Span<byte> buf = stackalloc byte[32];
        if (ZipCentralDirectory.ReadExact(file, offset, buf) < 32)
            return false;

        // sig(6) + verMajor(1) == 0
        if (buf[6] != 0)
            return false;

        uint startHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(8, 4));
        uint computedCrc = Crc32.Compute(buf.Slice(12, 20));
        if (computedCrc != startHeaderCrc)
            return false;

        ulong nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(12, 8));
        ulong nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(20, 8));
        ulong remaining = (ulong)(fileLength - offset - 32);

        return nextHeaderOffset <= remaining && nextHeaderSize <= remaining - nextHeaderOffset;
    }

    private static bool ValidateRar5(SafeFileHandle file, long fileLength, long offset)
    {
        // sig(8) + headerCrc32(4) + vint(1..3) + headerData
        if (offset + 14 > fileLength)
            return false;

        Span<byte> prefix = stackalloc byte[15];
        int read = ZipCentralDirectory.ReadExact(file, offset, prefix);
        if (read < 14)
            return false;

        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
        if (!TryReadVint(prefix.Slice(12, read - 12), out ulong headerSize, out int vintLen) || vintLen > 3)
            return false;

        if (headerSize == 0 || headerSize > 1024 * 1024)
            return false;

        long dataStart = offset + 12 + vintLen;
        if (dataStart + (long)headerSize > fileLength)
            return false;

        int totalCrcLen = vintLen + (int)headerSize;
        byte[] crcBuf = ArrayPool<byte>.Shared.Rent(totalCrcLen);
        try
        {
            if (ZipCentralDirectory.ReadExact(file, offset + 12, crcBuf.AsSpan(0, totalCrcLen)) < totalCrcLen)
                return false;

            uint actualCrc = Crc32.Compute(crcBuf.AsSpan(0, totalCrcLen));
            if (actualCrc != expectedCrc)
                return false;

            // 第一个 vint 是 headerType，必须为 1（主头）
            if (!TryReadVint(crcBuf.AsSpan(vintLen, (int)headerSize), out ulong headerType, out _))
                return false;

            return headerType == 1;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(crcBuf);
        }
    }

    private static bool ValidateRar4(SafeFileHandle file, long fileLength, long offset)
    {
        // sig(7) + HEAD_CRC(2) + HEAD_TYPE(1)=0x73 + HEAD_FLAGS(2) + HEAD_SIZE(2)
        if (offset + 14 > fileLength)
            return false;

        Span<byte> hdr = stackalloc byte[14];
        if (ZipCentralDirectory.ReadExact(file, offset, hdr) < 14)
            return false;

        if (hdr[9] != 0x73)
            return false;

        ushort headCrc = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(7, 2));
        ushort headSize = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(12, 2));
        if (headSize < 7 || offset + 7 + headSize > fileLength)
            return false;

        int crcDataLen = headSize - 2;
        byte[] buf = ArrayPool<byte>.Shared.Rent(crcDataLen);
        try
        {
            if (ZipCentralDirectory.ReadExact(file, offset + 9, buf.AsSpan(0, crcDataLen)) < crcDataLen)
                return false;

            uint crc = Crc32.Compute(buf.AsSpan(0, crcDataLen));
            return (ushort)(crc & 0xFFFF) == headCrc;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static bool ValidateZip(SafeFileHandle file, long fileLength, long offset)
    {
        if (offset + 4 > fileLength)
            return false;

        Span<byte> sig = stackalloc byte[4];
        if (ZipCentralDirectory.ReadExact(file, offset, sig) < 4)
            return false;

        if (sig[0] == 0x50 && sig[1] == 0x4B && sig[2] == 0x05 && sig[3] == 0x06)
            return ZipCentralDirectory.TryParseEocdAt(file, fileLength, offset) is not null;

        if (sig[0] != 0x50 || sig[1] != 0x4B || sig[2] != 0x03 || sig[3] != 0x04)
            return false;

        if (offset + 30 > fileLength)
            return false;

        Span<byte> lfh = stackalloc byte[30];
        if (ZipCentralDirectory.ReadExact(file, offset, lfh) < 30)
            return false;

        ushort verNeeded = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(4, 2));
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(8, 2));
        ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(26, 2));

        if (verNeeded > 63 || nameLen < 1 || nameLen > 1024)
            return false;

        return method is 0 or 1 or 6 or 8 or 9 or 12 or 14 or 93 or 95 or 98 or 99;
    }

    private static bool TryReadVint(ReadOnlySpan<byte> data, out ulong value, out int bytesRead)
    {
        value = 0;
        bytesRead = 0;
        int shift = 0;
        for (int i = 0; i < data.Length && i < 10; i++)
        {
            byte b = data[i];
            value |= (ulong)(b & 0x7F) << shift;
            bytesRead++;
            if ((b & 0x80) == 0)
                return true;
            shift += 7;
        }
        return false;
    }
}

/// <summary>载体文件“合法结束位置”解析。</summary>
public static class CarrierParsers
{
    /// <summary>识别 JPEG / PNG / GIF / ISO-BMFF(MP4/MOV) / RIFF(AVI/WAV/WEBP)，返回 (载体类型, 载体终点偏移)；无法识别或终点即文件尾返回 null。</summary>
    public static (string CarrierType, long End)? FindCarrierEnd(SafeFileHandle file, long fileLength)
    {
        if (fileLength < 12)
            return null;

        Span<byte> head = stackalloc byte[12];
        if (ZipCentralDirectory.ReadExact(file, 0, head) < 12)
            return null;

        if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return ParseJpegEnd(file, fileLength);

        if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47 &&
            head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A)
            return ParsePngEnd(file, fileLength);

        if (head.Slice(0, 6).SequenceEqual("GIF87a"u8) || head.Slice(0, 6).SequenceEqual("GIF89a"u8))
            return ParseGifEnd(file, fileLength);

        if (head.Slice(4, 4).SequenceEqual("ftyp"u8))
            return ParseIsoBmffEnd(file, fileLength);

        if (head.Slice(0, 4).SequenceEqual("RIFF"u8))
            return ParseRiffEnd(head, fileLength);

        return null;
    }

    private static (string, long)? ParseJpegEnd(SafeFileHandle file, long fileLength)
    {
        long pos = 2;
        Span<byte> buf = stackalloc byte[4];

        while (pos + 2 <= fileLength)
        {
            if (ZipCentralDirectory.ReadExact(file, pos, buf.Slice(0, 2)) < 2)
                return null;

            if (buf[0] != 0xFF)
                return null;

            // 跳过填充字节 0xFF
            if (buf[1] == 0xFF)
            {
                pos++;
                continue;
            }

            byte marker = buf[1];
            if (marker == 0xD9) // EOI
            {
                long end = pos + 2;
                return end < fileLength ? ("jpeg", end) : null;
            }

            if (marker == 0xD8 || marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                pos += 2;
                continue;
            }

            if (pos + 4 > fileLength || ZipCentralDirectory.ReadExact(file, pos + 2, buf.Slice(0, 2)) < 2)
                return null;

            ushort segLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(0, 2));
            if (segLen < 2)
                return null;

            pos += 2 + segLen;

            if (marker == 0xDA) // SOS：扫描熵编码数据直到下一个非填充/非 RST marker
            {
                if (!ScanJpegEntropyToNextMarker(file, fileLength, ref pos))
                    return null;
            }
        }

        return null;
    }

    private static bool ScanJpegEntropyToNextMarker(SafeFileHandle file, long fileLength, ref long pos)
    {
        const int chunkSize = 64 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            bool prevWasFf = false;
            while (pos < fileLength)
            {
                int toRead = (int)Math.Min(chunkSize, fileLength - pos);
                int read = ZipCentralDirectory.ReadExact(file, pos, buffer.AsSpan(0, toRead));
                if (read <= 0)
                    return false;

                for (int i = 0; i < read; i++)
                {
                    byte b = buffer[i];
                    if (prevWasFf)
                    {
                        if (b == 0x00 || (b >= 0xD0 && b <= 0xD7))
                        {
                            prevWasFf = false;
                        }
                        else if (b == 0xFF)
                        {
                            // 连续 0xFF 填充
                            prevWasFf = true;
                        }
                        else
                        {
                            // 找到下一个 marker，pos 指向 0xFF
                            pos = pos + i - 1;
                            return true;
                        }
                    }
                    else if (b == 0xFF)
                    {
                        prevWasFf = true;
                    }
                }

                pos += read;
            }

            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (string, long)? ParsePngEnd(SafeFileHandle file, long fileLength)
    {
        long pos = 8;
        Span<byte> chunkHdr = stackalloc byte[8];

        while (pos + 12 <= fileLength)
        {
            if (ZipCentralDirectory.ReadExact(file, pos, chunkHdr) < 8)
                return null;

            uint len = BinaryPrimitives.ReadUInt32BigEndian(chunkHdr.Slice(0, 4));
            long nextPos = pos + 12L + len;
            if (nextPos > fileLength)
                return null;

            if (chunkHdr.Slice(4, 4).SequenceEqual("IEND"u8))
            {
                return nextPos < fileLength ? ("png", nextPos) : null;
            }

            pos = nextPos;
        }

        return null;
    }

    private static (string, long)? ParseGifEnd(SafeFileHandle file, long fileLength)
    {
        if (fileLength < 13)
            return null;

        Span<byte> lsd = stackalloc byte[7];
        if (ZipCentralDirectory.ReadExact(file, 6, lsd) < 7)
            return null;

        long pos = 13;
        byte gctPacked = lsd[4];
        if ((gctPacked & 0x80) != 0)
        {
            int gctSize = 3 * (1 << ((gctPacked & 0x07) + 1));
            pos += gctSize;
        }

        Span<byte> b = stackalloc byte[10];
        while (pos < fileLength)
        {
            if (ZipCentralDirectory.ReadExact(file, pos, b.Slice(0, 1)) < 1)
                return null;

            byte introducer = b[0];
            if (introducer == 0x3B) // Trailer
            {
                long end = pos + 1;
                return end < fileLength ? ("gif", end) : null;
            }
            else if (introducer == 0x21) // Extension
            {
                pos += 2; // introducer + label
                if (!SkipGifSubBlocks(file, fileLength, ref pos))
                    return null;
            }
            else if (introducer == 0x2C) // Image Descriptor
            {
                if (pos + 10 > fileLength || ZipCentralDirectory.ReadExact(file, pos, b.Slice(0, 10)) < 10)
                    return null;

                byte lctPacked = b[9];
                pos += 10;
                if ((lctPacked & 0x80) != 0)
                {
                    int lctSize = 3 * (1 << ((lctPacked & 0x07) + 1));
                    pos += lctSize;
                }

                pos += 1; // LZW minimum code size
                if (!SkipGifSubBlocks(file, fileLength, ref pos))
                    return null;
            }
            else
            {
                return null;
            }
        }

        return null;
    }

    private static bool SkipGifSubBlocks(SafeFileHandle file, long fileLength, ref long pos)
    {
        Span<byte> lenBuf = stackalloc byte[1];
        while (pos < fileLength)
        {
            if (ZipCentralDirectory.ReadExact(file, pos, lenBuf) < 1)
                return false;

            byte blockSize = lenBuf[0];
            pos += 1 + blockSize;
            if (blockSize == 0)
                return pos <= fileLength;
        }
        return false;
    }

    private static (string, long)? ParseIsoBmffEnd(SafeFileHandle file, long fileLength)
    {
        long pos = 0;
        Span<byte> hdr = stackalloc byte[16];

        while (pos + 8 <= fileLength)
        {
            if (ZipCentralDirectory.ReadExact(file, pos, hdr.Slice(0, 8)) < 8)
                break;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(0, 4));
            bool validType = true;
            for (int i = 4; i < 8; i++)
            {
                if (hdr[i] < 0x20 || hdr[i] > 0x7E)
                {
                    validType = false;
                    break;
                }
            }

            if (!validType)
                return pos > 0 && pos < fileLength ? ("isobmff", pos) : null;

            if (size32 == 0)
                return null; // 延伸到文件尾

            long boxSize;
            if (size32 == 1)
            {
                if (pos + 16 > fileLength || ZipCentralDirectory.ReadExact(file, pos + 8, hdr.Slice(8, 8)) < 8)
                    return pos > 0 && pos < fileLength ? ("isobmff", pos) : null;

                ulong largeSize = BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
                if (largeSize < 16 || largeSize > (ulong)(fileLength - pos))
                    return pos > 0 && pos < fileLength ? ("isobmff", pos) : null;

                boxSize = (long)largeSize;
            }
            else
            {
                if (size32 < 8 || pos + size32 > fileLength)
                    return pos > 0 && pos < fileLength ? ("isobmff", pos) : null;

                boxSize = size32;
            }

            pos += boxSize;
            if (pos == fileLength)
                return null;
        }

        return pos > 0 && pos < fileLength ? ("isobmff", pos) : null;
    }

    private static (string, long)? ParseRiffEnd(ReadOnlySpan<byte> head, long fileLength)
    {
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4));
        long end = 8L + size + (size & 1);
        return end < fileLength ? ("riff", end) : null;
    }
}
