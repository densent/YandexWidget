#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod autostart;
mod launcher;
mod log;
mod occupancy;
mod overlay;
mod smtc;
mod state;
mod tooltip;
mod tray;

use state::{PlayerCommand, Shared, UiState};
use std::sync::atomic::Ordering;
use std::sync::{mpsc, Arc};
use tauri::{Manager, RunEvent};
use windows::core::w;
use windows::Win32::Foundation::{SetLastError, ERROR_ALREADY_EXISTS, ERROR_SUCCESS, HWND};
use windows::Win32::System::Threading::CreateMutexW;

#[tauri::command]
fn get_state(shared: tauri::State<'_, Arc<Shared>>) -> UiState {
    shared.current_ui()
}

#[tauri::command]
fn frontend_ready(shared: tauri::State<'_, Arc<Shared>>) {
    let first = !shared.frontend_ready.swap(true, Ordering::SeqCst);
    if first {
        log::write("frontend_ready");
    }
    shared.wake_layout();
}

#[tauri::command]
fn play_pause(shared: tauri::State<'_, Arc<Shared>>) {
    let has_track = {
        let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        inner.player.has_track
    };
    if has_track {
        shared.send_player_command(PlayerCommand::TogglePlayPause);
    } else {
        launcher::open_or_activate();
    }
}

#[tauri::command]
fn next(shared: tauri::State<'_, Arc<Shared>>) {
    let has_track = {
        let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        inner.player.has_track
    };
    if has_track {
        shared.send_player_command(PlayerCommand::Next);
    }
}

#[tauri::command]
fn prev(shared: tauri::State<'_, Arc<Shared>>) {
    let has_track = {
        let inner = shared.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        inner.player.has_track
    };
    if has_track {
        shared.send_player_command(PlayerCommand::Previous);
    }
}

#[tauri::command]
fn open_player() {
    launcher::open_or_activate();
}

#[tauri::command]
fn toggle_layout(shared: tauri::State<'_, Arc<Shared>>) {
    shared.toggle_layout();
}

fn acquire_single_instance() -> Option<windows::Win32::Foundation::HANDLE> {
    unsafe {
        SetLastError(ERROR_SUCCESS);
        let handle = CreateMutexW(None, false, w!("Local\\YandexWidgetTauriInstance")).ok()?;
        if windows::Win32::Foundation::GetLastError().0 == ERROR_ALREADY_EXISTS.0 {
            return None;
        }
        Some(handle)
    }
}

fn main() {
    // Keep the mutex alive for the whole process lifetime: dropping the last
    // handle would let a second instance start.
    let Some(_instance_mutex) = acquire_single_instance() else {
        return;
    };

    unsafe {
        let _ = windows::Win32::System::Com::CoInitializeEx(
            None,
            windows::Win32::System::Com::COINIT_APARTMENTTHREADED,
        );
    }

    let (zorder_tx, zorder_rx) = mpsc::channel::<()>();
    let zorder_rx = std::sync::Mutex::new(Some(zorder_rx));

    let app = tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![
            get_state,
            frontend_ready,
            play_pause,
            next,
            prev,
            open_player,
            toggle_layout
        ])
        .setup(move |app| {
            log::write("Tauri setup start");
            let window = app
                .get_webview_window("main")
                .ok_or_else(|| "main window is missing".to_string())?;
            let tauri_hwnd = window.hwnd().map_err(|error| error.to_string())?;
            let hwnd = HWND(tauri_hwnd.0 as isize as *mut std::ffi::c_void);
            log::write(&format!("HWND=0x{:X}", hwnd.0 as usize));

            unsafe {
                overlay::configure_native_window(hwnd);
            }

            let receiver = zorder_rx
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .take()
                .ok_or_else(|| "z-order receiver already taken".to_string())?;

            let shared = Shared::new(app.handle().clone(), hwnd.0 as isize, zorder_tx);
            state::install_global(shared.clone());
            app.manage(shared.clone());

            overlay::spawn_layout_thread(shared.clone());
            overlay::spawn_win_event_thread();
            overlay::spawn_zorder_thread(shared.clone(), receiver);
            tooltip::spawn_hover_thread(shared.clone());
            smtc::spawn(shared.clone());
            tray::spawn(shared.clone());

            log::write("Tauri setup done");
            Ok(())
        })
        .build(tauri::generate_context!());

    let app = match app {
        Ok(app) => app,
        Err(error) => {
            log::error("Tauri build", error);
            return;
        }
    };

    app.run(|_app_handle, event| match event {
        RunEvent::ExitRequested { .. } => {
            log::write("ExitRequested");
            tray::remove_icon();
        }
        RunEvent::Exit => {
            log::write("Exit");
            tray::remove_icon();
        }
        _ => {}
    });
}
