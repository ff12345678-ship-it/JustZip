// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using JustZip.Core.Engine;
using JustZip.Core.Extraction;
using Xunit;

namespace JustZip.Core.Tests.Engine;

public sealed class ExtractConflictTests
{
    [Fact]
    public void DirectoryConflictWithExistingFile_RespectsOverwriteMode()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"justzip-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string zipPath = Path.Combine(tempRoot, "dir-conflict.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                // 文件排在目录条目之前，另有第二个根条目，避免规划阶段直接给单根目录改名
                using (var writer = new StreamWriter(zip.CreateEntry("sub/hello.txt").Open()))
                    writer.Write("world");
                zip.CreateEntry("sub/");
                using (var writer = new StreamWriter(zip.CreateEntry("other.txt").Open()))
                    writer.Write("other");
            }

            // 1. Rename：目录换名为 sub (2)，子项落入 sub (2)/hello.txt
            string outRename = Path.Combine(tempRoot, "out-rename");
            Directory.CreateDirectory(outRename);
            File.WriteAllText(Path.Combine(outRename, "sub"), "existing-file");

            using (var session = ArchiveSession.Open(zipPath))
            {
                var res = session.Extract(new ExtractOptions
                {
                    DestinationParent = outRename,
                    Smart = Here(),
                    Overwrite = OverwriteMode.Rename,
                });
                Assert.Equal(0, res.Errors);
            }

            Assert.Equal("existing-file", File.ReadAllText(Path.Combine(outRename, "sub")));
            Assert.Equal("world", File.ReadAllText(Path.Combine(outRename, "sub (2)", "hello.txt")));

            // 2. Skip：不中止，保留原文件
            string outSkip = Path.Combine(tempRoot, "out-skip");
            Directory.CreateDirectory(outSkip);
            File.WriteAllText(Path.Combine(outSkip, "sub"), "existing-file");

            using (var session = ArchiveSession.Open(zipPath))
            {
                var res = session.Extract(new ExtractOptions
                {
                    DestinationParent = outSkip,
                    Smart = Here(),
                    Overwrite = OverwriteMode.Skip,
                });
                Assert.Equal(0, res.Errors);
                Assert.True(res.ItemsSkipped >= 1);
            }

            Assert.Equal("existing-file", File.ReadAllText(Path.Combine(outSkip, "sub")));

            // 3. Overwrite：不删除原文件，内容落到改名后的目录
            string outOverwrite = Path.Combine(tempRoot, "out-overwrite");
            Directory.CreateDirectory(outOverwrite);
            File.WriteAllText(Path.Combine(outOverwrite, "sub"), "existing-file");

            using (var session = ArchiveSession.Open(zipPath))
            {
                var res = session.Extract(new ExtractOptions
                {
                    DestinationParent = outOverwrite,
                    Smart = Here(),
                    Overwrite = OverwriteMode.Overwrite,
                });
                Assert.Equal(0, res.Errors);
            }

            Assert.Equal("existing-file", File.ReadAllText(Path.Combine(outOverwrite, "sub")));
            Assert.Equal("world", File.ReadAllText(Path.Combine(outOverwrite, "sub (2)", "hello.txt")));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void RenameMode_MultipleCollisions_DoesNotDoubleSuffix()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"justzip-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string zipPath = Path.Combine(tempRoot, "rename.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("a.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("new-content");
            }

            string outDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "a.txt"), "0");
            File.WriteAllText(Path.Combine(outDir, "a (2).txt"), "2");
            File.WriteAllText(Path.Combine(outDir, "a (3).txt"), "3");

            using (var session = ArchiveSession.Open(zipPath))
            {
                var res = session.Extract(new ExtractOptions
                {
                    DestinationParent = outDir,
                    Overwrite = OverwriteMode.Rename,
                });
                Assert.Equal(0, res.Errors);
                Assert.Equal(1, res.FilesWritten);
            }

            Assert.True(File.Exists(Path.Combine(outDir, "a (4).txt")));
            Assert.False(File.Exists(Path.Combine(outDir, "a (2) (2).txt")));
            Assert.Equal("new-content", File.ReadAllText(Path.Combine(outDir, "a (4).txt")));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    [Fact]
    public void BlockedDirectory_RenameAvoidsArchivePaths_AndAsksWithTrailingSeparator()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"justzip-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string zipPath = Path.Combine(tempRoot, "merge.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("sub/hello.txt").Open()))
                    writer.Write("a");
                using (var writer = new StreamWriter(zip.CreateEntry("sub (2)/independent.txt").Open()))
                    writer.Write("b");
            }

            string outDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "sub"), "existing-file");

            var asked = new List<string>();
            using (var session = ArchiveSession.Open(zipPath))
            {
                var res = session.Extract(new ExtractOptions
                {
                    DestinationParent = outDir,
                    Smart = Here(),
                    Overwrite = OverwriteMode.Ask,
                    AskOverwrite = p => { asked.Add(p); return OverwriteDecision.Rename; },
                });
                Assert.Equal(0, res.Errors);
            }

            Assert.Equal(Path.Combine(outDir, "sub") + Path.DirectorySeparatorChar, Assert.Single(asked));
            Assert.Equal("a", File.ReadAllText(Path.Combine(outDir, "sub (3)", "hello.txt")));
            Assert.Equal("b", File.ReadAllText(Path.Combine(outDir, "sub (2)", "independent.txt")));
            Assert.False(File.Exists(Path.Combine(outDir, "sub (2)", "hello.txt")));
        }
        finally
        {
            TryDeleteDir(tempRoot);
        }
    }

    private static SmartExtractOptions Here() => new() { Mode = SmartExtractMode.NeverCreateFolder };

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
