// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;
using Microsoft.Win32.SafeHandles;

namespace JustZip.Core.Streams;

/// <summary>
/// 多分卷零拷贝拼接输入流：将连续分卷（.001, .002, ...）按逻辑偏移无缝映射为单一 <see cref="IInStream"/>。
/// 句柄生命周期由调用方（如 <c>ArchiveSession</c>）统一管理，本类不负责关闭句柄。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class MultiVolumeInStream : IInStream, IStreamGetSize, IDisposable
{
    private readonly record struct VolumeSlice(SafeFileHandle Handle, long StartOffset, long Length);

    private readonly VolumeSlice[] _volumes;
    private readonly long _totalLength;
    private long _position;
    private bool _disposed;

    /// <summary>HRESULT_FROM_WIN32(ERROR_NEGATIVE_SEEK)。</summary>
    private const int E_NEGATIVE_SEEK = unchecked((int)0x80070083);

    /// <summary>STG_E_INVALIDFUNCTION。</summary>
    private const int STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);

    public MultiVolumeInStream(IReadOnlyList<SafeFileHandle> handles, IReadOnlyList<long> lengths)
    {
        ArgumentNullException.ThrowIfNull(handles);
        ArgumentNullException.ThrowIfNull(lengths);
        if (handles.Count == 0 || handles.Count != lengths.Count)
            throw new ArgumentException("分卷句柄与长度列表不能为空且数量必须一致。");

        _volumes = new VolumeSlice[handles.Count];
        long offset = 0;
        for (int i = 0; i < handles.Count; i++)
        {
            SafeFileHandle h = handles[i] ?? throw new ArgumentNullException(nameof(handles));
            long len = lengths[i];
            if (len < 0)
                throw new ArgumentOutOfRangeException(nameof(lengths));

            _volumes[i] = new VolumeSlice(h, offset, len);
            offset = checked(offset + len);
        }
        _totalLength = offset;
    }

    /// <summary>逻辑总长度。</summary>
    public long Length => _totalLength;

    /// <summary>当前逻辑读取位置。</summary>
    public long Position => _position;

    public int Read(byte* data, uint size, uint* processedSize)
    {
        try
        {
            if (processedSize != null)
                *processedSize = 0;

            if (_disposed)
                return HResult.E_FAIL;

            if (size == 0)
                return HResult.S_OK;

            if (data == null)
                return HResult.E_INVALIDARG;

            long remaining = _totalLength - _position;
            if (remaining <= 0)
                return HResult.S_OK; // EOF

            int toRead = (int)Math.Min(Math.Min(size, (ulong)remaining), int.MaxValue);
            int totalRead = 0;

            while (totalRead < toRead)
            {
                int volIdx = FindVolumeIndex(_position);
                if (volIdx < 0)
                    break;

                VolumeSlice vol = _volumes[volIdx];
                long offsetInVol = _position - vol.StartOffset;
                long volRemaining = vol.Length - offsetInVol;
                if (volRemaining <= 0)
                    break;

                int chunk = (int)Math.Min(toRead - totalRead, volRemaining);
                int read = RandomAccess.Read(vol.Handle, new Span<byte>(data + totalRead, chunk), offsetInVol);
                if (read <= 0)
                    break;

                _position += read;
                totalRead += read;
            }

            if (processedSize != null)
                *processedSize = (uint)totalRead;
            return HResult.S_OK;
        }
        catch (Exception)
        {
            if (processedSize != null)
                *processedSize = 0;
            return HResult.E_FAIL;
        }
    }

    public int Seek(long offset, uint seekOrigin, ulong* newPosition)
    {
        try
        {
            if (_disposed)
                return HResult.E_FAIL;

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
                    position = checked(_totalLength + offset);
                    break;
                default:
                    return STG_E_INVALIDFUNCTION;
            }

            if (position < 0)
                return E_NEGATIVE_SEEK;

            _position = position;
            if (newPosition != null)
                *newPosition = (ulong)position;
            return HResult.S_OK;
        }
        catch (OverflowException)
        {
            return HResult.E_INVALIDARG;
        }
        catch (Exception)
        {
            return HResult.E_FAIL;
        }
    }

    public int GetSize(ulong* size)
    {
        try
        {
            if (size == null)
                return HResult.E_INVALIDARG;
            if (_disposed)
                return HResult.E_FAIL;

            *size = (ulong)_totalLength;
            return HResult.S_OK;
        }
        catch (Exception)
        {
            return HResult.E_FAIL;
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private int FindVolumeIndex(long position)
    {
        int lo = 0;
        int hi = _volumes.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            VolumeSlice vol = _volumes[mid];
            if (position < vol.StartOffset)
                hi = mid - 1;
            else if (position >= vol.StartOffset + vol.Length)
                lo = mid + 1;
            else
                return mid;
        }
        return -1;
    }
}
