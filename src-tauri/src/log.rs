use std::fs::OpenOptions;
use std::io::Write;
use std::sync::{Mutex, OnceLock};
use std::time::{SystemTime, UNIX_EPOCH};

static LOG_FILE: OnceLock<Mutex<Option<std::fs::File>>> = OnceLock::new();

fn file() -> &'static Mutex<Option<std::fs::File>> {
    LOG_FILE.get_or_init(|| {
        let file = std::env::var("YANDEXWIDGET_LOG")
            .ok()
            .filter(|path| !path.is_empty())
            .and_then(|path| OpenOptions::new().create(true).append(true).open(path).ok());
        Mutex::new(file)
    })
}

fn lock() -> std::sync::MutexGuard<'static, Option<std::fs::File>> {
    file().lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

pub fn write(message: &str) {
    let mut guard = lock();
    if let Some(output) = guard.as_mut() {
        let millis = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|value| value.as_millis())
            .unwrap_or(0);
        let _ = writeln!(output, "[{millis}] {message}");
        let _ = output.flush();
    }
}

pub fn error(context: &str, error: impl std::fmt::Display) {
    write(&format!("ERROR {context}: {error}"));
}
