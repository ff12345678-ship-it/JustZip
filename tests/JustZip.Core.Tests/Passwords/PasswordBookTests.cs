// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using JustZip.Core.Passwords;
using Xunit;

namespace JustZip.Core.Tests.Passwords;

public sealed class PasswordBookTests : IDisposable
{
    private readonly string _tempRoot;

    public PasswordBookTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "JustZip_PwBookTests_" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Load_NonExistentFile_ReturnsEmptyBook()
    {
        string path = Path.Combine(_tempRoot, "missing.dat");
        var book = PasswordBook.Load(path);
        Assert.Empty(book.Entries);
    }

    [Fact]
    public void SaveAndLoad_RoundTrips_AndDoesNotContainPlaintext()
    {
        string path = Path.Combine(_tempRoot, "sub", "passwords.dat");
        var book = PasswordBook.Load(path);
        book.Add("SecretPass123!", "work archive");
        book.Add("AnotherPass", null);
        book.MarkUsed("SecretPass123!");
        book.Save();

        Assert.True(File.Exists(path));
        byte[] raw = File.ReadAllBytes(path);
        string rawAscii = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("SecretPass123!", rawAscii, StringComparison.Ordinal);
        Assert.DoesNotContain("AnotherPass", rawAscii, StringComparison.Ordinal);

        var loaded = PasswordBook.Load(path);
        Assert.Equal(2, loaded.Entries.Count);
        Assert.Equal("SecretPass123!", loaded.Entries[0].Password);
        Assert.Equal("work archive", loaded.Entries[0].Note);
        Assert.NotNull(loaded.Entries[0].LastUsedUtc);
        Assert.Equal("AnotherPass", loaded.Entries[1].Password);
        Assert.Null(loaded.Entries[1].Note);
        Assert.Null(loaded.Entries[1].LastUsedUtc);
    }

    [Fact]
    public void Load_CorruptFile_ReturnsEmpty_AndSaveCreatesBak()
    {
        string path = Path.Combine(_tempRoot, "corrupt.dat");
        byte[] garbage = "not-valid-dpapi-data"u8.ToArray();
        File.WriteAllBytes(path, garbage);

        var book = PasswordBook.Load(path);
        Assert.Empty(book.Entries);

        book.Add("NewPass");
        book.Save();

        string bakPath = path + ".bak";
        Assert.True(File.Exists(bakPath));
        Assert.Equal(garbage, File.ReadAllBytes(bakPath));

        var reloaded = PasswordBook.Load(path);
        Assert.Single(reloaded.Entries);
        Assert.Equal("NewPass", reloaded.Entries[0].Password);
    }

    [Fact]
    public void Entries_SortedByMostRecentlyUsed_ThenInsertionOrder()
    {
        string path = Path.Combine(_tempRoot, "sort.dat");
        var book = PasswordBook.Load(path);
        book.Add("unused-1");
        book.Add("used-older");
        book.Add("unused-2");
        book.Add("used-newer");

        book.MarkUsed("used-older");
        Thread.Sleep(20);
        book.MarkUsed("used-newer");

        var entries = book.Entries;
        Assert.Equal(4, entries.Count);
        Assert.Equal("used-newer", entries[0].Password);
        Assert.Equal("used-older", entries[1].Password);
        Assert.Equal("unused-1", entries[2].Password);
        Assert.Equal("unused-2", entries[3].Password);
    }

    [Fact]
    public void Add_And_Remove_RespectCaseAndEmptyStrings()
    {
        string path = Path.Combine(_tempRoot, "ops.dat");
        var book = PasswordBook.Load(path);
        book.Add("");
        Assert.Empty(book.Entries);

        book.Add("Abc", "note1");
        book.Add("abc", "note2");
        Assert.Equal(2, book.Entries.Count);

        book.Add("Abc", null); // 保留原备注
        Assert.Equal("note1", book.Entries[0].Note);

        book.Add("Abc", "updated");
        Assert.Equal("updated", book.Entries[0].Note);

        Assert.True(book.Remove("abc"));
        Assert.False(book.Remove("abc"));
        Assert.Single(book.Entries);
    }
}
