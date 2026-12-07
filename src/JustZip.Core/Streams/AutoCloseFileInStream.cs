// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;

namespace JustZip.Core.Streams;

/// <summary>
/// 面向 7z.dll 的只读输入流（实现 <see cref="IInStream"/> 与 <see cref="IStreamGetSize"/>）。
/// 读到 EOF（Read 返回 0 字节）时立即自动关闭底层文件句柄，避免批量打包时句柄耗尽；
/// 若后续 7z.dll 再次 Seek 回读，则按需重新打开并定位。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class AutoCloseFileInStream : IInStream, IStreamGetSize, IDisposable
{
    private readonly string _path;
    private FileStream? _stream;
    private readonly long _length;
    private long _position;
    private int _disposed;

    public AutoCloseFileInStream(string path)
    {
        _path = path;
        _stream = OpenFile(path);
        _length = _stream.Length;
    }

    private static FileStream OpenFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536);

    private FileStream EnsureOpen()
    {
        if (_stream != null) return _stream;
        var fs = OpenFile(_path);
        fs.Position = _position;
        _stream = fs;
        return fs;
    }

    private void CloseStream()
    {
        var fs = Interlocked.Exchange(ref _stream, null);
        try { fs?.Dispose(); } catch { }
    }

    public int Read(byte* data, uint size, uint* processedSize)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            if (processedSize != null) *processedSize = 0;
            return HResult.E_FAIL;
        }

        try
        {
            if (size == 0)
            {
                if (processedSize != null) *processedSize = 0;
                return HResult.S_OK;
            }

            if (_position >= _length)
            {
                if (processedSize != null) *processedSize = 0;
                CloseStream();
                return HResult.S_OK;
            }

            var fs = EnsureOpen();
            int toRead = (int)Math.Min(size, int.MaxValue);
            int read = fs.Read(new Span<byte>(data, toRead));
            _position += read;
            if (processedSize != null)
                *processedSize = (uint)read;

            if (read == 0)
                CloseStream();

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
        if (Volatile.Read(ref _disposed) != 0)
            return HResult.E_FAIL;

        try
        {
            long target = seekOrigin switch
            {
                0 => offset,
                1 => _position + offset,
                2 => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(seekOrigin))
            };
            if (target < 0)
                return HResult.E_FAIL;

            _position = target;
            if (_stream != null)
                _stream.Position = _position;

            if (newPosition != null)
                *newPosition = (ulong)_position;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int GetSize(ulong* size)
    {
        if (size != null)
            *size = (ulong)_length;
        return HResult.S_OK;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CloseStream();
    }
}
