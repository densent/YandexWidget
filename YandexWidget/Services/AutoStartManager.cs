using System.Reflection;
using Microsoft.Win32;

namespace YandexWidget.Services;

/// <summary>
/// Opt-in "start with Windows" support through the per-user Run key
/// (HKCU\Software\Microsoft\Windows\CurrentVersion\Run). No elevation and no
/// scheduled task are required for the unpackaged widget.
/// </summary>
internal static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "YandexWidget";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(value))
                return false;

            var registered = Unquote(value).Trim();
            var current = GetExecutablePath();
            return PathsEqual(registered, current);
        }
        catch (Exception ex)
        {
            WidgetLog.Error("AutoStartManager.IsEnabled failed", ex);
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
                return false;

            if (enabled)
            {
                var executable = GetExecutablePath();
                if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
                    return false;

                key.SetValue(ValueName, $"\"{executable}\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            var actual = IsEnabled();
            WidgetLog.Write($"Autostart set to {enabled}; now {actual}");
            return actual == enabled;
        }
        catch (Exception ex)
        {
            WidgetLog.Error("AutoStartManager.SetEnabled failed", ex);
            return false;
        }
    }

    public static bool Toggle() => SetEnabled(!IsEnabled());

    private static string GetExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath)
            && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        // Fallback for hosts that start the managed dll through dotnet.exe.
        var assemblyPath = Assembly.GetEntryAssembly()?.Location;
        if (!string.IsNullOrEmpty(assemblyPath))
        {
            var appHost = Path.ChangeExtension(assemblyPath, ".exe");
            if (File.Exists(appHost))
                return appHost;
        }

        return processPath ?? string.Empty;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];
        return value;
    }

    private static bool PathsEqual(string first, string second)
    {
        if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second))
            return false;

        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
        }
    }
}
