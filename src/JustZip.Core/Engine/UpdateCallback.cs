// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Core.Interop;
using JustZip.Core.Streams;

namespace JustZip.Core.Engine;

internal sealed record ArchiveInputEntry(
    string ArchivePath,
    string? SourceFilePath,
    bool IsDirectory,
    long Size,
    uint Attributes,
    DateTime CreationTimeUtc,
    DateTime LastAccessTimeUtc,
    DateTime LastWriteTimeUtc,
    Stream? VirtualStream = null);

/// <summary>
/// 7z.dll 压缩/打包回调（实现 <see cref="IArchiveUpdateCallback"/> 与 <see cref="ICryptoGetTextPassword2"/>）。
/// 所有方法均捕获异常并转换为 HRESULT，绝不让异常穿越 COM 边界。
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class UpdateCallback : IArchiveUpdateCallback, ICryptoGetTextPassword2, IDisposable
{
    private readonly IReadOnlyList<ArchiveInputEntry> _entries;
    private readonly string? _password;
    private readonly IProgress<CreateProgress>? _progress;
    private readonly CancellationToken _ct;

    private ulong _totalBytes;
    private ulong _completedBytes;
    private int _currentIndex = -1;
    private int _itemsDone;
    private readonly ConcurrentBag<IDisposable> _openedStreams = [];
    private readonly Lock _progressLock = new();

    public UpdateCallback(
        IReadOnlyList<ArchiveInputEntry> entries,
        string? password,
        IProgress<CreateProgress>? progress,
        CancellationToken ct)
    {
        _entries = entries;
        _password = string.IsNullOrEmpty(password) ? null : password;
        _progress = progress;
        _ct = ct;

        ulong total = 0;
        foreach (var e in entries)
        {
            if (!e.IsDirectory && e.Size > 0)
                total += (ulong)e.Size;
        }
        _totalBytes = total;
    }

    public int SetTotal(ulong total)
    {
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        try
        {
            Interlocked.Exchange(ref _totalBytes, total);
            ReportProgress();
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int SetCompleted(ulong* completeValue)
    {
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        try
        {
            if (completeValue != null)
                Interlocked.Exchange(ref _completedBytes, *completeValue);
            ReportProgress();
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int GetUpdateItemInfo(uint index, int* newData, int* newProperties, uint* indexInArchive)
    {
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        if (newData != null) *newData = 1;
        if (newProperties != null) *newProperties = 1;
        if (indexInArchive != null) *indexInArchive = 0xFFFFFFFF;
        return HResult.S_OK;
    }

    public int GetProperty(uint index, uint propId, PropVariant* value)
    {
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        if (value == null || index >= (uint)_entries.Count) return HResult.E_INVALIDARG;

        try
        {
            var entry = _entries[(int)index];
            *value = propId switch
            {
                PropId.Path => PropVariant.FromString(entry.ArchivePath),
                PropId.IsDir => PropVariant.FromBool(entry.IsDirectory),
                PropId.Size => PropVariant.FromUInt64(entry.IsDirectory ? 0UL : (ulong)Math.Max(0L, entry.Size)),
                PropId.Attrib => PropVariant.FromUInt32(entry.Attributes),
                PropId.CTime => PropVariant.FromFileTime(entry.CreationTimeUtc),
                PropId.ATime => PropVariant.FromFileTime(entry.LastAccessTimeUtc),
                PropId.MTime => PropVariant.FromFileTime(entry.LastWriteTimeUtc),
                _ => default,
            };
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int GetStream(uint index, out ISequentialInStream? inStream)
    {
        inStream = null;
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        if (index >= (uint)_entries.Count) return HResult.E_INVALIDARG;

        try
        {
            int idx = (int)index;
            Volatile.Write(ref _currentIndex, idx);
            var entry = _entries[idx];
            ReportProgress();

            if (entry.IsDirectory)
                return HResult.S_OK;

            if (entry.VirtualStream != null)
            {
                entry.VirtualStream.Position = 0;
                inStream = new ManagedInStream(entry.VirtualStream);
                return HResult.S_OK;
            }

            if (string.IsNullOrEmpty(entry.SourceFilePath))
                return HResult.E_FAIL;

            var stream = new AutoCloseFileInStream(entry.SourceFilePath);
            _openedStreams.Add(stream);
            inStream = stream;
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int SetOperationResult(int operationResult)
    {
        if (_ct.IsCancellationRequested) return HResult.E_ABORT;
        try
        {
            if (Volatile.Read(ref _currentIndex) >= 0)
                Interlocked.Increment(ref _itemsDone);

            ReportProgress();
            return operationResult == UpdateOperationResult.OK ? HResult.S_OK : HResult.E_FAIL;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public int CryptoGetTextPassword2(int* passwordIsDefined, nint* password)
    {
        try
        {
            if (_password != null)
            {
                if (passwordIsDefined != null) *passwordIsDefined = 1;
                if (password != null) *password = Marshal.StringToBSTR(_password);
            }
            else
            {
                if (passwordIsDefined != null) *passwordIsDefined = 0;
                if (password != null) *password = 0;
            }
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            return Marshal.GetHRForException(ex);
        }
    }

    public void Dispose()
    {
        while (_openedStreams.TryTake(out var stream))
        {
            try { stream.Dispose(); } catch { }
        }
    }

    private void ReportProgress()
    {
        if (_progress == null) return;
        lock (_progressLock)
        {
            int idx = Volatile.Read(ref _currentIndex);
            string? currentItem = (idx >= 0 && idx < _entries.Count)
                ? _entries[idx].ArchivePath
                : null;
            int done = Math.Min(Volatile.Read(ref _itemsDone), _entries.Count);
            _progress.Report(new CreateProgress(
                Volatile.Read(ref _completedBytes),
                Volatile.Read(ref _totalBytes),
                currentItem,
                done,
                _entries.Count));
        }
    }
}
