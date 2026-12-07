// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using JustZip.Core.Engine;
using JustZip.Core.Passwords;
using Xunit;

namespace JustZip.Core.Tests.Passwords;

public sealed class PasswordFinderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _sampleFile;

    public PasswordFinderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "JustZip_PwFinderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _sampleFile = Path.Combine(_tempRoot, "hello.txt");
        File.WriteAllText(_sampleFile, "JustZip PasswordFinder test content 1234567890!", Encoding.UTF8);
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

    private string CreateArchive(string fileName, CompressFormat format, string? password, bool encryptHeaders = false, ZipEncryptionMethod zipMethod = ZipEncryptionMethod.Aes256)
    {
        string outPath = Path.Combine(_tempRoot, fileName);
        ArchiveCreator.Create(new CreateOptions
        {
            SourcePaths = [_sampleFile],
            OutputPath = outPath,
            Format = format,
            Level = 5,
            Password = password,
            EncryptFileNames = encryptHeaders,
            ZipEncryption = zipMethod,
        });
        return outPath;
    }

    [Fact]
    public void Find_Unencrypted_ReturnsNotEncrypted()
    {
        string path = CreateArchive("plain.zip", CompressFormat.Zip, null);
        var result = PasswordFinder.Find(path, ["wrong1", "wrong2"]);
        Assert.Equal(PasswordFindStatus.NotEncrypted, result.Status);
        Assert.Null(result.Password);
    }

    [Fact]
    public void Find_ZipAes_FoundAndNotFound()
    {
        string path = CreateArchive("aes.zip", CompressFormat.Zip, "AesSecret!", zipMethod: ZipEncryptionMethod.Aes256);

        var found = PasswordFinder.Find(path, ["", "wrong1", "wrong1", "AesSecret!", "wrong2"]);
        Assert.Equal(PasswordFindStatus.Found, found.Status);
        Assert.Equal("AesSecret!", found.Password);

        var notFound = PasswordFinder.Find(path, ["wrong1", "wrong2"]);
        Assert.Equal(PasswordFindStatus.NotFound, notFound.Status);
        Assert.Null(notFound.Password);
    }

    [Fact]
    public void Find_ZipCrypto_FoundAndNotFound()
    {
        string path = CreateArchive("crypto.zip", CompressFormat.Zip, "ZipCrypto99", zipMethod: ZipEncryptionMethod.ZipCrypto);

        var found = PasswordFinder.Find(path, ["wrong1", "ZipCrypto99"]);
        Assert.Equal(PasswordFindStatus.Found, found.Status);
        Assert.Equal("ZipCrypto99", found.Password);

        var notFound = PasswordFinder.Find(path, ["wrong1", "wrong2"]);
        Assert.Equal(PasswordFindStatus.NotFound, notFound.Status);
        Assert.Null(notFound.Password);
    }

    [Fact]
    public void Find_7zContentEncrypted_FoundAndNotFound()
    {
        string path = CreateArchive("content.7z", CompressFormat.SevenZip, "7zContentPass", encryptHeaders: false);

        var found = PasswordFinder.Find(path, ["wrong1", "7zContentPass"]);
        Assert.Equal(PasswordFindStatus.Found, found.Status);
        Assert.Equal("7zContentPass", found.Password);

        var notFound = PasswordFinder.Find(path, ["wrong1", "wrong2"]);
        Assert.Equal(PasswordFindStatus.NotFound, notFound.Status);
        Assert.Null(notFound.Password);
    }

    [Fact]
    public void Find_7zHeaderEncrypted_FoundAndNotFound()
    {
        string path = CreateArchive("header.7z", CompressFormat.SevenZip, "7zHeaderPass", encryptHeaders: true);

        var found = PasswordFinder.Find(path, ["wrong1", "7zHeaderPass"]);
        Assert.Equal(PasswordFindStatus.Found, found.Status);
        Assert.Equal("7zHeaderPass", found.Password);

        var notFound = PasswordFinder.Find(path, ["wrong1", "wrong2"]);
        Assert.Equal(PasswordFindStatus.NotFound, notFound.Status);
        Assert.Null(notFound.Password);
    }

    [Fact]
    public void Find_Cancelled_ThrowsOperationCanceledException()
    {
        string path = CreateArchive("cancel.zip", CompressFormat.Zip, "Secret");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            PasswordFinder.Find(path, ["Secret"], ct: cts.Token));
    }
}
