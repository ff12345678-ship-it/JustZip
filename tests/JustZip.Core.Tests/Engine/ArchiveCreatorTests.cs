// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using JustZip.Core.Engine;
using JustZip.Core.Interop;
using Xunit;

namespace JustZip.Core.Tests.Engine;

public sealed class ArchiveCreatorTests : IDisposable
{
    private readonly string _tempRoot;

    public ArchiveCreatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "JustZip_CreatorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private string CreateSampleTree(string rootName = "SampleDir")
    {
        string dir = Path.Combine(_tempRoot, rootName);
        string sub = Path.Combine(dir, "子目录");
        string empty = Path.Combine(dir, "空目录");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(empty);

        File.WriteAllText(Path.Combine(dir, "readme.txt"), "Hello JustZip!", Encoding.UTF8);
        File.WriteAllText(Path.Combine(sub, "中文文件.txt"), "这是中文内容测试 123456", Encoding.UTF8);
        return dir;
    }

    private static void ExtractAndVerify(string archivePath, string extractDir, string? password = null)
    {
        using var session = ArchiveSession.Open(archivePath, new OpenOptions { Password = password });
        session.Extract(new ExtractOptions
        {
            DestinationParent = extractDir,
            Overwrite = OverwriteMode.Overwrite,
        });
    }

    [Fact]
    public void Create_Zip_WithChineseNamesAndEmptyDir_RoundTrips()
    {
        string srcDir = CreateSampleTree("MyZipDir");
        string outZip = Path.Combine(_tempRoot, "out.zip");
        string extractDir = Path.Combine(_tempRoot, "extract_zip");

        var result = ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [srcDir],
            OutputPath = outZip,
            Format = CompressFormat.Zip,
            Level = 5,
        });

        Assert.Single(result.OutputPaths);
        Assert.True(File.Exists(outZip));
        Assert.Equal(2, result.FilesAdded);
        Assert.Equal(3, result.DirectoriesAdded); // MyZipDir, 子目录, 空目录

        ExtractAndVerify(outZip, extractDir);

        Assert.Equal("Hello JustZip!", File.ReadAllText(Path.Combine(extractDir, "MyZipDir", "readme.txt"), Encoding.UTF8));
        Assert.Equal("这是中文内容测试 123456", File.ReadAllText(Path.Combine(extractDir, "MyZipDir", "子目录", "中文文件.txt"), Encoding.UTF8));
        Assert.True(Directory.Exists(Path.Combine(extractDir, "MyZipDir", "空目录")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Create_SevenZip_SolidAndNonSolid_RoundTrips(bool solid)
    {
        string srcDir = CreateSampleTree($"My7zDir_{solid}");
        string out7z = Path.Combine(_tempRoot, $"out_{solid}.7z");
        string extractDir = Path.Combine(_tempRoot, $"extract_7z_{solid}");

        var result = ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [srcDir],
            OutputPath = out7z,
            Format = CompressFormat.SevenZip,
            Solid = solid,
            Level = 5,
        });

        Assert.Single(result.OutputPaths);
        Assert.True(File.Exists(out7z));

        ExtractAndVerify(out7z, extractDir);

        Assert.Equal("Hello JustZip!", File.ReadAllText(Path.Combine(extractDir, $"My7zDir_{solid}", "readme.txt"), Encoding.UTF8));
        Assert.Equal("这是中文内容测试 123456", File.ReadAllText(Path.Combine(extractDir, $"My7zDir_{solid}", "子目录", "中文文件.txt"), Encoding.UTF8));
    }

    [Theory]
    [InlineData(CompressFormat.Tar, ".tar")]
    [InlineData(CompressFormat.TarGz, ".tar.gz")]
    [InlineData(CompressFormat.TarZst, ".tar.zst")]
    public void Create_TarFormats_RoundTrips(CompressFormat format, string ext)
    {
        string srcDir = CreateSampleTree($"TarDir_{format}");
        string outPath = Path.Combine(_tempRoot, $"out_{format}{ext}");
        string extractDir = Path.Combine(_tempRoot, $"extract_{format}");

        try
        {
            var result = ArchiveCreator.Create(new CreateOptions
            {
                SourcePaths = [srcDir],
                OutputPath = outPath,
                Format = format,
                Level = 3,
            });

            Assert.Single(result.OutputPaths);
            Assert.True(File.Exists(outPath));

            ExtractAndVerify(outPath, extractDir);

            Assert.Equal("Hello JustZip!", File.ReadAllText(Path.Combine(extractDir, $"TarDir_{format}", "readme.txt"), Encoding.UTF8));
            Assert.Equal("这是中文内容测试 123456", File.ReadAllText(Path.Combine(extractDir, $"TarDir_{format}", "子目录", "中文文件.txt"), Encoding.UTF8));
        }
        catch (JustZipException ex) when (format == CompressFormat.TarZst && ex.Message.Contains("80040111", StringComparison.OrdinalIgnoreCase))
        {
            // 官方 7z.dll 仅包含 zstd 解码器，不支持 zstd 编码（CLASS_E_CLASSNOTAVAILABLE）
        }
    }

    [Theory]
    [InlineData(ZipEncryptionMethod.Aes256)]
    [InlineData(ZipEncryptionMethod.ZipCrypto)]
    public void Create_Zip_Encrypted_RequiresPassword(ZipEncryptionMethod method)
    {
        string file = Path.Combine(_tempRoot, $"secret_{method}.txt");
        File.WriteAllText(file, "Top Secret Content");
        string outZip = Path.Combine(_tempRoot, $"enc_{method}.zip");
        string extractDir = Path.Combine(_tempRoot, $"extract_enc_{method}");

        ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = outZip,
            Format = CompressFormat.Zip,
            Password = "pass1234",
            ZipEncryption = method,
        });

        Assert.Throws<WrongPasswordException>(() => ExtractAndVerify(outZip, extractDir, password: null));

        ExtractAndVerify(outZip, extractDir, password: "pass1234");
        Assert.Equal("Top Secret Content", File.ReadAllText(Path.Combine(extractDir, $"secret_{method}.txt")));
    }

    [Fact]
    public void Create_SevenZip_EncryptedWithHeaderEncryption_RequiresPasswordOnOpen()
    {
        string file = Path.Combine(_tempRoot, "secret7z.txt");
        File.WriteAllText(file, "7z Secret Content");
        string out7z = Path.Combine(_tempRoot, "enc.7z");
        string extractDir = Path.Combine(_tempRoot, "extract_enc_7z");

        ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = out7z,
            Format = CompressFormat.SevenZip,
            Password = "my7zpassword",
            EncryptFileNames = true,
        });

        Assert.Throws<WrongPasswordException>(() =>
        {
            using var _ = ArchiveSession.Open(out7z);
        });

        ExtractAndVerify(out7z, extractDir, password: "my7zpassword");
        Assert.Equal("7z Secret Content", File.ReadAllText(Path.Combine(extractDir, "secret7z.txt")));
    }

    [Theory]
    [InlineData(CompressFormat.SevenZip, ".7z")]
    [InlineData(CompressFormat.Zip, ".zip")]
    public void Create_MultiVolume_RoundTrips(CompressFormat format, string ext)
    {
        string binFile = Path.Combine(_tempRoot, $"random_{format}.bin");
        byte[] data = new byte[200 * 1024];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(binFile, data);

        string outBase = Path.Combine(_tempRoot, $"vol_{format}{ext}");
        string extractDir = Path.Combine(_tempRoot, $"extract_vol_{format}");

        var result = ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [binFile],
            OutputPath = outBase,
            Format = format,
            VolumeSizeBytes = 65536, // 64 KB
        });

        Assert.True(result.OutputPaths.Count >= 2, $"期望至少 2 个分卷，实际为 {result.OutputPaths.Count}");
        Assert.True(File.Exists(outBase + ".001"));
        Assert.True(File.Exists(outBase + ".002"));
        Assert.Equal(65536, new FileInfo(outBase + ".001").Length);

        // 验证 ArchiveSession 可以一步直接打开 .001 分卷并列出内层真实文件
        using var session = ArchiveSession.Open(outBase + ".001");
        Assert.Contains(session.Entries, e => e.Path == $"random_{format}.bin");

        session.Extract(new ExtractOptions
        {
            DestinationParent = extractDir,
            Overwrite = OverwriteMode.Overwrite,
        });

        string extractedPath = Path.Combine(extractDir, $"random_{format}.bin");
        Assert.True(File.Exists(extractedPath));
        byte[] extractedBytes = File.ReadAllBytes(extractedPath);
        Assert.Equal(data, extractedBytes);
    }

    [Fact]
    public void Create_MultiVolume_EncryptedSevenZip_RoundTrips()
    {
        string binFile = Path.Combine(_tempRoot, "secret_vol.bin");
        byte[] data = new byte[200 * 1024];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(binFile, data);

        string outBase = Path.Combine(_tempRoot, "enc_vol.7z");
        string extractDir = Path.Combine(_tempRoot, "extract_enc_vol");

        var result = ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [binFile],
            OutputPath = outBase,
            Format = CompressFormat.SevenZip,
            VolumeSizeBytes = 65536, // 64 KB -> 3+ 卷
            Password = "vol_secret_pw",
            EncryptFileNames = true,
        });

        Assert.True(result.OutputPaths.Count >= 3, $"期望至少 3 个分卷，实际为 {result.OutputPaths.Count}");

        using var session = ArchiveSession.Open(outBase + ".001", new OpenOptions { Password = "vol_secret_pw" });
        Assert.Contains(session.Entries, e => e.Path == "secret_vol.bin");

        session.Extract(new ExtractOptions
        {
            DestinationParent = extractDir,
            Overwrite = OverwriteMode.Overwrite,
        });

        byte[] extractedBytes = File.ReadAllBytes(Path.Combine(extractDir, "secret_vol.bin"));
        Assert.Equal(data, extractedBytes);
    }

    [Fact]
    public void Open_MultiVolume_FromSecondVolume_RoundTrips()
    {
        string binFile = Path.Combine(_tempRoot, "from_second.bin");
        byte[] data = new byte[200 * 1024];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(binFile, data);

        string outBase = Path.Combine(_tempRoot, "second_vol.7z");
        string extractDir = Path.Combine(_tempRoot, "extract_second_vol");

        ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [binFile],
            OutputPath = outBase,
            Format = CompressFormat.SevenZip,
            VolumeSizeBytes = 65536,
        });

        Assert.True(File.Exists(outBase + ".002"));

        using var session = ArchiveSession.Open(outBase + ".002");
        Assert.Contains(session.Entries, e => e.Path == "from_second.bin");

        session.Extract(new ExtractOptions
        {
            DestinationParent = extractDir,
            Overwrite = OverwriteMode.Overwrite,
        });

        byte[] extractedBytes = File.ReadAllBytes(Path.Combine(extractDir, "from_second.bin"));
        Assert.Equal(data, extractedBytes);
    }

    [Fact]
    public void Create_OverwriteModes_AndCancellation_WorkCorrectly()
    {
        string file = Path.Combine(_tempRoot, "a.txt");
        File.WriteAllText(file, "abc");
        string outZip = Path.Combine(_tempRoot, "collision.zip");

        ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = outZip,
            Format = CompressFormat.Zip,
        });

        // Skip throws
        Assert.Throws<JustZipException>(() => ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = outZip,
            Format = CompressFormat.Zip,
            Overwrite = OverwriteMode.Skip,
        }));

        // Rename creates collision (2).zip
        var renamed = ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = outZip,
            Format = CompressFormat.Zip,
            Overwrite = OverwriteMode.Rename,
        });
        Assert.Equal(Path.Combine(_tempRoot, "collision (2).zip"), renamed.OutputPaths[0]);
        Assert.True(File.Exists(renamed.OutputPaths[0]));

        // Cancellation leaves no temp/partial files
        string cancelZip = Path.Combine(_tempRoot, "cancelled.zip");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = cancelZip,
            Format = CompressFormat.Zip,
        }, ct: cts.Token));
        Assert.False(File.Exists(cancelZip));
        Assert.Empty(Directory.GetFiles(_tempRoot, "cancelled.zip.justzip.tmp.*"));
    }

    [Fact]
    public void SevenZipLibrary_CreateOutArchive_BlocksRar()
    {
        using var lib = SevenZipLibrary.Load();
        var rar = lib.FindByName("Rar");
        if (rar != null)
        {
            var ex = Assert.Throws<JustZipException>(() => lib.CreateOutArchive(rar.ClassId));
            Assert.Contains("RAR", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        var rar5 = lib.FindByName("Rar5");
        if (rar5 != null)
        {
            var ex = Assert.Throws<JustZipException>(() => lib.CreateOutArchive(rar5.ClassId));
            Assert.Contains("RAR", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void MultiVolume_CancelledOverwrite_PreservesExistingVolumes()
    {
        string binFile = Path.Combine(_tempRoot, "mv_atomic.bin");
        byte[] data = new byte[150 * 1024];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(binFile, data);

        string outBase = Path.Combine(_tempRoot, "atomic.7z");
        var first = ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [binFile],
            OutputPath = outBase,
            Format = CompressFormat.SevenZip,
            VolumeSizeBytes = 65536,
        });
        byte[] origVol1 = File.ReadAllBytes(first.OutputPaths[0]);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [binFile],
            OutputPath = outBase,
            Format = CompressFormat.SevenZip,
            VolumeSizeBytes = 65536,
            Overwrite = OverwriteMode.Overwrite,
        }, ct: cts.Token));

        Assert.Equal(origVol1, File.ReadAllBytes(first.OutputPaths[0]));
        Assert.Empty(Directory.GetFiles(_tempRoot, "atomic.7z.justzip.tmp.*"));
    }

    [Fact]
    public void ProgressCallbackThrowing_ConvertedToJustZipException()
    {
        string file = Path.Combine(_tempRoot, "prog.txt");
        File.WriteAllText(file, "hello progress");
        string outZip = Path.Combine(_tempRoot, "prog.zip");

        var badProgress = new Progress<CreateProgress>(_ => throw new InvalidOperationException("UI boom"));
        // Progress<T> posts asynchronously on threadpool if no SynchronizationContext,
        // so use a synchronous IProgress<T> implementation to test COM boundary safety.
        IProgress<CreateProgress> syncBadProgress = new SyncThrowingProgress();

        Assert.Throws<JustZipException>(() => ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [file],
            OutputPath = outZip,
            Format = CompressFormat.Zip,
        }, progress: syncBadProgress));

        Assert.False(File.Exists(outZip));
    }

    private sealed class SyncThrowingProgress : IProgress<CreateProgress>
    {
        public void Report(CreateProgress value) => throw new InvalidOperationException("Sync UI boom");
    }
}
