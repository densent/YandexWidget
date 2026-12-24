use crate::log;
use std::path::{Path, PathBuf};
use winreg::enums::HKEY_CURRENT_USER;
use winreg::RegKey;

const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
const VALUE_NAME: &str = "YandexWidget";

fn current_executable() -> Option<PathBuf> {
    std::env::current_exe().ok()
}

fn normalize(path: &str) -> String {
    let trimmed = path.trim().trim_matches('"');
    let candidate = Path::new(trimmed);
    let resolved = std::fs::canonicalize(candidate).unwrap_or_else(|_| candidate.to_path_buf());
    let text = resolved.to_string_lossy().to_string();
    text.strip_prefix(r"\\?\").unwrap_or(&text).to_lowercase()
}

pub fn is_enabled() -> bool {
    let result = (|| -> std::io::Result<bool> {
        let key = RegKey::predef(HKEY_CURRENT_USER).open_subkey(RUN_KEY)?;
        let value: String = key.get_value(VALUE_NAME)?;
        if value.trim().is_empty() {
            return Ok(false);
        }

        let executable = match current_executable() {
            Some(path) => path,
            None => return Ok(false),
        };

        Ok(normalize(&value) == normalize(&executable.to_string_lossy()))
    })();

    match result {
        Ok(enabled) => enabled,
        Err(_) => false,
    }
}

pub fn set_enabled(enabled: bool) -> bool {
    let result = (|| -> std::io::Result<()> {
        if enabled {
            let executable = current_executable()
                .ok_or_else(|| std::io::Error::new(std::io::ErrorKind::NotFound, "executable path unavailable"))?;
            if !executable.exists() {
                return Err(std::io::Error::new(std::io::ErrorKind::NotFound, "executable does not exist"));
            }
            let (key, _) = RegKey::predef(HKEY_CURRENT_USER).create_subkey(RUN_KEY)?;
            key.set_value(VALUE_NAME, &format!("\"{}\"", executable.to_string_lossy()))?;
        } else {
            let key = RegKey::predef(HKEY_CURRENT_USER).open_subkey_with_flags(
                RUN_KEY,
                winreg::enums::KEY_SET_VALUE,
            )?;
            match key.delete_value(VALUE_NAME) {
                Ok(()) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(error) => return Err(error),
            }
        }
        Ok(())
    })();

    if let Err(error) = result {
        log::error("AutoStart set", error);
        return false;
    }

    let actual = is_enabled();
    log::write(&format!("Autostart set to {enabled}; now {actual}"));
    actual == enabled
}

pub fn toggle() -> bool {
    set_enabled(!is_enabled())
}
