// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using JustZip.Core.Engine;
using JustZip.Core.Passwords;
using Xunit;

namespace JustZip.Core.Tests.Passwords;

public sealed class ReviewFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jz-review-" + Guid.NewGuid().ToString("N"));

    public ReviewFixTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Update_KeepsChangesMadeByOtherInstances()
    {
        string path = Path.Combine(_dir, "book.dat");
        PasswordBook.Update(b => b.Add("first"), path);
        PasswordBook stale = PasswordBook.Load(path);

        PasswordBook.Update(b => b.Add("second"), path);
        PasswordBook.Update(b => b.MarkUsed("first"), path);

        Assert.Single(stale.Entries);
        Assert.Equal(["first", "second"], PasswordBook.Load(path).Entries.Select(e => e.Password));
    }

    [Fact]
    public void MaxFileBytes_SkipsOversizedEntry()
    {
        string zip = Path.Combine(_dir, "a.zip");
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (Stream s = archive.CreateEntry("big.txt").Open())
                s.Write(new byte[4096]);
            using (Stream s = archive.CreateEntry("small.txt").Open())
                s.Write(new byte[10]);
        }

        string output = Path.Combine(_dir, "out");
        using ArchiveSession session = ArchiveSession.Open(zip);
        ExtractResult result = session.Extract(new ExtractOptions
        {
            DestinationParent = output,
            Smart = new SmartExtractOptions { Mode = SmartExtractMode.NeverCreateFolder },
            MaxFileBytes = 100,
        });

        Assert.Equal(1, result.FilesWritten);
        Assert.Equal(1, result.ItemsSkipped);
        Assert.False(File.Exists(Path.Combine(output, "big.txt")));
        Assert.True(File.Exists(Path.Combine(output, "small.txt")));
    }
}
