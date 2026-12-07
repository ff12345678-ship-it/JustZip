// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace JustZip.Quick.Interop;

/// <summary>
/// 系统外壳进度对话框（Shell IProgressDialog）。
/// <para>
/// 方法顺序、参数类型必须与 Windows SDK 的 shlobj_core.h 中的 vtable 严格一致，不可调整。
/// 字符串参数按 LPCWSTR 处理，由调用方分配/释放（见 <see cref="ProgressDialogHost"/>）。
/// BOOL 一律用 int 表示，返回非 0 为真。
/// </para>
/// </summary>
[GeneratedComInterface]
[Guid("EBBC7C04-315E-11d2-B62F-006097DF5BD4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IProgressDialog
{
    /// <summary>显示进度对话框（模态/非模态由 flags 决定）。</summary>
    [PreserveSig] int StartProgressDialog(nint hwndParent, nint punkEnableModless, uint dwFlags, nint pvReserved);

    /// <summary>关闭进度对话框。</summary>
    [PreserveSig] int StopProgressDialog();

    /// <summary>设置标题文字。</summary>
    [PreserveSig] int SetTitle(nint pwzTitle);

    /// <summary>设置动画资源（一般不用）。</summary>
    [PreserveSig] int SetAnimation(nint hInstAnimation, uint idAnimation);

    /// <summary>用户是否点击了取消按钮。返回非 0 表示已取消。</summary>
    [PreserveSig] int HasUserCancelled();

    /// <summary>设置进度（32 位，仅用于 &lt;4GB 的老接口）。</summary>
    [PreserveSig] int SetProgress(uint dwCompleted, uint dwTotal);

    /// <summary>设置进度（64 位，支持 &gt;4GB）。</summary>
    [PreserveSig] int SetProgress64(ulong ullCompleted, ulong ullTotal);

    /// <summary>设置第 0/1/2 行文本。</summary>
    [PreserveSig] int SetLine(uint dwLineNum, nint pwzString, int fCompactPath, nint pvReserved);

    /// <summary>设置点击取消后显示的提示文字。</summary>
    [PreserveSig] int SetCancelMsg(nint pwzCancelMsg, nint pvReserved);

    /// <summary>计时器动作（PDTIMER_*）。</summary>
    [PreserveSig] int Timer(uint dwTimerAction, nint pvReserved);
}
