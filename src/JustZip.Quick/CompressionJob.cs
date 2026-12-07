// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;
using JustZip.Core.Engine;

namespace JustZip.Quick;

/// <summary>
/// 后台线程执行的快速压缩任务：把选中的文件/目录打包成 ZIP 或 7z。
/// <para>
/// 输出路径由 <see cref="ArchiveCreator.SuggestOutputPath"/> 决定（同名自动编号），
/// 创建时再用 <see cref="OverwriteMode.Rename"/> 兜底，保证不覆盖已有文件。
/// </para>
/// </summary>
internal sealed class CompressionJob
{
    /// <summary>快速压缩使用的压缩级别（标准）。</summary>
    private const int CompressionLevel = 5;

    private readonly QuickCommand _command;
    private readonly CompressFormat _format;
    private readonly string _outputPath;
    private readonly CompressionProgressState _state;
    private readonly CancellationToken _ct;
    private readonly object _gate = new();
    private string? _producedPath;
    private Exception? _fatal;

    public CompressionJob(QuickCommand command, CompressFormat format, string outputPath,
        CompressionProgressState state, CancellationToken ct)
    {
        _command = command;
        _format = format;
        _outputPath = outputPath;
        _state = state;
        _ct = ct;
    }

    /// <summary>压缩产物完整路径（成功后才有效）。</summary>
    public string? ProducedPath
    {
        get { lock (_gate) return _producedPath; }
    }

    /// <summary>任务级致命错误。</summary>
    public Exception? FatalError
    {
        get { lock (_gate) return _fatal; }
    }

    /// <summary>执行压缩。</summary>
    /// <exception cref="OperationCanceledException">用户取消</exception>
    public void Run()
    {
        var options = new CreateOptions
        {
            SourcePaths = _command.Paths,
            OutputPath = _outputPath,
            Format = _format,
            Level = CompressionLevel,
            // 7z 固实压缩（对 ZIP 无效，Core 会忽略）。
            Solid = true,
            // 同名时自动改名，绝不覆盖已有文件。
            Overwrite = OverwriteMode.Rename,
        };

        var reporter = new CreateProgressReporter(_state);
        CreateResult result = ArchiveCreator.Create(options, reporter, _ct);

        lock (_gate)
        {
            _producedPath = result.OutputPaths.Count > 0 ? result.OutputPaths[0] : _outputPath;
        }
    }

    public void SetFatalError(Exception ex)
    {
        lock (_gate) _fatal = ex;
    }
}

/// <summary>
/// 压缩进度状态（后台压缩线程与 STA 主线程共享，加锁保护）。
/// </summary>
internal sealed class CompressionProgressState
{
    private readonly object _gate = new();
    private string _targetName = string.Empty;
    private string _currentItem = string.Empty;
    private ulong _completed;
    private ulong _total;
    private int _itemsDone;
    private int _totalItems;

    /// <summary>设置目标压缩包文件名（进度窗第 1 行）。</summary>
    public void SetTarget(string name)
    {
        lock (_gate) _targetName = name;
    }

    /// <summary>更新压缩进度。</summary>
    public void Update(ulong completed, ulong total, string? currentItem, int itemsDone, int totalItems)
    {
        lock (_gate)
        {
            if (completed >= _completed) _completed = completed;
            if (total > 0) _total = total;
            if (!string.IsNullOrEmpty(currentItem)) _currentItem = currentItem;
            if (itemsDone >= _itemsDone) _itemsDone = itemsDone;
            if (totalItems > 0) _totalItems = totalItems;
        }
    }

    /// <summary>取当前快照。</summary>
    public CompressionSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new CompressionSnapshot(
                _targetName,
                _currentItem,
                _itemsDone,
                _totalItems,
                _completed,
                _total);
        }
    }
}

/// <summary>压缩进度快照（不可变）。</summary>
internal readonly record struct CompressionSnapshot(
    string TargetName,
    string CurrentItem,
    int ItemsDone,
    int TotalItems,
    ulong CompletedBytes,
    ulong TotalBytes);

/// <summary>把 Core 的压缩进度转发到共享状态。</summary>
internal sealed class CreateProgressReporter : IProgress<CreateProgress>
{
    private readonly CompressionProgressState _state;

    public CreateProgressReporter(CompressionProgressState state) => _state = state;

    public void Report(CreateProgress value)
        => _state.Update(value.CompletedBytes, value.TotalBytes, value.CurrentItem, value.ItemsDone, value.TotalItems);
}
