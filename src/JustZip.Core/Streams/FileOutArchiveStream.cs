// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;

namespace JustZip.Core.Streams;

/// <summary>
/// 面向 7z.dll 的可写可寻址输出流（实现 <see cref="IOutStream"/>）。
/// 支持单文件输出以及两步管道中的 <see cref="SpillToTempStream"/>。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class FileOutArchiveStream : IOutStream, IDisposable
{
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private bool _disposed;

    public FileOutArchiveStream(string path)
    {
        _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536);
        _ownsStream = true;
    }

    public FileOutArchiveStream(Stream stream, bool ownsStream = false)
    {
        _stream = stream;
        _ownsStream = ownsStream;
    }

    public long Length => _stream.Length;

    public int Write(byte* data, uint size, uint* processedSize)
    {
        if (_disposed) return HResult.E_FAIL;
        try
        {
            uint written = 0;
            if (size > 0 && data != null)
            {
                written = Math.Min(size, (uint)int.MaxValue);
                _stream.Write(new ReadOnlySpan<byte>(data, (int)written));
            }
            if (processedSize != null)
                *processedSize = written;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            if (processedSize != null) *processedSize = 0;
            return Marshal.GetHRForException(ex);
        }
    }

    public int Seek(long offset, uint seekOrigin, ulong* newPosition)
    {
        if (_disposed) return HResult.E_FAIL;
        try
        {
            SeekOrigin origin = seekOrigin switch
            {
                0 => SeekOrigin.Begin,
                1 => SeekOrigin.Current,
                2 => SeekOrigin.End,
                _ => throw new ArgumentOutOfRangeException(nameof(seekOrigin))
            };
            long pos = _stream.Seek(offset, origin);
            if (newPosition != null)
                *newPosition = (ulong)pos;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int SetSize(ulong newSize)
    {
        if (_disposed) return HResult.E_FAIL;
        try
        {
            _stream.SetLength((long)newSize);
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsStream)
            _stream.Dispose();
    }
}
