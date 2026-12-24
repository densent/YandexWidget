use crate::log;
use std::collections::HashSet;
use std::path::PathBuf;
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{CloseHandle, HWND, LPARAM, RECT};
use windows::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    keybd_event, KEYBD_EVENT_FLAGS, VK_MENU,
};
use windows::Win32::UI::Shell::ShellExecuteW;
use windows::Win32::UI::WindowsAndMessaging::{
    EnumWindows, GetClassNameW, GetWindowRect, GetWindowTextLengthW, GetWindowTextW,
    GetWindowThreadProcessId, IsIconic, IsWindowVisible, SetForegroundWindow, ShowWindow,
    SwitchToThisWindow, SW_RESTORE, SW_SHOW, SW_SHOWNORMAL,
};

fn is_music_process_name(name: &str) -> bool {
    let lower = name.to_lowercase();
    if lower.is_empty() {
        return false;
    }

    lower.contains("яндекс музыка")
        || lower.contains("яндекс.музыка")
        || (lower.contains("yandex") && lower.contains("music") && !lower.contains("widget"))
}

fn find_music_pids() -> Vec<u32> {
    let mut pids = Vec::new();
    unsafe {
        let Ok(snapshot) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
            return pids;
        };

        let mut entry: PROCESSENTRY32W = std::mem::zeroed();
        entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;

        if Process32FirstW(snapshot, &mut entry).is_ok() {
            loop {
                let end = entry
                    .szExeFile
                    .iter()
                    .position(|value| *value == 0)
                    .unwrap_or(entry.szExeFile.len());
                let name = String::from_utf16_lossy(&entry.szExeFile[..end]);
                if is_music_process_name(&name) {
                    pids.push(entry.th32ProcessID);
                }

                if Process32NextW(snapshot, &mut entry).is_err() {
                    break;
                }
            }
        }

        let _ = CloseHandle(snapshot);
    }

    pids
}

pub fn is_running() -> bool {
    !find_music_pids().is_empty()
}

struct FindContext {
    pids: HashSet<u32>,
    include_hidden: bool,
    best: HWND,
    best_score: i64,
}

unsafe extern "system" fn enum_window_proc(hwnd: HWND, lparam: LPARAM) -> windows::Win32::Foundation::BOOL {
    let context = &mut *(lparam.0 as *mut FindContext);

    let mut pid = 0u32;
    GetWindowThreadProcessId(hwnd, Some(&mut pid));
    if !context.pids.contains(&pid) {
        return windows::Win32::Foundation::BOOL(1);
    }

    let visible = IsWindowVisible(hwnd).as_bool();
    if !visible && !context.include_hidden {
        return windows::Win32::Foundation::BOOL(1);
    }

    let mut class_buffer = [0u16; 128];
    let class_len = GetClassNameW(hwnd, &mut class_buffer);
    if class_len <= 0 {
        return windows::Win32::Foundation::BOOL(1);
    }
    let class_name = String::from_utf16_lossy(&class_buffer[..class_len as usize]);
    if !class_name.starts_with("Chrome_WidgetWin_1") {
        return windows::Win32::Foundation::BOOL(1);
    }

    let title_len = GetWindowTextLengthW(hwnd).max(0) as usize;
    let mut title_buffer = vec![0u16; title_len + 2];
    let copied = GetWindowTextW(hwnd, &mut title_buffer).max(0) as usize;
    let has_title = copied > 0;

    // Chromium creates hidden helper windows with the same class but no title.
    if !visible && !has_title {
        return windows::Win32::Foundation::BOOL(1);
    }

    let mut rect = RECT::default();
    let area = if GetWindowRect(hwnd, &mut rect).is_ok() {
        (rect.right - rect.left).max(0) as i64 * (rect.bottom - rect.top).max(0) as i64
    } else {
        0
    };

    let mut score = area;
    if has_title {
        score += 1_000_000_000;
    }
    if visible {
        score += 4_000_000_000;
    }

    if score > context.best_score {
        context.best_score = score;
        context.best = hwnd;
    }

    windows::Win32::Foundation::BOOL(1)
}

fn find_main_window(pids: &HashSet<u32>, include_hidden: bool) -> HWND {
    let mut context = FindContext {
        pids: pids.clone(),
        include_hidden,
        best: HWND::default(),
        best_score: i64::MIN,
    };

    unsafe {
        let _ = EnumWindows(
            Some(enum_window_proc),
            LPARAM(&mut context as *mut FindContext as isize),
        );
    }

    context.best
}

fn try_activate_window(hwnd: HWND, allow_hidden: bool) -> bool {
    if hwnd.0.is_null() {
        return false;
    }

    unsafe {
        let visible = IsWindowVisible(hwnd).as_bool();
        if !visible && !allow_hidden {
            return false;
        }

        if IsIconic(hwnd).as_bool() {
            let _ = ShowWindow(hwnd, SW_RESTORE);
        } else {
            let _ = ShowWindow(hwnd, SW_SHOW);
        }

        // Clicking our WS_EX_NOACTIVATE window does not grant foreground
        // rights, so tap Alt to unlock SetForegroundWindow.
        keybd_event(VK_MENU.0 as u8, 0, KEYBD_EVENT_FLAGS(0), 0);
        keybd_event(VK_MENU.0 as u8, 0, KEYBD_EVENT_FLAGS(2), 0);
        let _ = SetForegroundWindow(hwnd);
        SwitchToThisWindow(hwnd, true);
    }

    true
}

fn candidate_executables() -> Vec<PathBuf> {
    let mut candidates = Vec::new();
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let local = PathBuf::from(local);
        candidates.push(local.join(r"Programs\YandexMusic\Яндекс Музыка.exe"));
        candidates.push(local.join(r"Programs\YandexMusic\Yandex Music.exe"));
        candidates.push(local.join(r"YandexMusic\Яндекс Музыка.exe"));
        candidates.push(local.join(r"Programs\YandexMusic\Яндекс Музыка\Яндекс Музыка.exe"));
    }
    if let Ok(program_files) = std::env::var("ProgramFiles") {
        candidates.push(PathBuf::from(program_files).join(r"YandexMusic\Яндекс Музыка.exe"));
    }
    candidates
}

unsafe fn shell_open(path: &std::path::Path) {
    let wide: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    ShellExecuteW(
        HWND::default(),
        w!("open"),
        PCWSTR(wide.as_ptr()),
        PCWSTR::null(),
        PCWSTR::null(),
        SW_SHOWNORMAL,
    );
}

use std::os::windows::ffi::OsStrExt;

fn launch_new_instance() {
    for candidate in candidate_executables() {
        if candidate.exists() {
            log::write(&format!("Launching {}", candidate.display()));
            unsafe { shell_open(&candidate) };
            return;
        }
    }

    if let Ok(appdata) = std::env::var("APPDATA") {
        let shortcut = PathBuf::from(appdata)
            .join(r"Microsoft\Windows\Start Menu\Programs\Яндекс Музыка.lnk");
        if shortcut.exists() {
            log::write(&format!("Launching shortcut {}", shortcut.display()));
            unsafe { shell_open(&shortcut) };
            return;
        }
    }

    log::write("Launching Yandex Music via shell:AppsFolder");
    let _ = std::process::Command::new("explorer.exe")
        .arg(r"shell:AppsFolder\ru.yandex.desktop.music")
        .spawn();
}

/// Opens Yandex Music or restores and focuses its main window.
pub fn open_or_activate() {
    let pids = find_music_pids();
    let pid_set: HashSet<u32> = pids.into_iter().collect();

    if !pid_set.is_empty() {
        let visible = find_main_window(&pid_set, false);
        if try_activate_window(visible, false) {
            return;
        }

        let hidden = find_main_window(&pid_set, true);
        if try_activate_window(hidden, true) {
            return;
        }
    }

    launch_new_instance();
}
