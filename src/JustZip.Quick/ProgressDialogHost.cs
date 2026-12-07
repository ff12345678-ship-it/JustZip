// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JustZip.Quick.Interop;

namespace JustZip.Quick;

/// <summary>
/// 系统进度对话框（IProgressDialog）的封装。所有调用必须发生在创建它的 STA 线程上。
/// <para>
/// 字符串按 LPCWSTR 传入：调用前用 <see cref="Marshal.StringToHGlobalUni"/> 分配，调用后立即释放。
/// 任何 COM 调用都不允许异常逃逸（对话框消失不应导致程序崩溃）。
/// </para>
/// </summary>
internal sealed class ProgressDialogHost : IDisposable
{
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    private static readonly Guid Clsid = new("F8383852-FCD3-11d1-A6B9-006097DF5BD4");
    private static readonly Guid Iid = new("EBBC7C04-315E-11d2-B62F-006097DF5BD4");

    private IProgressDialog? _dialog;
    private object? _comObject;
    private bool _started;
    private bool _disposed;

    /// <summary>进度对话框是否可用（创建失败时为 false，程序仍可继续解压，只是不显示 UI）。</summary>
    public bool Available => _dialog is not null;

    /// <summary>创建系统进度对话框实例；失败返回 false（不抛异常）。</summary>
    public bool TryCreate()
    {
        if (_disposed) return false;
        if (_dialog is not null) return true;

        nint ptr = 0;
        int hr;
        try
        {
            hr = NativeMethods.CoCreateInstance(in Clsid, 0, NativeMethods.CLSCTX_INPROC_SERVER, in Iid, out ptr);
        }
        catch
        {
            return false;
        }

        if (hr != 0 || ptr == 0)
            return false;

        try
        {
            object obj = ComWrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
            _comObject = obj;
            _dialog = (IProgressDialog)obj;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            // ComWrappers 内部已 AddRef，这里释放我们自己那一份引用。
            try { Marshal.Release(ptr); } catch { }
        }
    }

    /// <summary>显示对话框并设置标题。</summary>
    public void Start(string title)
    {
        if (_dialog is null || _started) return;
        try
        {
            _dialog.StartProgressDialog(0, 0, NativeMethods.PROGDLG_NORMAL | NativeMethods.PROGDLG_NOMINIMIZE, 0);
            _started = true;
            SetTitle(title);
            SetCancelMessage("正在取消…");
        }
        catch
        {
            // 忽略：对话框不可用时静默继续
        }
    }

    /// <summary>关闭对话框。</summary>
    public void Stop()
    {
        if (_dialog is null || !_started) return;
        _started = false;
        try { _dialog.StopProgressDialog(); } catch { }
    }

    /// <summary>用户是否点了取消。</summary>
    public bool HasUserCancelled
    {
        get
        {
            IProgressDialog? d = _dialog;
            if (d is null) return false;
            try { return d.HasUserCancelled() != 0; }
            catch { return false; }
        }
    }

    /// <summary>设置标题。</summary>
    public void SetTitle(string title)
    {
        IProgressDialog? d = _dialog;
        if (d is null) return;
        nint p = Marshal.StringToHGlobalUni(title);
        try { d.SetTitle(p); } catch { }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>设置第 0/1/2 行文本。<paramref name="compactPath"/> 对应 SDK 的 fCompactPath，我们的文本不是路径，一律传 false。</summary>
    public void SetLine(uint lineNumber, string text, bool compactPath = false)
    {
        IProgressDialog? d = _dialog;
        if (d is null) return;
        nint p = Marshal.StringToHGlobalUni(text);
        try { d.SetLine(lineNumber, p, compactPath ? 1 : 0, 0); } catch { }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>设置取消按钮点击后显示的提示文字。</summary>
    public void SetCancelMessage(string text)
    {
        IProgressDialog? d = _dialog;
        if (d is null) return;
        nint p = Marshal.StringToHGlobalUni(text);
        try { d.SetCancelMsg(p, 0); } catch { }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>设置进度条（64 位，支持 &gt;4GB）。</summary>
    public void SetProgress64(ulong completed, ulong total)
    {
        IProgressDialog? d = _dialog;
        if (d is null) return;
        try { d.SetProgress64(completed, total); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Stop();

        if (_comObject is ComObject co)
        {
            try { co.FinalRelease(); } catch { }
        }
        _comObject = null;
        _dialog = null;
    }
}
