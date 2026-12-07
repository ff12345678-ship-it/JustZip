// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JustZip.App.Services;

/// <summary>右键菜单单个菜单项的注册表配置定义。</summary>
public sealed record ContextMenuOptionDefinition(string RegistryValueName, string DisplayName, string Group);

/// <summary>
/// 系统集成服务（纯 HKCU 注册表操作，无需管理员权限）：
/// 1. 经典右键菜单（IContextMenu）一键开关；
/// 2. 右键菜单直接预览包内文件列表开关与逐项显示控制；
/// 3. 常见压缩包格式文件关联（支持 Windows 默认应用能力声明 + SHChangeNotify 即时刷新）。
/// </summary>
public static partial class SystemIntegrationService
{
    private const string ContextMenuClsid = "{A2CEA23F-D922-41C6-97ED-D8ABE3FF6A84}";
    private const string ProgId = "JustZip.Archive";
    private const string AppSettingsKeyPath = @"Software\JustZip";
    private const string AutoTryPasswordsValueName = "AutoTryPasswords";
    private const string ShellExtSettingsKeyPath = @"Software\JustZip\ShellExt";
    private const string PreviewValueName = "PreviewInContextMenu";

    /// <summary>右键菜单可逐项控制显示/隐藏的菜单项（HKCU\Software\JustZip\ShellExt 下 DWORD，缺省=显示，0=隐藏）。</summary>
    public static IReadOnlyList<ContextMenuOptionDefinition> ContextMenuItemOptions { get; } =
    [
        new("ShowSmartExtract", "智能解压到此处", "解压与查看"),
        new("ShowExtractFolder", "解压到同名文件夹", "解压与查看"),
        new("ShowExtractDialog", "解压到…", "解压与查看"),
        new("ShowOpen", "用 JustZip 打开", "解压与查看"),
        new("ShowScan", "扫描隐藏压缩包", "解压与查看"),
        new("ShowCompressZip", "压缩为 .zip", "压缩"),
        new("ShowCompress7z", "压缩为 .7z", "压缩"),
        new("ShowCompressDialog", "添加到压缩包…", "压缩"),
    ];

    private static readonly string[] FileContextMenuKeys =
    [
        @"Software\Classes\*\shellex\ContextMenuHandlers\JustZip",
        @"Software\Classes\Directory\shellex\ContextMenuHandlers\JustZip",
    ];

    private static readonly string[] LegacyStaticMenuKeys =
    [
        @"Software\Classes\*\shell\JustZip",
        @"Software\Classes\Directory\shell\JustZip",
    ];

    /// <summary>支持一键关联的常见压缩包扩展名。</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
    [
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz",
        ".bz2", ".xz", ".zst", ".iso", ".cab", ".wim", ".001"
    ];

    /// <summary>推荐默认关联的常用格式。</summary>
    public static IReadOnlySet<string> RecommendedExtensions { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz" };

    public static string CurrentExePath =>
        !string.IsNullOrWhiteSpace(Environment.ProcessPath)
            ? Environment.ProcessPath
            : Path.Combine(AppContext.BaseDirectory, "JustZip.exe");

    public static string ShellExtDllPath =>
        Path.Combine(AppContext.BaseDirectory, "JustZip.ShellExt.dll");

    public static bool HasShellExtDll => File.Exists(ShellExtDllPath);

    /// <summary>检测经典右键菜单（IContextMenu）是否已注册。</summary>
    public static bool IsClassicContextMenuEnabled()
    {
        try
        {
            using RegistryKey? handlerKey = Registry.CurrentUser.OpenSubKey(FileContextMenuKeys[0]);
            if (handlerKey?.GetValue(null) is string clsid &&
                string.Equals(clsid, ContextMenuClsid, StringComparison.OrdinalIgnoreCase))
            {
                using RegistryKey? inproc = Registry.CurrentUser.OpenSubKey($@"Software\Classes\CLSID\{ContextMenuClsid}\InprocServer32");
                string? dll = inproc?.GetValue(null) as string;
                return !string.IsNullOrWhiteSpace(dll) && File.Exists(dll);
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>一键开启或关闭经典右键菜单（含压缩包动态预览与文件夹压缩）。</summary>
    public static void SetClassicContextMenuEnabled(bool enabled)
    {
        // 先清理旧版静态菜单键，避免出现两个重复的 JustZip 菜单
        foreach (string legacy in LegacyStaticMenuKeys)
            Registry.CurrentUser.DeleteSubKeyTree(legacy, throwOnMissingSubKey: false);

        if (!enabled)
        {
            foreach (string keyPath in FileContextMenuKeys)
                Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);

            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\CLSID\{ContextMenuClsid}", throwOnMissingSubKey: false);
            NotifyShellAssocChanged();
            return;
        }

        string dllPath = ShellExtDllPath;
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"未找到右键菜单组件：{dllPath}");

        using (RegistryKey inproc = Registry.CurrentUser.CreateSubKey($@"Software\Classes\CLSID\{ContextMenuClsid}\InprocServer32"))
        {
            inproc.SetValue(null, dllPath, RegistryValueKind.String);
            inproc.SetValue("ThreadingModel", "Apartment", RegistryValueKind.String);
        }

        foreach (string keyPath in FileContextMenuKeys)
        {
            using RegistryKey handlerKey = Registry.CurrentUser.CreateSubKey(keyPath);
            handlerKey.SetValue(null, ContextMenuClsid, RegistryValueKind.String);
        }

        NotifyShellAssocChanged();
    }

    /// <summary>读取“自动尝试密码本”设置（HKCU\Software\JustZip\AutoTryPasswords DWORD，缺省=开启，0=关闭，与 Quick / CLI 共用）。</summary>
    public static bool GetAutoTryPasswords()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AppSettingsKeyPath);
            if (key?.GetValue(AutoTryPasswordsValueName) is int v)
                return v != 0;
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>写入“自动尝试密码本”设置（HKCU\Software\JustZip\AutoTryPasswords DWORD，1=开启，0=关闭）。</summary>
    public static void SetAutoTryPasswords(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(AppSettingsKeyPath);
        key.SetValue(AutoTryPasswordsValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    /// <summary>读取“在右键菜单中预览压缩包内容”设置（默认开启）。</summary>
    public static bool GetPreviewInContextMenu() => GetContextMenuOption(PreviewValueName);

    /// <summary>保存“在右键菜单中预览压缩包内容”设置，立即被 ShellExt.dll 生效。</summary>
    public static void SetPreviewInContextMenu(bool enabled) => SetContextMenuOption(PreviewValueName, enabled);

    /// <summary>读取 HKCU\Software\JustZip\ShellExt 下的布尔 DWORD（缺省或非 0 为 true，0 为 false）。</summary>
    public static bool GetContextMenuOption(string valueName)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(ShellExtSettingsKeyPath);
            if (key?.GetValue(valueName) is int v)
                return v != 0;
            return true;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>写入 HKCU\Software\JustZip\ShellExt 下的 DWORD（1=显示，0=隐藏），立即被 ShellExt.dll 生效。</summary>
    public static void SetContextMenuOption(string valueName, bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(ShellExtSettingsKeyPath);
        key.SetValue(valueName, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    /// <summary>检测指定扩展名当前是否已关联给 JustZip。</summary>
    public static bool IsExtensionAssociated(string ext)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ext}");
            if (key?.GetValue(null) is string progId &&
                string.Equals(progId, ProgId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>批量应用文件关联勾选状态。</summary>
    public static void ApplyFileAssociations(IReadOnlySet<string> selectedExtensions)
    {
        string exe = CurrentExePath;
        bool anySelected = selectedExtensions.Count > 0;

        if (anySelected)
        {
            EnsureProgIdRegistered(exe);
        }

        using RegistryKey? capAssoc = anySelected
            ? Registry.CurrentUser.CreateSubKey(@"Software\JustZip\Capabilities\FileAssociations")
            : Registry.CurrentUser.OpenSubKey(@"Software\JustZip\Capabilities\FileAssociations", writable: true);

        foreach (string ext in SupportedExtensions)
        {
            bool want = selectedExtensions.Contains(ext);
            if (want)
            {
                using (RegistryKey extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}"))
                {
                    extKey.SetValue(null, ProgId, RegistryValueKind.String);
                }
                using (RegistryKey openWith = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids"))
                {
                    openWith.SetValue(ProgId, string.Empty, RegistryValueKind.String);
                }
                capAssoc?.SetValue(ext, ProgId, RegistryValueKind.String);
            }
            else
            {
                using RegistryKey? extKey = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ext}", writable: true);
                if (extKey is not null)
                {
                    if (extKey.GetValue(null) is string current &&
                        string.Equals(current, ProgId, StringComparison.OrdinalIgnoreCase))
                    {
                        extKey.DeleteValue(string.Empty, throwOnMissingValue: false);
                    }
                    using RegistryKey? openWith = extKey.OpenSubKey("OpenWithProgids", writable: true);
                    openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
                }
                capAssoc?.DeleteValue(ext, throwOnMissingValue: false);
            }
        }

        if (!anySelected)
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false);
        }

        NotifyShellAssocChanged();
    }

    /// <summary>打开 Windows 系统“默认应用”设置页。</summary>
    public static void OpenWindowsDefaultAppsSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static void EnsureProgIdRegistered(string exePath)
    {
        using (RegistryKey progKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
        {
            progKey.SetValue(null, "JustZip 压缩包", RegistryValueKind.String);
            progKey.SetValue("FriendlyTypeName", "JustZip 压缩包", RegistryValueKind.String);
        }
        using (RegistryKey iconKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\DefaultIcon"))
        {
            iconKey.SetValue(null, $"\"{exePath}\",0", RegistryValueKind.String);
        }
        using (RegistryKey cmdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}\shell\open\command"))
        {
            cmdKey.SetValue(null, $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
        }
        using (RegistryKey capKey = Registry.CurrentUser.CreateSubKey(@"Software\JustZip\Capabilities"))
        {
            capKey.SetValue("ApplicationName", "JustZip", RegistryValueKind.String);
            capKey.SetValue("ApplicationDescription", "免费、无广告、全兼容桌面解压缩软件", RegistryValueKind.String);
        }
        using (RegistryKey regApps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
        {
            regApps.SetValue("JustZip", @"Software\JustZip\Capabilities", RegistryValueKind.String);
        }
    }

    private static void NotifyShellAssocChanged()
    {
        try
        {
            SHChangeNotify(0x08000000, 0x0000, 0, 0); // SHCNE_ASSOCCHANGED | SHCNF_IDLIST
        }
        catch
        {
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int wEventId, uint uFlags, nint dwItem1, nint dwItem2);
}
