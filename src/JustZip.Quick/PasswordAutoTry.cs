// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core;
using JustZip.Core.Engine;
using JustZip.Core.Passwords;
using Microsoft.Win32;

namespace JustZip.Quick;

/// <summary>
/// 快速解压的“自动试密码”开关。
/// <para>开关：注册表 HKCU\Software\JustZip\AutoTryPasswords（DWORD，0 = 关闭，缺省开启），与主程序、命令行共用。</para>
/// </summary>
internal static class PasswordAutoTry
{
    /// <summary>注册表开关所在键。</summary>
    private const string RegistryKeyPath = @"Software\JustZip";

    /// <summary>注册表开关值名（DWORD）。</summary>
    private const string RegistryValueName = "AutoTryPasswords";

    /// <summary>开关只在进程内读取一次。</summary>
    private static readonly bool Enabled = ComputeEnabled();

    /// <summary>是否启用自动试密码（缺省开启）。</summary>
    public static bool IsEnabled => Enabled;

    /// <summary>
    /// 用密码本里的候选密码找一个能用的。
    /// </summary>
    /// <param name="archivePath">压缩包完整路径。</param>
    /// <param name="candidates">候选密码（按优先级排列）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="password">命中时输出正确密码。</param>
    /// <returns>命中返回 true；没命中或任何异常返回 false（调用方应退回“交接给主程序”）。</returns>
    public static bool TryFindPassword(
        string archivePath,
        IEnumerable<string> candidates,
        CancellationToken ct,
        out string? password)
    {
        password = null;
        try
        {
            if (!IsEnabled)
                return false;

            string[] list = candidates
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (list.Length == 0)
                return false;

            // PasswordFinder 忽略 options 里的 Password / PasswordProvider，只用扫描相关选项。
            PasswordFindResult found = PasswordFinder.Find(archivePath, list, new OpenOptions(), ct);
            if (found.Status != PasswordFindStatus.Found || string.IsNullOrEmpty(found.Password))
                return false;

            password = found.Password;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 密码本只是辅助（文件损坏、接口不可用等）：任何异常都退回“交接给主程序”。
            password = null;
            return false;
        }
    }

    /// <summary>
    /// 用密码本里的候选密码查找并直接打开压缩包会话。
    /// </summary>
    public static bool TryFindAndOpen(
        string archivePath,
        IEnumerable<string> candidates,
        bool headerEncrypted,
        IProgress<(int Tried, int Total)>? progress,
        CancellationToken ct,
        out string? password,
        out ArchiveSession? session)
    {
        password = null;
        session = null;
        try
        {
            if (!IsEnabled)
                return false;

            string[] list = candidates
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (list.Length == 0)
                return false;

            PasswordOpenResult found = PasswordFinder.FindAndOpen(
                archivePath,
                list,
                new OpenOptions(),
                headerEncrypted: headerEncrypted,
                progress: progress,
                ct: ct);

            if (found.Status != PasswordFindStatus.Found || string.IsNullOrEmpty(found.Password) || found.Session is null)
            {
                found.Dispose();
                return false;
            }

            password = found.Password;
            session = found.Session;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            session?.Dispose();
            session = null;
            password = null;
            return false;
        }
    }

    /// <summary>读开关，缺省开启。</summary>
    private static bool ComputeEnabled()
    {
        return ReadRegistrySwitch() ?? true;
    }

    /// <summary>读注册表 DWORD；没有该值返回 null（表示“未设置”）。</summary>
    private static bool? ReadRegistrySwitch()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key is null)
                return null;

            return key.GetValue(RegistryValueName) switch
            {
                int i => i != 0,
                long l => l != 0,
                string s => ParseSwitchText(s),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>解析注册表里写成字符串的开关值（"0"/"1"/"true"/"false"）。</summary>
    private static bool ParseSwitchText(string text)
    {
        string t = text.Trim();
        if (bool.TryParse(t, out bool b))
            return b;
        if (int.TryParse(t, out int i))
            return i != 0;
        return true;
    }
}
