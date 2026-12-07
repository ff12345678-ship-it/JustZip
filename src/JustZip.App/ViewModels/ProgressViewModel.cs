// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Windows.Shell;
using System.Windows.Threading;
using JustZip.App.Services;
using JustZip.Core;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace JustZip.App.ViewModels;

/// <summary>
/// 进度窗口 ViewModel：后台线程通过 Thread-safe 快照上报进度，UI 线程用 33ms DispatcherTimer 拉取更新，
/// 避免每个 7z 回调都 Dispatcher.Invoke；速度与剩余时间采用 EMA 平滑。
/// </summary>
public sealed partial class ProgressViewModel : ObservableObject, IDisposable
{
    private const double EmaAlpha = 0.25;

    private readonly object _sync = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();

    private bool _isScanMode;
    private ulong _latestCompletedBytes;
    private ulong _latestTotalBytes;
    private string? _latestCurrentItem;
    private int _latestItemsDone;
    private double _latestScanRatio;

    private ulong _lastSampleBytes;
    private double _lastSampleSeconds;
    private double _emaBytesPerSec;
    private bool _disposed;

    [ObservableProperty] private string _title = "正在处理…";
    [ObservableProperty] private string _subtitle = string.Empty;
    [ObservableProperty] private string _currentItem = "准备中…";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private double _taskbarProgressValue;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private TaskbarItemProgressState _taskbarState = TaskbarItemProgressState.Indeterminate;
    [ObservableProperty] private string _bytesText = string.Empty;
    [ObservableProperty] private string _speedText = "—";
    [ObservableProperty] private string _elapsedText = "00:00";
    [ObservableProperty] private string _remainingText = "计算中…";
    [ObservableProperty] private bool _isCancelling;

    public ProgressViewModel(string title, string subtitle, bool isScanMode = false)
    {
        _title = title;
        _subtitle = subtitle;
        _isScanMode = isScanMode;

        _timer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _timer.Tick += OnTimerTick;
    }

    public CancellationToken CancellationToken => _cts.Token;

    public void Start()
    {
        _stopwatch.Restart();
        _lastSampleSeconds = 0;
        _lastSampleBytes = 0;
        _emaBytesPerSec = 0;
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _stopwatch.Stop();
    }

    /// <summary>供后台线程调用：记录最新的解压进度快照（无 UI 跨线程调度）。</summary>
    public void ReportExtractProgress(ExtractProgress progress)
    {
        lock (_sync)
        {
            _latestCompletedBytes = progress.CompletedBytes;
            _latestTotalBytes = progress.TotalBytes;
            if (!string.IsNullOrEmpty(progress.CurrentItem))
                _latestCurrentItem = progress.CurrentItem;
            _latestItemsDone = progress.ItemsDone;
        }
    }

    /// <summary>供后台线程调用：记录最新的压缩进度快照（无 UI 跨线程调度）。</summary>
    public void ReportCreateProgress(CreateProgress progress)
    {
        lock (_sync)
        {
            _latestCompletedBytes = progress.CompletedBytes;
            _latestTotalBytes = progress.TotalBytes;
            if (!string.IsNullOrEmpty(progress.CurrentItem))
                _latestCurrentItem = progress.CurrentItem;
            _latestItemsDone = progress.ItemsDone;
        }
    }

    /// <summary>供后台线程调用：记录最新的深度扫描比例（0..1）。</summary>
    public void ReportScanProgress(double ratio)
    {
        lock (_sync)
        {
            _latestScanRatio = Math.Clamp(ratio, 0.0, 1.0);
        }
    }

    /// <summary>供后台线程更新副标题（如批量解压切换下一个包）。</summary>
    public void UpdateSubtitle(string subtitle)
    {
        lock (_sync)
        {
            _latestCurrentItem = subtitle;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (IsCancelling)
            return;
        IsCancelling = true;
        CurrentItem = "正在取消…";
        TaskbarState = TaskbarItemProgressState.Paused;
        CancelCommand.NotifyCanExecuteChanged();
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
    }

    private bool CanCancel() => !IsCancelling;

    private void OnTimerTick(object? sender, EventArgs e)
    {
        double elapsedSec = _stopwatch.Elapsed.TotalSeconds;
        ElapsedText = FormatHelper.FormatDuration(_stopwatch.Elapsed);

        if (_isScanMode)
        {
            double ratio;
            lock (_sync)
            {
                ratio = _latestScanRatio;
            }

            if (ratio > 0.001)
            {
                IsIndeterminate = false;
                ProgressPercent = ratio * 100.0;
                TaskbarProgressValue = ratio;
                TaskbarState = IsCancelling ? TaskbarItemProgressState.Paused : TaskbarItemProgressState.Normal;
                BytesText = $"{ProgressPercent:F1}%";
                if (elapsedSec > 0.5 && ratio < 1.0)
                {
                    double remSec = elapsedSec * (1.0 - ratio) / ratio;
                    RemainingText = FormatHelper.FormatDuration(TimeSpan.FromSeconds(remSec));
                }
                else
                {
                    RemainingText = "00:00";
                }
            }
            else
            {
                IsIndeterminate = true;
                TaskbarState = TaskbarItemProgressState.Indeterminate;
                BytesText = "正在扫描…";
                RemainingText = "计算中…";
            }
            return;
        }

        ulong completed, total;
        string? item;
        lock (_sync)
        {
            completed = _latestCompletedBytes;
            total = _latestTotalBytes;
            item = _latestCurrentItem;
        }

        if (!string.IsNullOrEmpty(item) && !IsCancelling)
            CurrentItem = item;

        // 每 >= 0.2 秒采样一次速度并用 EMA 平滑
        double dt = elapsedSec - _lastSampleSeconds;
        if (dt >= 0.2)
        {
            double deltaBytes = completed >= _lastSampleBytes ? (double)(completed - _lastSampleBytes) : 0;
            double instantSpeed = deltaBytes / dt;
            _emaBytesPerSec = _emaBytesPerSec <= 0
                ? instantSpeed
                : (EmaAlpha * instantSpeed) + ((1.0 - EmaAlpha) * _emaBytesPerSec);
            _lastSampleBytes = completed;
            _lastSampleSeconds = elapsedSec;
        }

        SpeedText = FormatHelper.FormatSpeed(_emaBytesPerSec);

        if (total > 0)
        {
            double ratio = Math.Clamp((double)completed / total, 0.0, 1.0);
            IsIndeterminate = false;
            ProgressPercent = ratio * 100.0;
            TaskbarProgressValue = ratio;
            TaskbarState = IsCancelling ? TaskbarItemProgressState.Paused : TaskbarItemProgressState.Normal;
            BytesText = $"{FormatHelper.FormatSize(completed)} / {FormatHelper.FormatSize(total)}（{ProgressPercent:F1}%）";

            if (_emaBytesPerSec > 10 && completed < total)
            {
                double remSec = (total - completed) / _emaBytesPerSec;
                RemainingText = FormatHelper.FormatDuration(TimeSpan.FromSeconds(remSec));
            }
            else if (completed >= total)
            {
                RemainingText = "00:00";
            }
            else
            {
                RemainingText = "计算中…";
            }
        }
        else
        {
            IsIndeterminate = true;
            TaskbarState = TaskbarItemProgressState.Indeterminate;
            BytesText = completed > 0 ? FormatHelper.FormatSize(completed) : "正在处理…";
            RemainingText = "—";
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _cts.Dispose();
    }
}
