// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;

namespace JustZip.Core.Streams;

/// <summary>
/// 分卷输出流（实现 <see cref="IOutStream"/>）：按固定卷大小自动切分为
/// &lt;basePath&gt;.001、.002、.003...，支持跨卷随机写与 Seek。
/// 同一时刻仅保持 1 个活跃卷句柄打开，避免大文件多卷时耗尽文件句柄。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class MultiVolumeOutStream : IOutStream, IDisposable
{
    private readonly string _basePath;
    private readonly long _volumeSize;
    private readonly List<string> _paths = [];
    private int _activeIndex = -1;
    private FileStream? _activeStream;
    private long _position;
    private long _totalSize;
    private bool _disposed;

    public MultiVolumeOutStream(string basePath, long volumeSizeBytes)
    {
        if (volumeSizeBytes < 65536)
            throw new ArgumentOutOfRangeException(nameof(volumeSizeBytes), "分卷大小不能小于 65536 字节。");
        _basePath = basePath;
        _volumeSize = volumeSizeBytes;
    }

    /// <summary>已创建的分卷文件路径列表（按 .001, .002... 顺序）。</summary>
    public IReadOnlyList<string> VolumePaths => _paths;

    /// <summary>所有分卷的总字节数。</summary>
    public long TotalLength => _totalSize;

    public int Write(byte* data, uint size, uint* processedSize)
    {
        if (_disposed) return HResult.E_FAIL;
        try
        {
            if (size == 0 || data == null)
            {
                if (processedSize != null) *processedSize = 0;
                return HResult.S_OK;
            }

            long remaining = size;
            long offset = 0;

            while (remaining > 0)
            {
                int volIndex = checked((int)(_position / _volumeSize));
                long volOffset = _position % _volumeSize;
                FileStream fs = SwitchToVolume(volIndex, padPrecedingVolumes: true);

                int toWrite = checked((int)Math.Min(remaining, _volumeSize - volOffset));
                fs.Position = volOffset;
                fs.Write(new ReadOnlySpan<byte>(data + offset, toWrite));

                _position += toWrite;
                offset += toWrite;
                remaining -= toWrite;
                if (_position > _totalSize)
                    _totalSize = _position;
            }

            if (processedSize != null) *processedSize = size;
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
            long target = seekOrigin switch
            {
                0 => offset,
                1 => _position + offset,
                2 => _totalSize + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(seekOrigin))
            };
            if (target < 0)
                return HResult.E_FAIL;

            _position = target;
            if (newPosition != null)
                *newPosition = (ulong)_position;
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
            long size = checked((long)newSize);
            int neededVolumes = size == 0 ? 0 : checked((int)((size - 1) / _volumeSize)) + 1;

            while (_paths.Count > neededVolumes)
            {
                int last = _paths.Count - 1;
                if (_activeIndex == last)
                    CloseActiveStream();
                TryDeleteFile(_paths[last]);
                _paths.RemoveAt(last);
            }

            if (neededVolumes > 0)
            {
                FileStream fs = SwitchToVolume(neededVolumes - 1, padPrecedingVolumes: true);
                long lastVolLen = size - (long)(neededVolumes - 1) * _volumeSize;
                fs.SetLength(lastVolLen);
            }

            _totalSize = size;
            if (_position > _totalSize)
                _position = _totalSize;

            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    /// <summary>显式刷盘并关闭当前活跃卷句柄（传播落盘异常，不吞错）。</summary>
    public void FlushAndClose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_activeStream != null)
        {
            try
            {
                _activeStream.Flush();
            }
            finally
            {
                _activeStream.Dispose();
                _activeStream = null;
                _activeIndex = -1;
            }
        }
    }

    /// <summary>关闭流并删除所有已生成的半截分卷（用于取消或失败清理）。</summary>
    public void DeleteAllVolumes()
    {
        Dispose();
        foreach (string path in _paths)
            TryDeleteFile(path);
        _paths.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { CloseActiveStream(); } catch { }
    }

    private FileStream SwitchToVolume(int index, bool padPrecedingVolumes)
    {
        if (_activeIndex == index && _activeStream != null)
            return _activeStream;

        CloseActiveStream();

        while (_paths.Count <= index)
        {
            int volNum = _paths.Count + 1;
            string volPath = $"{_basePath}.{volNum:D3}";
            _paths.Add(volPath);

            if (padPrecedingVolumes && _paths.Count - 1 < index)
            {
                using var padFs = new FileStream(volPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536);
                if (padFs.Length < _volumeSize)
                    padFs.SetLength(_volumeSize);
            }
        }

        if (padPrecedingVolumes)
        {
            for (int i = 0; i < index; i++)
            {
                string prevPath = _paths[i];
                var fi = new FileInfo(prevPath);
                if (!fi.Exists || fi.Length < _volumeSize)
                {
                    using var padFs = new FileStream(prevPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536);
                    if (padFs.Length < _volumeSize)
                        padFs.SetLength(_volumeSize);
                }
            }
        }

        var fs = new FileStream(_paths[index], FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 65536);
        _activeIndex = index;
        _activeStream = fs;
        return fs;
    }

    private void CloseActiveStream()
    {
        if (_activeStream != null)
        {
            try
            {
                _activeStream.Flush();
            }
            finally
            {
                _activeStream.Dispose();
                _activeStream = null;
                _activeIndex = -1;
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
