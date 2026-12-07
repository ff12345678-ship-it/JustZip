// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Quick.Interop;

namespace JustZip.Quick;

/// <summary>轻量 UI 辅助：消息框提示与尺寸格式化。</summary>
internal static class Ui
{
    /// <summary>错误提示框（中文）。</summary>
    public static void ShowError(string text) => Show(text, "JustZip", NativeMethods.MB_OK | NativeMethods.MB_ICONERROR);

    /// <summary>警告提示框（中文）。</summary>
    public static void ShowWarning(string text) => Show(text, "JustZip", NativeMethods.MB_OK | NativeMethods.MB_ICONWARNING);

    /// <summary>信息提示框（中文）。</summary>
    public static void ShowInfo(string text) => Show(text, "JustZip", NativeMethods.MB_OK | NativeMethods.MB_ICONINFORMATION);

    private static void Show(string text, string caption, uint type)
    {
        try { NativeMethods.MessageBoxW(0, text, caption, type); }
        catch { }
    }

    /// <summary>格式化字节数为可读文本。</summary>
    public static string FormatSize(double bytes)
    {
        if (double.IsNaN(bytes) || double.IsInfinity(bytes) || bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024d && u < units.Length - 1)
        {
            v /= 1024d;
            u++;
        }
        return u == 0 ? $"{v:0} {units[u]}" : $"{v:0.0} {units[u]}";
    }
}
