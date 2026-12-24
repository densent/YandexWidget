use crate::log;
use crate::state::{LayoutMode, RectI, Shared};
use std::cell::RefCell;
use std::ffi::c_void;
use std::mem::size_of;
use std::sync::atomic::Ordering;
use std::sync::Arc;
use std::time::{Duration, Instant};
use windows::core::{w, PCWSTR};
use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, POINT, RECT, SIZE, WPARAM};
use windows::Win32::Graphics::Dwm::{
    DwmSetWindowAttribute, DWMWA_BORDER_COLOR, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND,
};
use windows::Win32::Graphics::Gdi::{
    BeginPaint, CreateFontW, CreateSolidBrush, DeleteObject, DrawTextW, EndPaint, FillRect,
    GetDC, GetMonitorInfoW, GetTextExtentPoint32W, InvalidateRect, MonitorFromPoint, ReleaseDC,
    SelectObject, SetBkMode, SetTextColor, BACKGROUND_MODE, DT_END_ELLIPSIS,
    DT_LEFT, DT_NOPREFIX, DT_SINGLELINE, DT_VCENTER, HBRUSH, HFONT, HGDIOBJ, MONITORINFO,
    MONITOR_DEFAULTTONEAREST, PAINTSTRUCT, TRANSPARENT,
};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Input::KeyboardAndMouse::{GetAsyncKeyState, VK_LBUTTON};
use windows::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DispatchMessageW, GetAncestor, GetClientRect, GetCursorPos,
    PeekMessageW, RegisterClassExW, SetWindowPos, ShowWindow, TranslateMessage, WindowFromPoint,
    WNDCLASSEXW, WNDCLASS_STYLES, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST,
    WS_EX_TRANSPARENT, WS_POPUP, SWP_NOACTIVATE, SWP_SHOWWINDOW, SW_HIDE, HWND_TOPMOST,
    HTTRANSPARENT, MSG, PM_REMOVE, WM_DESTROY, WM_ERASEBKGND, WM_NCHITTEST, WM_PAINT,
};
use windows::Win32::Foundation::HINSTANCE;

const HOVER_DELAY: Duration = Duration::from_millis(550);
const HOVER_MOVE_TOLERANCE_PX: i32 = 5;

struct TipState {
    hwnd: HWND,
    line1: Vec<u16>,
    line2: Vec<u16>,
    is_light: bool,
    dpi: i32,
    font_primary: HFONT,
    font_secondary: HFONT,
    font_dpi: i32,
    visible: bool,
}

impl TipState {
    fn new() -> Self {
        Self {
            hwnd: HWND::default(),
            line1: Vec::new(),
            line2: Vec::new(),
            is_light: false,
            dpi: 96,
            font_primary: HFONT::default(),
            font_secondary: HFONT::default(),
            font_dpi: 0,
            visible: false,
        }
    }
}

thread_local! {
    static TIP: RefCell<TipState> = RefCell::new(TipState::new());
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}

unsafe fn delete_fonts(tip: &mut TipState) {
    if !tip.font_primary.0.is_null() {
        let _ = DeleteObject(HGDIOBJ(tip.font_primary.0));
        tip.font_primary = HFONT::default();
    }
    if !tip.font_secondary.0.is_null() {
        let _ = DeleteObject(HGDIOBJ(tip.font_secondary.0));
        tip.font_secondary = HFONT::default();
    }
    tip.font_dpi = 0;
}

unsafe fn ensure_fonts(tip: &mut TipState, dpi: i32) {
    if tip.font_dpi == dpi && !tip.font_primary.0.is_null() && !tip.font_secondary.0.is_null() {
        return;
    }

    delete_fonts(tip);
    tip.font_dpi = dpi;
    let face = wide("Segoe UI Variable Text");
    let primary_height = -((13.0 * dpi as f64 / 96.0).round() as i32);
    let secondary_height = -((12.0 * dpi as f64 / 96.0).round() as i32);

    tip.font_primary = CreateFontW(
        primary_height,
        0,
        0,
        0,
        600,
        0,
        0,
        0,
        1,
        0,
        0,
        5,
        0x20,
        PCWSTR(face.as_ptr()),
    );
    tip.font_secondary = CreateFontW(
        secondary_height,
        0,
        0,
        0,
        400,
        0,
        0,
        0,
        1,
        0,
        0,
        5,
        0x20,
        PCWSTR(face.as_ptr()),
    );
}

unsafe fn measure_width(hwnd: HWND, text: &[u16], font: HFONT) -> i32 {
    if text.is_empty() || font.0.is_null() {
        return 0;
    }

    let dc = GetDC(hwnd);
    if dc.0.is_null() {
        return 0;
    }

    let old = SelectObject(dc, HGDIOBJ(font.0));
    let mut size = SIZE::default();
    let ok = GetTextExtentPoint32W(dc, text, &mut size).as_bool();
    if !old.0.is_null() {
        SelectObject(dc, old);
    }
    let _ = ReleaseDC(hwnd, dc);

    if ok { size.cx } else { 0 }
}

unsafe fn paint(tip: &mut TipState) {
    let mut paint = PAINTSTRUCT::default();
    let hdc = BeginPaint(tip.hwnd, &mut paint);
    if hdc.0.is_null() {
        return;
    }

    let mut client = RECT::default();
    let _ = GetClientRect(tip.hwnd, &mut client);
    let width = (client.right - client.left).max(1);
    let _ = width;

    let (surface, text_primary, text_secondary) = if tip.is_light {
        (0x00FF_FFFFu32, 0x001A_1A1Au32, 0x0060_6060u32)
    } else {
        (0x002E_2B2Bu32, 0x00F5_F5F5u32, 0x00A8_A8A8u32)
    };

    let brush = CreateSolidBrush(COLORREF(surface));
    FillRect(hdc, &client, brush);
    let _ = DeleteObject(HGDIOBJ(brush.0));

    let _ = SetBkMode(hdc, BACKGROUND_MODE(TRANSPARENT.0));

    let scale = tip.dpi as f64 / 96.0;
    let pad_h = (14.0 * scale).round() as i32;
    let pad_v = (8.0 * scale).round() as i32;
    let gap = (2.0 * scale).round() as i32;
    let line1_height = (18.0 * scale).round() as i32;
    let line2_height = (16.0 * scale).round() as i32;

    let format = DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS;

    let mut first = RECT {
        left: pad_h,
        top: pad_v,
        right: (client.right - pad_h).max(pad_h + 1),
        bottom: pad_v + line1_height,
    };
    let old = SelectObject(hdc, HGDIOBJ(tip.font_primary.0));
    SetTextColor(hdc, COLORREF(text_primary));
    let mut line1 = tip.line1.clone();
    DrawTextW(hdc, &mut line1, &mut first, format);
    SelectObject(hdc, old);

    if !tip.line2.is_empty() {
        let mut second = RECT {
            left: pad_h,
            top: pad_v + line1_height + gap,
            right: (client.right - pad_h).max(pad_h + 1),
            bottom: pad_v + line1_height + gap + line2_height,
        };
        let old = SelectObject(hdc, HGDIOBJ(tip.font_secondary.0));
        SetTextColor(hdc, COLORREF(text_secondary));
        let mut line2 = tip.line2.clone();
        DrawTextW(hdc, &mut line2, &mut second, format);
        SelectObject(hdc, old);
    }

    let _ = EndPaint(tip.hwnd, &paint);
}

unsafe fn show_tip(
    tip: &mut TipState,
    line1: &str,
    line2: &str,
    is_light: bool,
    dpi: i32,
    anchor_x: i32,
    taskbar: RectI,
) {
    if tip.hwnd.0.is_null() {
        return;
    }

    let dpi = dpi.clamp(96, 480);
    ensure_fonts(tip, dpi);

    let w1: Vec<u16> = line1.encode_utf16().collect();
    let w2: Vec<u16> = line2.encode_utf16().collect();
    let changed = tip.line1 != w1
        || tip.line2 != w2
        || tip.is_light != is_light
        || tip.dpi != dpi;

    let scale = dpi as f64 / 96.0;
    let px = |dip: f64| (dip * scale).round() as i32;

    let pad_h = px(14.0);
    let pad_v = px(8.0);
    let gap = px(2.0);
    let line1_height = px(18.0);
    let line2_height = if w2.is_empty() { 0 } else { px(16.0) };

    let text_width = measure_width(tip.hwnd, &w1, tip.font_primary)
        .max(if w2.is_empty() { 0 } else { measure_width(tip.hwnd, &w2, tip.font_secondary) });
    let width = (text_width + pad_h * 2).clamp(px(96.0), px(620.0));
    let height = pad_v * 2 + line1_height + if w2.is_empty() { 0 } else { gap + line2_height };

    let mut work = RECT {
        left: taskbar.left,
        top: taskbar.top,
        right: taskbar.right,
        bottom: taskbar.bottom,
    };
    let monitor = MonitorFromPoint(
        POINT {
            x: anchor_x,
            y: taskbar.top,
        },
        MONITOR_DEFAULTTONEAREST,
    );
    if !monitor.0.is_null() {
        let mut info = MONITORINFO {
            cbSize: size_of::<MONITORINFO>() as u32,
            ..Default::default()
        };
        if GetMonitorInfoW(monitor, &mut info).as_bool() {
            work = info.rcWork;
        }
    }

    let min_x = work.left + px(4.0);
    let max_x = (work.right - width - px(4.0)).max(min_x);
    let x = (anchor_x - width / 2).clamp(min_x, max_x);
    let y = if taskbar.top >= work.top + (work.bottom - work.top) / 2 {
        taskbar.top - height - px(6.0)
    } else {
        taskbar.bottom + px(6.0)
    };

    let border: u32 = if is_light { 0x00D4_D4D4 } else { 0x0042_3E3E };
    let _ = DwmSetWindowAttribute(
        tip.hwnd,
        DWMWA_BORDER_COLOR,
        &border as *const u32 as *const c_void,
        size_of::<u32>() as u32,
    );

    let _ = SetWindowPos(
        tip.hwnd,
        HWND_TOPMOST,
        x,
        y,
        width,
        height,
        SWP_NOACTIVATE | SWP_SHOWWINDOW,
    );
    tip.visible = true;
    tip.line1 = w1;
    tip.line2 = w2;
    tip.is_light = is_light;
    tip.dpi = dpi;

    if changed {
        // Painting is done by the message pump right after show_tip returns.
        // UpdateWindow() here would re-enter the window proc while TipState is
        // mutably borrowed and abort the process.
        let _ = InvalidateRect(tip.hwnd, None, false);
    }
}

unsafe fn hide_tip(tip: &mut TipState) {
    if !tip.visible || tip.hwnd.0.is_null() {
        return;
    }

    let _ = ShowWindow(tip.hwnd, SW_HIDE);
    tip.visible = false;
    tip.line1.clear();
    tip.line2.clear();
}

unsafe extern "system" fn tip_window_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_ERASEBKGND => LRESULT(1),
        WM_NCHITTEST => LRESULT(HTTRANSPARENT as isize),
        WM_PAINT => {
            // UpdateWindow()/ShowWindow() can dispatch WM_PAINT synchronously
            // while the hover loop holds a mutable borrow of TIP. Skip that
            // pass; the pending update region is painted by the next pump.
            TIP.with(|cell| {
                if let Ok(mut tip) = cell.try_borrow_mut() {
                    if tip.hwnd.0.is_null() {
                        tip.hwnd = hwnd;
                    }
                    paint(&mut tip);
                }
            });
            LRESULT(0)
        }
        WM_DESTROY => {
            TIP.with(|cell| {
                if let Ok(mut tip) = cell.try_borrow_mut() {
                    delete_fonts(&mut tip);
                    tip.hwnd = HWND::default();
                }
            });
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

unsafe fn pump_messages(hwnd: HWND) {
    let mut message: MSG = std::mem::zeroed();
    while PeekMessageW(&mut message, hwnd, 0, 0, PM_REMOVE).as_bool() {
        let _ = TranslateMessage(&message);
        DispatchMessageW(&message);
    }
}

unsafe fn create_tip_window() -> Option<HWND> {
    let class_name = format!("YandexWidgetTip_{}", std::process::id());
    let class_w = wide(&class_name);
    let instance = GetModuleHandleW(None).unwrap_or_default();
    let hinstance = HINSTANCE(instance.0);

    let window_class = WNDCLASSEXW {
        cbSize: size_of::<WNDCLASSEXW>() as u32,
        style: WNDCLASS_STYLES(0),
        lpfnWndProc: Some(tip_window_proc),
        cbClsExtra: 0,
        cbWndExtra: 0,
        hInstance: hinstance,
        hIcon: Default::default(),
        hCursor: Default::default(),
        hbrBackground: HBRUSH::default(),
        lpszMenuName: PCWSTR::null(),
        lpszClassName: PCWSTR(class_w.as_ptr()),
        hIconSm: Default::default(),
    };

    if RegisterClassExW(&window_class) == 0 {
        let error = windows::Win32::Foundation::GetLastError();
        if error.0 != 1410 {
            log::error("RegisterClassExW(tooltip)", format!("win32 error {}", error.0));
            return None;
        }
    }

    let hwnd = match CreateWindowExW(
        WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TRANSPARENT,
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
    ) {
        Ok(hwnd) => hwnd,
        Err(error) => {
            log::error("CreateWindowExW(tooltip)", error);
            return None;
        }
    };

    let corner = DWMWCP_ROUND.0;
    let _ = DwmSetWindowAttribute(
        hwnd,
        DWMWA_WINDOW_CORNER_PREFERENCE,
        &corner as *const i32 as *const c_void,
        size_of::<i32>() as u32,
    );

    Some(hwnd)
}

#[derive(Clone, Copy)]
struct HoverTarget {
    key: &'static str,
    is_action: bool,
}

const TRACK_TARGET: HoverTarget = HoverTarget {
    key: "track",
    is_action: false,
};

fn action_target(key: &'static str) -> Option<HoverTarget> {
    Some(HoverTarget {
        key,
        is_action: true,
    })
}

fn hit_test(mode: LayoutMode, expanded_fits: bool, local_x: i32, dpi: i32) -> Option<HoverTarget> {
    let dip_x = local_x as f64 * 96.0 / dpi.max(96) as f64;
    match mode {
        LayoutMode::Expanded => {
            if dip_x < 256.0 {
                Some(TRACK_TARGET)
            } else if dip_x < 284.0 {
                action_target("prev")
            } else if dip_x < 316.0 {
                action_target("play")
            } else if dip_x < 344.0 {
                action_target("next")
            } else if dip_x < 460.0 {
                Some(TRACK_TARGET)
            } else if dip_x < 488.0 {
                action_target("chevron")
            } else {
                None
            }
        }
        LayoutMode::Compact => {
            if dip_x < 256.0 {
                Some(TRACK_TARGET)
            } else if dip_x < 288.0 {
                action_target("play")
            } else if (290.0..318.0).contains(&dip_x) && expanded_fits {
                action_target("chevron")
            } else {
                None
            }
        }
        LayoutMode::Mini => {
            if dip_x < 56.0 {
                Some(TRACK_TARGET)
            } else if dip_x < 88.0 {
                action_target("play")
            } else {
                None
            }
        }
    }
}

struct HoverTrack {
    has_track: bool,
    title: String,
    artist: String,
    is_playing: bool,
    position: i64,
    duration: i64,
}

struct HoverSnapshot {
    desired_visible: bool,
    visible: bool,
    placement: Option<RectI>,
    mode: LayoutMode,
    expanded_fits: bool,
    is_light: bool,
    dpi: i32,
    taskbar: RectI,
    track: HoverTrack,
}

fn format_time(value_100ns: i64) -> String {
    let seconds = value_100ns.max(0) / 10_000_000;
    let hours = seconds / 3600;
    let minutes = (seconds % 3600) / 60;
    let secs = seconds % 60;
    if hours > 0 {
        format!("{hours}:{minutes:02}:{secs:02}")
    } else {
        format!("{minutes}:{secs:02}")
    }
}

fn build_hover_text(target: HoverTarget, mode: LayoutMode, track: &HoverTrack) -> (String, String) {
    if target.is_action {
        let label = match target.key {
            "prev" => "Предыдущий трек",
            "next" => "Следующий трек",
            "play" => {
                if track.has_track {
                    if track.is_playing {
                        "Пауза"
                    } else {
                        "Воспроизвести"
                    }
                } else {
                    "Открыть Яндекс Музыку"
                }
            }
            "chevron" => {
                if mode == LayoutMode::Expanded {
                    "Свернуть виджет"
                } else {
                    "Развернуть виджет"
                }
            }
            _ => "",
        };
        return (label.to_string(), String::new());
    }

    if !track.has_track {
        return ("Яндекс Музыка — нажмите, чтобы открыть плеер".to_string(), String::new());
    }

    let mut line = if track.artist.trim().is_empty() {
        track.title.clone()
    } else {
        format!("{} — {}", track.title, track.artist)
    };
    let line2 = if track.duration > 0 {
        format!(
            "{} / {}",
            format_time(track.position),
            format_time(track.duration)
        )
    } else {
        String::new()
    };
    if line.is_empty() {
        line = "Яндекс Музыка".to_string();
    }
    (line, line2)
}

fn snapshot(shared: &Arc<Shared>) -> HoverSnapshot {
    let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let player = &inner.player;
    HoverSnapshot {
        desired_visible: inner.desired_visible,
        visible: inner.visible,
        placement: inner.placement,
        mode: inner.mode,
        expanded_fits: inner.expanded_fits,
        is_light: inner.is_light,
        dpi: inner.dpi,
        taskbar: inner.taskbar_rect,
        track: HoverTrack {
            has_track: player.has_track,
            title: player.title.clone(),
            artist: player.artist.clone(),
            is_playing: player.is_playing,
            position: player.position,
            duration: player.duration,
        },
    }
}

pub fn spawn_hover_thread(shared: Arc<Shared>) {
    std::thread::Builder::new()
        .name("hover".to_string())
        .spawn(move || unsafe {
            let Some(hwnd) = create_tip_window() else {
                return;
            };
            TIP.with(|cell| {
                cell.borrow_mut().hwnd = hwnd;
            });

            let mut last_generation = shared.hover_gen.load(Ordering::SeqCst);
            let mut hover_start: Option<Instant> = None;
            let mut hover_key: Option<&'static str> = None;
            let mut hover_last = POINT::default();

            loop {
                std::thread::sleep(Duration::from_millis(140));
                pump_messages(hwnd);

                let hide = || {
                    TIP.with(|cell| hide_tip(&mut cell.borrow_mut()));
                };
                let reset = |start: &mut Option<Instant>, key: &mut Option<&'static str>| {
                    *start = None;
                    *key = None;
                    TIP.with(|cell| hide_tip(&mut cell.borrow_mut()));
                };

                let generation = shared.hover_gen.load(Ordering::SeqCst);
                if generation != last_generation {
                    last_generation = generation;
                    reset(&mut hover_start, &mut hover_key);
                }

                let snapshot = snapshot(&shared);
                if !snapshot.desired_visible || !snapshot.visible {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                }
                let Some(placement) = snapshot.placement else {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                };

                let mut cursor = POINT::default();
                if GetCursorPos(&mut cursor).is_err() {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                }

                if (GetAsyncKeyState(VK_LBUTTON.0 as i32) as u16 & 0x8000) != 0 {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                }

                if !placement.contains(cursor.x, cursor.y) {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                }

                let hit = WindowFromPoint(cursor);
                if hit.0.is_null() || GetAncestor(hit, windows::Win32::UI::WindowsAndMessaging::GA_ROOT) != shared.hwnd() {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                }

                let Some(target) = hit_test(
                    snapshot.mode,
                    snapshot.expanded_fits,
                    cursor.x - placement.left,
                    snapshot.dpi,
                ) else {
                    reset(&mut hover_start, &mut hover_key);
                    continue;
                };

                let moved = (cursor.x - hover_last.x).abs() > HOVER_MOVE_TOLERANCE_PX
                    || (cursor.y - hover_last.y).abs() > HOVER_MOVE_TOLERANCE_PX;
                if hover_start.is_none() || hover_key != Some(target.key) || moved {
                    hover_start = Some(Instant::now());
                    hover_key = Some(target.key);
                    hover_last = cursor;
                    hide();
                    continue;
                }

                if hover_start.map(|start| start.elapsed()).unwrap_or_default() < HOVER_DELAY {
                    continue;
                }

                let (line1, line2) = build_hover_text(target, snapshot.mode, &snapshot.track);
                if line1.is_empty() {
                    hide();
                    continue;
                }

                TIP.with(|cell| {
                    show_tip(
                        &mut cell.borrow_mut(),
                        &line1,
                        &line2,
                        snapshot.is_light,
                        snapshot.dpi,
                        cursor.x,
                        snapshot.taskbar,
                    );
                });
                pump_messages(hwnd);
            }
        })
        .expect("failed to spawn hover thread");
}
