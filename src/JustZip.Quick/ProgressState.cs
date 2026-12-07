// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace JustZip.Quick;

/// <summary>
/// 后台解压线程与 STA 主线程之间共享的进度状态（加锁保护）。
/// 总体进度 = 文件序号 + 当前文件百分比：每个压缩包在进度条上占 1/1_000_000 的刻度。
/// </summary>
internal sealed class ProgressState
{
    private const ulong UnitsPerFile = 1_000_000;

    private readonly object _gate = new();
    private string _archiveName = string.Empty;
    private string _currentItem = string.Empty;
    private ulong _completed;
    private ulong _total;
    private int _fileIndex;
    private int _fileCount = 1;

    /// <summary>开始处理第 <paramref name="index"/> 个压缩包（从 0 开始）。</summary>
    public void BeginFile(int index, int count, string archiveName)
    {
        lock (_gate)
        {
            _fileIndex = index;
            _fileCount = count < 1 ? 1 : count;
            _archiveName = archiveName;
            _currentItem = string.Empty;
            _completed = 0;
            _total = 0;
        }
    }

    /// <summary>更新当前文件的进度。</summary>
    public void Update(ulong completed, ulong total, string? currentItem)
    {
        lock (_gate)
        {
            if (completed >= _completed) _completed = completed;
            if (total > 0) _total = total;
            if (!string.IsNullOrEmpty(currentItem)) _currentItem = currentItem;
        }
    }

    /// <summary>取当前快照。</summary>
    public ProgressSnapshot Snapshot()
    {
        lock (_gate)
        {
            double fraction = _total > 0 ? Math.Clamp((double)_completed / (double)_total, 0d, 1d) : 0d;
            ulong overallTotal = (ulong)_fileCount * UnitsPerFile;
            ulong overallDone = (ulong)_fileIndex * UnitsPerFile + (ulong)(fraction * UnitsPerFile);
            if (overallDone > overallTotal) overallDone = overallTotal;

            return new ProgressSnapshot(
                _archiveName,
                _currentItem,
                _fileIndex + 1,
                _fileCount,
                overallDone,
                overallTotal,
                _completed,
                _total);
        }
    }
}

/// <summary>进度快照（不可变）。</summary>
internal readonly record struct ProgressSnapshot(
    string ArchiveName,
    string CurrentItem,
    int FileNumber,
    int FileCount,
    ulong OverallCompleted,
    ulong OverallTotal,
    ulong CurrentCompleted,
    ulong CurrentTotal);
