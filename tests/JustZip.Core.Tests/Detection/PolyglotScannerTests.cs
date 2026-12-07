// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using JustZip.Core.Detection;
using JustZip.Core.Util;
using Xunit;

namespace JustZip.Core.Tests.Detection;

public sealed class PolyglotScannerTests : IDisposable
{
    private readonly string _tempDir;

    public PolyglotScannerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustZip_DetectionTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 忽略清理异常
        }
    }

    private string WriteTempFile(string name, byte[] data)
    {
        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] CreateRealZipBytes(int entryCount = 1)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (int i = 0; i < entryCount; i++)
            {
                var entry = archive.CreateEntry($"file_{i}.txt");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write($"hello {i}");
            }
        }
        return ms.ToArray();
    }

    private static byte[] CreateFakeJpegBytes(bool includeFakeEoiInApp1 = false)
    {
        using var ms = new MemoryStream();
        // SOI
        ms.Write([0xFF, 0xD8]);

        // APP0
        ms.Write([0xFF, 0xE0, 0x00, 0x06, 0x4A, 0x46, 0x49, 0x46]);

        if (includeFakeEoiInApp1)
        {
            // APP1 包含一个假的 FFD9 缩略图结束标记
            ms.Write([0xFF, 0xE1, 0x00, 0x08, 0x45, 0x78, 0xFF, 0xD9, 0x00, 0x00]);
        }

        // SOS
        ms.Write([0xFF, 0xDA, 0x00, 0x04, 0x01, 0x02]);
        // 熵编码数据（含 FF 00 字节填充）
        ms.Write([0x11, 0x22, 0xFF, 0x00, 0x33, 0x44]);
        // 真正的 EOI
        ms.Write([0xFF, 0xD9]);
        return ms.ToArray();
    }

    private static byte[] CreateFakePngBytes()
    {
        using var ms = new MemoryStream();
        // PNG 签名
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        // IHDR (len=13)
        ms.Write([0x00, 0x00, 0x00, 0x0D]);
        ms.Write("IHDR"u8);
        ms.Write(new byte[13]);
        ms.Write(new byte[4]); // CRC
        // IEND (len=0)
        ms.Write([0x00, 0x00, 0x00, 0x00]);
        ms.Write("IEND"u8);
        ms.Write(new byte[4]); // CRC
        return ms.ToArray();
    }

    private static byte[] CreateFakeMp4Bytes()
    {
        using var ms = new MemoryStream();
        // ftyp box (size=20)
        ms.Write([0x00, 0x00, 0x00, 0x14]);
        ms.Write("ftyp"u8);
        ms.Write("isom"u8);
        ms.Write(new byte[8]);
        // mdat box (size=24)
        ms.Write([0x00, 0x00, 0x00, 0x18]);
        ms.Write("mdat"u8);
        ms.Write(new byte[16]);
        return ms.ToArray();
    }

    private static byte[] CreateMinimalValid7zBytes(int payloadSize = 16)
    {
        byte[] buf = new byte[32 + payloadSize];
        // sig(6)
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }.CopyTo(buf, 0);
        // ver(2) = 0.4
        buf[6] = 0;
        buf[7] = 4;
        // nextHeaderOffset(8) = 0, nextHeaderSize(8) = payloadSize, nextHeaderCrc(4) = 0
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(12, 8), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(20, 8), (ulong)payloadSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 0);
        uint crc = Crc32.Compute(buf.AsSpan(12, 20));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), crc);
        return buf;
    }

    private static byte[] CreateMinimalValidRar5Bytes()
    {
        // sig(8) + crc(4) + vint(size=2) + headerData(type=1, flags=0)
        byte[] buf = new byte[8 + 4 + 1 + 2];
        new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 }.CopyTo(buf, 0);
        buf[12] = 2; // vint headerSize = 2
        buf[13] = 1; // vint headerType = 1 (main header)
        buf[14] = 0; // vint flags = 0
        uint crc = Crc32.Compute(buf.AsSpan(12, 3));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), crc);
        return buf;
    }

    [Fact]
    public void PureZip_ReturnsOnlyHeadCandidate()
    {
        string path = WriteTempFile("pure.zip", CreateRealZipBytes());
        var results = PolyglotScanner.Scan(path);

        Assert.Single(results);
        Assert.Equal(ArchiveKind.Zip, results[0].Kind);
        Assert.Equal(0, results[0].Offset);
        Assert.Equal("head", results[0].Source);
    }

    [Fact]
    public void JpgPlusZip_FindsZipEocdTailAtCarrierEnd()
    {
        byte[] jpg = CreateFakeJpegBytes();
        byte[] zip = CreateRealZipBytes();
        string path = WriteTempFile("poly.jpg", [.. jpg, .. zip]);

        var results = PolyglotScanner.Scan(path);
        Assert.Contains(results, c => c.Kind == ArchiveKind.Zip && c.Offset == jpg.Length && c.Source == "zip-eocd-tail");
    }

    [Fact]
    public void PngPlusZip_FindsZipEocdTailAtCarrierEnd()
    {
        byte[] png = CreateFakePngBytes();
        byte[] zip = CreateRealZipBytes();
        string path = WriteTempFile("poly.png", [.. png, .. zip]);

        var results = PolyglotScanner.Scan(path);
        Assert.Contains(results, c => c.Kind == ArchiveKind.Zip && c.Offset == png.Length && c.Source == "zip-eocd-tail");
    }

    [Fact]
    public void Mp4PlusZip_FindsZipEocdTailAtCarrierEnd()
    {
        byte[] mp4 = CreateFakeMp4Bytes();
        byte[] zip = CreateRealZipBytes();
        string path = WriteTempFile("poly.mp4", [.. mp4, .. zip]);

        var results = PolyglotScanner.Scan(path);
        Assert.Contains(results, c => c.Kind == ArchiveKind.Zip && c.Offset == mp4.Length && c.Source == "zip-eocd-tail");
    }

    [Fact]
    public void Mp4PlusZipPlusGarbage_L3FindsCorrectZipBase()
    {
        byte[] mp4 = CreateFakeMp4Bytes();
        byte[] zip = CreateRealZipBytes();
        byte[] garbage = new byte[70000];
        Random.Shared.NextBytes(garbage);
        string path = WriteTempFile("garbage.mp4", [.. mp4, .. zip, .. garbage]);

        var results = PolyglotScanner.Scan(path, new PolyglotScanOptions { DeepScan = true });
        Assert.Contains(results, c => c.Kind == ArchiveKind.Zip && c.Offset == mp4.Length);
    }

    [Fact]
    public void RandomPrefixPlusZipPlusGarbage_L3FindsCorrectZipBase()
    {
        byte[] prefix = new byte[128];
        Random.Shared.NextBytes(prefix);
        byte[] zip = CreateRealZipBytes();
        byte[] garbage = new byte[70000];
        Random.Shared.NextBytes(garbage);
        string path = WriteTempFile("l3_zip.bin", [.. prefix, .. zip, .. garbage]);

        var results = PolyglotScanner.Scan(path, new PolyglotScanOptions { DeepScan = true });
        Assert.Contains(results, c => c.Kind == ArchiveKind.Zip && c.Offset == prefix.Length && c.Source == "scan");
    }

    [Fact]
    public void Mp4Plus7z_FindsCarrierEndSevenZip()
    {
        byte[] mp4 = CreateFakeMp4Bytes();
        byte[] sz = CreateMinimalValid7zBytes();
        string path = WriteTempFile("poly7z.mp4", [.. mp4, .. sz]);

        var results = PolyglotScanner.Scan(path);
        Assert.Contains(results, c => c.Kind == ArchiveKind.SevenZip && c.Offset == mp4.Length && c.Source == "carrier-end:isobmff");
    }

    [Fact]
    public void JpgPlusRar5_FindsCarrierEndRar5()
    {
        byte[] jpg = CreateFakeJpegBytes();
        byte[] rar5 = CreateMinimalValidRar5Bytes();
        string path = WriteTempFile("poly_rar5.jpg", [.. jpg, .. rar5]);

        var results = PolyglotScanner.Scan(path);
        Assert.Contains(results, c => c.Kind == ArchiveKind.Rar5 && c.Offset == jpg.Length && c.Source == "carrier-end:jpeg");
    }

    [Fact]
    public void Random8MbWithBadCrc7zSignature_ProducesNoCandidates()
    {
        byte[] data = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(data);
        // 植入一个 CRC 错误的 7z 签名
        int offset = 4 * 1024 * 1024 + 123;
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 }.CopyTo(data, offset);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 8, 4), 0xDEADBEEF);

        string path = WriteTempFile("random8mb.bin", data);
        var results = PolyglotScanner.Scan(path, new PolyglotScanOptions { DeepScan = true });
        Assert.DoesNotContain(results, c => c.Kind == ArchiveKind.SevenZip);
    }

    [Fact]
    public void Zip64_SetsIsZip64True()
    {
        byte[] zip64 = CreateRealZipBytes(entryCount: 65536);
        string path = WriteTempFile("zip64.zip", zip64);

        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
        var info = ZipCentralDirectory.FindFromTail(handle, RandomAccess.GetLength(handle));

        Assert.NotNull(info);
        Assert.True(info.IsZip64);
        Assert.Equal(65536, info.EntryCount);
        Assert.Equal(0, info.ZipBase);
    }

    [Fact]
    public void JpegWithFakeEoiInApp1_FindsRealCarrierEnd()
    {
        byte[] jpg = CreateFakeJpegBytes(includeFakeEoiInApp1: true);
        byte[] zip = CreateRealZipBytes();
        string path = WriteTempFile("fake_eoi.jpg", [.. jpg, .. zip]);

        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
        var carrierEnd = CarrierParsers.FindCarrierEnd(handle, RandomAccess.GetLength(handle));

        Assert.NotNull(carrierEnd);
        Assert.Equal("jpeg", carrierEnd.Value.CarrierType);
        Assert.Equal(jpg.Length, carrierEnd.Value.End);
    }
}
