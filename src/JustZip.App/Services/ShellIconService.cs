// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JustZip.App.Services;

/// <summary>
/// 通过 Win32 SHGetFileInfo 按扩展名/目录属性获取系统图标并缓存为冻结 BitmapSource。
/// 全程使用 SHGFI_USEFILEATTRIBUTES，零磁盘 I/O，可安全用于虚拟化 ListView。
/// </summary>
public static partial class ShellIconService
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbSizeFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    public static ImageSource? GetIcon(string name, bool isDirectory)
    {
        if (isDirectory)
            return Cache.GetOrAdd(":folder:", _ => FetchIcon("folder", FILE_ATTRIBUTE_DIRECTORY));

        string ext = Path.GetExtension(name);
        string key = string.IsNullOrEmpty(ext) ? ":file:" : ext.ToLowerInvariant();
        string pseudoName = string.IsNullOrEmpty(ext) ? "file" : "file" + ext;
        return Cache.GetOrAdd(key, _ => FetchIcon(pseudoName, FILE_ATTRIBUTE_NORMAL));
    }

    private static ImageSource? FetchIcon(string pseudoPath, uint attributes)
    {
        var shfi = new SHFILEINFO();
        uint flags = SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES;
        nint res = SHGetFileInfoW(pseudoPath, attributes, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
        if (res == 0 || shfi.hIcon == 0)
            return null;

        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                shfi.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            DestroyIcon(shfi.hIcon);
        }
    }
}
