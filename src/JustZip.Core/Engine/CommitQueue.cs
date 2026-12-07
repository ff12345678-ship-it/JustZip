// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace JustZip.Core.Engine;

/// <summary>
/// 把“关闭文件 → 改名到目标 → 设置属性”放到后台并行执行。大量小文件时耗时主要在这里（关闭句柄会触发杀毒扫描）。
/// 在途数量有上限，避免缓冲占用过多内存。只由解码线程调用 Enqueue / DrainIfBlocks / Drain。
/// </summary>
internal sealed class CommitQueue
{
    private const int MaxInFlight = 16;

    private readonly object _gate = new();
    private readonly HashSet<string> _targets = new(StringComparer.OrdinalIgnoreCase);
    private int _inFlight;

    /// <summary>排队提交一个文件。<paramref name="work"/> 自行处理异常。</summary>
    public void Enqueue(string target, Action work)
    {
        lock (_gate)
        {
            while (_inFlight >= MaxInFlight)
                Monitor.Wait(_gate);
            _inFlight++;
            _targets.Add(target);
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                work();
            }
            finally
            {
                lock (_gate)
                {
                    _inFlight--;
                    _targets.Remove(target);
                    Monitor.PulseAll(_gate);
                }
            }
        });
    }

    /// <summary>
    /// 若 <paramref name="path"/> 本身或它的某一级父路径还没落盘，先等全部完成，
    /// 使“目标是否已存在”的判断与串行解压一致（包内重名、文件与目录同名）。
    /// </summary>
    public void DrainIfBlocks(string path)
    {
        lock (_gate)
        {
            if (_inFlight == 0)
                return;

            for (string? p = path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                if (_targets.Contains(p))
                {
                    while (_inFlight > 0)
                        Monitor.Wait(_gate);
                    return;
                }
            }
        }
    }

    /// <summary>等待所有排队的提交完成。</summary>
    public void Drain()
    {
        lock (_gate)
        {
            while (_inFlight > 0)
                Monitor.Wait(_gate);
        }
    }
}
