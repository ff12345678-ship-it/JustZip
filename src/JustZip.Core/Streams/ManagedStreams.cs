// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;

namespace JustZip.Core.Streams;

/// <summary>
/// 把托管 Stream 暴露给 7z.dll：同时实现 IInStream（可 seek）与 IStreamGetSize，
/// 因此既能当 ISequentialInStream 用（OpenSeq），也能当 IInStream 用（Open）。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class ManagedInStream : IInStream, IStreamGetSize
{
    private readonly Stream _stream;

    public ManagedInStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    /// <summary>最近一次失败的异常（仅用于诊断）。</summary>
    public Exception? LastError { get; private set; }

    public int Read(byte* data, uint size, uint* processedSize)
    {
        try
        {
            if (processedSize != null)
                *processedSize = 0;

            if (data == null || size == 0)
                return HResult.S_OK;

            int toRead = (int)Math.Min(size, int.MaxValue);
            int read = _stream.Read(new Span<byte>(data, toRead));
            if (processedSize != null)
                *processedSize = (uint)read;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            LastError = ex;
            if (processedSize != null)
                *processedSize = 0;
            return HResult.E_FAIL;
        }
    }

    public int Seek(long offset, uint seekOrigin, ulong* newPosition)
    {
        try
        {
            long position = seekOrigin switch
            {
                0 => offset,
                1 => _stream.Position + offset,
                2 => _stream.Length + offset,
                _ => long.MinValue,
            };

            if (position == long.MinValue)
                return HResult.E_INVALIDARG;
            if (position < 0)
                return unchecked((int)0x80070083); // ERROR_NEGATIVE_SEEK

            _stream.Position = position;
            if (newPosition != null)
                *newPosition = (ulong)position;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            LastError = ex;
            return HResult.E_FAIL;
        }
    }

    public int GetSize(ulong* size)
    {
        try
        {
            if (size == null)
                return HResult.E_INVALIDARG;

            *size = (ulong)_stream.Length;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            LastError = ex;
            return HResult.E_FAIL;
        }
    }
}

/// <summary>把托管 Stream 暴露为顺序写流（7z.dll 的 ISequentialOutStream）。</summary>
[GeneratedComClass]
internal sealed unsafe partial class ManagedOutStream : ISequentialOutStream
{
    private readonly Stream _stream;

    public ManagedOutStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    /// <summary>最近一次失败的异常（仅用于诊断）。</summary>
    public Exception? LastError { get; private set; }

    public int Write(byte* data, uint size, uint* processedSize)
    {
        try
        {
            if (processedSize != null)
                *processedSize = 0;

            if (data == null || size == 0)
                return HResult.S_OK;

            int toWrite = (int)Math.Min(size, int.MaxValue);
            _stream.Write(new ReadOnlySpan<byte>(data, toWrite));
            if (processedSize != null)
                *processedSize = (uint)toWrite;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            LastError = ex;
            if (processedSize != null)
                *processedSize = 0;
            return HResult.E_FAIL;
        }
    }
}

/// <summary>
/// 写入时累计字节数检查：64MB 以内保存在内存，超过 64MB 后自动转存到 %TEMP% 下的临时文件（DeleteOnClose）。
/// </summary>
internal sealed class SpillToTempStream : Stream
{
    public const long DefaultMemoryLimit = 64L * 1024 * 1024;
    private readonly long _memoryLimit;
    private MemoryStream? _memory;
    private FileStream? _file;
    private bool _disposed;

    public SpillToTempStream(long memoryLimit = DefaultMemoryLimit)
    {
        if (memoryLimit <= 0)
            throw new ArgumentOutOfRangeException(nameof(memoryLimit), "内存上限必须大于 0。");
        _memoryLimit = memoryLimit;
        _memory = new MemoryStream();
    }

    private Stream Active
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (Stream?)_file ?? _memory!;
        }
    }

    public override bool CanRead => Active.CanRead;
    public override bool CanSeek => Active.CanSeek;
    public override bool CanWrite => Active.CanWrite;
    public override long Length => Active.Length;

    public override long Position
    {
        get => Active.Position;
        set => Active.Position = value;
    }

    public override void Flush() => Active.Flush();

    public override int Read(byte[] buffer, int offset, int count) => Active.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => Active.Read(buffer);

    public override long Seek(long offset, SeekOrigin origin) => Active.Seek(offset, origin);

    public override void SetLength(long value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_file is null && value > _memoryLimit)
            SpillToFile();
        Active.SetLength(value);
    }

    public override void Write(byte[] buffer, int offset, int count)
        => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_file is null && _memory!.Position + buffer.Length > _memoryLimit)
            SpillToFile();
        Active.Write(buffer);
    }

    private void SpillToFile()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"justzip_inner_{Guid.NewGuid():N}.tmp");
        long savedPos = _memory!.Position;
        FileStream? fs = null;
        try
        {
            fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.DeleteOnClose);

            _memory.Position = 0;
            _memory.CopyTo(fs);
            fs.Position = savedPos;

            // 事务化切换：仅在复制和游标恢复成功后才切换底层流
            _memory.Dispose();
            _memory = null;
            _file = fs;
            fs = null;
        }
        catch
        {
            try { fs?.Dispose(); } catch { }
            if (_memory is not null)
                _memory.Position = savedPos;
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed)
            return;
        _disposed = true;
        if (disposing)
        {
            _memory?.Dispose();
            _memory = null;
            _file?.Dispose();
            _file = null;
        }
        base.Dispose(disposing);
    }
}
