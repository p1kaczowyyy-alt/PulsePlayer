use rodio::{Decoder, OutputStream, Sink};
use serde::Serialize;
use std::{
    fs::File,
    io::BufReader,
    path::Path,
    sync::Mutex,
};
use tauri::State;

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

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .manage(Mutex::new(AudioState::default()))
        .invoke_handler(tauri::generate_handler![
            play_file,
            toggle_pause,
            stop,
            set_volume,
            playback_status
        ])
        .run(tauri::generate_context!())
        .expect("błąd podczas uruchamiania PulsePlayer");
}
