// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JustZip.Quick.Interop;
using Microsoft.Win32;
using static JustZip.Quick.Interop.WindowMethods;

namespace JustZip.Quick;

/// <summary>
/// JustZip 自绘的进度窗（Win32 + GDI，NativeAOT 友好，无 WPF）：应用图标、标题行、当前文件、
/// 圆角进度条、速度 / 百分比、取消按钮，跟随系统深浅色与 DPI。
/// <para>
/// 成员与旧的系统进度对话框封装保持一致，所有调用必须发生在创建它的 STA 线程上，
/// 消息由 Program 里的 DrainMessages 统一泵。窗口过程里绝不让异常逃逸。
/// </para>
/// </summary>
internal sealed unsafe class ProgressWindowHost : IDisposable
{
    private const string ClassName = "JustZip.Quick.ProgressWindow";
    private const int CancelButtonId = 1001;

    // 96 DPI 下的布局（逻辑像素）
    private const int ClientWidth = 460;
    private const int ClientHeight = 176;
    private const int Margin = 20;

    private static ProgressWindowHost? s_current;
    private static bool s_classRegistered;
    private static nint s_classNamePtr;

    private nint _hwnd;
    private nint _cancelButton;
    private nint _iconBig;
    private nint _iconSmall;
    private nint _bodyFont;
    private nint _headFont;
    private nint _bgBrush;
    private nint _trackBrush;
    private nint _fillBrush;
    private uint _dpi = 96;
    private bool _dark;
    private bool _cancelled;
    private bool _disposed;

    private string _title = "JustZip";
    private string _cancelingText = "正在取消…";
    private readonly string[] _lines = { string.Empty, string.Empty, string.Empty };
    private ulong _completed;
    private ulong _total;

    // 配色（COLORREF = 0x00BBGGRR）
    private uint _textColor;
    private uint _subColor;

    /// <summary>窗口是否可用（创建失败时为 false，程序仍可继续解压，只是不显示 UI）。</summary>
    public bool Available => _hwnd != 0;

    /// <summary>创建窗口（先不显示）；失败返回 false，不抛异常。</summary>
    public bool TryCreate()
    {
        if (_disposed) return false;
        if (_hwnd != 0) return true;

        try
        {
            nint instance = GetModuleHandleW(0);
            if (!EnsureClassRegistered(instance))
                return false;

            _dark = IsDarkTheme();
            _dpi = GetDpiForSystem();
            if (_dpi == 0) _dpi = 96;
            CreateThemeResources();
            LoadIcons();

            s_current = this;
            uint style = WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN;
            _hwnd = CreateWindowExW(WS_EX_APPWINDOW, ClassName, _title, style,
                CW_USEDEFAULT, CW_USEDEFAULT, S(ClientWidth), S(ClientHeight), 0, 0, instance, 0);
            if (_hwnd == 0)
            {
                s_current = null;
                return false;
            }

            uint windowDpi = GetDpiForWindow(_hwnd);
            if (windowDpi != 0 && windowDpi != _dpi)
            {
                _dpi = windowDpi;
                RecreateFonts();
            }

            int dark = _dark ? 1 : 0;
            DwmSetWindowAttribute(_hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
            if (_iconSmall != 0) SendMessageW(_hwnd, WM_SETICON, ICON_SMALL, _iconSmall);
            if (_iconBig != 0) SendMessageW(_hwnd, WM_SETICON, ICON_BIG, _iconBig);

            CreateCancelButton(instance);
            ApplyLayout(center: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>显示窗口并设置标题。</summary>
    public void Start(string title)
    {
        if (_hwnd == 0) return;
        SetTitle(title);
        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        InvalidateRect(_hwnd, 0, 0);
    }

    /// <summary>关闭窗口。</summary>
    public void Stop()
    {
        nint hwnd = _hwnd;
        if (hwnd == 0) return;
        _hwnd = 0;
        _cancelButton = 0;
        try { DestroyWindow(hwnd); } catch { }
        if (ReferenceEquals(s_current, this)) s_current = null;
    }

    /// <summary>用户是否点了取消（按钮或右上角关闭）。</summary>
    public bool HasUserCancelled => _cancelled;

    /// <summary>设置标题。</summary>
    public void SetTitle(string title)
    {
        _title = title;
        if (_hwnd != 0) SetWindowTextW(_hwnd, title);
    }

    /// <summary>设置第 0/1/2 行文本：0 = 标题行，1 = 当前文件，2 = 速度等统计。</summary>
    public void SetLine(uint lineNumber, string text, bool compactPath = false)
    {
        if (lineNumber >= _lines.Length) return;
        if (string.Equals(_lines[lineNumber], text, StringComparison.Ordinal)) return;
        _lines[lineNumber] = text;
        Invalidate();
    }

    /// <summary>设置点击取消后按钮上显示的文字。</summary>
    public void SetCancelMessage(string text) => _cancelingText = text;

    /// <summary>设置进度（64 位，支持 &gt;4GB）。</summary>
    public void SetProgress64(ulong completed, ulong total)
    {
        if (completed == _completed && total == _total) return;
        _completed = completed;
        _total = total;
        Invalidate();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        DeleteGdi(ref _bodyFont);
        DeleteGdi(ref _headFont);
        DeleteGdi(ref _bgBrush);
        DeleteGdi(ref _trackBrush);
        DeleteGdi(ref _fillBrush);
        if (_iconBig != 0) { DestroyIcon(_iconBig); _iconBig = 0; }
        if (_iconSmall != 0) { DestroyIcon(_iconSmall); _iconSmall = 0; }
    }

    // ------------------------------------------------------------------ 创建

    private static bool EnsureClassRegistered(nint instance)
    {
        if (s_classRegistered) return true;

        s_classNamePtr = Marshal.StringToHGlobalUni(ClassName);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)sizeof(WNDCLASSEXW),
            lpfnWndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&WndProc,
            hInstance = instance,
            hCursor = LoadCursorW(0, IDC_ARROW),
            lpszClassName = s_classNamePtr,
        };
        s_classRegistered = RegisterClassExW(ref wc) != 0;
        return s_classRegistered;
    }

    private static bool IsDarkTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    private void CreateThemeResources()
    {
        uint bg, track;
        if (_dark)
        {
            bg = Rgb(32, 32, 32);
            track = Rgb(66, 66, 66);
            _textColor = Rgb(255, 255, 255);
            _subColor = Rgb(172, 172, 172);
        }
        else
        {
            bg = Rgb(249, 249, 249);
            track = Rgb(224, 224, 224);
            _textColor = Rgb(26, 26, 26);
            _subColor = Rgb(96, 96, 96);
        }

        _bgBrush = CreateSolidBrush(bg);
        _trackBrush = CreateSolidBrush(track);
        _fillBrush = CreateSolidBrush(Rgb(0, 188, 200)); // JustZip 图标的青色
        RecreateFonts();
    }

    private void RecreateFonts()
    {
        DeleteGdi(ref _bodyFont);
        DeleteGdi(ref _headFont);
        _bodyFont = CreateFontW(-S(13), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
        _headFont = CreateFontW(-S(17), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
        if (_cancelButton != 0)
            SendMessageW(_cancelButton, WM_SETFONT, _bodyFont, 1);
    }

    private void LoadIcons()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            ExtractIconExW(exe, 0, out _iconBig, out _iconSmall, 1);
        }
        catch
        {
            _iconBig = 0;
            _iconSmall = 0;
        }
    }

    private void CreateCancelButton(nint instance)
    {
        _cancelButton = CreateWindowExW(0, "BUTTON", "取消",
            WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_DEFPUSHBUTTON,
            0, 0, S(88), S(30), _hwnd, CancelButtonId, instance, 0);
        if (_cancelButton == 0) return;

        SendMessageW(_cancelButton, WM_SETFONT, _bodyFont, 1);
        SetWindowTheme(_cancelButton, _dark ? "DarkMode_Explorer" : "Explorer", null);
    }

    /// <summary>按当前 DPI 重算窗口大小（可选居中）与按钮位置。</summary>
    private void ApplyLayout(bool center)
    {
        if (_hwnd == 0) return;

        uint style = WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN;
        var rect = new RECT { Left = 0, Top = 0, Right = S(ClientWidth), Bottom = S(ClientHeight) };
        AdjustWindowRectExForDpi(ref rect, style, 0, WS_EX_APPWINDOW, _dpi);
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;

        int x = 0, y = 0;
        uint flags = SWP_NOZORDER | SWP_NOACTIVATE;
        if (center)
        {
            x = (GetSystemMetrics(SM_CXSCREEN) - width) / 2;
            y = (GetSystemMetrics(SM_CYSCREEN) - height) / 2 - S(40);
            if (y < 0) y = 0;
        }
        else
        {
            flags |= 0x0002; // SWP_NOMOVE
        }
        SetWindowPos(_hwnd, 0, x, y, width, height, flags);

        PositionButton();
    }

    private void PositionButton()
    {
        if (_cancelButton == 0) return;
        int w = S(88), h = S(30);
        SetWindowPos(_cancelButton, 0, S(ClientWidth) - S(Margin) - w, S(ClientHeight) - S(Margin) - h + S(6),
            w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // ------------------------------------------------------------------ 交互

    private void RequestCancel()
    {
        if (_cancelled) return;
        _cancelled = true;
        if (_cancelButton != 0)
        {
            SetWindowTextW(_cancelButton, _cancelingText);
            EnableWindow(_cancelButton, 0);
        }
    }

    private void Invalidate()
    {
        if (_hwnd != 0) InvalidateRect(_hwnd, 0, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            ProgressWindowHost? host = s_current;
            if (host is not null && host.Owns(hwnd))
                return host.HandleMessage(hwnd, msg, wParam, lParam);
        }
        catch
        {
            // 窗口过程里不允许异常逃逸
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // CreateWindowEx 期间 _hwnd 还没赋值，此时的早期消息交给默认处理即可。
    private bool Owns(nint hwnd) => _hwnd != 0 && _hwnd == hwnd;

    private nint HandleMessage(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_CLOSE:
                // 右上角关闭 = 取消；真正销毁由 Stop() 负责
                RequestCancel();
                return 0;

            case WM_ERASEBKGND:
                return 1;

            case WM_PAINT:
                Paint(hwnd);
                return 0;

            case WM_COMMAND:
                if ((int)(wParam & 0xFFFF) == CancelButtonId)
                {
                    RequestCancel();
                    return 0;
                }
                break;

            case WM_DPICHANGED:
                _dpi = (uint)((wParam >> 16) & 0xFFFF);
                RecreateFonts();
                if (lParam != 0)
                {
                    RECT* suggested = (RECT*)lParam;
                    SetWindowPos(hwnd, 0, suggested->Left, suggested->Top,
                        suggested->Right - suggested->Left, suggested->Bottom - suggested->Top,
                        SWP_NOZORDER | SWP_NOACTIVATE);
                }
                PositionButton();
                Invalidate();
                return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // ------------------------------------------------------------------ 绘制

    private void Paint(nint hwnd)
    {
        BeginPaint(hwnd, out PAINTSTRUCT ps);
        try
        {
            GetClientRect(hwnd, out RECT client);
            int w = client.Right, h = client.Bottom;
            if (w <= 0 || h <= 0) return;

            nint mem = CreateCompatibleDC(ps.hdc);
            nint bmp = CreateCompatibleBitmap(ps.hdc, w, h);
            nint oldBmp = SelectObject(mem, bmp);
            try
            {
                FillRect(mem, in client, _bgBrush);
                SetBkMode(mem, TRANSPARENT);
                DrawContent(mem, w);
                BitBlt(ps.hdc, 0, 0, w, h, mem, 0, 0, SRCCOPY);
            }
            finally
            {
                SelectObject(mem, oldBmp);
                DeleteObject(bmp);
                DeleteDC(mem);
            }
        }
        finally
        {
            EndPaint(hwnd, in ps);
        }
    }

    private void DrawContent(nint hdc, int width)
    {
        int margin = S(Margin);
        int textLeft = margin + S(44);

        // 图标
        if (_iconBig != 0)
            DrawIconEx(hdc, margin, S(18), _iconBig, S(32), S(32), 0, 0, DI_NORMAL);

        // 标题行
        var head = new RECT { Left = textLeft, Top = S(16), Right = width - margin, Bottom = S(38) };
        DrawText(hdc, _lines[0], _headFont, _textColor, ref head, DT_NOPREFIX | DT_END_ELLIPSIS);

        // 当前文件
        var item = new RECT { Left = textLeft, Top = S(40), Right = width - margin, Bottom = S(60) };
        DrawText(hdc, _lines[1], _bodyFont, _subColor, ref item, DT_NOPREFIX | DT_PATH_ELLIPSIS | DT_END_ELLIPSIS);

        // 进度条
        int barTop = S(84), barHeight = S(8);
        int barLeft = margin, barRight = width - margin;
        DrawBar(hdc, barLeft, barTop, barRight, barTop + barHeight);

        // 百分比（右）与统计（左）
        int percent = 0;
        if (_total > 0)
            percent = (int)Math.Clamp((double)_completed / _total * 100d, 0d, 100d);

        string percentText = percent + "%";
        int percentWidth = S(56);
        var pct = new RECT { Left = barRight - percentWidth, Top = S(100), Right = barRight, Bottom = S(120) };
        DrawText(hdc, percentText, _bodyFont, _textColor, ref pct, DT_NOPREFIX | DT_RIGHT);

        var stats = new RECT { Left = barLeft, Top = S(100), Right = barRight - percentWidth - S(8), Bottom = S(120) };
        DrawText(hdc, _lines[2], _bodyFont, _subColor, ref stats, DT_NOPREFIX | DT_END_ELLIPSIS);
    }

    private void DrawBar(nint hdc, int left, int top, int right, int bottom)
    {
        nint oldPen = SelectObject(hdc, GetStockObject(NULL_PEN));
        int height = bottom - top;

        nint oldBrush = SelectObject(hdc, _trackBrush);
        RoundRect(hdc, left, top, right + 1, bottom + 1, height, height);

        if (_total > 0 && _completed > 0)
        {
            double fraction = Math.Clamp((double)_completed / _total, 0d, 1d);
            int fillRight = left + (int)((right - left) * fraction);
            if (fillRight - left < height) fillRight = left + height; // 太短时保持圆头完整
            SelectObject(hdc, _fillBrush);
            RoundRect(hdc, left, top, fillRight + 1, bottom + 1, height, height);
        }

        SelectObject(hdc, oldBrush);
        SelectObject(hdc, oldPen);
    }

    private static void DrawText(nint hdc, string text, nint font, uint color, ref RECT rect, uint flags)
    {
        if (string.IsNullOrEmpty(text)) return;
        nint oldFont = SelectObject(hdc, font);
        SetTextColor(hdc, color);
        DrawTextW(hdc, text, -1, ref rect, flags | DT_SINGLELINE | DT_VCENTER);
        SelectObject(hdc, oldFont);
    }

    // ------------------------------------------------------------------ 工具

    private int S(int logical) => (int)Math.Round(logical * _dpi / 96d);

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    private static void DeleteGdi(ref nint handle)
    {
        if (handle == 0) return;
        DeleteObject(handle);
        handle = 0;
    }
}
