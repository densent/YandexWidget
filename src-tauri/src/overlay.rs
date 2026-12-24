use crate::log;
use crate::occupancy;
use crate::state::{LayoutMode, RectI, Shared};
use std::ffi::c_void;
use std::mem::size_of;
use std::sync::atomic::Ordering;
use std::sync::mpsc::Receiver;
use std::sync::Arc;
use std::time::{Duration, Instant};
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{HWND, POINT, RECT};
use windows::Win32::Graphics::Dwm::{
    DwmSetWindowAttribute, DWMWA_BORDER_COLOR, DWMWA_COLOR_NONE, DWMWA_TRANSITIONS_FORCEDISABLED,
    DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_DONOTROUND,
};
use windows::Win32::Graphics::Gdi::{GetDC, GetPixel, ReleaseDC};
use windows::Win32::UI::Accessibility::{SetWinEventHook, UnhookWinEvent, HWINEVENTHOOK};
use windows::Win32::UI::HiDpi::GetDpiForWindow;
use windows::Win32::UI::Shell::{
    SHAppBarMessage, SHQueryUserNotificationState, ABM_GETSTATE, ABS_AUTOHIDE, APPBARDATA,
    QUNS_BUSY, QUNS_PRESENTATION_MODE, QUNS_RUNNING_D3D_FULL_SCREEN,
};
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, FindWindowExW, FindWindowW, GetAncestor, GetMessageW, GetWindowLongPtrW,
    GetWindowRect, IsWindow, IsWindowVisible, SetWindowLongPtrW, SetWindowPos, ShowWindow,
    TranslateMessage, WindowFromPoint, EVENT_SYSTEM_FOREGROUND, GA_ROOT, GWL_EXSTYLE, GWL_STYLE,
    HWND_TOPMOST, MSG, SWP_FRAMECHANGED, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE, SW_HIDE,
    SW_SHOWNOACTIVATE, WINEVENT_OUTOFCONTEXT, WINEVENT_SKIPOWNPROCESS, WS_CAPTION,
    WS_EX_APPWINDOW, WS_EX_CLIENTEDGE, WS_EX_DLGMODALFRAME, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
    WS_EX_TOPMOST, WS_EX_WINDOWEDGE, WS_MAXIMIZEBOX, WS_MINIMIZEBOX, WS_POPUP, WS_SYSMENU,
    WS_THICKFRAME,
};

const EXPANDED_WIDTH_DIP: i32 = 496;
const COMPACT_WIDTH_DIP: i32 = 326;
const MINI_WIDTH_DIP: i32 = 96;
const EDGE_MARGIN_DIP: i32 = 8;
const OCCUPANCY_REFRESH: Duration = Duration::from_millis(2500);
const CLR_INVALID: u32 = 0xFFFF_FFFF;

struct LayoutLocal {
    shell: HWND,
    has_occupancy: bool,
    last_app_right: i32,
    tray_left: i32,
    occupancy_taskbar: RectI,
    last_occupancy_query: Instant,
    has_theme: bool,
    is_light: bool,
    surface: String,
    border: String,
    expanded_fits: bool,
    placement: Option<RectI>,
    visible: bool,
    initial_show_done: bool,
    desired_visible: bool,
}

impl Default for LayoutLocal {
    fn default() -> Self {
        Self {
            shell: HWND::default(),
            has_occupancy: false,
            last_app_right: 0,
            tray_left: 0,
            occupancy_taskbar: RectI::default(),
            last_occupancy_query: Instant::now() - OCCUPANCY_REFRESH,
            has_theme: false,
            is_light: false,
            surface: "#1C1C1C".to_string(),
            border: "#404040".to_string(),
            expanded_fits: false,
            placement: None,
            visible: false,
            initial_show_done: false,
            desired_visible: false,
        }
    }
}

pub unsafe fn configure_native_window(hwnd: HWND) {
    let style = GetWindowLongPtrW(hwnd, GWL_STYLE) as u32;
    let style = (style
        & !(WS_CAPTION.0
            | WS_THICKFRAME.0
            | WS_MINIMIZEBOX.0
            | WS_MAXIMIZEBOX.0
            | WS_SYSMENU.0))
        | WS_POPUP.0;
    SetWindowLongPtrW(hwnd, GWL_STYLE, style as isize);

    let ex_style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE) as u32;
    let ex_style = (ex_style
        & !(WS_EX_APPWINDOW.0
            | WS_EX_WINDOWEDGE.0
            | WS_EX_CLIENTEDGE.0
            | WS_EX_DLGMODALFRAME.0))
        | WS_EX_TOOLWINDOW.0
        | WS_EX_TOPMOST.0
        | WS_EX_NOACTIVATE.0;
    SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex_style as isize);

    let corner = DWMWCP_DONOTROUND.0;
    let _ = DwmSetWindowAttribute(
        hwnd,
        DWMWA_WINDOW_CORNER_PREFERENCE,
        &corner as *const i32 as *const c_void,
        size_of::<i32>() as u32,
    );

    let border: u32 = DWMWA_COLOR_NONE;
    let _ = DwmSetWindowAttribute(
        hwnd,
        DWMWA_BORDER_COLOR,
        &border as *const u32 as *const c_void,
        size_of::<u32>() as u32,
    );

    let transitions = 1i32;
    let _ = DwmSetWindowAttribute(
        hwnd,
        DWMWA_TRANSITIONS_FORCEDISABLED,
        &transitions as *const i32 as *const c_void,
        size_of::<i32>() as u32,
    );

    let _ = SetWindowPos(
        hwnd,
        HWND_TOPMOST,
        0,
        0,
        0,
        0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED,
    );
}

pub fn spawn_layout_thread(shared: Arc<Shared>) {
    std::thread::Builder::new()
        .name("layout".to_string())
        .spawn(move || {
            unsafe {
                let _ = windows::Win32::System::Com::CoInitializeEx(
                    None,
                    windows::Win32::System::Com::COINIT_MULTITHREADED,
                );
            }

            let mut local = LayoutLocal::default();
            let mut seen = 0u64;
            loop {
                refresh(&shared, &mut local);
                shared.wait_layout(&mut seen, Duration::from_millis(800));
            }
        })
        .expect("failed to spawn layout thread");
}

fn refresh(shared: &Arc<Shared>, local: &mut LayoutLocal) {
    unsafe {
        let hwnd = shared.hwnd();
        if hwnd.0.is_null() || !IsWindow(hwnd).as_bool() {
            return;
        }

        // Explorer restarts recreate Shell_TrayWnd, so resolve it every tick.
        local.shell = match FindWindowW(w!("Shell_TrayWnd"), PCWSTR::null()) {
            Ok(shell) => shell,
            Err(_) => HWND::default(),
        };
        let mut rect = RECT::default();
        let taskbar = if !local.shell.0.is_null()
            && IsWindowVisible(local.shell).as_bool()
            && GetWindowRect(local.shell, &mut rect).is_ok()
        {
            RectI::from_win32(rect)
        } else {
            RectI::default()
        };

        if taskbar.width() <= 0 || taskbar.height() <= 0 || taskbar.width() <= taskbar.height() {
            set_hidden(
                shared,
                local,
                &format!("taskbar unavailable shell=0x{:X}", local.shell.0 as usize),
            );
            return;
        }

        shared.shell_hwnd.store(local.shell.0 as isize, Ordering::SeqCst);

        let auto_hide = is_auto_hide_enabled();
        let quiet = is_fullscreen_or_quiet();
        if auto_hide || quiet {
            set_hidden(
                shared,
                local,
                &format!("autoHideOrFullscreen autoHide={auto_hide} quiet={quiet}"),
            );
            return;
        }

        // The widget only lives on the taskbar while Yandex Music is running.
        // Without the player there is nothing to control, so keep the overlay
        // completely hidden (the tray icon stays available for launching it).
        let app_running = {
            let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            inner.player.app_running
        };
        if !app_running {
            set_hidden(shared, local, "Yandex Music not running");
            return;
        }

        let mut dpi = GetDpiForWindow(local.shell) as i32;
        if dpi == 0 {
            dpi = 96;
        }
        dpi = dpi.clamp(96, 480);
        let scale = dpi as f64 / 96.0;
        let px = |dip: i32| (dip as f64 * scale).round() as i32;

        let now = Instant::now();
        let taskbar_changed = local.occupancy_taskbar != taskbar;
        if !local.has_occupancy || taskbar_changed || now.duration_since(local.last_occupancy_query) >= OCCUPANCY_REFRESH {
            local.last_occupancy_query = now;

            let queried = occupancy::try_query(local.shell, taskbar).filter(|snapshot| {
                snapshot.tray_left > snapshot.last_app_right
                    && snapshot.last_app_right >= taskbar.left
                    && snapshot.tray_left <= taskbar.right
            });

            if let Some(snapshot) = queried {
                if snapshot.last_app_right != local.last_app_right || snapshot.tray_left != local.tray_left {
                    log::write(&format!(
                        "Occupancy {}..{} -> {}..{}",
                        local.last_app_right, local.tray_left, snapshot.last_app_right, snapshot.tray_left
                    ));
                }
                local.last_app_right = snapshot.last_app_right;
                local.tray_left = snapshot.tray_left;
                local.occupancy_taskbar = taskbar;
                local.has_occupancy = true;
            } else if !local.has_occupancy || taskbar_changed {
                if let Some((app_right, tray_left)) = try_fallback_occupancy(local.shell, taskbar) {
                    local.last_app_right = app_right;
                    local.tray_left = tray_left;
                    local.occupancy_taskbar = taskbar;
                    local.has_occupancy = true;
                } else {
                    local.has_occupancy = false;
                    local.expanded_fits = false;
                    {
                        let mut inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                        inner.expanded_fits = false;
                    }
                    set_hidden(shared, local, "no occupancy fallback");
                    shared.emit_ui_if_changed();
                    return;
                }
            }
        }

        let edge_margin = px(EDGE_MARGIN_DIP);
        let left_limit = local.last_app_right + edge_margin;
        let right_limit = local.tray_left - edge_margin;
        let free_width = right_limit - left_limit;

        let expanded_width = px(EXPANDED_WIDTH_DIP);
        let compact_width = px(COMPACT_WIDTH_DIP);
        let mini_width = px(MINI_WIDTH_DIP);

        local.expanded_fits = free_width >= expanded_width;

        let user_collapsed = {
            let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            inner.user_collapsed
        };

        let (mode, width) = if !user_collapsed && local.expanded_fits {
            (LayoutMode::Expanded, expanded_width)
        } else if free_width >= compact_width {
            (LayoutMode::Compact, compact_width)
        } else if free_width >= mini_width {
            (LayoutMode::Mini, mini_width)
        } else {
            local.expanded_fits = false;
            {
                let mut inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                inner.expanded_fits = false;
            }
            set_hidden(
                shared,
                local,
                &format!(
                    "no room freeWidth={free_width} apps={} tray={} taskbar={}..{}",
                    local.last_app_right, local.tray_left, taskbar.left, taskbar.right
                ),
            );
            shared.emit_ui_if_changed();
            return;
        };

        let left = right_limit - width;
        let right = right_limit;
        let top = taskbar.top;
        let bottom = taskbar.bottom;

        // Sample the real taskbar surface and its top border in the gap to the
        // left of the widget, where the overlay never covers the taskbar.
        let mut sample_x = local.last_app_right + (edge_margin / 2).max(2);
        sample_x = sample_x.clamp(taskbar.left + 1, taskbar.right - 1);
        let sample_y = taskbar.bottom - (taskbar.height() / 8).max(4);
        if let Some((is_light, surface, border)) =
            try_sample_taskbar_colors(sample_x, sample_y, taskbar.top)
        {
            let changed = !local.has_theme
                || local.is_light != is_light
                || local.surface != surface
                || local.border != border;
            local.has_theme = true;
            local.is_light = is_light;
            local.surface = surface;
            local.border = border;
            if changed {
                log::write(&format!(
                    "Sample ({sample_x},{sample_y}) -> surface={} border={} light={is_light}",
                    local.surface, local.border
                ));
            }
        }

        let placement = RectI {
            left,
            top,
            right,
            bottom,
        };

        {
            let mut inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            inner.mode = mode;
            inner.expanded_fits = local.expanded_fits;
            inner.is_light = local.is_light;
            inner.surface = local.surface.clone();
            inner.border = local.border.clone();
            inner.placement = Some(placement);
            inner.taskbar_rect = taskbar;
            inner.dpi = dpi;
            inner.desired_visible = true;
        }

        let placement_changed = local.placement != Some(placement);
        if placement_changed {
            shared.reset_hover();
            let flags = SWP_NOACTIVATE | if local.placement.is_none() { SWP_FRAMECHANGED } else { windows::Win32::UI::WindowsAndMessaging::SET_WINDOW_POS_FLAGS(0) };
            let _ = SetWindowPos(
                hwnd,
                HWND_TOPMOST,
                placement.left,
                placement.top,
                placement.width(),
                placement.height(),
                flags,
            );
            local.placement = Some(placement);
            log::write(&format!(
                "Placement mode={} rect={},{} {}x{} taskbar={}..{} dpi={}",
                mode.as_str(),
                placement.left,
                placement.top,
                placement.width(),
                placement.height(),
                local.last_app_right,
                local.tray_left,
                dpi
            ));
        }

        local.desired_visible = true;
        ensure_above_taskbar(shared);

        let frontend_ready = shared.frontend_ready.load(Ordering::SeqCst);
        if frontend_ready {
            let native_visible = IsWindowVisible(hwnd).as_bool();
            if !local.visible || !local.initial_show_done || !native_visible {
                log::write(&format!(
                    "Show mode={} rect={},{} {}x{} taskbar={}..{} wasVisible={} wasShown={} nativeVisible={}",
                    mode.as_str(),
                    placement.left,
                    placement.top,
                    placement.width(),
                    placement.height(),
                    local.last_app_right,
                    local.tray_left,
                    local.visible,
                    local.initial_show_done,
                    native_visible
                ));
                let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                local.initial_show_done = true;
                local.visible = true;
                let mut inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                inner.visible = true;
            }
        }

        shared.emit_ui_if_changed();
    }
}

fn set_hidden(shared: &Arc<Shared>, local: &mut LayoutLocal, reason: &str) {
    if local.desired_visible || local.visible {
        log::write(&format!("Hide: {reason}"));
    }
    local.desired_visible = false;
    shared.reset_hover();

    {
        let mut inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        inner.desired_visible = false;
    }

    if local.visible || local.initial_show_done {
        unsafe {
            let hwnd = shared.hwnd();
            if !hwnd.0.is_null() {
                let _ = ShowWindow(hwnd, SW_HIDE);
            }
        }
        local.visible = false;
    }

    let mut inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    inner.visible = false;
}

pub fn ensure_above_taskbar(shared: &Arc<Shared>) {
    unsafe {
        let hwnd = shared.hwnd();
        if hwnd.0.is_null() {
            return;
        }

        let (placement, shell) = {
            let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            (inner.placement, shared.shell_hwnd.load(Ordering::SeqCst))
        };

        let Some(placement) = placement else {
            return;
        };
        if shell == 0 || placement.width() <= 0 || placement.height() <= 0 {
            return;
        }

        // Only raise above the taskbar. If a shell flyout (Start, quick
        // settings, notification centre) is above us, leave it there.
        let probe = POINT {
            x: placement.left + placement.width() / 2,
            y: placement.top + placement.height() / 2,
        };
        let hit = WindowFromPoint(probe);
        if hit.0.is_null() {
            return;
        }
        let root = GetAncestor(hit, GA_ROOT);
        if root == hwnd {
            return;
        }
        if root.0 as isize != shell {
            return;
        }

        let _ = SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE,
        );
    }
}

fn try_sample_taskbar_colors(
    sample_x: i32,
    sample_y: i32,
    taskbar_top: i32,
) -> Option<(bool, String, String)> {
    unsafe {
        let screen_dc = GetDC(HWND::default());
        if screen_dc.0.is_null() {
            return None;
        }

        let background = GetPixel(screen_dc, sample_x, sample_y).0;
        let top_line = GetPixel(screen_dc, sample_x, taskbar_top).0;
        let _ = ReleaseDC(HWND::default(), screen_dc);

        if background == CLR_INVALID {
            return None;
        }

        let (mut sr, mut sg, mut sb) = colorref_to_rgb(background);
        let is_light = 0.2126 * sr as f32 + 0.7152 * sg as f32 + 0.0722 * sb as f32 > 0.52 * 255.0;

        let (mut br, mut bg, mut bb) = if top_line != CLR_INVALID {
            colorref_to_rgb(top_line)
        } else if is_light {
            (0xD6, 0xD6, 0xD6)
        } else {
            (0x40, 0x40, 0x40)
        };

        let distance = color_distance((br, bg, bb), (sr, sg, sb));
        if distance < 0.015 * 255.0 {
            if is_light {
                (br, bg, bb) = (0xD0, 0xD0, 0xD0);
            } else {
                (br, bg, bb) = (0x3A, 0x3A, 0x3A);
            }
        }

        // Keep the compiler from warning about unused mutable bindings when
        // the fallback branches are not taken.
        let _ = (&mut sr, &mut sg, &mut sb);

        Some((is_light, rgb_to_hex(sr, sg, sb), rgb_to_hex(br, bg, bb)))
    }
}

fn colorref_to_rgb(color: u32) -> (u8, u8, u8) {
    ((color & 0xFF) as u8, ((color >> 8) & 0xFF) as u8, ((color >> 16) & 0xFF) as u8)
}

fn rgb_to_hex(r: u8, g: u8, b: u8) -> String {
    format!("#{r:02X}{g:02X}{b:02X}")
}

fn color_distance(a: (u8, u8, u8), b: (u8, u8, u8)) -> f32 {
    let dr = a.0 as f32 - b.0 as f32;
    let dg = a.1 as f32 - b.1 as f32;
    let db = a.2 as f32 - b.2 as f32;
    (dr * dr + dg * dg + db * db).sqrt()
}

fn try_fallback_occupancy(shell: HWND, taskbar: RectI) -> Option<(i32, i32)> {
    unsafe {
        let tray = FindWindowExW(shell, HWND::default(), w!("TrayNotifyWnd"), PCWSTR::null()).ok()?;
        if tray.0.is_null() {
            return None;
        }
        let mut rect = RECT::default();
        if GetWindowRect(tray, &mut rect).is_err() {
            return None;
        }
        let tray_rect = RectI::from_win32(rect);
        if tray_rect.width() > 0 && tray_rect.left > taskbar.left && tray_rect.left <= taskbar.right {
            if tray_rect.left - taskbar.left > 0 {
                return Some((taskbar.left, tray_rect.left));
            }
        }
        None
    }
}

fn is_auto_hide_enabled() -> bool {
    unsafe {
        let mut data: APPBARDATA = std::mem::zeroed();
        data.cbSize = size_of::<APPBARDATA>() as u32;
        let state = SHAppBarMessage(ABM_GETSTATE, &mut data) as u32;
        (state & ABS_AUTOHIDE) != 0
    }
}

fn is_fullscreen_or_quiet() -> bool {
    unsafe {
        match SHQueryUserNotificationState() {
            Ok(state) => {
                state == QUNS_BUSY
                    || state == QUNS_RUNNING_D3D_FULL_SCREEN
                    || state == QUNS_PRESENTATION_MODE
            }
            Err(_) => false,
        }
    }
}

unsafe extern "system" fn foreground_event(
    _hook: HWINEVENTHOOK,
    _event: u32,
    _hwnd: HWND,
    _id_object: i32,
    _id_child: i32,
    _thread: u32,
    _time: u32,
) {
    let shared = crate::state::global();
    ensure_above_taskbar(&shared);

    let deadline = shared.now_ms().saturating_add(150);
    shared.zorder_deadline_ms.store(deadline, Ordering::SeqCst);
    {
        let guard = shared
            .zorder_tx
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let _ = guard.send(());
    }
}

pub fn spawn_win_event_thread() {
    std::thread::Builder::new()
        .name("win-event".to_string())
        .spawn(|| unsafe {
            let hook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                None,
                Some(foreground_event),
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS,
            );
            if hook.is_invalid() {
                log::write("Foreground WinEvent hook unavailable; z-order guard timer will cover it");
                return;
            }

            let mut message: MSG = std::mem::zeroed();
            loop {
                let result = GetMessageW(&mut message, HWND::default(), 0, 0);
                if result.0 <= 0 {
                    break;
                }
                let _ = TranslateMessage(&message);
                DispatchMessageW(&message);
            }
            let _ = UnhookWinEvent(hook);
        })
        .expect("failed to spawn WinEvent thread");
}

pub fn spawn_zorder_thread(shared: Arc<Shared>, receiver: Receiver<()>) {
    std::thread::Builder::new()
        .name("zorder".to_string())
        .spawn(move || {
            let mut last_guard = Instant::now() - Duration::from_secs(1);
            loop {
                let now_ms = shared.now_ms();
                if shared.zorder_deadline_ms.load(Ordering::SeqCst) > now_ms {
                    let active = {
                        let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                        inner.desired_visible && inner.visible
                    };
                    if active {
                        ensure_above_taskbar(&shared);
                    }
                    std::thread::sleep(Duration::from_millis(5));
                    continue;
                }

                let wait = Duration::from_millis(100).saturating_sub(last_guard.elapsed());
                match receiver.recv_timeout(wait) {
                    Ok(()) => {
                        let active = {
                            let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                            inner.desired_visible && inner.visible
                        };
                        if active {
                            ensure_above_taskbar(&shared);
                        }
                    }
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {
                        last_guard = Instant::now();
                        let active = {
                            let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                            inner.desired_visible && inner.visible
                        };
                        if active {
                            ensure_above_taskbar(&shared);
                        }
                    }
                    Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => return,
                }
            }
        })
        .expect("failed to spawn z-order thread");
}
