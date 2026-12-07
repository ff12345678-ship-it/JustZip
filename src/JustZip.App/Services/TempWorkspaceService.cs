// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.IO;

namespace JustZip.App.Services;

/// <summary>
/// 管理本实例的临时工作目录（%TEMP%\JustZip\run_&lt;guid&gt;\preview\&lt;guid&gt;\ 与 drag\&lt;guid&gt;\）：
/// - 每个运行中的实例在自身根目录下持有独占锁文件，避免多实例互相误删；
/// - 支持随时删除单个预览目录（取消/过期/失败/切换条目时），退出时尽力清理全部目录；
/// - 启动时后台清理上次异常退出遗留的无锁实例目录。
/// </summary>
public sealed class TempWorkspaceService
{
    private const string InstanceDirPrefix = "run_";
    private const string LockFileName = ".instance.lock";

    private readonly object _initLock = new();
    private readonly ConcurrentBag<string> _createdDirs = new();

    private string? _instanceRoot;
    private FileStream? _instanceLockStream;

    private static string RootTemp => Path.Combine(Path.GetTempPath(), "JustZip");

    private string EnsureInstanceRoot()
    {
        lock (_initLock)
        {
            if (_instanceRoot is not null)
                return _instanceRoot;

            string dir = Path.Combine(RootTemp, InstanceDirPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string lockPath = Path.Combine(dir, LockFileName);
            _instanceLockStream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);

            _instanceRoot = dir;
            return dir;
        }
    }

    public string CreatePreviewDirectory()
    {
        string root = EnsureInstanceRoot();
        string dir = Path.Combine(root, "preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        return dir;
    }

    public string CreateDragDirectory()
    {
        string root = EnsureInstanceRoot();
        string dir = Path.Combine(root, "drag", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _createdDirs.Add(dir);
        return dir;
    }

    /// <summary>尽力立即删除指定临时目录（若文件正被外部程序占用则静默忽略，留到退出或下次启动清理）。</summary>
    public void DeleteDirectoryBestEffort(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return;

        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    /// <summary>启动时清理上次异常退出遗留的临时目录（严格跳过正被其他运行中实例锁定的目录）。</summary>
    public void CleanupOrphanedSessionsOnStartup()
    {
        try
        {
            if (!Directory.Exists(RootTemp))
                return;

            string? ownRoot;
            lock (_initLock)
            {
                ownRoot = _instanceRoot;
            }

            foreach (string dir in Directory.EnumerateDirectories(RootTemp, InstanceDirPrefix + "*"))
            {
                if (ownRoot is not null && string.Equals(dir, ownRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                string lockPath = Path.Combine(dir, LockFileName);
                bool canDelete = false;
                try
                {
                    // 尝试以独占方式打开锁文件：若仍被另一个运行中实例持有则抛出 IOException，直接跳过
                    using var probe = new FileStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 1);
                    canDelete = true;
                }
                catch
                {
                    canDelete = false;
                }

                if (canDelete)
                {
                    DeleteDirectoryBestEffort(dir);
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>退出时尽力删除本次创建的全部临时目录（忽略仍被外部程序占用的文件）。</summary>
    public void CleanupBestEffort()
    {
        while (_createdDirs.TryTake(out string? dir))
        {
            DeleteDirectoryBestEffort(dir);
        }

        string? rootToDelete;
        lock (_initLock)
        {
            try { _instanceLockStream?.Dispose(); } catch { }
            _instanceLockStream = null;
            rootToDelete = _instanceRoot;
            _instanceRoot = null;
        }

        DeleteDirectoryBestEffort(rootToDelete);
    }
}
