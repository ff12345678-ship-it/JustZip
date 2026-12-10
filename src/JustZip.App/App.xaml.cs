// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Windows;
using System.Windows.Threading;
using JustZip.App.Models;
using JustZip.App.Services;
using JustZip.App.ViewModels;
using JustZip.App.Views;

namespace JustZip.App;

public partial class App : Application
{
    private readonly SettingsService _settingsService = new();
    private readonly TempWorkspaceService _tempWorkspace = new();
    private ArchiveOperationService? _operations;
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        RegisterGlobalExceptionHandlers();

        _settingsService.Load();
        _ = Task.Run(_tempWorkspace.CleanupOrphanedSessionsOnStartup);
        _operations = new ArchiveOperationService(_settingsService, _tempWorkspace);

        CommandLineRequest request = CommandLineParser.Parse(e.Args);
        ApplyThemeOverride(request.ThemeOverride);

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        switch (request.Mode)
        {
            case AppCommandMode.ExtractDialog:
                HandleExtractDialogMode(request.Files);
                break;

            case AppCommandMode.QuickHandoff:
                HandleQuickHandoffMode(request.Files, request.HandoffMode ?? JustZip.Core.SmartExtractMode.Smart, request.SkipPasswordBook);
                break;

            case AppCommandMode.CompressDialog:
                HandleCompressDialogMode(request.Files);
                break;

            case AppCommandMode.Scan:
                HandleScanMode(request.Files);
                break;

            case AppCommandMode.OpenArchive:
                ShowMainWindowAndOpen(request.Files[0]);
                break;

            default:
                ShowMainWindow();
                break;
        }
    }

    private void ApplyThemeOverride(string? themeOverride)
    {
        if (string.Equals(themeOverride, "light", StringComparison.OrdinalIgnoreCase))
            ThemeMode = ThemeMode.Light;
        else if (string.Equals(themeOverride, "dark", StringComparison.OrdinalIgnoreCase))
            ThemeMode = ThemeMode.Dark;
        else
            ThemeMode = ThemeMode.System;
    }

    private void ShowMainWindow()
    {
        _mainViewModel = new MainViewModel(_settingsService, _operations!);
        var window = new MainWindow(_mainViewModel);
        _mainViewModel.OwnerWindow = window;
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        window.Show();
    }

    private void ShowMainWindowAndOpen(string archivePath)
    {
        ShowMainWindow();
        _ = _mainViewModel!.OpenArchiveAsync(archivePath);
    }

    private void HandleExtractDialogMode(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            MessageBox.Show("未指定需要解压的文件。", "JustZip", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var dlgVm = new ExtractDialogViewModel(_settingsService, files);
        var dlg = new ExtractDialog(dlgVm)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };

        if (dlg.ShowDialog() == true)
        {
            _operations!.RunExtractWithProgress(
                files,
                dlgVm.TargetDirectory,
                dlgVm.ExtractMode,
                dlgVm.OverwriteMode,
                dlgVm.OpenFolderAfterExtract);
        }

        Shutdown();
    }

    private void HandleQuickHandoffMode(IReadOnlyList<string> files, JustZip.Core.SmartExtractMode mode, bool skipPasswordBook)
    {
        if (files.Count == 0)
        {
            Shutdown();
            return;
        }

        // 按压缩包各自所在目录分组直接解压（需要密码时直接弹密码框，不再重复弹“解压到…”对话框，也不弹新窗口）
        foreach (var group in files.GroupBy(
            f => System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(f)) ?? Environment.CurrentDirectory,
            StringComparer.OrdinalIgnoreCase))
        {
            _operations!.RunExtractWithProgress(
                group.ToArray(),
                group.Key,
                mode,
                JustZip.Core.OverwriteMode.Rename,
                openFolderAfter: false,
                skipPasswordBook: skipPasswordBook);
        }

        Shutdown();
    }

    private void HandleCompressDialogMode(IReadOnlyList<string> files)
    {
        var dlgVm = new CompressDialogViewModel(files);
        var dlg = new CompressDialog(dlgVm)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };

        if (dlg.ShowDialog() == true && dlg.ResultOptions is { } options)
        {
            _operations!.RunCompressWithProgress(
                options,
                dlgVm.OpenFolderAfterCompress,
                savePasswordToBook: dlgVm.SavePasswordToBook,
                passwordBookNote: dlgVm.PasswordBookNote);
        }

        Shutdown();
    }

    private void HandleScanMode(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            MessageBox.Show("未指定需要扫描的文件。", "JustZip", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        string filePath = files[0];
        var candidates = _operations!.ScanHiddenArchiveWithProgress(filePath, null);
        if (candidates is null)
        {
            Shutdown();
            return;
        }

        if (candidates.Count == 0)
        {
            MessageBox.Show("未发现隐藏压缩包。", "JustZip 扫描结果", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ShowMainWindowAndOpen(filePath);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Dispose();
        _tempWorkspace.CleanupBestEffort();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string logPath = CrashLogger.LogException(e.Exception, "DispatcherUnhandledException");
        MessageBox.Show(
            $"程序遇到未处理的异常：{e.Exception.Message}\n\n详细日志已保存到：\n{logPath}",
            "JustZip 发生错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        CrashLogger.LogException(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLogger.LogException(e.Exception, "TaskScheduler.UnobservedTaskException");
        e.SetObserved();
    }
}
