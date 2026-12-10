// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using JustZip.Core;
using JustZip.Core.Engine;
using JustZip.Quick.Interop;

namespace JustZip.Quick;

/// <summary>
/// JustZip.Quick —— 右键菜单“智能解压 / 解压到此处 / 解压到同名文件夹”与
/// “压缩为 ZIP / 压缩为 7z”的快速路径。
/// <para>
/// 架构：STA 主线程负责创建并刷新自绘进度窗（ProgressWindowHost）并泵消息；
/// 解压在后台线程执行（每个压缩包一个 ArchiveSession，用完即弃）；
/// 压缩同样在后台线程执行（一次调用 Core 的 ArchiveCreator.Create）。
/// 遇到需要交互的情况（需要密码、无法识别）不弹自己的输入框，
/// 而是交接给同目录的 JustZip.exe --extract-dialog --list。
/// </para>
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        int hr = NativeMethods.CoInitializeEx(0, NativeMethods.COINIT_APARTMENTTHREADED);
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Ui.ShowError((IsCompressArgs(args) ? "JustZip 快速压缩出错：\n" : "JustZip 快速解压出错：\n") + ex.Message);
            return 1;
        }
        finally
        {
            // S_OK / S_FALSE：需要配对 CoUninitialize；RPC_E_CHANGED_MODE 则不碰
            if (hr == 0 || hr == 1)
                NativeMethods.CoUninitialize();
        }
    }

    /// <summary>首参数是否为压缩命令（zip / 7z）。</summary>
    private static bool IsCompressArgs(IReadOnlyList<string> args)
        => args.Count > 0
            && (args[0].Equals("zip", StringComparison.OrdinalIgnoreCase)
                || args[0].Equals("7z", StringComparison.OrdinalIgnoreCase));

    private static int Run(IReadOnlyList<string> args)
    {
        QuickCommand command;
        try
        {
            command = QuickCommand.Parse(args);
        }
        catch (Exception ex)
        {
            Ui.ShowError(ex.Message);
            return 2;
        }

        if (command.Paths.Count == 0)
            return 0;

        return command.IsCompression ? RunCompression(command) : RunExtraction(command);
    }

    /// <summary>解压流程（smart / here / folder）：行为与既有版本完全一致。</summary>
    private static int RunExtraction(QuickCommand command)
    {
        using var dialog = new ProgressWindowHost();
        bool hasDialog = dialog.TryCreate();
        if (hasDialog)
        {
            dialog.Start(command.Title);
            dialog.SetLine(0, "正在准备…");
            dialog.SetLine(1, string.Empty);
            dialog.SetLine(2, string.Empty);
        }

        var state = new ProgressState();
        using var cts = new CancellationTokenSource();
        var job = new ExtractionJob(command, state, cts.Token);
        using var done = new ManualResetEventSlim(false);

        var worker = new Thread(() =>
        {
            try
            {
                job.Run();
            }
            catch (Exception ex)
            {
                job.SetFatalError(ex);
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = false,
            Name = "JustZip.Quick.Extract",
        };
        worker.Start();

        PumpMessages(done, dialog, state, cts);

        // 最后刷新一次并关闭进度窗
        RefreshProgress(dialog, state, null);
        dialog.Stop();
        DrainMessages();

        IReadOnlyList<string> handoff = job.Handoff;
        if (handoff.Count > 0)
            HandOff(handoff, command.Mode, job.BookTriedWithoutHit);

        if (job.FatalError is { } fatal)
            Ui.ShowError("JustZip 快速解压出错：\n" + fatal.Message);

        IReadOnlyList<string> errors = job.Errors;
        if (errors.Count > 0)
            Ui.ShowError(BuildErrorSummary(errors));

        // 右键快速解压产物就在当前目录旁，默认静默完成，不再额外弹出新资源管理器窗口。
        return errors.Count > 0 || job.FatalError is not null ? 1 : 0;
    }

    /// <summary>快速压缩流程（zip / 7z）：静默压缩到当前目录旁。</summary>
    private static int RunCompression(QuickCommand command)
    {
        CompressFormat format = command.Format!.Value;

        // 先定输出路径：既能立刻显示目标文件名，也保证同名时自动避让。
        string outputPath;
        try
        {
            outputPath = ArchiveCreator.SuggestOutputPath(command.Paths, format, avoidCollision: true);
        }
        catch (Exception ex)
        {
            Ui.ShowError("无法确定压缩包保存位置：\n" + ex.Message);
            return 1;
        }

        string targetName = Path.GetFileName(outputPath);

        using var dialog = new ProgressWindowHost();
        bool hasDialog = dialog.TryCreate();
        if (hasDialog)
        {
            dialog.Start(command.Title);
            dialog.SetLine(0, targetName);
            dialog.SetLine(1, string.Empty);
            dialog.SetLine(2, string.Empty);
        }

        var state = new CompressionProgressState();
        state.SetTarget(targetName);

        using var cts = new CancellationTokenSource();
        var job = new CompressionJob(command, format, outputPath, state, cts.Token);
        using var done = new ManualResetEventSlim(false);

        var worker = new Thread(() =>
        {
            try
            {
                job.Run();
            }
            catch (Exception ex)
            {
                job.SetFatalError(ex);
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = false,
            Name = "JustZip.Quick.Compress",
        };
        worker.Start();

        PumpCompressionMessages(done, dialog, state, cts);

        // 最后刷新一次并关闭进度窗
        RefreshCompressionProgress(dialog, state, null);
        dialog.Stop();
        DrainMessages();

        if (job.FatalError is { } fatal)
        {
            // 用户取消：正常退出，不弹错误框。
            if (cts.IsCancellationRequested || fatal is OperationCanceledException)
                return 0;

            Ui.ShowError("JustZip 压缩出错：\n" + fatal.Message);
            return 1;
        }

        if (job.ProducedPath is not { } produced || !File.Exists(produced))
        {
            Ui.ShowError("压缩已结束，但没有找到生成的压缩包：\n" + outputPath);
            return 1;
        }

        // 右键快速压缩产物就在当前目录旁，静默完成即可，不再额外弹出新资源管理器窗口。
        return 0;
    }

    /// <summary>主线程消息循环（压缩）：等待后台线程完成，同时泵消息、刷新进度、轮询取消。</summary>
    private static void PumpCompressionMessages(ManualResetEventSlim done, ProgressWindowHost dialog,
        CompressionProgressState state, CancellationTokenSource cts)
    {
        nint[] handles = { done.WaitHandle.SafeWaitHandle.DangerousGetHandle() };

        bool sampled = false;
        ulong lastBytes = 0;
        long lastTick = (long)NativeMethods.GetTickCount64();
        double speed = 0;

        while (!done.IsSet)
        {
            uint r = NativeMethods.MsgWaitForMultipleObjects(1, handles, 0, 50, NativeMethods.QS_ALLINPUT);
            if (r == NativeMethods.WAIT_OBJECT_0)
                break;

            if (r == NativeMethods.WAIT_FAILED)
            {
                Thread.Sleep(10);
                continue;
            }

            if (r == NativeMethods.WAIT_OBJECT_0 + 1)
                DrainMessages();

            CompressionSnapshot snap = state.Snapshot();

            // 速度：按累计字节增量算（压缩的 CompletedBytes 是整包累计值，无需按文件重置采样）。
            long now = (long)NativeMethods.GetTickCount64();
            if (!sampled)
            {
                sampled = true;
                lastBytes = snap.CompletedBytes;
                lastTick = now;
            }
            else
            {
                double dt = (now - lastTick) / 1000d;
                if (dt >= 0.25d)
                {
                    double instant = (snap.CompletedBytes - lastBytes) / dt;
                    speed = speed <= 0 ? instant : speed * 0.7 + instant * 0.3;
                    lastBytes = snap.CompletedBytes;
                    lastTick = now;
                }
            }

            RefreshCompressionProgress(dialog, state, (snap, speed));

            if (dialog.HasUserCancelled && !cts.IsCancellationRequested)
                cts.Cancel();
        }
    }

    /// <summary>刷新压缩进度：第 1 行目标文件名，第 2 行当前文件，第 3 行速度与条目进度。</summary>
    private static void RefreshCompressionProgress(ProgressWindowHost dialog, CompressionProgressState state,
        (CompressionSnapshot Snapshot, double Speed)? extra)
    {
        if (!dialog.Available)
            return;

        CompressionSnapshot snap = state.Snapshot();
        double speed = extra?.Speed ?? 0;

        string target = string.IsNullOrEmpty(snap.TargetName) ? "压缩包" : snap.TargetName;
        dialog.SetLine(0, target);
        dialog.SetLine(1, snap.CurrentItem);
        dialog.SetLine(2, $"速度 {Ui.FormatSize(speed)}/s · {snap.ItemsDone}/{snap.TotalItems} 个");

        // 进度条优先用字节数；没有字节信息时退化为按条目数估算。
        ulong total = snap.TotalBytes;
        ulong done = snap.CompletedBytes;
        if (total <= 0)
        {
            total = 1000;
            done = snap.TotalItems > 0 ? (ulong)(snap.ItemsDone * 1000L / snap.TotalItems) : 0;
        }
        dialog.SetProgress64(Math.Min(done, total), total);
    }

    /// <summary>主线程消息循环：等待后台线程完成，同时泵消息、刷新进度、轮询取消。</summary>
    private static void PumpMessages(ManualResetEventSlim done, ProgressWindowHost dialog,
        ProgressState state, CancellationTokenSource cts)
    {
        nint[] handles = { done.WaitHandle.SafeWaitHandle.DangerousGetHandle() };

        int lastFileNumber = -1;
        ulong lastBytes = 0;
        long lastTick = (long)NativeMethods.GetTickCount64();
        double speed = 0;

        while (!done.IsSet)
        {
            uint r = NativeMethods.MsgWaitForMultipleObjects(1, handles, 0, 50, NativeMethods.QS_ALLINPUT);
            if (r == NativeMethods.WAIT_OBJECT_0)
                break;

            if (r == NativeMethods.WAIT_FAILED)
            {
                Thread.Sleep(10);
                continue;
            }

            if (r == NativeMethods.WAIT_OBJECT_0 + 1)
                DrainMessages();

            ProgressSnapshot snap = state.Snapshot();

            // 速度：按当前文件的字节增量算，换文件时重置采样
            long now = (long)NativeMethods.GetTickCount64();
            if (snap.FileNumber != lastFileNumber)
            {
                lastFileNumber = snap.FileNumber;
                lastBytes = snap.CurrentCompleted;
                lastTick = now;
                speed = 0;
            }
            else
            {
                double dt = (now - lastTick) / 1000d;
                if (dt >= 0.25d)
                {
                    double instant = (snap.CurrentCompleted - lastBytes) / dt;
                    speed = speed <= 0 ? instant : speed * 0.7 + instant * 0.3;
                    lastBytes = snap.CurrentCompleted;
                    lastTick = now;
                }
            }

            RefreshProgress(dialog, state, (snap, speed));

            if (dialog.HasUserCancelled && !cts.IsCancellationRequested)
                cts.Cancel();
        }
    }

    private static void RefreshProgress(ProgressWindowHost dialog, ProgressState state,
        (ProgressSnapshot Snapshot, double Speed)? extra)
    {
        if (!dialog.Available)
            return;

        ProgressSnapshot snap = state.Snapshot();
        double speed = extra?.Speed ?? 0;

        string name = string.IsNullOrEmpty(snap.ArchiveName) ? "压缩包" : snap.ArchiveName;
        dialog.SetLine(0, $"正在解压 {name}");
        dialog.SetLine(1, snap.CurrentItem);
        string stats = $"速度 {Ui.FormatSize(speed)}/s · 第 {snap.FileNumber}/{snap.FileCount} 个";
        // 只有一个压缩包时才估剩余时间（多个包时按单个文件估算会误导）
        if (snap.FileCount == 1 && speed > 1d && snap.CurrentTotal > snap.CurrentCompleted)
        {
            double remaining = (snap.CurrentTotal - snap.CurrentCompleted) / speed;
            if (remaining < 359999d)
                stats += $" · 剩余 {FormatDuration(remaining)}";
        }
        dialog.SetLine(2, stats);
        dialog.SetProgress64(snap.OverallCompleted, snap.OverallTotal);
    }

    /// <summary>把秒数格式化成 m:ss / h:mm:ss。</summary>
    private static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0d, Math.Ceiling(seconds)));
        return t.TotalHours >= 1d
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }
    /// <summary>排空线程消息队列（进度对话框的按钮/动画都靠它）。</summary>
    private static void DrainMessages()
    {
        while (NativeMethods.PeekMessageW(out NativeMethods.MSG msg, 0, 0, 0, NativeMethods.PM_REMOVE) != 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);
        }
    }

    /// <summary>把需要交互的文件交接给同目录的 JustZip.exe（直接沿用原快速解压模式，不重复弹“解压到…”配置框）。</summary>
    private static void HandOff(IReadOnlyList<string> paths, QuickMode mode, bool skipPasswordBook)
    {
        string listFile;
        try
        {
            listFile = PathListFile.Write(paths);
        }
        catch (Exception ex)
        {
            Ui.ShowError("无法写入交接列表文件：\n" + ex.Message);
            return;
        }

        string exe = Path.Combine(AppContext.BaseDirectory, "JustZip.exe");
        if (!File.Exists(exe))
        {
            Ui.ShowError(
                "以下文件需要主程序处理（需要密码或无法识别），但没有找到 JustZip.exe：\n\n" +
                string.Join("\n", paths) +
                $"\n\n列表文件：{listFile}");
            return;
        }

        string modeArg = mode switch
        {
            QuickMode.Here => "here",
            QuickMode.Folder => "folder",
            _ => "smart",
        };

        try
        {
            Process.Start(new ProcessStartInfo(exe, $"--quick-handoff {modeArg}{(skipPasswordBook ? " --skip-book" : string.Empty)} --list \"{listFile}\"")
            {
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            Ui.ShowError("启动 JustZip.exe 失败：\n" + ex.Message);
        }
    }

    private static string BuildErrorSummary(IReadOnlyList<string> errors)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("以下文件解压失败：\n\n");
        foreach (string e in errors)
        {
            sb.Append("· ");
            sb.Append(e);
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
