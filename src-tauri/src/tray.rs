use crate::autostart;
use crate::launcher;
use crate::log;
use crate::state::{LayoutMode, Shared};
use std::ffi::c_void;
use std::mem::size_of;
use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU32, Ordering};
use std::sync::Arc;
use std::thread;
use windows::core::{w, PCSTR, PCWSTR};
use windows::Win32::Foundation::{
    GetLastError, HINSTANCE, HMODULE, HWND, LPARAM, LRESULT, POINT, WPARAM,
};
use windows::Win32::Graphics::Gdi::HBRUSH;
use windows::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress};
use windows::Win32::UI::Shell::{
    ExtractIconExW, Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE,
    NOTIFYICONDATAW,
};
use windows::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyIcon, DestroyMenu,
    DispatchMessageW, GetCursorPos, GetMessageW, LoadIconW, PostMessageW, RegisterClassExW,
    RegisterWindowMessageW, SetForegroundWindow, SetMenuDefaultItem, TrackPopupMenuEx,
    TranslateMessage, HCURSOR, HICON, IDI_APPLICATION, MENU_ITEM_FLAGS, MF_CHECKED, MF_GRAYED,
    MF_SEPARATOR, MF_STRING, MSG, TPM_BOTTOMALIGN, TPM_RETURNCMD, TPM_RIGHTBUTTON,
    WINDOW_EX_STYLE, WM_CONTEXTMENU, WM_LBUTTONDBLCLK, WM_LBUTTONUP, WM_NULL, WM_RBUTTONUP,
    WNDCLASSEXW, WNDCLASS_STYLES, WS_POPUP,
};

const WM_APP: u32 = 0x8000;
const WM_TRAY_CALLBACK: u32 = WM_APP + 1;

const ID_OPEN: u32 = 1;
const ID_TOGGLE: u32 = 2;
const ID_AUTOSTART: u32 = 3;
const ID_EXIT: u32 = 4;

static TRAY_HWND: AtomicIsize = AtomicIsize::new(0);
static TRAY_ICON: AtomicIsize = AtomicIsize::new(0);
static ICON_OWNS: AtomicBool = AtomicBool::new(false);
static ICON_ADDED: AtomicBool = AtomicBool::new(false);
static TASKBAR_CREATED: AtomicU32 = AtomicU32::new(0);

unsafe fn load_icon() -> (HICON, bool) {
    if let Ok(exe) = std::env::current_exe() {
        use std::os::windows::ffi::OsStrExt;
        let wide: Vec<u16> = exe
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let mut large = HICON::default();
        let mut small = HICON::default();
        let count = ExtractIconExW(
            PCWSTR(wide.as_ptr()),
            0,
            Some(&mut large as *mut HICON),
            Some(&mut small as *mut HICON),
            1,
        );
        if count > 0 {
            if !large.0.is_null() {
                let _ = DestroyIcon(large);
            }
            if !small.0.is_null() {
                return (small, true);
            }
        }
    }

    let fallback = LoadIconW(HINSTANCE::default(), IDI_APPLICATION).unwrap_or_default();
    (fallback, false)
}

unsafe fn add_icon() -> bool {
    let hwnd_raw = TRAY_HWND.load(Ordering::SeqCst);
    let icon_raw = TRAY_ICON.load(Ordering::SeqCst);
    if hwnd_raw == 0 || icon_raw == 0 {
        return false;
    }
    if ICON_ADDED.load(Ordering::SeqCst) {
        return true;
    }

    let mut data = NOTIFYICONDATAW::default();
    data.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
    data.hWnd = HWND(hwnd_raw as *mut c_void);
    data.uID = 1;
    data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    data.uCallbackMessage = WM_TRAY_CALLBACK;
    data.hIcon = HICON(icon_raw as *mut c_void);
    let tip: Vec<u16> = "Яндекс Музыка — виджет".encode_utf16().collect();
    for (slot, ch) in data.szTip.iter_mut().zip(tip) {
        *slot = ch;
    }

    let added = Shell_NotifyIconW(NIM_ADD, &data).as_bool();
    ICON_ADDED.store(added, Ordering::SeqCst);
    if !added {
        log::write("Shell_NotifyIconW(NIM_ADD) failed");
    }
    added
}

pub fn remove_icon() {
    let hwnd_raw = TRAY_HWND.load(Ordering::SeqCst);
    if hwnd_raw == 0 {
        return;
    }
    unsafe {
        let mut data = NOTIFYICONDATAW::default();
        data.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
        data.hWnd = HWND(hwnd_raw as *mut c_void);
        data.uID = 1;
        let _ = Shell_NotifyIconW(NIM_DELETE, &data);
    }
    ICON_ADDED.store(false, Ordering::SeqCst);
}

unsafe fn apply_menu_theme(shared: &Arc<Shared>) {
    let dark = {
        let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        !inner.is_light
    };

    if let Ok(module) = GetModuleHandleW(w!("uxtheme.dll")) {
        if let Some(address) = GetProcAddress(module, PCSTR(135 as *const u8)) {
            let set_preferred_mode: unsafe extern "system" fn(i32) -> i32 =
                std::mem::transmute(address);
            // 2 = ForceDark, 3 = ForceLight.
            let _ = set_preferred_mode(if dark { 2 } else { 3 });
        }
        if let Some(address) = GetProcAddress(module, PCSTR(136 as *const u8)) {
            let flush_menu_themes: unsafe extern "system" fn() = std::mem::transmute(address);
            flush_menu_themes();
        }
    }
}

unsafe fn show_menu(shared: &Arc<Shared>) {
    let Ok(menu) = CreatePopupMenu() else {
        return;
    };

    apply_menu_theme(shared);

    let (expanded, can_toggle) = {
        let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        (
            inner.mode == LayoutMode::Expanded,
            inner.mode == LayoutMode::Expanded || inner.expanded_fits,
        )
    };

    let _ = AppendMenuW(menu, MF_STRING, ID_OPEN as usize, w!("Открыть Яндекс Музыку"));
    let _ = SetMenuDefaultItem(menu, ID_OPEN, 0);
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());

    let toggle_flags = MF_STRING
        | if can_toggle || expanded {
            MENU_ITEM_FLAGS(0)
        } else {
            MF_GRAYED
        };
    let _ = AppendMenuW(
        menu,
        toggle_flags,
        ID_TOGGLE as usize,
        if expanded {
            w!("Свернуть виджет")
        } else {
            w!("Развернуть виджет")
        },
    );
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());

    let autostart_flags = MF_STRING
        | if autostart::is_enabled() {
            MF_CHECKED
        } else {
            MENU_ITEM_FLAGS(0)
        };
    let _ = AppendMenuW(
        menu,
        autostart_flags,
        ID_AUTOSTART as usize,
        w!("Запускать при входе в Windows"),
    );
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, PCWSTR::null());
    let _ = AppendMenuW(menu, MF_STRING, ID_EXIT as usize, w!("Выход"));

    let mut cursor = POINT::default();
    let _ = GetCursorPos(&mut cursor);
    let hwnd = HWND(TRAY_HWND.load(Ordering::SeqCst) as *mut c_void);
    let _ = SetForegroundWindow(hwnd);

    let command = TrackPopupMenuEx(
        menu,
        TPM_RETURNCMD.0 | TPM_RIGHTBUTTON.0 | TPM_BOTTOMALIGN.0,
        cursor.x,
        cursor.y,
        hwnd,
        None,
    )
    .0 as u32;
    let _ = PostMessageW(hwnd, WM_NULL, WPARAM(0), LPARAM(0));
    let _ = DestroyMenu(menu);

    match command {
        ID_OPEN => launcher::open_or_activate(),
        ID_TOGGLE => shared.toggle_layout(),
        ID_AUTOSTART => {
            autostart::toggle();
        }
        ID_EXIT => {
            log::write("Exit requested from tray");
            remove_icon();
            shared.app.exit(0);
        }
        _ => {}
    }
}

unsafe extern "system" fn tray_window_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let taskbar_created = TASKBAR_CREATED.load(Ordering::SeqCst);
    if taskbar_created != 0 && msg == taskbar_created {
        log::write("TaskbarCreated: re-adding tray icon");
        ICON_ADDED.store(false, Ordering::SeqCst);
        add_icon();
        return LRESULT(0);
    }

    if msg == WM_TRAY_CALLBACK {
        let mouse_message = (lparam.0 & 0xFFFF) as u32;
        if mouse_message == WM_LBUTTONUP || mouse_message == WM_LBUTTONDBLCLK {
            launcher::open_or_activate();
            return LRESULT(0);
        }
        if mouse_message == WM_RBUTTONUP || mouse_message == WM_CONTEXTMENU {
            let shared = crate::state::global();
            show_menu(&shared);
            return LRESULT(0);
        }
    }

    DefWindowProcW(hwnd, msg, wparam, lparam)
}

pub fn spawn(shared: Arc<Shared>) {
    let _ = thread::Builder::new()
        .name("tray".to_string())
        .spawn(move || unsafe {
            let _ = shared;
            if let Err(error) = run() {
                log::error("Tray thread", error);
            }
        });
}

unsafe fn run() -> windows::core::Result<()> {
    let taskbar_created = RegisterWindowMessageW(w!("TaskbarCreated"));
    TASKBAR_CREATED.store(taskbar_created, Ordering::SeqCst);

    let class_name = format!("YandexWidgetTray_{}", std::process::id());
    let class_w: Vec<u16> = class_name
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();

    let module: HMODULE = GetModuleHandleW(None)?;
    let hinstance = HINSTANCE(module.0);

    let window_class = WNDCLASSEXW {
        cbSize: size_of::<WNDCLASSEXW>() as u32,
        style: WNDCLASS_STYLES(0),
        lpfnWndProc: Some(tray_window_proc),
        cbClsExtra: 0,
        cbWndExtra: 0,
        hInstance: hinstance,
        hIcon: HICON::default(),
        hCursor: HCURSOR::default(),
        hbrBackground: HBRUSH::default(),
        lpszMenuName: PCWSTR::null(),
        lpszClassName: PCWSTR(class_w.as_ptr()),
        hIconSm: HICON::default(),
    };

    if RegisterClassExW(&window_class) == 0 {
        let error = GetLastError();
        if error.0 != 1410 {
            return Err(windows::core::Error::from_win32());
        }
    }

    let hwnd = CreateWindowExW(
        WINDOW_EX_STYLE(0),
        PCWSTR(class_w.as_ptr()),
        w!(""),
        WS_POPUP,
        0,
        0,
        0,
        0,
        None,
        None,
        hinstance,
        None,
    )?;

    TRAY_HWND.store(hwnd.0 as isize, Ordering::SeqCst);
    let (icon, owns) = load_icon();
    TRAY_ICON.store(icon.0 as isize, Ordering::SeqCst);
    ICON_OWNS.store(owns, Ordering::SeqCst);
    add_icon();

    let mut message: MSG = std::mem::zeroed();
    loop {
        let result = GetMessageW(&mut message, HWND::default(), 0, 0);
        if result.0 <= 0 {
            break;
        }
        let _ = TranslateMessage(&message);
        DispatchMessageW(&message);
    }

    remove_icon();
    Ok(())
}
