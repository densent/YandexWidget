use serde::Serialize;
use std::ffi::c_void;
use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU64, Ordering};
use std::sync::mpsc::Sender;
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::time::{Duration, Instant};
use tauri::{AppHandle, Emitter};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LayoutMode {
    Expanded,
    Compact,
    Mini,
}

impl LayoutMode {
    pub fn as_str(self) -> &'static str {
        match self {
            LayoutMode::Expanded => "expanded",
            LayoutMode::Compact => "compact",
            LayoutMode::Mini => "mini",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Default)]
pub struct RectI {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

impl RectI {
    pub fn width(self) -> i32 {
        self.right - self.left
    }

    pub fn height(self) -> i32 {
        self.bottom - self.top
    }

    pub fn contains(self, x: i32, y: i32) -> bool {
        x >= self.left && x < self.right && y >= self.top && y < self.bottom
    }

    pub fn from_win32(rect: windows::Win32::Foundation::RECT) -> Self {
        Self {
            left: rect.left,
            top: rect.top,
            right: rect.right,
            bottom: rect.bottom,
        }
    }
}

#[derive(Clone, Debug)]
pub struct PlayerState {
    pub app_running: bool,
    pub has_track: bool,
    pub title: String,
    pub artist: String,
    /// Artwork encoded as a ready-to-use `data:` URL.
    pub artwork: Option<String>,
    pub is_playing: bool,
    pub can_next: bool,
    pub can_prev: bool,
    /// Current position in 100-nanosecond units.
    pub position: i64,
    /// Track duration in 100-nanosecond units.
    pub duration: i64,
}

impl PlayerState {
    pub fn idle(app_running: bool) -> Self {
        Self {
            app_running,
            has_track: false,
            title: String::new(),
            artist: String::new(),
            artwork: None,
            is_playing: false,
            can_next: false,
            can_prev: false,
            position: 0,
            duration: 0,
        }
    }
}

impl Default for PlayerState {
    fn default() -> Self {
        Self::idle(false)
    }
}

#[derive(Clone, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UiState {
    pub mode: String,
    pub has_track: bool,
    pub is_playing: bool,
    pub can_prev: bool,
    pub can_next: bool,
    pub can_expand: bool,
    pub title: String,
    pub artist: String,
    pub cover: Option<String>,
    pub is_light: bool,
    pub surface: String,
    pub border: String,
}

pub struct Inner {
    pub player: PlayerState,
    pub mode: LayoutMode,
    pub expanded_fits: bool,
    pub user_collapsed: bool,
    pub is_light: bool,
    pub surface: String,
    pub border: String,
    pub placement: Option<RectI>,
    pub taskbar_rect: RectI,
    pub dpi: i32,
    pub desired_visible: bool,
    pub visible: bool,
    pub last_ui: Option<UiState>,
}

impl Default for Inner {
    fn default() -> Self {
        Self {
            player: PlayerState::default(),
            mode: LayoutMode::Expanded,
            expanded_fits: true,
            user_collapsed: false,
            is_light: false,
            surface: "#1C1C1C".to_string(),
            border: "#404040".to_string(),
            placement: None,
            taskbar_rect: RectI::default(),
            dpi: 96,
            desired_visible: false,
            visible: false,
            last_ui: None,
        }
    }
}

#[derive(Clone, Copy, Debug)]
pub enum PlayerCommand {
    TogglePlayPause,
    Next,
    Previous,
}

pub struct Shared {
    pub inner: Mutex<Inner>,
    pub app: AppHandle,
    pub hwnd: AtomicIsize,
    pub shell_hwnd: AtomicIsize,
    pub frontend_ready: AtomicBool,
    pub player_tx: Mutex<Option<Sender<PlayerCommand>>>,
    pub layout_wake: (Mutex<u64>, Condvar),
    pub hover_gen: AtomicU64,
    pub zorder_deadline_ms: AtomicU64,
    pub zorder_tx: Mutex<Sender<()>>,
    pub started: Instant,
}

impl Shared {
    pub fn new(app: AppHandle, hwnd: isize, zorder_tx: Sender<()>) -> Arc<Self> {
        Arc::new(Self {
            inner: Mutex::new(Inner::default()),
            app,
            hwnd: AtomicIsize::new(hwnd),
            shell_hwnd: AtomicIsize::new(0),
            frontend_ready: AtomicBool::new(false),
            player_tx: Mutex::new(None),
            layout_wake: (Mutex::new(0), Condvar::new()),
            hover_gen: AtomicU64::new(0),
            zorder_deadline_ms: AtomicU64::new(0),
            zorder_tx: Mutex::new(zorder_tx),
            started: Instant::now(),
        })
    }

    pub fn hwnd(&self) -> windows::Win32::Foundation::HWND {
        windows::Win32::Foundation::HWND(self.hwnd.load(Ordering::SeqCst) as *mut c_void)
    }

    pub fn now_ms(&self) -> u64 {
        self.started.elapsed().as_millis() as u64
    }

    pub fn wake_layout(&self) {
        let (lock, condvar) = &self.layout_wake;
        let mut generation = lock.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        *generation = generation.wrapping_add(1);
        condvar.notify_all();
    }

    pub fn wait_layout(&self, seen: &mut u64, timeout: Duration) {
        let (lock, condvar) = &self.layout_wake;
        let mut generation = lock.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        if *generation == *seen {
            let (next, _) = condvar
                .wait_timeout(generation, timeout)
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            generation = next;
        }
        *seen = *generation;
    }

    pub fn reset_hover(&self) {
        self.hover_gen.fetch_add(1, Ordering::SeqCst);
    }

    pub fn send_player_command(&self, command: PlayerCommand) {
        let guard = self.player_tx.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        if let Some(tx) = guard.as_ref() {
            let _ = tx.send(command);
        }
    }

    pub fn apply_player_state(&self, state: PlayerState) {
        let app_running_changed = {
            let mut inner = self.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            let changed = inner.player.app_running != state.app_running;
            inner.player = state;
            changed
        };
        self.emit_ui_if_changed();
        if app_running_changed {
            // Show the overlay as soon as Yandex Music starts and hide it as
            // soon as the process is gone, without waiting for the layout tick.
            self.wake_layout();
        }
    }

    pub fn emit_ui_if_changed(&self) {
        let ui = {
            let mut inner = self.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            let ui = build_ui_state(&inner);
            if inner.last_ui.as_ref() == Some(&ui) {
                return;
            }
            inner.last_ui = Some(ui.clone());
            ui
        };

        let _ = self.app.emit("widget-state", &ui);
    }

    pub fn current_ui(&self) -> UiState {
        let inner = self.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        build_ui_state(&inner)
    }

    pub fn toggle_layout(&self) {
        {
            let mut inner = self.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
            if inner.mode == LayoutMode::Expanded {
                inner.user_collapsed = true;
            } else if inner.expanded_fits {
                inner.user_collapsed = false;
            } else {
                return;
            }
        }
        self.wake_layout();
    }
}

fn build_ui_state(inner: &Inner) -> UiState {
    let player = &inner.player;
    let idle = !player.has_track;

    let artist = if idle {
        if player.app_running {
            "Нет активного трека".to_string()
        } else {
            "Приложение не запущено".to_string()
        }
    } else {
        player.artist.clone()
    };

    UiState {
        mode: inner.mode.as_str().to_string(),
        has_track: player.has_track,
        is_playing: player.has_track && player.is_playing,
        can_prev: player.has_track && player.can_prev,
        can_next: player.has_track && player.can_next,
        can_expand: inner.expanded_fits,
        title: if idle {
            "Яндекс Музыка".to_string()
        } else {
            player.title.clone()
        },
        artist,
        cover: if idle { None } else { player.artwork.clone() },
        is_light: inner.is_light,
        surface: inner.surface.clone(),
        border: inner.border.clone(),
    }
}

static GLOBAL: OnceLock<Arc<Shared>> = OnceLock::new();

pub fn install_global(shared: Arc<Shared>) {
    let _ = GLOBAL.set(shared);
}

pub fn global() -> Arc<Shared> {
    GLOBAL
        .get()
        .cloned()
        .expect("shared state must be installed before callbacks run")
}
