// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Detection;

/// <summary>
/// ZIP 中央目录解析（不依赖 7z.dll）。
/// 被 PolyglotScanner（定位图种 ZIP 基址）和编码检测（读取原始文件名字节）共用。
/// 基址公式：ZipBase = CD 实际位置 − CD 记录偏移；CD 实际位置 = EOCD 位置 − CD 大小（ZIP64 时用 ZIP64 EOCD 记录位置）。
/// 需支持 ZIP64（locator 50 4B 06 07、record 50 4B 06 06）和偏移已是绝对值的 SFX 型 ZIP（此时 ZipBase=0）。
/// </summary>
public static class ZipCentralDirectory
{
    private const int MaxEocdSearchWindow = 65535 + 22;
    private const int MaxCdReadBytes = 64 * 1024 * 1024;
    private const int CdChunkSize = 256 * 1024;

    /// <summary>在文件最后 65535+22 字节中倒序查找 EOCD（50 4B 05 06），找到并通过校验（CD 起始处为 50 4B 01 02 或空包）即返回。</summary>
    public static ZipCentralDirectoryInfo? FindFromTail(SafeFileHandle file, long fileLength)
    {
        if (fileLength < 22)
            return null;

        int windowSize = (int)Math.Min(fileLength, MaxEocdSearchWindow);
        long windowStart = fileLength - windowSize;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(windowSize);
        try
        {
            int bytesRead = ReadExact(file, windowStart, buffer.AsSpan(0, windowSize));
            if (bytesRead < 22)
                return null;

            ReadOnlySpan<byte> span = buffer.AsSpan(0, bytesRead);
            for (int i = bytesRead - 22; i >= 0; i--)
            {
                if (span[i] == 0x50 && span[i + 1] == 0x4B && span[i + 2] == 0x05 && span[i + 3] == 0x06)
                {
                    var info = TryParseEocdAt(file, fileLength, windowStart + i);
                    if (info is not null)
                        return info;
                }
            }

            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>解析并校验 eocdPosition 处的 EOCD；L3 扫描命中 EOCD 签名时调用。</summary>
    public static ZipCentralDirectoryInfo? TryParseEocdAt(SafeFileHandle file, long fileLength, long eocdPosition)
    {
        if (eocdPosition < 0 || eocdPosition + 22 > fileLength)
            return null;

        Span<byte> eocd = stackalloc byte[22];
        if (ReadExact(file, eocdPosition, eocd) < 22)
            return null;

        if (eocd[0] != 0x50 || eocd[1] != 0x4B || eocd[2] != 0x05 || eocd[3] != 0x06)
            return null;

        ushort totalEntries16 = BinaryPrimitives.ReadUInt16LittleEndian(eocd.Slice(10, 2));
        uint cdSize32 = BinaryPrimitives.ReadUInt32LittleEndian(eocd.Slice(12, 4));
        uint cdOffset32 = BinaryPrimitives.ReadUInt32LittleEndian(eocd.Slice(16, 4));
        ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(eocd.Slice(20, 2));

        long archiveEnd = eocdPosition + 22L + commentLen;
        if (archiveEnd > fileLength)
            return null;

        bool isZip64 = totalEntries16 == 0xFFFF || cdSize32 == 0xFFFFFFFF || cdOffset32 == 0xFFFFFFFF;
        long totalEntries = totalEntries16;
        long cdSize = cdSize32;
        long cdOffset = cdOffset32;
        long anchorPos = eocdPosition;

        // 检查是否存在 ZIP64 EOCD Locator (50 4B 06 07)
        if (eocdPosition >= 20)
        {
            Span<byte> locator = stackalloc byte[20];
            if (ReadExact(file, eocdPosition - 20, locator) == 20 &&
                locator[0] == 0x50 && locator[1] == 0x4B && locator[2] == 0x06 && locator[3] == 0x07)
            {
                isZip64 = true;
                ulong zip64EocdOffsetFromLocator = BinaryPrimitives.ReadUInt64LittleEndian(locator.Slice(8, 8));

                long? recordPos = null;
                Span<byte> record = stackalloc byte[56];

                // 优先尝试紧邻 locator 前的 56 字节标准 ZIP64 EOCD record
                long candidatePos = eocdPosition - 20 - 56;
                if (candidatePos >= 0 && ReadExact(file, candidatePos, record) == 56 &&
                    record[0] == 0x50 && record[1] == 0x4B && record[2] == 0x06 && record[3] == 0x06)
                {
                    recordPos = candidatePos;
                }
                else if (zip64EocdOffsetFromLocator <= (ulong)(eocdPosition - 20 - 56))
                {
                    // 退回使用 locator 中的偏移（当 ZipBase == 0 时）
                    long locPos = (long)zip64EocdOffsetFromLocator;
                    if (ReadExact(file, locPos, record) == 56 &&
                        record[0] == 0x50 && record[1] == 0x4B && record[2] == 0x06 && record[3] == 0x06)
                    {
                        recordPos = locPos;
                    }
                }

                if (recordPos is null)
                    return null;

                ulong entries64 = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(32, 8));
                ulong cdSize64 = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(40, 8));
                ulong cdOffset64 = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(48, 8));

                if (entries64 > long.MaxValue || cdSize64 > long.MaxValue || cdOffset64 > long.MaxValue)
                    return null;

                totalEntries = (long)entries64;
                cdSize = (long)cdSize64;
                cdOffset = (long)cdOffset64;
                anchorPos = recordPos.Value;
            }
            else if (isZip64)
            {
                // EOCD 标记为 0xFFFF/0xFFFFFFFF 但找不到 ZIP64 locator
                return null;
            }
        }
        else if (isZip64)
        {
            return null;
        }

        long cdPos = anchorPos - cdSize;
        long zipBase = cdPos - cdOffset;
        if (cdPos < 0 || zipBase < 0)
            return null;

        if (totalEntries == 0)
        {
            if (cdSize != 0)
                return null;
        }
        else
        {
            if (cdPos + 4 > fileLength)
                return null;

            Span<byte> cdSig = stackalloc byte[4];
            if (ReadExact(file, cdPos, cdSig) < 4)
                return null;

            if (cdSig[0] != 0x50 || cdSig[1] != 0x4B || cdSig[2] != 0x01 || cdSig[3] != 0x02)
                return null;
        }

        return new ZipCentralDirectoryInfo(
            EocdPosition: eocdPosition,
            ZipBase: zipBase,
            CentralDirectoryPosition: cdPos,
            CentralDirectorySize: cdSize,
            EntryCount: totalEntries,
            IsZip64: isZip64,
            ArchiveEnd: archiveEnd);
    }

    /// <summary>读取中央目录所有文件名原始字节；最多读 maxEntries 条、CD 超过 64MB 只读前 64MB。</summary>
    public static IReadOnlyList<ZipRawName> ReadRawNames(SafeFileHandle file, ZipCentralDirectoryInfo info, int maxEntries = 200_000)
    {
        if (info.EntryCount <= 0 || info.CentralDirectorySize <= 0 || maxEntries <= 0)
            return Array.Empty<ZipRawName>();

        long limitBytes = Math.Min(info.CentralDirectorySize, MaxCdReadBytes);
        long cdStart = info.CentralDirectoryPosition;
        var result = new List<ZipRawName>((int)Math.Min(info.EntryCount, Math.Min(maxEntries, 4096)));

        byte[] buffer = ArrayPool<byte>.Shared.Rent(CdChunkSize);
        try
        {
            long processed = 0;
            int validInBuffer = 0;

            while (processed < limitBytes && result.Count < maxEntries)
            {
                int toRead = (int)Math.Min(CdChunkSize - validInBuffer, limitBytes - (processed + validInBuffer));
                if (toRead > 0)
                {
                    int read = ReadExact(file, cdStart + processed + validInBuffer, buffer.AsSpan(validInBuffer, toRead));
                    validInBuffer += read;
                }

                if (validInBuffer < 46)
                    break;

                int pos = 0;
                while (pos + 46 <= validInBuffer && result.Count < maxEntries)
                {
                    ReadOnlySpan<byte> hdr = buffer.AsSpan(pos, 46);
                    if (hdr[0] != 0x50 || hdr[1] != 0x4B || hdr[2] != 0x01 || hdr[3] != 0x02)
                    {
                        // 格式错误，停止并返回已读部分
                        return result;
                    }

                    ushort verMadeBy = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(4, 2));
                    ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(8, 2));
                    ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(28, 2));
                    ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(30, 2));
                    ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(32, 2));

                    int totalRecordLen = 46 + nameLen + extraLen + commentLen;
                    if (totalRecordLen <= CdChunkSize)
                    {
                        if (pos + totalRecordLen > validInBuffer)
                            break; // 需要更多数据

                        byte[] nameBytes = buffer.AsSpan(pos + 46, nameLen).ToArray();
                        bool hasUnicodeExtra = HasUnicodePathExtraField(buffer.AsSpan(pos + 46 + nameLen, extraLen));
                        result.Add(new ZipRawName(
                            NameBytes: nameBytes,
                            Utf8Flag: (flags & 0x0800) != 0,
                            HasUnicodePathExtra: hasUnicodeExtra,
                            HostOs: (byte)(verMadeBy >> 8)));

                        pos += totalRecordLen;
                    }
                    else
                    {
                        // 罕见超大记录：直接从文件按精确偏移读取 name 和 extra
                        long recordStart = cdStart + processed + pos;
                        if (processed + pos + totalRecordLen > limitBytes)
                            return result;

                        byte[] nameBytes = new byte[nameLen];
                        if (nameLen > 0 && ReadExact(file, recordStart + 46, nameBytes) < nameLen)
                            return result;

                        bool hasUnicodeExtra = false;
                        if (extraLen > 0)
                        {
                            byte[] extraBuf = ArrayPool<byte>.Shared.Rent(extraLen);
                            try
                            {
                                if (ReadExact(file, recordStart + 46 + nameLen, extraBuf.AsSpan(0, extraLen)) < extraLen)
                                    return result;
                                hasUnicodeExtra = HasUnicodePathExtraField(extraBuf.AsSpan(0, extraLen));
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(extraBuf);
                            }
                        }

                        result.Add(new ZipRawName(
                            NameBytes: nameBytes,
                            Utf8Flag: (flags & 0x0800) != 0,
                            HasUnicodePathExtra: hasUnicodeExtra,
                            HostOs: (byte)(verMadeBy >> 8)));

                        // 跳过整个记录，重置缓冲区状态
                        processed += pos + totalRecordLen;
                        validInBuffer = 0;
                        pos = 0;
                        break;
                    }
                }

                if (pos > 0)
                {
                    int remaining = validInBuffer - pos;
                    if (remaining > 0)
                        buffer.AsSpan(pos, remaining).CopyTo(buffer);
                    processed += pos;
                    validInBuffer = remaining;
                }
                else if (validInBuffer > 0 && toRead == 0)
                {
                    // 已到 limitBytes 或文件尾，但剩余数据不足一条完整记录
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return result;
    }

    private static bool HasUnicodePathExtraField(ReadOnlySpan<byte> extra)
    {
        int i = 0;
        while (i + 4 <= extra.Length)
        {
            ushort headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(i, 2));
            ushort dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(i + 2, 2));
            if (headerId == 0x7075)
                return true;
            i += 4 + dataSize;
        }
        return false;
    }

    internal static int ReadExact(SafeFileHandle file, long offset, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = RandomAccess.Read(file, buffer.Slice(totalRead), offset + totalRead);
            if (read == 0)
                break;
            totalRead += read;
        }
        return totalRead;
    }
}
