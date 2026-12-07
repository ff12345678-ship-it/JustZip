// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;

namespace JustZip.Core.Streams;

/// <summary>顺序写流：把 7z.dll 写出的数据落到 FileStream（缓冲 1MB）。</summary>
[GeneratedComClass]
internal sealed unsafe partial class FileOutStream : ISequentialOutStream, IDisposable
{
    private readonly FileStream _stream;
    private bool _disposed;

    private readonly long _maxBytes;

    public FileOutStream(FileStream stream, long maxBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _maxBytes = maxBytes;
    }

    /// <summary>最近一次失败的异常（仅用于诊断）。</summary>
    public Exception? LastError { get; private set; }

    /// <summary>已写出的字节数。</summary>
    public long Written { get; private set; }

    public int Write(byte* data, uint size, uint* processedSize)
    {
        try
        {
            if (processedSize != null)
                *processedSize = 0;

            if (data == null || size == 0)
                return HResult.S_OK;

            int toWrite = (int)Math.Min(size, int.MaxValue);
            if (toWrite > _maxBytes - Written)
                throw new IOException("文件超过允许写出的大小上限。");
            _stream.Write(new ReadOnlySpan<byte>(data, toWrite));
            Written += toWrite;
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

    /// <summary>刷出缓冲后直接在句柄上设置时间；失败返回 false，由调用方按路径补设。</summary>
    public bool TrySetTimes(DateTime? creationUtc, DateTime? lastWriteUtc)
    {
        _stream.Flush();
        try
        {
            if (lastWriteUtc is { } mtime)
                File.SetLastWriteTimeUtc(_stream.SafeFileHandle, mtime);
            if (creationUtc is { } ctime)
                File.SetCreationTimeUtc(_stream.SafeFileHandle, ctime);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }
}
