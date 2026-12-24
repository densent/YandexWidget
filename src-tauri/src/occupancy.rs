use crate::state::RectI;
use windows::Win32::Foundation::HWND;
use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER};
use windows::Win32::UI::Accessibility::{
    CUIAutomation8, IUIAutomation, TreeScope_Descendants, UIA_ButtonControlTypeId,
};

#[derive(Clone, Copy, Debug)]
pub struct Occupancy {
    pub last_app_right: i32,
    pub tray_left: i32,
}

/// Finds the real free stretch of the taskbar with UI Automation: the
/// rightmost application button and the leftmost notification-area button.
pub fn try_query(shell: HWND, taskbar: RectI) -> Option<Occupancy> {
    unsafe {
        let automation: IUIAutomation =
            CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER).ok()?;
        let root = automation.ElementFromHandle(shell).ok()?;
        let condition = automation.CreateTrueCondition().ok()?;
        let elements = root.FindAll(TreeScope_Descendants, &condition).ok()?;
        let count = elements.Length().ok()?;
        if count <= 0 {
            return None;
        }

        let mut max_app_right = i32::MIN;
        let mut min_tray_left = i32::MAX;
        let mut app_buttons = 0;
        let mut tray_buttons = 0;

        for index in 0..count {
            let Ok(element) = elements.GetElement(index) else {
                continue;
            };
            let Ok(control_type) = element.CurrentControlType() else {
                continue;
            };
            if control_type != UIA_ButtonControlTypeId {
                continue;
            }
            let Ok(rect) = element.CurrentBoundingRectangle() else {
                continue;
            };

            if rect.right <= rect.left || rect.bottom <= rect.top {
                continue;
            }
            if rect.top < taskbar.top - 2 || rect.bottom > taskbar.bottom + 2 {
                continue;
            }
            if rect.right < taskbar.left || rect.left > taskbar.right {
                continue;
            }

            let automation_id = element
                .CurrentAutomationId()
                .map(|value| String::from_utf16_lossy(value.as_wide()))
                .unwrap_or_default();

            if automation_id == "SystemTrayIcon" {
                tray_buttons += 1;
                min_tray_left = min_tray_left.min(rect.left);
            } else {
                app_buttons += 1;
                max_app_right = max_app_right.max(rect.right);
            }
        }

        if app_buttons == 0 || tray_buttons == 0 || min_tray_left <= max_app_right {
            return None;
        }

        Some(Occupancy {
            last_app_right: max_app_right,
            tray_left: min_tray_left,
        })
    }
}
