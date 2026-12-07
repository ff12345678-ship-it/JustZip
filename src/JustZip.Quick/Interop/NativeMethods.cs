// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;

namespace JustZip.Quick.Interop;

/// <summary>
/// Quick 用到的 Win32 入口点。全部用 [LibraryImport] 源码生成 P/Invoke，兼容 NativeAOT（无反射、无 dynamic）。
/// </summary>
internal static partial class NativeMethods
{
    // ---- 常量 ----
    internal const uint CLSCTX_INPROC_SERVER = 0x00000001;
    internal const uint COINIT_APARTMENTTHREADED = 0x00000002;

    // IProgressDialog::StartProgressDialog 的 dwFlags（shlobj_core.h）
    internal const uint PROGDLG_NORMAL = 0x00000000;
    internal const uint PROGDLG_NOMINIMIZE = 0x00000008;

    // PeekMessage 的 wRemoveMsg
    internal const uint PM_REMOVE = 0x00000001;

    // MsgWaitForMultipleObjects 的 dwWakeMask
    internal const uint QS_ALLINPUT = 0x00FF0000;

    // MsgWaitForMultipleObjects 返回值
    internal const uint WAIT_OBJECT_0 = 0x00000000;
    internal const uint WAIT_TIMEOUT = 0x00000102;
    internal const uint WAIT_FAILED = 0xFFFFFFFF;

    // MessageBoxW 的 uType
    internal const uint MB_OK = 0x00000000;
    internal const uint MB_ICONERROR = 0x00000010;
    internal const uint MB_ICONWARNING = 0x00000030;
    internal const uint MB_ICONINFORMATION = 0x00000040;

    /// <summary>Win32 MSG 结构（不用 System.Drawing，避免额外依赖）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int x;
        public int y;
    }

    // ---- COM ----

    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();

    // ---- 窗口 / 消息 ----

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int MessageBoxW(nint hWnd, string lpText, string lpCaption, uint uType);

    [LibraryImport("user32.dll", SetLastError = true)]
    internal static partial uint MsgWaitForMultipleObjects(uint nCount, nint[] pHandles, int fWaitAll, uint dwMilliseconds, uint dwWakeMask);

    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    internal static partial int PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [LibraryImport("user32.dll", EntryPoint = "TranslateMessage")]
    internal static partial int TranslateMessage(ref MSG lpMsg);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    internal static partial nint DispatchMessageW(ref MSG lpMsg);

    // ---- 其它 ----

    [LibraryImport("kernel32.dll", EntryPoint = "GetTickCount64")]
    internal static partial ulong GetTickCount64();
}
