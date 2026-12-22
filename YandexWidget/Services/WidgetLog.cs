using System.Diagnostics;

namespace YandexWidget.Services;

/// <summary>
/// Optional diagnostics: set YANDEXWIDGET_LOG to a file path to capture
/// startup/layout/tooltip errors. Silent and disabled by default.
/// </summary>
internal static class WidgetLog
{
    private static readonly string? LogPath =
        Environment.GetEnvironmentVariable("YANDEXWIDGET_LOG") is { Length: > 0 } path ? path : null;

    public static void Write(string message)
    {
        if (LogPath is null)
            return;

        try
        {
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never affect the widget.
        }
    }

    public static void Error(string context, Exception exception)
    {
        Debug.WriteLine($"[YandexWidget] {context}: {exception}");
        Write($"{context}: {exception}");
    }
}
