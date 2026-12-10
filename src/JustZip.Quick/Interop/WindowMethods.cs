// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;

namespace JustZip.Quick.Interop;

/// <summary>
/// 自绘进度窗用到的窗口 / GDI 入口点。全部是 blittable 的 [LibraryImport]，兼容 NativeAOT。
/// </summary>
internal static unsafe partial class WindowMethods
{
    // ---- 窗口消息 ----
    internal const uint WM_DESTROY = 0x0002;
    internal const uint WM_CLOSE = 0x0010;
    internal const uint WM_ERASEBKGND = 0x0014;
    internal const uint WM_PAINT = 0x000F;
    internal const uint WM_SETFONT = 0x0030;
    internal const uint WM_SETICON = 0x0080;
    internal const uint WM_COMMAND = 0x0111;
    internal const uint WM_DPICHANGED = 0x02E0;

    // ---- 窗口样式 ----
    internal const uint WS_CAPTION = 0x00C00000;
    internal const uint WS_SYSMENU = 0x00080000;
    internal const uint WS_MINIMIZEBOX = 0x00020000;
    internal const uint WS_CLIPCHILDREN = 0x02000000;
    internal const uint WS_CHILD = 0x40000000;
    internal const uint WS_VISIBLE = 0x10000000;
    internal const uint WS_TABSTOP = 0x00010000;
    internal const uint WS_EX_APPWINDOW = 0x00040000;
    internal const uint BS_DEFPUSHBUTTON = 0x00000001;

    internal const int CW_USEDEFAULT = unchecked((int)0x80000000);
    internal const int SW_SHOW = 5;
    internal const int IDC_ARROW = 32512;
    internal const int SM_CXSCREEN = 0;
    internal const int SM_CYSCREEN = 1;

    internal const uint SWP_NOZORDER = 0x0004;
    internal const uint SWP_NOACTIVATE = 0x0010;

    internal const int ICON_SMALL = 0;
    internal const int ICON_BIG = 1;

    // ---- DrawText 标志 ----
    internal const uint DT_RIGHT = 0x0002;
    internal const uint DT_VCENTER = 0x0004;
    internal const uint DT_SINGLELINE = 0x0020;
    internal const uint DT_NOPREFIX = 0x0800;
    internal const uint DT_PATH_ELLIPSIS = 0x4000;
    internal const uint DT_END_ELLIPSIS = 0x8000;

    internal const uint DI_NORMAL = 0x0003;
    internal const uint SRCCOPY = 0x00CC0020;
    internal const int NULL_PEN = 8;
    internal const int TRANSPARENT = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PAINTSTRUCT
    {
        public nint hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        public fixed byte rgbReserved[32];
    }

    // ---- user32 ----

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    internal static partial ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial nint CreateWindowExW(uint exStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    internal static partial nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    internal static partial nint LoadCursorW(nint instance, nint cursorName);

    [LibraryImport("user32.dll")]
    internal static partial int ShowWindow(nint hwnd, int cmd);

    [LibraryImport("user32.dll")]
    internal static partial int DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    internal static partial nint BeginPaint(nint hwnd, out PAINTSTRUCT ps);

    [LibraryImport("user32.dll")]
    internal static partial int EndPaint(nint hwnd, in PAINTSTRUCT ps);

    [LibraryImport("user32.dll")]
    internal static partial int InvalidateRect(nint hwnd, nint rect, int erase);

    [LibraryImport("user32.dll")]
    internal static partial int GetClientRect(nint hwnd, out RECT rect);

    [LibraryImport("user32.dll")]
    internal static partial int FillRect(nint hdc, in RECT rect, nint brush);

    [LibraryImport("user32.dll", EntryPoint = "DrawTextW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int DrawTextW(nint hdc, string text, int length, ref RECT rect, uint format);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int SetWindowTextW(nint hwnd, string text);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForSystem();

    [LibraryImport("user32.dll")]
    internal static partial int AdjustWindowRectExForDpi(ref RECT rect, uint style, int hasMenu, uint exStyle, uint dpi);

    [LibraryImport("user32.dll")]
    internal static partial int SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    internal static partial nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    internal static partial int EnableWindow(nint hwnd, int enable);

    [LibraryImport("user32.dll")]
    internal static partial int DrawIconEx(nint hdc, int x, int y, nint icon, int cx, int cy, uint step, nint brush, uint flags);

    [LibraryImport("user32.dll")]
    internal static partial int DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    internal static partial int SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    internal static partial int GetSystemMetrics(int index);

    // ---- gdi32 ----

    [LibraryImport("gdi32.dll")]
    internal static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    internal static partial nint CreateCompatibleBitmap(nint hdc, int width, int height);

    [LibraryImport("gdi32.dll")]
    internal static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport("gdi32.dll")]
    internal static partial int DeleteObject(nint obj);

    [LibraryImport("gdi32.dll")]
    internal static partial int DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    internal static partial int BitBlt(nint dest, int x, int y, int cx, int cy, nint src, int x1, int y1, uint rop);

    [LibraryImport("gdi32.dll")]
    internal static partial nint CreateSolidBrush(uint colorRef);

    [LibraryImport("gdi32.dll")]
    internal static partial nint GetStockObject(int index);

    [LibraryImport("gdi32.dll")]
    internal static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll")]
    internal static partial uint SetTextColor(nint hdc, uint colorRef);

    [LibraryImport("gdi32.dll")]
    internal static partial int RoundRect(nint hdc, int left, int top, int right, int bottom, int width, int height);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateFontW(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string faceName);

    // ---- 其它 ----

    [LibraryImport("shell32.dll", EntryPoint = "ExtractIconExW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint ExtractIconExW(string file, int index, out nint large, out nint small, uint count);

    [LibraryImport("dwmapi.dll")]
    internal static partial int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, uint size);

    [LibraryImport("uxtheme.dll", EntryPoint = "SetWindowTheme", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int SetWindowTheme(nint hwnd, string? subAppName, string? subIdList);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    internal static partial nint GetModuleHandleW(nint moduleName);
}
