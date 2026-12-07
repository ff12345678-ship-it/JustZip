// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Streams;

/// <summary>
/// 文件子流：从 <paramref name="baseOffset"/> 起、长度为 <paramref name="length"/> 的区间视图，不拥有句柄。
/// Seek 的三种 origin 都相对子流（SEEK_END 以 length 为准）；允许定位到末尾之后（7z.dll 会自行处理）。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class OffsetInStream : IInStream, IStreamGetSize
{
    private readonly SafeFileHandle _handle;
    private readonly long _baseOffset;
    private readonly long _length;
    private long _position;

    public OffsetInStream(SafeFileHandle handle, long baseOffset, long length)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (baseOffset < 0) throw new ArgumentOutOfRangeException(nameof(baseOffset));
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));

        _handle = handle;
        _baseOffset = baseOffset;
        long fileLength = RandomAccess.GetLength(handle);
        long maxLen = Math.Max(0, fileLength - baseOffset);
        _length = Math.Min(length, maxLen);
    }

    /// <summary>最近一次失败的异常（仅用于诊断）。</summary>
    public Exception? LastError { get; private set; }

    /// <summary>子流长度。</summary>
    public long Length => _length;

    /// <summary>当前读取位置（相对子流起点）。</summary>
    public long Position => _position;

    /// <summary>HRESULT_FROM_WIN32(ERROR_NEGATIVE_SEEK)。</summary>
    private const int E_NEGATIVE_SEEK = unchecked((int)0x80070083);

    /// <summary>STG_E_INVALIDFUNCTION。</summary>
    private const int STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);

    public int Read(byte* data, uint size, uint* processedSize)
    {
        try
        {
            if (processedSize != null)
                *processedSize = 0;

            if (size == 0)
                return HResult.S_OK;

            if (data == null)
                return HResult.E_INVALIDARG;

            long remaining = _length - _position;
            if (remaining <= 0)
                return HResult.S_OK; // EOF

            int toRead = (int)Math.Min(Math.Min(size, (ulong)remaining), int.MaxValue);
            int read = RandomAccess.Read(_handle, new Span<byte>(data, toRead), _baseOffset + _position);
            _position += read;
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
            long position;
            switch (seekOrigin)
            {
                case 0:
                    position = offset;
                    break;
                case 1:
                    position = checked(_position + offset);
                    break;
                case 2:
                    position = checked(_length + offset);
                    break;
                default:
                    return STG_E_INVALIDFUNCTION;
            }

            if (position < 0)
                return E_NEGATIVE_SEEK;

            _position = position; // 允许超出末尾
            if (newPosition != null)
                *newPosition = (ulong)position;
            return HResult.S_OK;
        }
        catch (OverflowException)
        {
            return HResult.E_INVALIDARG;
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

            *size = (ulong)_length;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            LastError = ex;
            return HResult.E_FAIL;
        }
    }
}
