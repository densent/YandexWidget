using System.Runtime.InteropServices;

namespace YandexWidget.Platforms.Windows;

internal sealed record TaskbarOccupancySnapshot(int LastAppRight, int TrayLeft, NativeMethods.RECT Taskbar);

/// <summary>
/// Finds the real free stretch of the Windows 11 taskbar by asking UI Automation
/// for the bounding rectangles of taskbar buttons: the rightmost application
/// button (Start, Search, pinned and running apps) and the leftmost tray button.
/// </summary>
internal static class TaskbarOccupancy
{
    private const int TreeScopeDescendants = 4;
    private const int UiaButtonControlTypeId = 50000;

    public static TaskbarOccupancySnapshot? TryQuery(IntPtr shellHwnd, NativeMethods.RECT taskbar)
    {
        object? automationObject = null;
        IUIAutomation? automation = null;
        IUIAutomationElement? root = null;
        IUIAutomationCondition? condition = null;
        IUIAutomationElementArray? elements = null;

        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("E22AD333-B25F-460C-83D0-0581107395C9"));
            if (type is null)
                return null;

            automationObject = Activator.CreateInstance(type);
            automation = automationObject as IUIAutomation;
            if (automation is null)
                return null;

            if (automation.ElementFromHandle(shellHwnd, out root) != 0 || root is null)
                return null;
            if (automation.CreateTrueCondition(out condition) != 0 || condition is null)
                return null;
            if (root.FindAll(TreeScopeDescendants, condition, out elements) != 0 || elements is null)
                return null;
            if (elements.get_Length(out var count) != 0 || count <= 0)
                return null;

            var maxAppRight = int.MinValue;
            var minTrayLeft = int.MaxValue;
            var appButtons = 0;
            var trayButtons = 0;

            for (var i = 0; i < count; i++)
            {
                IUIAutomationElement? element = null;
                try
                {
                    if (elements.GetElement(i, out element) != 0 || element is null)
                        continue;

                    if (element.get_CurrentControlType(out var controlType) != 0
                        || controlType != UiaButtonControlTypeId)
                        continue;

                    if (element.get_CurrentBoundingRectangle(out var rect) != 0)
                        continue;

                    if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
                        continue;

                    // Only taskbar-band buttons; ignore anything outside the bar.
                    if (rect.Top < taskbar.Top - 2 || rect.Bottom > taskbar.Bottom + 2)
                        continue;
                    if (rect.Right < taskbar.Left || rect.Left > taskbar.Right)
                        continue;

                    element.get_CurrentAutomationId(out var automationId);

                    if (string.Equals(automationId, "SystemTrayIcon", StringComparison.Ordinal))
                    {
                        trayButtons++;
                        minTrayLeft = Math.Min(minTrayLeft, rect.Left);
                    }
                    else
                    {
                        appButtons++;
                        maxAppRight = Math.Max(maxAppRight, rect.Right);
                    }
                }
                finally
                {
                    Release(element);
                }
            }

            if (appButtons == 0 || trayButtons == 0 || minTrayLeft <= maxAppRight)
                return null;

            return new TaskbarOccupancySnapshot(maxAppRight, minTrayLeft, taskbar);
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(elements);
            Release(condition);
            Release(root);
            Release(automation);
            Release(automationObject);
        }
    }

    private static void Release(object? value)
    {
        if (value is null || !Marshal.IsComObject(value))
            return;

        try
        {
            Marshal.FinalReleaseComObject(value);
        }
        catch
        {
            // Already released or a non-RCW wrapper.
        }
    }

    [ComImport]
    [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        [PreserveSig] int R1();
        [PreserveSig] int R2();
        [PreserveSig] int R3();
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement? element);
        [PreserveSig] int R5();
        [PreserveSig] int R6();
        [PreserveSig] int R7();
        [PreserveSig] int R8();
        [PreserveSig] int R9();
        [PreserveSig] int R10();
        [PreserveSig] int R11();
        [PreserveSig] int R12();
        [PreserveSig] int R13();
        [PreserveSig] int R14();
        [PreserveSig] int R15();
        [PreserveSig] int R16();
        [PreserveSig] int R17();
        [PreserveSig] int R18();
        [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition? condition);
    }

    [ComImport]
    [Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition
    {
    }

    [ComImport]
    [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        [PreserveSig] int R1();
        [PreserveSig] int R2();
        [PreserveSig] int R3();
        [PreserveSig] int FindAll(int scope, IUIAutomationCondition condition, out IUIAutomationElementArray? found);
        [PreserveSig] int R5();
        [PreserveSig] int R6();
        [PreserveSig] int R7();
        [PreserveSig] int R8();
        [PreserveSig] int R9();
        [PreserveSig] int R10();
        [PreserveSig] int R11();
        [PreserveSig] int R12();
        [PreserveSig] int R13();
        [PreserveSig] int R14();
        [PreserveSig] int R15();
        [PreserveSig] int R16();
        [PreserveSig] int R17();
        [PreserveSig] int R18();
        [PreserveSig] int get_CurrentControlType(out int retVal);
        [PreserveSig] int R20();
        [PreserveSig] int R21();
        [PreserveSig] int R22();
        [PreserveSig] int R23();
        [PreserveSig] int R24();
        [PreserveSig] int R25();
        [PreserveSig] int R26();
        [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
        [PreserveSig] int R28();
        [PreserveSig] int R29();
        [PreserveSig] int R30();
        [PreserveSig] int R31();
        [PreserveSig] int R32();
        [PreserveSig] int R33();
        [PreserveSig] int R34();
        [PreserveSig] int R35();
        [PreserveSig] int R36();
        [PreserveSig] int R37();
        [PreserveSig] int R38();
        [PreserveSig] int R39();
        [PreserveSig] int R40();
        [PreserveSig] int get_CurrentBoundingRectangle(out NativeMethods.RECT retVal);
    }

    [ComImport]
    [Guid("14314595-B4BC-4055-95F2-58F2E42C9855")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        [PreserveSig] int get_Length(out int retVal);
        [PreserveSig] int GetElement(int index, out IUIAutomationElement? element);
    }
}
