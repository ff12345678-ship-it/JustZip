// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Text;
using JustZip.Core;

namespace JustZip.Cli;

/// <summary>把解压/压缩进度输出到 stderr，用 \r 覆盖同一行：百分比、速度、当前文件。</summary>
internal sealed class ConsoleProgress : IProgress<ExtractProgress>, IProgress<CreateProgress>
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastBytes;
    private long _lastTicks;
    private double _speedMbPerSecond;
    private bool _wroteAnything;

    public void Report(ExtractProgress value)
        => ReportCore(value.CompletedBytes, value.TotalBytes, value.CurrentItem);

    public void Report(CreateProgress value)
        => ReportCore(value.CompletedBytes, value.TotalBytes, value.CurrentItem);

    private void ReportCore(ulong completedBytes, ulong totalBytes, string? currentItem)
    {
        long now = _clock.ElapsedTicks;
        long bytes = (long)Math.Min(completedBytes, long.MaxValue);

        long deltaTicks = now - _lastTicks;
        if (deltaTicks > 0)
        {
            double seconds = (double)deltaTicks / Stopwatch.Frequency;
            double instant = (bytes - _lastBytes) / seconds / (1024.0 * 1024.0);
            if (instant >= 0)
                _speedMbPerSecond = _speedMbPerSecond <= 0 ? instant : (_speedMbPerSecond * 0.6) + (instant * 0.4);
        }
        _lastBytes = bytes;
        _lastTicks = now;

        string percent = totalBytes > 0
            ? $"{Math.Min(100.0, completedBytes * 100.0 / totalBytes):F1}%"
            : "  ?  ";

        string item = currentItem ?? string.Empty;
        if (item.Length > 40)
            item = "…" + item[^39..];

        var line = new StringBuilder();
        line.Append('\r').Append(percent).Append("  ")
            .Append(_speedMbPerSecond.ToString("F2")).Append(" MB/s  ")
            .Append(item);
        // 补空格覆盖上一行残留
        line.Append(' ', Math.Max(0, 64 - line.Length));

        try
        {
            Console.Error.Write(line.ToString());
        }
        catch (IOException)
        {
            // stderr 不可写时忽略进度
        }
        _wroteAnything = true;
    }

    /// <summary>结束进度行。</summary>
    public void Finish()
    {
        if (!_wroteAnything)
            return;
        try
        {
            Console.Error.WriteLine();
        }
        catch (IOException)
        {
        }
        _wroteAnything = false;
    }
}
