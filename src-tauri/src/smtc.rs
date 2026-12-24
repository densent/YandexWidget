use crate::launcher;
use crate::log;
use crate::state::{PlayerCommand, PlayerState, Shared};
use base64::engine::general_purpose::STANDARD;
use base64::Engine as _;
use windows::core::Interface;
use std::sync::mpsc::{self, RecvTimeoutError};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use windows::Media::Control::{
    GlobalSystemMediaTransportControlsSession,
    GlobalSystemMediaTransportControlsSessionManager,
    GlobalSystemMediaTransportControlsSessionMediaProperties,
    GlobalSystemMediaTransportControlsSessionPlaybackStatus,
};
use windows::Storage::Streams::{DataReader, IInputStream};
use windows::Win32::System::Com::{CoInitializeEx, COINIT_MULTITHREADED};

const YANDEX_APP_MODEL_ID: &str = "ru.yandex.desktop.music";

struct SmtcService {
    shared: Arc<Shared>,
    manager: Option<GlobalSystemMediaTransportControlsSessionManager>,
    last_track_state: Option<PlayerState>,
    track_missing_since: Option<Instant>,
    artwork_key: Option<String>,
    artwork: Option<String>,
    last_error: Option<String>,
}

impl SmtcService {
    fn new(shared: Arc<Shared>) -> Self {
        Self {
            shared,
            manager: None,
            last_track_state: None,
            track_missing_since: None,
            artwork_key: None,
            artwork: None,
            last_error: None,
        }
    }

    fn report_error(&mut self, context: &str, message: String) {
        if self.last_error.as_deref() != Some(message.as_str()) {
            log::write(&format!("{context}: {message}"));
            self.last_error = Some(message);
        }
    }

    fn ensure_manager(&mut self) -> bool {
        if self.manager.is_some() {
            return true;
        }

        match GlobalSystemMediaTransportControlsSessionManager::RequestAsync()
            .and_then(|operation| operation.get())
        {
            Ok(manager) => {
                self.manager = Some(manager);
                self.last_error = None;
                true
            }
            Err(error) => {
                self.report_error("SMTC RequestAsync failed", error.to_string());
                false
            }
        }
    }

    fn is_yandex_session(session: &GlobalSystemMediaTransportControlsSession) -> bool {
        let Ok(id) = session.SourceAppUserModelId() else {
            return false;
        };
        let id = id.to_string().to_lowercase();
        id == YANDEX_APP_MODEL_ID || (id.contains("yandex") && id.contains("music"))
    }

    fn get_yandex_session(&self) -> Option<GlobalSystemMediaTransportControlsSession> {
        let manager = self.manager.as_ref()?;
        let sessions = manager.GetSessions().ok()?;
        let count = sessions.Size().ok()?;
        for index in 0..count {
            if let Ok(candidate) = sessions.GetAt(index) {
                if Self::is_yandex_session(&candidate) {
                    return Some(candidate);
                }
            }
        }
        None
    }

    fn poll_and_publish(&mut self) -> bool {
        let running = launcher::is_running();
        if !self.ensure_manager() {
            let state = self.apply_grace(PlayerState::idle(running));
            let has_track = state.has_track;
            self.shared.apply_player_state(state);
            return has_track;
        }

        let state = match self.build_state(running) {
            Ok(state) => state,
            Err(error) => {
                self.report_error("SMTC poll failed", error.to_string());
                PlayerState::idle(running)
            }
        };

        let state = self.apply_grace(state);
        let has_track = state.has_track;
        self.shared.apply_player_state(state);
        has_track
    }

    fn build_state(&mut self, running: bool) -> windows::core::Result<PlayerState> {
        let Some(session) = self.get_yandex_session() else {
            return Ok(PlayerState::idle(running));
        };

        let media = match session.TryGetMediaPropertiesAsync().and_then(|operation| operation.get()) {
            Ok(media) => media,
            Err(error) => {
                self.report_error("TryGetMediaPropertiesAsync failed", error.to_string());
                return Ok(PlayerState::idle(launcher::is_running()));
            }
        };

        let title = media.Title().map(|value| value.to_string()).unwrap_or_default().trim().to_string();
        let artist = media.Artist().map(|value| value.to_string()).unwrap_or_default().trim().to_string();
        let album = media.AlbumTitle().map(|value| value.to_string()).unwrap_or_default().trim().to_string();

        if title.is_empty() {
            return Ok(PlayerState::idle(running));
        }

        let key = format!("{title}\u{1f}{artist}\u{1f}{album}");
        if self.artwork_key.as_deref() != Some(key.as_str()) {
            match Self::load_artwork(&media) {
                Ok(artwork) => {
                    self.artwork_key = Some(key);
                    self.artwork = artwork;
                }
                Err(error) => {
                    self.artwork_key = None;
                    self.artwork = None;
                    self.report_error("Artwork load failed", error.to_string());
                }
            }
        }

        let playback = session.GetPlaybackInfo()?;
        let status = playback.PlaybackStatus()?;
        let controls = playback.Controls()?;
        let is_playing = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing;
        let _ = controls.IsPlayEnabled()? || controls.IsPauseEnabled()?;
        let can_next = controls.IsNextEnabled()?;
        let can_prev = controls.IsPreviousEnabled()?;

        let timeline = session.GetTimelineProperties()?;
        let raw_position = timeline.Position()?.Duration as i128;
        let start = timeline.StartTime()?.Duration as i128;
        let end = timeline.EndTime()?.Duration as i128;
        let last_updated = timeline.LastUpdatedTime()?.UniversalTime as i128;
        let now = system_time_100ns();

        let mut position = raw_position;
        if is_playing {
            position += now - last_updated;
        }
        position = position.max(0);

        let mut duration = if end > start { end - start } else { end };
        duration = duration.max(0);
        if duration > 0 && position > duration {
            position = duration;
        }

        Ok(PlayerState {
            app_running: running,
            has_track: true,
            title,
            artist,
            artwork: self.artwork.clone(),
            is_playing,
            can_next,
            can_prev,
            position: clamp_i64(position),
            duration: clamp_i64(duration),
        })
    }

    fn load_artwork(
        media: &GlobalSystemMediaTransportControlsSessionMediaProperties,
    ) -> windows::core::Result<Option<String>> {
        let thumbnail = media.Thumbnail()?;
        let stream = thumbnail.OpenReadAsync()?.get()?;
        let size = stream.Size()?;
        if size == 0 || size > 16 * 1024 * 1024 {
            return Ok(None);
        }

        let input: IInputStream = stream.cast()?;
        let reader = DataReader::CreateDataReader(&input)?;
        reader.LoadAsync(size as u32)?.get()?;
        let length = reader.UnconsumedBufferLength()? as usize;
        if length == 0 {
            return Ok(None);
        }

        let mut bytes = vec![0u8; length];
        reader.ReadBytes(&mut bytes)?;
        if bytes.is_empty() {
            return Ok(None);
        }

        let mime = sniff_image_mime(&bytes).unwrap_or("image/jpeg");
        let encoded = STANDARD.encode(&bytes);
        Ok(Some(format!("data:{mime};base64,{encoded}")))
    }

    /// Yandex Music briefly withdraws SMTC metadata while switching tracks.
    /// Keep the previous track for a few seconds to avoid flashing idle.
    fn apply_grace(&mut self, state: PlayerState) -> PlayerState {
        if state.has_track {
            self.last_track_state = Some(state.clone());
            self.track_missing_since = None;
            return state;
        }

        if state.app_running {
            if let Some(previous) = self.last_track_state.as_ref() {
                let since = *self.track_missing_since.get_or_insert_with(Instant::now);
                if since.elapsed() < Duration::from_secs(4) {
                    return previous.clone();
                }
            }
        }

        self.last_track_state = None;
        self.track_missing_since = None;
        state
    }

    fn handle_command(&mut self, command: PlayerCommand) {
        let Some(session) = self.get_yandex_session() else {
            log::write("SMTC command ignored: no Yandex session");
            return;
        };

        let result = match command {
            PlayerCommand::TogglePlayPause => {
                let toggled = session
                    .TryTogglePlayPauseAsync()
                    .and_then(|operation| operation.get())
                    .unwrap_or(false);
                if toggled {
                    true
                } else {
                    let playing = session
                        .GetPlaybackInfo()
                        .and_then(|info| info.PlaybackStatus())
                        .map(|status| status == GlobalSystemMediaTransportControlsSessionPlaybackStatus::Playing)
                        .unwrap_or(false);
                    let fallback = if playing {
                        session.TryPauseAsync()
                    } else {
                        session.TryPlayAsync()
                    };
                    fallback.and_then(|operation| operation.get()).unwrap_or(false)
                }
            }
            PlayerCommand::Next => session
                .TrySkipNextAsync()
                .and_then(|operation| operation.get())
                .unwrap_or(false),
            PlayerCommand::Previous => session
                .TrySkipPreviousAsync()
                .and_then(|operation| operation.get())
                .unwrap_or(false),
        };

        if !result {
            log::write(&format!("SMTC command {command:?} returned false"));
        }
    }
}

fn clamp_i64(value: i128) -> i64 {
    value.clamp(i64::MIN as i128, i64::MAX as i128) as i64
}

fn system_time_100ns() -> i128 {
    const UNIX_EPOCH_IN_100NS: i128 = 116_444_736_000_000_000;
    let since_unix = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    UNIX_EPOCH_IN_100NS + (since_unix / 100) as i128
}

fn sniff_image_mime(bytes: &[u8]) -> Option<&'static str> {
    if bytes.len() >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF {
        return Some("image/jpeg");
    }
    if bytes.len() >= 8 && bytes[..8] == [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A] {
        return Some("image/png");
    }
    if bytes.len() >= 12 && &bytes[..4] == b"RIFF" && &bytes[8..12] == b"WEBP" {
        return Some("image/webp");
    }
    if bytes.len() >= 6 && (&bytes[..6] == b"GIF87a" || &bytes[..6] == b"GIF89a") {
        return Some("image/gif");
    }
    if bytes.len() >= 2 && bytes[0] == b'B' && bytes[1] == b'M' {
        return Some("image/bmp");
    }
    None
}

pub fn spawn(shared: Arc<Shared>) {
    std::thread::Builder::new()
        .name("smtc".to_string())
        .spawn(move || {
            unsafe {
                let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
            }

            let (tx, rx) = mpsc::channel::<PlayerCommand>();
            {
                let mut guard = shared.player_tx.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
                *guard = Some(tx);
            }

            let mut service = SmtcService::new(shared.clone());

            loop {
                let has_track = service.poll_and_publish();
                let timeout = if has_track {
                    Duration::from_millis(600)
                } else {
                    Duration::from_millis(1500)
                };

                let started = Instant::now();
                loop {
                    let remaining = timeout.saturating_sub(started.elapsed());
                    if remaining.is_zero() {
                        break;
                    }

                    match rx.recv_timeout(remaining) {
                        Ok(command) => {
                            service.handle_command(command);
                            std::thread::sleep(Duration::from_millis(130));
                            break;
                        }
                        Err(RecvTimeoutError::Timeout) => break,
                        Err(RecvTimeoutError::Disconnected) => return,
                    }
                }
            }
        })
        .expect("failed to spawn SMTC thread");
}
