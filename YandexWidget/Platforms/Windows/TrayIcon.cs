using System.ComponentModel;
using System.Runtime.InteropServices;

namespace YandexWidget.Platforms.Windows;

/// <summary>
/// Lightweight native notification-area icon and context menu, so the
/// taskbar widget can be controlled and closed without occupying the taskbar
/// or the Alt+Tab switcher with a regular window.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint WmApp = 0x8000;
    private const uint WmTrayCallback = WmApp + 1;
    private const uint WmNull = 0x0000;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;

    private const uint NimAdd = 0;
    private const uint NimDelete = 2;
    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;

    private const uint MfString = 0x0000;
    private const uint MfGrayed = 0x0001;
    private const uint MfChecked = 0x0008;
    private const uint MfSeparator = 0x0800;

    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;

    private const uint IdOpen = 1;
    private const uint IdToggle = 2;
    private const uint IdExit = 3;
    private const uint IdAutoStart = 4;

    private readonly Action _open;
    private readonly Action _toggleLayout;
    private readonly Func<bool> _isExpanded;
    private readonly Func<bool> _canToggle;
    private readonly Func<bool> _isAutoStartEnabled;
    private readonly Action _toggleAutoStart;
    private readonly Func<bool> _isDarkTheme;
    private readonly Action _exit;

    private readonly WndProcDelegate _wndProc;
    private readonly string _className;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _hwnd;
    private IntPtr _iconHandle;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _disposed;

    public TrayIcon(
        Action open,
        Action toggleLayout,
        Func<bool> isExpanded,
        Func<bool> canToggle,
        Func<bool> isAutoStartEnabled,
        Action toggleAutoStart,
        Action exit,
        Func<bool> isDarkTheme)
    {
        _open = open;
        _toggleLayout = toggleLayout;
        _isExpanded = isExpanded;
        _canToggle = canToggle;
        _isAutoStartEnabled = isAutoStartEnabled;
        _toggleAutoStart = toggleAutoStart;
        _exit = exit;
        _isDarkTheme = isDarkTheme;
        _wndProc = WindowProc;
        _className = $"YandexWidgetTray_{Environment.ProcessId}";
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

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
            // 1410 = class already registered; anything else is a real failure.
            if (error != 1410)
                throw new Win32Exception(error);
        }

        _hwnd = CreateWindowExW(
            0,
            _className,
            string.Empty,
            0x80000000, // WS_POPUP, never shown
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            instance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        _iconHandle = LoadTrayIcon();
        if (!AddIcon())
        {
            Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private IntPtr LoadTrayIcon()
    {
        var executable = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(executable)
            && ExtractIconExW(executable, 0, out var large, out var small, 1) > 0)
        {
            if (large != IntPtr.Zero)
                DestroyIcon(large);
            if (small != IntPtr.Zero)
            {
                _ownsIcon = true;
                return small;
            }
        }

        return LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
    }

    private bool AddIcon()
    {
        if (_hwnd == IntPtr.Zero || _iconHandle == IntPtr.Zero)
            return false;

        if (_iconAdded)
            return true;

        var data = CreateIconData();
        _iconAdded = Shell_NotifyIconW(NimAdd, ref data);
        return _iconAdded;
    }

    private NOTIFYICONDATAW CreateIconData()
    {
        return new NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _iconHandle,
            szTip = "Яндекс Музыка — виджет",
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
            {
                _iconAdded = false;
                AddIcon();
                return IntPtr.Zero;
            }

            if (msg == WmTrayCallback)
            {
                var mouseMessage = (uint)((long)lParam & 0xFFFF);
                if (mouseMessage is WmLButtonUp or WmLButtonDblClk)
                {
                    _open();
                    return IntPtr.Zero;
                }

                if (mouseMessage is WmRButtonUp or WmContextMenu)
                {
                    ShowMenu();
                    return IntPtr.Zero;
                }
            }
        }
        catch
        {
            // Never let a managed exception unwind through the native window procedure.
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;

        try
        {
            // Use the immersive dark/light Win32 menu style so the context
            // menu matches the taskbar and widget. Best effort: these uxtheme
            // entry points are undocumented and simply skipped if unavailable.
            SetPreferredAppMode(_isDarkTheme() ? 2 /* ForceDark */ : 3 /* ForceLight */);
            FlushMenuThemes();
        }
        catch
        {
            // classic menu fallback
        }

        try
        {
            var expanded = _isExpanded();
            var canToggle = _canToggle();

            AppendMenuW(menu, MfString, new UIntPtr(IdOpen), "Открыть Яндекс Музыку");
            SetMenuDefaultItem(menu, IdOpen, 0);
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);

            var toggleFlags = MfString | (canToggle || expanded ? 0u : MfGrayed);
            AppendMenuW(menu, toggleFlags, new UIntPtr(IdToggle), expanded ? "Свернуть виджет" : "Развернуть виджет");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);

            var autoStartFlags = MfString | (_isAutoStartEnabled() ? MfChecked : 0u);
            AppendMenuW(menu, autoStartFlags, new UIntPtr(IdAutoStart), "Запускать при входе в Windows");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);

            AppendMenuW(menu, MfString, new UIntPtr(IdExit), "Выход");

            NativeMethods.GetCursorPos(out var cursor);
            NativeMethods.SetForegroundWindow(_hwnd);
            var command = TrackPopupMenuEx(
                menu,
                TpmReturnCmd | TpmRightButton | TpmBottomAlign,
                cursor.X,
                cursor.Y,
                _hwnd,
                IntPtr.Zero);
            PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            switch (command)
            {
                case IdOpen:
                    _open();
                    break;
                case IdToggle:
                    _toggleLayout();
                    break;
                case IdAutoStart:
                    _toggleAutoStart();
                    break;
                case IdExit:
                    _exit();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            if (_iconAdded)
            {
                var data = CreateIconData();
                Shell_NotifyIconW(NimDelete, ref data);
                _iconAdded = false;
            }

            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_ownsIcon && _iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
            _ownsIcon = false;
        }

        UnregisterClassW(_className, GetModuleHandleW(null));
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int iconIndex, out IntPtr large, out IntPtr small, uint icons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr iconName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string className, IntPtr instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr itemId, string? item);

    [DllImport("user32.dll")]
    private static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPosition);

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int mode);

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hWnd, IntPtr paramsPtr);
}
