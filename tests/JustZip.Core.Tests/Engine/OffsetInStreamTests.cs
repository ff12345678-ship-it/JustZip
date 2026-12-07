// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core.Streams;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace JustZip.Core.Tests.Engine;

/// <summary>OffsetInStream 的定位与读取语义（不需要 7z.dll）。</summary>
public sealed unsafe class OffsetInStreamTests : IDisposable
{
    private readonly string _tempDir;

    public OffsetInStreamTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustZip_StreamTests_" + Guid.NewGuid().ToString("N"));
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
        }
    }

    private SafeFileHandle CreateFile(int length)
    {
        string path = Path.Combine(_tempDir, "data.bin");
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)i;
        File.WriteAllBytes(path, data);
        return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    [Fact]
    public void Seek_AllOriginsAreRelativeToSubStream()
    {
        using SafeFileHandle handle = CreateFile(100);
        var stream = new OffsetInStream(handle, 10, 20); // 子流 = [10, 30)

        ulong pos;
        Assert.Equal(0, stream.Seek(0, 2, &pos)); // SEEK_END 以子流长度为准
        Assert.Equal(20ul, pos);

        Assert.Equal(0, stream.Seek(-5, 1, &pos)); // SEEK_CUR
        Assert.Equal(15ul, pos);

        Assert.Equal(0, stream.Seek(3, 0, &pos)); // SEEK_SET
        Assert.Equal(3ul, pos);

        Assert.Equal(0, stream.Seek(1000, 0, &pos)); // 允许超出末尾
        Assert.Equal(1000ul, pos);

        Assert.Equal(unchecked((int)0x80070083), stream.Seek(-1, 0, &pos)); // 负位置（SEEK_SET）

        stream.Seek(3, 0, &pos);
        Assert.Equal(unchecked((int)0x80070083), stream.Seek(-100, 1, &pos)); // 负位置（SEEK_CUR）

        stream.Seek(0, 0, &pos);
        Assert.Equal(unchecked((int)0x80070083), stream.Seek(-100, 2, &pos)); // 负位置（SEEK_END：20-100<0）
        Assert.Equal(0, stream.Seek(-1, 2, &pos)); // SEEK_END -1 是合法位置
        Assert.Equal(19ul, pos);
    }

    [Fact]
    public void Seek_NullNewPosition_IsAllowed()
    {
        using SafeFileHandle handle = CreateFile(50);
        var stream = new OffsetInStream(handle, 0, 50);

        Assert.Equal(0, stream.Seek(7, 0, null));
        Assert.Equal(7, stream.Position);
    }

    [Fact]
    public void Read_ReadsSubStreamRangeAndStopsAtEnd()
    {
        using SafeFileHandle handle = CreateFile(100);
        var stream = new OffsetInStream(handle, 10, 20);

        ulong size;
        Assert.Equal(0, stream.GetSize(&size));
        Assert.Equal(20ul, size);

        stream.Seek(15, 0, null); // 子流内 15 → 文件偏移 25，只剩 5 字节
        byte* buffer = stackalloc byte[16];
        uint processed;

        Assert.Equal(0, stream.Read(buffer, 16, &processed));
        Assert.Equal(5u, processed); // 读到子流末尾为止
        Assert.Equal(25, buffer[0]);
        Assert.Equal(29, buffer[4]);

        // 到末尾后返回 0
        Assert.Equal(0, stream.Read(buffer, 16, &processed));
        Assert.Equal(0u, processed);

        // 从头完整读取整个子流
        stream.Seek(0, 0, null);
        Assert.Equal(0, stream.Read(buffer, 20, &processed));
        Assert.Equal(20u, processed);
        Assert.Equal(10, buffer[0]);
        Assert.Equal(29, buffer[19]);
    }

    [Fact]
    public void Read_NullBufferWithNonZeroSize_ReturnsInvalidArg()
    {
        using SafeFileHandle handle = CreateFile(100);
        var stream = new OffsetInStream(handle, 0, 100);

        uint processed = 123;
        Assert.Equal(unchecked((int)0x80070057), stream.Read(null, 10, &processed));
        Assert.Equal(0u, processed);
        Assert.Equal(0, stream.Read(null, 0, &processed));
    }

    [Fact]
    public void Seek_InvalidOriginAndOverflow_ReturnExpectedHResults()
    {
        using SafeFileHandle handle = CreateFile(100);
        var stream = new OffsetInStream(handle, 10, 50);

        Assert.Equal(unchecked((int)0x80030001), stream.Seek(0, 99, null)); // STG_E_INVALIDFUNCTION
        Assert.Equal(unchecked((int)0x80070057), stream.Seek(long.MaxValue, 2, null)); // overflow -> E_INVALIDARG
    }

    [Fact]
    public void Ctor_ClampsLengthToFileEnd()
    {
        using SafeFileHandle handle = CreateFile(100);
        var stream = new OffsetInStream(handle, 80, 50);
        Assert.Equal(20, stream.Length);
    }
}
