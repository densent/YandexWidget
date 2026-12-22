using System.ComponentModel;
using System.Runtime.InteropServices;

namespace YandexWidget.Platforms.Windows;

/// <summary>
/// Small native hover tooltip shown just above the taskbar. WinUI's own
/// ToolTip does not open for a WS_EX_NOACTIVATE overlay, so the widget draws
/// its own non-activating, mouse-transparent popup with GDI text.
/// </summary>
internal sealed class HoverTooltipWindow : IDisposable
{
    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmEraseBkgnd = 0x0014;
    private const uint WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;

    private const uint WsPopup = 0x80000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolwindow = 0x00000080;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExNoactivate = 0x08000000;

    private const uint SwpNoactivate = 0x0010;
    private const uint SwpShowwindow = 0x0040;
    private const uint SwpHidewindow = 0x0080;

    private const int DtLeft = 0x0000;
    private const int DtVcenter = 0x0004;
    private const int DtSingleline = 0x0020;
    private const int DtNoprefix = 0x0800;
    private const int DtEndEllipsis = 0x8000;

    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private const int MonitorDefaultToNearest = 2;

    private readonly WndProcDelegate _wndProc;
    private readonly string _className;
    private IntPtr _hwnd;
    private IntPtr _fontPrimary;
    private IntPtr _fontSecondary;
    private int _fontDpi;
    private bool _disposed;

    private string _line1 = string.Empty;
    private string _line2 = string.Empty;
    private bool _isLight;
    private int _dpi = 96;
    private bool _visible;

    public bool IsVisible => _visible;

    public HoverTooltipWindow()
    {
        _wndProc = WindowProc;
        _className = $"YandexWidgetTip_{Environment.ProcessId}";

        var instance = GetModuleHandleW(null);
        var windowClass = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = _wndProc,
            hInstance = instance,
            lpszClassName = _className,
        };

        if (RegisterClassExW(ref windowClass) == 0)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1410)
                throw new Win32Exception(error);
        }

        _hwnd = CreateWindowExW(
            WsExToolwindow | WsExNoactivate | WsExTopmost | WsExTransparent,
            _className,
            string.Empty,
            WsPopup,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var corner = DwmwcpRound;
        DwmSetWindowAttribute(_hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
    }

    /// <summary>
    /// Shows or updates the tooltip. <paramref name="line2"/> may be empty for
    /// a single-line action hint. The popup is placed above a bottom taskbar
    /// (or below a top taskbar), horizontally near the pointer.
    /// </summary>
    public void Show(
        string line1,
        string line2,
        bool isLight,
        int dpi,
        int anchorX,
        NativeMethods.RECT taskbar)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
            return;

        line1 ??= string.Empty;
        line2 ??= string.Empty;
        dpi = Math.Clamp(dpi, 96, 480);

        EnsureFonts(dpi);

        var changed = !string.Equals(_line1, line1, StringComparison.Ordinal)
            || !string.Equals(_line2, line2, StringComparison.Ordinal)
            || _isLight != isLight
            || _dpi != dpi;

        _line1 = line1;
        _line2 = line2;
        _isLight = isLight;
        _dpi = dpi;

        var scale = dpi / 96.0;
        int Px(double dip) => (int)Math.Round(dip * scale);

        var padH = Px(14);
        var padV = Px(8);
        var gap = Px(2);
        var line1Height = Px(18);
        var line2Height = line2.Length > 0 ? Px(16) : 0;

        var maxTextWidth = Math.Max(MeasureLineWidth(line1, _fontPrimary), line2.Length > 0 ? MeasureLineWidth(line2, _fontSecondary) : 0);
        var width = Math.Clamp(maxTextWidth + padH * 2, Px(96), Px(620));
        var height = padV * 2 + line1Height + (line2.Length > 0 ? gap + line2Height : 0);

        // Work area of the monitor nearest to the widget.
        var monitorPoint = new POINT { X = anchorX, Y = taskbar.Top };
        var monitor = MonitorFromPoint(monitorPoint, MonitorDefaultToNearest);
        var work = new RECT { Left = taskbar.Left, Top = taskbar.Top, Right = taskbar.Right, Bottom = taskbar.Bottom };
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(monitor, ref info))
                work = info.rcWork;
        }

        var x = anchorX - width / 2;
        x = Math.Clamp(x, work.Left + Px(4), Math.Max(work.Left + Px(4), work.Right - width - Px(4)));

        int y;
        if (taskbar.Top >= work.Top + (work.Bottom - work.Top) / 2)
        {
            // Bottom taskbar: float above it.
            y = taskbar.Top - height - Px(6);
        }
        else
        {
            // Top taskbar: float below it.
            y = taskbar.Bottom + Px(6);
        }

        if (_isLight)
        {
            var border = unchecked((int)ToColorRef(0xD4, 0xD4, 0xD4));
            DwmSetWindowAttribute(_hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }
        else
        {
            var border = unchecked((int)ToColorRef(0x3E, 0x3E, 0x42));
            DwmSetWindowAttribute(_hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }

        SetWindowPos(_hwnd, NativeMethods.HwndTopmost, x, y, width, height, SwpNoactivate | SwpShowwindow);
        _visible = true;

        if (changed)
            InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    public void Hide()
    {
        if (!_visible || _hwnd == IntPtr.Zero)
            return;

        ShowWindow(_hwnd, 0);
        _visible = false;
        _line1 = string.Empty;
        _line2 = string.Empty;
    }

    private void EnsureFonts(int dpi)
    {
        if (_fontDpi == dpi && _fontPrimary != IntPtr.Zero && _fontSecondary != IntPtr.Zero)
            return;

        DeleteFonts();
        _fontDpi = dpi;
        _fontPrimary = CreateFontW(-(int)Math.Round(13 * dpi / 96.0), 600, "Segoe UI Variable Text");
        _fontSecondary = CreateFontW(-(int)Math.Round(12 * dpi / 96.0), 400, "Segoe UI Variable Text");
    }

    private void DeleteFonts()
    {
        if (_fontPrimary != IntPtr.Zero)
        {
            DeleteObject(_fontPrimary);
            _fontPrimary = IntPtr.Zero;
        }

        if (_fontSecondary != IntPtr.Zero)
        {
            DeleteObject(_fontSecondary);
            _fontSecondary = IntPtr.Zero;
        }
    }

    private int MeasureLineWidth(string text, IntPtr font)
    {
        if (text.Length == 0 || font == IntPtr.Zero)
            return 0;

        var dc = GetDC(_hwnd);
        if (dc == IntPtr.Zero)
            return 0;

        var old = IntPtr.Zero;
        try
        {
            old = SelectObject(dc, font);
            if (GetTextExtentPoint32W(dc, text, text.Length, out var size))
                return size.cx;
        }
        finally
        {
            if (old != IntPtr.Zero)
                SelectObject(dc, old);
            ReleaseDC(_hwnd, dc);
        }

        return 0;
    }

    private void Paint(IntPtr hwnd)
    {
        var hdc = BeginPaint(hwnd, out var paint);
        if (hdc == IntPtr.Zero)
            return;

        try
        {
            GetClientRect(hwnd, out var rect);
            var width = Math.Max(1, rect.Right - rect.Left);
            var height = Math.Max(1, rect.Bottom - rect.Top);

            var surface = _isLight ? ToColorRef(0xFF, 0xFF, 0xFF) : ToColorRef(0x2B, 0x2B, 0x2E);
            var textPrimary = _isLight ? ToColorRef(0x1A, 0x1A, 0x1A) : ToColorRef(0xF5, 0xF5, 0xF5);
            var textSecondary = _isLight ? ToColorRef(0x60, 0x60, 0x60) : ToColorRef(0xA8, 0xA8, 0xA8);

            var backgroundBrush = CreateSolidBrush(surface);
            FillRect(hdc, ref rect, backgroundBrush);
            DeleteObject(backgroundBrush);

            SetBkMode(hdc, 1 /* TRANSPARENT */);

            var scale = _dpi / 96.0;
            var padH = (int)Math.Round(14 * scale);
            var padV = (int)Math.Round(8 * scale);
            var gap = (int)Math.Round(2 * scale);
            var line1Height = (int)Math.Round(18 * scale);
            var line2Height = (int)Math.Round(16 * scale);

            var first = new RECT
            {
                Left = padH,
                Top = padV,
                Right = width - padH,
                Bottom = padV + line1Height,
            };

            var oldFont = SelectObject(hdc, _fontPrimary);
            SetTextColor(hdc, textPrimary);
            DrawTextW(hdc, _line1, _line1.Length, ref first, DtLeft | DtVcenter | DtSingleline | DtNoprefix | DtEndEllipsis);
            SelectObject(hdc, oldFont);

            if (_line2.Length > 0)
            {
                var second = new RECT
                {
                    Left = padH,
                    Top = padV + line1Height + gap,
                    Right = width - padH,
                    Bottom = padV + line1Height + gap + line2Height,
                };

                oldFont = SelectObject(hdc, _fontSecondary);
                SetTextColor(hdc, textSecondary);
                DrawTextW(hdc, _line2, _line2.Length, ref second, DtLeft | DtVcenter | DtSingleline | DtNoprefix | DtEndEllipsis);
                SelectObject(hdc, oldFont);
            }
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case WmEraseBkgnd:
                    return new IntPtr(1);

                case WmNcHitTest:
                    return new IntPtr(HtTransparent);

                case WmPaint:
                    Paint(hWnd);
                    return IntPtr.Zero;

                case WmDestroy:
                    DeleteFonts();
                    return IntPtr.Zero;
            }
        }
        catch
        {
            // Never let a managed exception unwind through the native wndproc.
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DeleteFonts();

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        UnregisterClassW(_className, GetModuleHandleW(null));
    }

    private static uint ToColorRef(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    private static IntPtr CreateFontW(int height, int weight, string face)
    {
        return CreateFontW(
            height, 0, 0, 0, weight, 0, 0, 0,
            1 /* DEFAULT_CHARSET */, 0, 0, 5 /* CLEARTYPE_QUALITY */, 0x20 /* FF_SWISS */, face);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx, cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string className, IntPtr instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr rect, bool erase);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT paint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT paint);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentPoint32W(IntPtr hdc, string text, int length, out SIZE size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr hdc, string text, int length, ref RECT rect, int format);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(
        int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision,
        uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);
}
