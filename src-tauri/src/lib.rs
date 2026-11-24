use rodio::{Decoder, OutputStream, Sink};
use serde::Serialize;
use std::{
    fs::File,
    io::BufReader,
    path::Path,
    sync::Mutex,
};
use tauri::State;
use velopack::{
    sources::GithubSource,
    UpdateCheck,
    UpdateInfo,
    UpdateManager,
};

const UPDATE_REPOSITORY: &str = "https://github.com/p1kaczowyyy-alt/PulsePlayer-Releases";

struct AudioState {
    // Keep the stream alive for as long as its sink is playing.
    stream: Option<OutputStream>,
    sink: Option<Sink>,
    volume: f32,
    current_path: Option<String>,
}

impl Default for AudioState {
    fn default() -> Self {
        Self {
            stream: None,
            sink: None,
            volume: 0.8,
            current_path: None,
        }
    }
}

#[derive(Serialize)]
struct PlaybackStatus {
    playing: bool,
    paused: bool,
    volume: f32,
    current_path: Option<String>,
}

#[derive(Default)]
struct UpdateState {
    manager: Option<UpdateManager>,
    pending: Option<UpdateInfo>,
}

#[derive(Serialize)]
struct UpdateStatus {
    installed: bool,
    available: bool,
    current_version: String,
    target_version: Option<String>,
}

#[tauri::command]
fn play_file(path: String, state: State<'_, Mutex<AudioState>>) -> Result<(), String> {
    if !Path::new(&path).is_file() {
        return Err("Nie znaleziono pliku.".into());
    }

    let file = File::open(&path).map_err(|e| format!("Nie można otworzyć pliku: {e}"))?;
    let source = Decoder::new(BufReader::new(file))
        .map_err(|e| format!("Nieobsługiwany format lub uszkodzony plik: {e}"))?;

    let mut audio = state.lock().map_err(|_| "Błąd blokady silnika audio.")?;
    audio.sink = None;
    audio.stream = None;

    let (stream, handle) =
        OutputStream::try_default().map_err(|e| format!("Nie można uruchomić urządzenia audio: {e}"))?;
    let sink = Sink::try_new(&handle).map_err(|e| format!("Nie można utworzyć odtwarzacza: {e}"))?;
    sink.set_volume(audio.volume);
    sink.append(source);

    audio.stream = Some(stream);
    audio.sink = Some(sink);
    audio.current_path = Some(path);
    Ok(())
}

#[tauri::command]
fn toggle_pause(state: State<'_, Mutex<AudioState>>) -> Result<bool, String> {
    let audio = state.lock().map_err(|_| "Błąd blokady silnika audio.")?;
    let sink = audio.sink.as_ref().ok_or("Najpierw wybierz utwór.")?;
    if sink.is_paused() {
        sink.play();
        Ok(true)
    } else {
        sink.pause();
        Ok(false)
    }
}

#[tauri::command]
fn stop(state: State<'_, Mutex<AudioState>>) -> Result<(), String> {
    let mut audio = state.lock().map_err(|_| "Błąd blokady silnika audio.")?;
    audio.sink = None;
    audio.stream = None;
    audio.current_path = None;
    Ok(())
}

#[tauri::command]
fn set_volume(volume: f32, state: State<'_, Mutex<AudioState>>) -> Result<(), String> {
    let mut audio = state.lock().map_err(|_| "Błąd blokady silnika audio.")?;
    audio.volume = volume.clamp(0.0, 1.0);
    if let Some(sink) = audio.sink.as_ref() {
        sink.set_volume(audio.volume);
    }
    Ok(())
}

#[tauri::command]
fn playback_status(state: State<'_, Mutex<AudioState>>) -> Result<PlaybackStatus, String> {
    let audio = state.lock().map_err(|_| "Błąd blokady silnika audio.")?;
    let (playing, paused) = match audio.sink.as_ref() {
        Some(sink) => (!sink.empty() && !sink.is_paused(), sink.is_paused()),
        None => (false, false),
    };
    Ok(PlaybackStatus {
        playing,
        paused,
        volume: audio.volume,
        current_path: audio.current_path.clone(),
    })
}

#[tauri::command]
fn check_for_updates(state: State<'_, Mutex<UpdateState>>) -> Result<UpdateStatus, String> {
    let source = GithubSource::new(UPDATE_REPOSITORY, None, false);
    let manager = match UpdateManager::new(source, None, None) {
        Ok(manager) => manager,
        // A development build or a portable build without Velopack metadata is not update-managed.
        Err(_) => {
            return Ok(UpdateStatus {
                installed: false,
                available: false,
                current_version: env!("CARGO_PKG_VERSION").to_string(),
                target_version: None,
            });
        }
    };

    let current_version = manager.get_current_version_as_string();
    let check = manager.check_for_updates().map_err(|e| format!("Nie udało się sprawdzić aktualizacji: {e}"))?;

    let mut updates = state.lock().map_err(|_| "Błąd blokady aktualizatora.")?;
    match check {
        UpdateCheck::UpdateAvailable(info) => {
            let target_version = info.TargetFullRelease.Version.clone();
            updates.manager = Some(manager);
            updates.pending = Some(*info);
            Ok(UpdateStatus {
                installed: true,
                available: true,
                current_version,
                target_version: Some(target_version),
            })
        }
        UpdateCheck::NoUpdateAvailable | UpdateCheck::RemoteIsEmpty => {
            updates.manager = Some(manager);
            updates.pending = None;
            Ok(UpdateStatus {
                installed: true,
                available: false,
                current_version,
                target_version: None,
            })
        }
    }
}

#[tauri::command]
fn install_update(state: State<'_, Mutex<UpdateState>>) -> Result<(), String> {
    let (manager, update) = {
        let updates = state.lock().map_err(|_| "Błąd blokady aktualizatora.")?;
        let manager = updates.manager.clone().ok_or("Aktualizator nie jest dostępny. Uruchom ponownie sprawdzanie aktualizacji.")?;
        let update = updates.pending.clone().ok_or("Nie ma oczekującej aktualizacji.")?;
        (manager, update)
    };

    manager.download_updates(&update, None)
        .map_err(|e| format!("Nie udało się pobrać aktualizacji: {e}"))?;
    manager.apply_updates_and_restart(&update.TargetFullRelease)
        .map_err(|e| format!("Nie udało się zainstalować aktualizacji: {e}"))?;
    Ok(())
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .manage(Mutex::new(AudioState::default()))
        .manage(Mutex::new(UpdateState::default()))
        .invoke_handler(tauri::generate_handler![
            play_file,
            toggle_pause,
            stop,
            set_volume,
            playback_status,
            check_for_updates,
            install_update
        ])
        .run(tauri::generate_context!())
        .expect("błąd podczas uruchamiania PulsePlayer");
}
