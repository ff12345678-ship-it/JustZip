// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using JustZip.Core.Engine;
using Xunit;

namespace JustZip.Core.Tests.Engine;

/// <summary>后台并行提交后，重名处理、时间、属性与来源标记仍应和串行解压一致。</summary>
public sealed class ParallelCommitTests : IDisposable
{
    // ZIP 只存本地时间，7z.dll 按当前时差换算；取与今天同在标准时或夏令时的日期，避免差 1 小时
    private static readonly DateTime Stamp = new(2020, DateTime.Today.Month, 6, 7, 8, 10, DateTimeKind.Local);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jz-commit-" + Guid.NewGuid().ToString("N"));

    public ParallelCommitTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string MakeZip(params (string Name, string Content, int Attributes)[] entries)
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content, attributes) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name);
            entry.LastWriteTime = Stamp;
            entry.ExternalAttributes = attributes;
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
        return path;
    }

    private static ExtractResult Extract(string zip, string output, OverwriteMode overwrite = OverwriteMode.Rename)
    {
        using ArchiveSession session = ArchiveSession.Open(zip);
        return session.Extract(new ExtractOptions
        {
            DestinationParent = output,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.NeverCreateFolder },
            Overwrite = overwrite,
        });
    }

    [Theory]
    [InlineData(OverwriteMode.Rename, 3, "first")]
    [InlineData(OverwriteMode.Overwrite, 1, "third")]
    [InlineData(OverwriteMode.Skip, 1, "first")]
    public void DuplicateNames_BehaveLikeSequentialExtraction(OverwriteMode mode, int expectedFiles, string expectedContent)
    {
        string zip = MakeZip(("a.txt", "first", 0), ("a.txt", "second", 0), ("A.TXT", "third", 0));
        string output = Path.Combine(_dir, "dup-" + mode);

        ExtractResult result = Extract(zip, output, mode);

        Assert.Equal(0, result.Errors);
        Assert.Equal(expectedFiles, Directory.GetFiles(output).Length);
        if (mode == OverwriteMode.Rename)
        {
            Assert.Equal("second", File.ReadAllText(Path.Combine(output, "a (2).txt")));
            Assert.Equal("third", File.ReadAllText(Path.Combine(output, "a (3).txt")));
        }
        Assert.Equal(expectedContent, File.ReadAllText(Path.Combine(output, "a.txt")));
    }

    [Fact]
    public void ManySmallFiles_AllWrittenWithTimestamps()
    {
        string zip = MakeZip(Enumerable.Range(0, 500).Select(i => ($"d{i % 7}/f{i}.txt", $"content-{i}", 0x20)).ToArray());
        string output = Path.Combine(_dir, "many");

        ExtractResult result = Extract(zip, output);

        Assert.Equal(500, result.FilesWritten);
        Assert.Equal(0, result.Errors);
        for (int i = 0; i < 500; i++)
        {
            string file = Path.Combine(output, $"d{i % 7}", $"f{i}.txt");
            Assert.Equal($"content-{i}", File.ReadAllText(file));
            Assert.Equal(Stamp, File.GetLastWriteTime(file));
        }
        Assert.Empty(Directory.GetFiles(output, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void ReadOnlyEntry_KeepsOriginMarkTimeAndAttribute()
    {
        string zip = MakeZip(("ro.txt", "x", 0x1 | 0x20));
        File.WriteAllText(zip + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        string output = Path.Combine(_dir, "ro");

        Extract(zip, output);

        string file = Path.Combine(output, "ro.txt");
        Assert.Contains("ZoneId=3", File.ReadAllText(file + ":Zone.Identifier"));
        Assert.Equal(Stamp, File.GetLastWriteTime(file));
        Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
    }
}
