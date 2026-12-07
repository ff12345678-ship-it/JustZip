// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;
using JustZip.Core.Streams;

namespace JustZip.Core.Engine;

/// <summary>
/// 把指定条目解压到内存的最小回调（用于 .tar.gz 一步解压：先取出内层 tar 字节，再用 tar handler 打开）。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class MemoryExtractCallback : IArchiveExtractCallback
{
    public const long DefaultMaxBytes = 16L * 1024 * 1024 * 1024;
    private readonly Stream _target;
    private readonly CancellationToken _ct;
    private readonly long _maxBytes;

    public MemoryExtractCallback(Stream target, CancellationToken ct = default, long maxBytes = DefaultMaxBytes)
    {
        _target = target;
        _ct = ct;
        _maxBytes = maxBytes;
    }

    /// <summary>是否所有条目都成功。</summary>
    public bool Success { get; private set; } = true;

    public int SetTotal(ulong total) => HResult.S_OK;

    public int SetCompleted(ulong* completeValue)
    {
        if (_ct.IsCancellationRequested || _target.Length > _maxBytes)
            return HResult.E_ABORT;
        return HResult.S_OK;
    }

    public int GetStream(uint index, out ISequentialOutStream? outStream, int askExtractMode)
    {
        outStream = null;
        try
        {
            outStream = new ManagedOutStream(_target);
            return HResult.S_OK;
        }
        catch (Exception)
        {
            return HResult.E_FAIL;
        }
    }

    public int PrepareOperation(int askExtractMode) => HResult.S_OK;

    public int SetOperationResult(int opRes)
    {
        if (opRes != OperationResult.OK)
            Success = false;
        return HResult.S_OK;
    }
}
