// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using JustZip.Core.Engine;
using Xunit;
using Xunit.Abstractions;

namespace JustZip.Core.Tests.Engine;

/// <summary>ArchiveSession / Extract 的端到端测试（需要输出目录下的 7z.dll）。</summary>
public sealed class ArchiveSessionTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;

    public ArchiveSessionTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "JustZip_EngineTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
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

    /// <summary>没有 7z.dll 时直接跳过（输出提示）。</summary>
    private bool EnsureSevenZip()
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "7z.dll");
        if (File.Exists(dll))
            return true;

        _output.WriteLine($"未找到 {dll}，跳过测试（先运行 tools/fetch-7z.ps1 下载 7z.dll）。");
        return false;
    }

    // ---- 列表 ----

    [Fact]
    public void Open_NormalZip_ListsEntries()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteZip("normal.zip",
        [
            ("a.txt", "hello"u8.ToArray()),
            ("dir/b.txt", "world"u8.ToArray()),
        ]);

        using ArchiveSession session = ArchiveSession.Open(path);

        Assert.Equal("zip", session.FormatName);
        Assert.Equal(ArchiveKind.Zip, session.Kind);
        Assert.Equal(0, session.Offset);
        Assert.False(session.IsPolyglot);
        Assert.Equal(2, session.Entries.Count);
        Assert.Contains(session.Entries, e => e.Path == "a.txt" && !e.IsDirectory && e.Size == 5);
        Assert.Contains(session.Entries, e => (e.Path == "dir/b.txt" || e.Path == "dir\\b.txt") && e.Size == 5);
    }

    // ---- 智能解压 ----

    [Fact]
    public void Extract_SingleRoot_ExtractsIntoParent()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteZip("single.zip",
        [
            ("MyFolder/a.txt", "hello"u8.ToArray()),
            ("MyFolder/sub/b.txt", "world"u8.ToArray()),
        ]);
        string dest = CreateDir("dest_single");

        using ArchiveSession session = ArchiveSession.Open(path);
        var reports = new List<ExtractProgress>();
        ExtractResult result = session.Extract(
            new ExtractOptions { DestinationParent = dest },
            new CollectingProgress(reports));

        // 单根 → 直接解到父目录，不新建同名文件夹
        Assert.Equal(dest, result.TargetDirectory);
        Assert.Equal(2, result.FilesWritten);
        Assert.Equal(0, result.Errors);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(dest, "MyFolder", "a.txt")));
        Assert.Equal("world", File.ReadAllText(Path.Combine(dest, "MyFolder", "sub", "b.txt")));

        // 小文件在节流下可能只报过 0.0%，结束必须补报一次 100%
        Assert.NotEmpty(reports);
        Assert.True(reports[^1].TotalBytes > 0);
        Assert.Equal(reports[^1].TotalBytes, reports[^1].CompletedBytes);
    }

    [Fact]
    public void Extract_MultiRoot_CreatesFolder()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteZip("multi.zip",
        [
            ("alpha.txt", "a"u8.ToArray()),
            ("beta/info.txt", "b"u8.ToArray()),
        ]);
        string dest = CreateDir("dest_multi");

        using ArchiveSession session = ArchiveSession.Open(path);
        ExtractResult result = session.Extract(new ExtractOptions { DestinationParent = dest });

        Assert.Equal(Path.Combine(dest, "multi"), result.TargetDirectory);
        Assert.Equal(2, result.FilesWritten);
        Assert.True(File.Exists(Path.Combine(dest, "multi", "alpha.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(dest, "multi", "beta", "info.txt")));
    }

    // ---- 图种 ----

    [Fact]
    public void Polyglot_JpegPlusZip_ListsAndExtracts()
    {
        if (!EnsureSevenZip()) return;

        byte[] jpeg = CreateMinimalJpeg();
        byte[] zip = CreateZipBytes(
        [
            ("MyProject/README.md", "readme"u8.ToArray()),
            ("MyProject/src/main.cs", "code"u8.ToArray()),
        ]);
        string path = WriteBytes("photo_with_zip.jpg", [.. jpeg, .. zip]);
        string dest = CreateDir("dest_poly");

        using ArchiveSession session = ArchiveSession.Open(path);

        Assert.Equal(ArchiveKind.Zip, session.Kind);
        Assert.Equal(jpeg.Length, session.Offset); // 偏移 = 载体长度
        Assert.True(session.IsPolyglot);
        Assert.Equal(2, session.Entries.Count);

        ExtractResult result = session.Extract(new ExtractOptions { DestinationParent = dest });

        Assert.Equal(2, result.FilesWritten);
        Assert.Equal("readme", File.ReadAllText(Path.Combine(dest, "MyProject", "README.md")));
        Assert.Equal("code", File.ReadAllText(Path.Combine(dest, "MyProject", "src", "main.cs")));
    }

    // ---- 编码 ----

    [Fact]
    public void ShiftJis_Zip_ExtractsCorrectFileNames()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteZip("sjis.zip",
        [
            ("新しいフォルダ/写真_01.jpg", "jpg"u8.ToArray()),
            ("新しいフォルダ/資料/見積書.pdf", "pdf"u8.ToArray()),
            ("音楽/プレイリスト.txt", "txt"u8.ToArray()),
        ],
        Encoding.GetEncoding(932));
        string dest = CreateDir("dest_sjis");

        using ArchiveSession session = ArchiveSession.Open(path);
        _output.WriteLine($"检测编码：{session.Encoding?.CodePage.ToString() ?? "未检测"}，已应用：{session.AppliedCodePage?.ToString() ?? "否"}");

        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.AlwaysCreateFolder },
        });

        Assert.Equal(3, result.FilesWritten);
        Assert.Equal(0, result.Errors);
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "新しいフォルダ", "写真_01.jpg")));
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "新しいフォルダ", "資料", "見積書.pdf")));
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "音楽", "プレイリスト.txt")));
    }

    // ---- 安全 ----

    [Fact]
    public void ZipSlip_ParentTraversal_IsBlocked()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteZip("slip.zip",
        [
            ("../evil.txt", "evil"u8.ToArray()),
            ("safe.txt", "safe"u8.ToArray()),
        ]);
        string dest = CreateDir("dest_slip");

        using ArchiveSession session = ArchiveSession.Open(path);
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.AlwaysCreateFolder },
        });

        Assert.True(result.ItemsSkipped >= 1);
        Assert.Contains(result.Messages, m => m.Contains("已拦截不安全路径"));

        // 目录外不得出现任何文件
        Assert.False(File.Exists(Path.Combine(dest, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "evil.txt")));
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "safe.txt")));
    }

    // ---- 取消 ----

    [Fact]
    public void Cancel_FromProgressCallback_ThrowsOperationCanceled()
    {
        if (!EnsureSevenZip()) return;

        var entries = new List<(string, byte[])>();
        for (int i = 0; i < 24; i++)
            entries.Add(($"file{i}.bin", RandomNumberGenerator.GetBytes(256 * 1024)));

        string path = WriteZip("big.zip", entries);
        string dest = CreateDir("dest_cancel");

        using var cts = new CancellationTokenSource();
        var progress = new CancelOnFirstReport(cts);

        using ArchiveSession session = ArchiveSession.Open(path);

        Assert.Throws<OperationCanceledException>(() =>
            session.Extract(new ExtractOptions { DestinationParent = dest }, progress, cts.Token));
        Assert.True(progress.Reported);
    }

    // ---- 测试模式 ----

    [Fact]
    public void TestOnly_CreatesNothing()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteZip("test.zip", [("a.txt", "hello"u8.ToArray())]);
        string dest = Path.Combine(_tempDir, "dest_testonly"); // 故意不创建

        using ArchiveSession session = ArchiveSession.Open(path);
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            TestOnly = true,
        });

        Assert.Equal(0, result.FilesWritten);
        Assert.Equal(0, result.Errors);
        Assert.False(Directory.Exists(dest));
    }

    // ---- tar.gz 一步解压 ----

    [Fact]
    public void TarGz_OpensNestedTarInOneStep()
    {
        if (!EnsureSevenZip()) return;

        byte[] tar = CreateTarBytes(
        [
            ("hello.txt", "hello"u8.ToArray()),
            ("dir/nested.txt", "nested"u8.ToArray()),
        ]);
        string path = WriteBytes("nested.tar.gz", Gzip(tar));
        string dest = CreateDir("dest_targz");

        using ArchiveSession session = ArchiveSession.Open(path);

        Assert.Equal(ArchiveKind.Gzip, session.Kind);
        Assert.True(session.HasNestedTar);
        Assert.Equal(2, session.Entries.Count); // Entries 直接是 tar 内容
        Assert.Contains(session.Entries, e => e.Path == "hello.txt");
        Assert.Contains(session.Entries, e => e.Path is "dir/nested.txt" or "dir\\nested.txt");

        ExtractResult result = session.Extract(new ExtractOptions { DestinationParent = dest });

        Assert.Equal(2, result.FilesWritten);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(result.TargetDirectory, "hello.txt")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(result.TargetDirectory, "dir", "nested.txt")));
    }

    [Fact]
    public void PlainGz_ListsSingleEntryWithFallbackName()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("plain.gz", Gzip("hello world"u8.ToArray()));

        using ArchiveSession session = ArchiveSession.Open(path);

        Assert.Equal(ArchiveKind.Gzip, session.Kind);
        Assert.False(session.HasNestedTar);
        Assert.Single(session.Entries);
        Assert.Equal("plain", session.Entries[0].Path); // 压缩包文件名去掉最后一个扩展名
    }

    // ---- 密码 ----

    [Fact]
    public void EncryptedZip_ExtractsWithPassword()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("enc.zip", CreateEncryptedZip("secret.txt", "top secret"u8.ToArray(), "pw123"));
        string dest = CreateDir("dest_pw");

        using ArchiveSession session = ArchiveSession.Open(path, new OpenOptions { Password = "pw123" });
        Assert.Single(session.Entries);
        Assert.True(session.Entries[0].IsEncrypted);

        ExtractResult result = session.Extract(new ExtractOptions { DestinationParent = dest });

        Assert.Equal(1, result.FilesWritten);
        Assert.Equal(0, result.Errors);
        Assert.Equal("top secret", File.ReadAllText(Path.Combine(dest, "secret.txt")));
    }

    [Fact]
    public void EncryptedZip_UsesPasswordProviderAndRemembersIt()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("enc2.zip", CreateEncryptedZip("secret.txt", "hello pw"u8.ToArray(), "pw123"));
        string dest = CreateDir("dest_pw2");

        int calls = 0;
        var options = new OpenOptions
        {
            PasswordProvider = () =>
            {
                calls++;
                return "pw123";
            },
        };

        using ArchiveSession session = ArchiveSession.Open(path, options);
        ExtractResult result = session.Extract(new ExtractOptions { DestinationParent = dest });

        Assert.Equal(1, result.FilesWritten);
        Assert.Equal("hello pw", File.ReadAllText(Path.Combine(dest, "secret.txt")));
        Assert.Equal("pw123", session.Password);
        Assert.Equal(1, calls); // 打开阶段拿到的密码在解压阶段复用，不再重复询问
    }

    [Fact]
    public void EncryptedZip_WrongPassword_ThrowsWrongPasswordException()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("enc3.zip", CreateEncryptedZip("secret.txt", "top secret"u8.ToArray(), "pw123"));
        string dest = CreateDir("dest_pw3");

        using ArchiveSession session = ArchiveSession.Open(path, new OpenOptions { Password = "wrong" });

        Assert.Throws<WrongPasswordException>(() =>
            session.Extract(new ExtractOptions { DestinationParent = dest }));

        // 解密失败的条目不应留下半截文件
        Assert.False(File.Exists(Path.Combine(dest, "secret.txt")));
    }

    [Fact]
    public void EncryptedZip_NoPassword_ThrowsWrongPasswordException()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("enc4.zip", CreateEncryptedZip("secret.txt", "top secret"u8.ToArray(), "pw123"));
        string dest = CreateDir("dest_pw4");

        using ArchiveSession session = ArchiveSession.Open(path);

        Assert.Throws<WrongPasswordException>(() =>
            session.Extract(new ExtractOptions { DestinationParent = dest }));

        // 缺密码导致 7z.dll 中止时，已创建的空文件必须被清理（且句柄已关闭）
        Assert.False(File.Exists(Path.Combine(dest, "secret.txt")));
    }

    // ---- 辅助 ----

    private sealed class CancelOnFirstReport(CancellationTokenSource cts) : IProgress<ExtractProgress>
    {
        public bool Reported { get; private set; }

        public void Report(ExtractProgress value)
        {
            Reported = true;
            cts.Cancel();
        }
    }

    /// <summary>同步收集进度报告（不用 Progress&lt;T&gt;，避免异步投递导致断言时序不确定）。</summary>
    private sealed class CollectingProgress(List<ExtractProgress> target) : IProgress<ExtractProgress>
    {
        public void Report(ExtractProgress value) => target.Add(value);
    }

    private string CreateDir(string name)
    {
        string dir = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string WriteBytes(string name, byte[] data)
    {
        string path = Path.Combine(_tempDir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private string WriteZip(string name, IEnumerable<(string EntryName, byte[] Data)> entries, Encoding? entryNameEncoding = null)
    {
        string path = Path.Combine(_tempDir, name);
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (entryNameEncoding == null)
            {
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
                Fill(zip, entries);
            }
            else
            {
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding);
                Fill(zip, entries);
            }
        }
        return path;
    }

    private static byte[] CreateZipBytes(IEnumerable<(string EntryName, byte[] Data)> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Fill(zip, entries);
        }
        return ms.ToArray();
    }

    private static void Fill(ZipArchive zip, IEnumerable<(string EntryName, byte[] Data)> entries)
    {
        foreach ((string entryName, byte[] data) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
            using Stream s = entry.Open();
            s.Write(data, 0, data.Length);
        }
    }

    /// <summary>最小合法 JPEG：SOI + APP0(JFIF) + EOI，共 22 字节。</summary>
    private static byte[] CreateMinimalJpeg()
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };               // SOI
        bytes.AddRange([0xFF, 0xE0, 0x00, 0x10]);               // APP0，长度 16
        bytes.AddRange(Encoding.ASCII.GetBytes("JFIF\0"));      // 5 字节
        bytes.AddRange([0x01, 0x02, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00]); // 9 字节
        bytes.AddRange([0xFF, 0xD9]);                            // EOI
        return bytes.ToArray();
    }

    /// <summary>手写一个最小 ustar 归档（只含普通文件）。</summary>
    private static byte[] CreateTarBytes(IEnumerable<(string Name, byte[] Data)> entries)
    {
        using var ms = new MemoryStream();
        foreach ((string name, byte[] data) in entries)
        {
            var header = new byte[512];
            Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
            WriteOctal(header, 100, 8, 0x1A4);          // mode 0644
            WriteOctal(header, 108, 8, 0);              // uid
            WriteOctal(header, 116, 8, 0);              // gid
            WriteOctal(header, 124, 12, data.Length);   // size
            WriteOctal(header, 136, 12, 0);             // mtime
            header.AsSpan(148, 8).Fill((byte)' ');      // 校验和字段先填空格
            header[156] = (byte)'0';                    // 普通文件
            Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
            Encoding.ASCII.GetBytes("00").CopyTo(header, 263);

            int sum = 0;
            foreach (byte b in header)
                sum += b;
            Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0')).CopyTo(header, 148);
            header[154] = 0;
            header[155] = (byte)' ';

            ms.Write(header);
            ms.Write(data);
            int pad = (512 - (data.Length % 512)) % 512;
            ms.Write(new byte[pad]);
        }
        ms.Write(new byte[1024]); // 结束标记：两个全零块
        return ms.ToArray();
    }

    private static void WriteOctal(byte[] header, int offset, int length, long value)
    {
        string text = Convert.ToString(value, 8).PadLeft(length - 1, '0');
        Encoding.ASCII.GetBytes(text).CopyTo(header, offset);
        header[offset + length - 1] = 0;
    }

    private static byte[] Gzip(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(data, 0, data.Length);
        }
        return ms.ToArray();
    }

    // ---- 手写 ZipCrypto（PKWARE 传统加密）样本 ----

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint Crc32Update(uint crc, byte b) => (crc >> 8) ^ CrcTable[(crc ^ b) & 0xFF];

    private static uint Crc32Of(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Crc32Update(crc, b);
        return crc ^ 0xFFFFFFFFu;
    }

    private static byte[] ZipCryptoEncrypt(byte[] plain, string password, uint crc)
    {
        uint k0 = 0x12345678, k1 = 0x23456789, k2 = 0x34567890;

        void UpdateKeys(byte c)
        {
            k0 = Crc32Update(k0, c);
            k1 = unchecked((k1 + (k0 & 0xFF)) * 134775813u + 1u);
            k2 = Crc32Update(k2, (byte)(k1 >> 24));
        }

        byte DecryptByte()
        {
            ushort temp = (ushort)(k2 | 2);
            return (byte)(((temp * (temp ^ 1)) >> 8) & 0xFF);
        }

        foreach (char ch in password)
            UpdateKeys((byte)ch);

        byte[] header = RandomNumberGenerator.GetBytes(12);
        header[11] = (byte)(crc >> 24); // 7-Zip 用它校验密码是否正确

        byte[] input = new byte[12 + plain.Length];
        header.CopyTo(input, 0);
        plain.CopyTo(input, 12);

        var output = new byte[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            output[i] = (byte)(input[i] ^ DecryptByte());
            UpdateKeys(input[i]);
        }
        return output;
    }

    /// <summary>生成一个单条目、store 方式、传统加密的 ZIP。</summary>
    private static byte[] CreateEncryptedZip(string entryName, byte[] data, string password)
    {
        byte[] nameBytes = Encoding.ASCII.GetBytes(entryName);
        uint crc = Crc32Of(data);
        byte[] encrypted = ZipCryptoEncrypt(data, password, crc);

        using var ms = new MemoryStream();

        var lfh = new byte[30];
        PutUInt32(lfh, 0, 0x04034b50);
        PutUInt16(lfh, 4, 20);            // version needed
        PutUInt16(lfh, 6, 0x0001);        // 通用标志：bit0 = 加密
        PutUInt16(lfh, 8, 0);             // method = store
        PutUInt16(lfh, 10, 0);            // 时间
        PutUInt16(lfh, 12, 0x0021);       // 日期 1980-01-01
        PutUInt32(lfh, 14, crc);
        PutUInt32(lfh, 18, (uint)encrypted.Length);
        PutUInt32(lfh, 22, (uint)data.Length);
        PutUInt16(lfh, 26, (ushort)nameBytes.Length);
        PutUInt16(lfh, 28, 0);
        ms.Write(lfh);
        ms.Write(nameBytes);
        ms.Write(encrypted);

        long cdOffset = ms.Position;
        var cdh = new byte[46];
        PutUInt32(cdh, 0, 0x02014b50);
        PutUInt16(cdh, 4, 20);            // version made by
        PutUInt16(cdh, 6, 20);            // version needed
        PutUInt16(cdh, 8, 0x0001);        // 加密
        PutUInt16(cdh, 10, 0);            // store
        PutUInt16(cdh, 12, 0);
        PutUInt16(cdh, 14, 0x0021);
        PutUInt32(cdh, 16, crc);
        PutUInt32(cdh, 20, (uint)encrypted.Length);
        PutUInt32(cdh, 24, (uint)data.Length);
        PutUInt16(cdh, 28, (ushort)nameBytes.Length);
        PutUInt32(cdh, 42, 0);            // 本地头偏移
        ms.Write(cdh);
        ms.Write(nameBytes);
        long cdSize = ms.Position - cdOffset;

        var eocd = new byte[22];
        PutUInt32(eocd, 0, 0x06054b50);
        PutUInt16(eocd, 8, 1);            // 本盘条目数
        PutUInt16(eocd, 10, 1);           // 总条目数
        PutUInt32(eocd, 12, (uint)cdSize);
        PutUInt32(eocd, 16, (uint)cdOffset);
        ms.Write(eocd);

        return ms.ToArray();
    }

    private static void PutUInt16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }

    private static void PutUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    // ---- 审查修复回归测试 ----

    [Fact]
    public void OverwriteMode_PreservesOriginalFileWhenExtractFails()
    {
        if (!EnsureSevenZip()) return;

        // 构造一个加密 zip，但提供错误密码导致解压失败
        string path = WriteBytes("fail_overwrite.zip", CreateEncryptedZip("data.txt", "new content"u8.ToArray(), "right"));
        string dest = CreateDir("dest_atomic_overwrite");
        string existingFile = Path.Combine(dest, "data.txt");
        File.WriteAllText(existingFile, "original content");

        using ArchiveSession session = ArchiveSession.Open(path, new OpenOptions { Password = "wrong" });
        Assert.Throws<WrongPasswordException>(() => session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.NeverCreateFolder },
            Overwrite = OverwriteMode.Overwrite,
        }));

        // 原文件必须完好无损
        Assert.Equal("original content", File.ReadAllText(existingFile));
        Assert.Empty(Directory.GetFiles(dest, ".~justzip-*.tmp"));
    }

    [Fact]
    public void TarWithSymlink_SkipsSymlinkAndDoesNotWriteFile()
    {
        if (!EnsureSevenZip()) return;

        using var ms = new MemoryStream();
        using (var writer = new System.Formats.Tar.TarWriter(ms, leaveOpen: true))
        {
            var regular = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "normal.txt")
            {
                DataStream = new MemoryStream("ok"u8.ToArray())
            };
            writer.WriteEntry(regular);

            var symlink = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.SymbolicLink, "evil_link.txt")
            {
                LinkName = "../../etc/passwd"
            };
            writer.WriteEntry(symlink);
        }

        string path = WriteBytes("symlink.tar", ms.ToArray());
        string dest = CreateDir("dest_symlink");

        using ArchiveSession session = ArchiveSession.Open(path);
        Assert.Contains(session.Entries, e => e.Path == "evil_link.txt" && e.IsLink);

        ExtractResult result = session.Extract(new ExtractOptions { DestinationParent = dest });
        Assert.Equal(1, result.FilesWritten);
        Assert.Equal(1, result.ItemsSkipped);
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "normal.txt")));
        Assert.False(File.Exists(Path.Combine(result.TargetDirectory, "evil_link.txt")));
    }

    [Fact]
    public void PasswordProviderThrows_WrapsInJustZipException()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("enc_provider_err.zip", CreateEncryptedZip("secret.txt", "top secret"u8.ToArray(), "pw123"));
        string dest = CreateDir("dest_pw_err");

        using ArchiveSession session = ArchiveSession.Open(path, new OpenOptions
        {
            PasswordProvider = () => throw new InvalidOperationException("UI cancelled")
        });

        var ex = Assert.Throws<JustZipException>(() => session.Extract(new ExtractOptions { DestinationParent = dest }));
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public void AskOverwrite_ReturningOverwrite_ReplacesOriginalFile()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("ask_overwrite.zip", CreateZipBytes([("data.txt", "new content"u8.ToArray()), ("other.txt", "x"u8.ToArray())]));
        string dest = CreateDir("dest_ask_overwrite");
        string existingFile = Path.Combine(dest, "data.txt");
        File.WriteAllText(existingFile, "old content");

        bool askCalled = false;
        using ArchiveSession session = ArchiveSession.Open(path);
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.NeverCreateFolder },
            Overwrite = OverwriteMode.Ask,
            AskOverwrite = p => { askCalled = true; return OverwriteDecision.Overwrite; },
        });

        Assert.True(askCalled);
        Assert.Equal(2, result.FilesWritten);
        Assert.Equal(0, result.Errors);
        Assert.Equal("new content", File.ReadAllText(existingFile));
    }

    [Fact]
    public void SpillToTempStream_ValidatesLimitSpillsAndDisposes()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JustZip.Core.Streams.SpillToTempStream(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JustZip.Core.Streams.SpillToTempStream(-1));

        var s = new JustZip.Core.Streams.SpillToTempStream(memoryLimit: 16);
        byte[] payload = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"u8.ToArray();
        s.Write(payload);
        s.Position = 0;
        byte[] readBack = new byte[payload.Length];
        int n = s.Read(readBack, 0, readBack.Length);
        Assert.Equal(payload.Length, n);
        Assert.Equal(payload, readBack);

        s.Dispose();
        Assert.Throws<ObjectDisposedException>(() => s.Read(readBack, 0, 1));
        Assert.Throws<ObjectDisposedException>(() => s.Write(payload));
        Assert.Throws<ObjectDisposedException>(() => s.Seek(0, SeekOrigin.Begin));
    }

    [Fact]
    public void TestOnly_EncryptedZipWithRightPassword_Succeeds()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("testonly_enc.zip", CreateEncryptedZip("secret.txt", "top secret"u8.ToArray(), "pw123"));
        string dest = CreateDir("dest_testonly_enc");

        using ArchiveSession session = ArchiveSession.Open(path, new OpenOptions { Password = "pw123" });
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            TestOnly = true,
        });

        Assert.Equal(0, result.FilesWritten);
        Assert.Equal(0, result.Errors);
    }

    [Fact]
    public void Indices_ExtractsOnlySelectedEntries()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("indices.zip", CreateZipBytes(
        [
            ("a.txt", "A"u8.ToArray()),
            ("b.txt", "B"u8.ToArray()),
            ("c.txt", "C"u8.ToArray()),
        ]));
        string dest = CreateDir("dest_indices");

        using ArchiveSession session = ArchiveSession.Open(path);
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            Indices = [2, 0, 2], // 乱序+重复
        });

        Assert.Equal(2, result.FilesWritten);
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "a.txt")));
        Assert.False(File.Exists(Path.Combine(result.TargetDirectory, "b.txt")));
        Assert.True(File.Exists(Path.Combine(result.TargetDirectory, "c.txt")));
    }

    [Fact]
    public void StripPathPrefix_StripsPrefixAndSkipsNonMatching()
    {
        if (!EnsureSevenZip()) return;

        string path = WriteBytes("strip.zip", CreateZipBytes(
        [
            ("a/b/c.txt", "inside"u8.ToArray()),
            ("other/d.txt", "outside"u8.ToArray()),
        ]));
        string dest = CreateDir("dest_strip");

        using ArchiveSession session = ArchiveSession.Open(path);
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = dest,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.NeverCreateFolder },
            StripPathPrefix = "a/",
        });

        Assert.Equal(1, result.FilesWritten);
        Assert.Equal(1, result.ItemsSkipped);
        Assert.Equal("inside", File.ReadAllText(Path.Combine(result.TargetDirectory, "b", "c.txt")));
        Assert.False(File.Exists(Path.Combine(result.TargetDirectory, "other", "d.txt")));
    }
}
