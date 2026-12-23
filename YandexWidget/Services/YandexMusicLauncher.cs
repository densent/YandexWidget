using System.Diagnostics;
using System.Runtime.InteropServices;

namespace YandexWidget.Services;

/// <summary>Finds, launches and brings the Yandex Music desktop app to the foreground.</summary>
public static class YandexMusicLauncher
{
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const byte VkMenu = 0x12;
    private const uint KeyEventFKeyUp = 0x0002;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public static bool IsRunning()
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (IsMusicProcessName(process.ProcessName))
                    return true;
            }
            catch
            {
                // The process may have exited between enumeration and name access.
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    /// <summary>Opens Yandex Music or restores and focuses its main window.</summary>
    public static void OpenOrActivate()
    {
        try
        {
            // Yandex Music runs several helper processes. Check the ones that
            // expose a top-level window first, then fall back to a full scan,
            // and finally to launching the app when nothing is running.
            var processes = FindMusicProcesses();
            try
            {
                // Fast path: the window handle cached by Process already points
                // at the visible player window.
                foreach (var process in processes)
                {
                    if (process.MainWindowHandle != IntPtr.Zero
                        && TryActivateWindow(process.MainWindowHandle, allowHidden: false))
                    {
                        return;
                    }
                }

                // Electron helper processes do not expose MainWindowHandle, so
                // look for a visible Chromium widget window across all of them.
                foreach (var process in processes)
                {
                    var window = FindMainWindow(process, includeHidden: false);
                    if (window != IntPtr.Zero && TryActivateWindow(window, allowHidden: false))
                        return;
                }

                // If the player was closed to the tray, its main window still
                // exists but is hidden. Reveal that window instead of spawning
                // a second copy of the application.
                foreach (var process in processes)
                {
                    var window = FindMainWindow(process, includeHidden: true);
                    if (window != IntPtr.Zero && TryActivateWindow(window, allowHidden: true))
                        return;
                }
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }

            var executable = FindExecutable();
            if (executable is not null)
            {
                Process.Start(new ProcessStartInfo(executable)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(executable),
                });
                return;
            }

            var shortcut = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs\Яндекс Музыка.lnk");
            if (File.Exists(shortcut))
            {
                Process.Start(new ProcessStartInfo(shortcut) { UseShellExecute = true });
                return;
            }

            Process.Start(new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\ru.yandex.desktop.music")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YandexWidget] Failed to open Yandex Music: {ex}");
        }
    }

    private static bool IsMusicProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return name.Contains("Яндекс Музыка", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Яндекс.Музыка", StringComparison.OrdinalIgnoreCase)
            || (name.Contains("Yandex", StringComparison.OrdinalIgnoreCase)
                && name.Contains("Music", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("Widget", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryActivateWindow(IntPtr window, bool allowHidden)
    {
        if (window == IntPtr.Zero)
            return false;

        var visible = IsWindowVisible(window);
        if (!visible && !allowHidden)
            return false;

        if (IsIconic(window))
            ShowWindow(window, SwRestore);
        else
            ShowWindow(window, SwShow);

        // Clicking our WS_EX_NOACTIVATE window does not give us the
        // foreground right, so unlock SetForegroundWindow with an Alt tap.
        keybd_event(VkMenu, 0, 0, UIntPtr.Zero);
        keybd_event(VkMenu, 0, KeyEventFKeyUp, UIntPtr.Zero);
        SetForegroundWindow(window);
        SwitchToThisWindow(window, true);
        return true;
    }

    private static List<Process> FindMusicProcesses()
    {
        var matches = new List<Process>();
        foreach (var process in Process.GetProcesses())
        {
            bool match;
            try
            {
                match = IsMusicProcessName(process.ProcessName);
            }
            catch
            {
                match = false;
            }

            if (match)
                matches.Add(process);
            else
                process.Dispose();
        }

        return matches;
    }

    private static string? FindExecutable()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        string[] candidates =
        {
            Path.Combine(local, @"Programs\YandexMusic\Яндекс Музыка.exe"),
            Path.Combine(local, @"Programs\YandexMusic\Yandex Music.exe"),
            Path.Combine(local, @"YandexMusic\Яндекс Музыка.exe"),
            Path.Combine(local, @"Programs\YandexMusic\Яндекс Музыка\Яндекс Музыка.exe"),
            Path.Combine(programFiles, @"YandexMusic\Яндекс Музыка.exe"),
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static IntPtr FindMainWindow(Process process, bool includeHidden)
    {
        var best = IntPtr.Zero;
        long bestScore = long.MinValue;
        var pid = process.Id;

        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var windowPid);
            if (windowPid != pid)
                return true;

            var visible = IsWindowVisible(hWnd);
            if (!visible && !includeHidden)
                return true;

            var className = new System.Text.StringBuilder(128);
            GetClassName(hWnd, className, className.Capacity);
            if (!className.ToString().StartsWith("Chrome_WidgetWin_1", StringComparison.Ordinal))
                return true;

            var title = new System.Text.StringBuilder(256);
            GetWindowText(hWnd, title, title.Capacity);

            // Chromium creates hidden helper windows with the same class but no
            // title. Only the real player window is allowed as a hidden candidate.
            if (!visible && title.Length == 0)
                return true;

            GetWindowRect(hWnd, out var rect);

            // The real player window has a title and is normally the largest one.
            long area = Math.Max(0, rect.Right - rect.Left) * (long)Math.Max(0, rect.Bottom - rect.Top);
            long score = area
                + (title.Length > 0 ? 1_000_000_000L : 0)
                + (visible ? 4_000_000_000L : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = hWnd;
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder className, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool altTab);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);
}
