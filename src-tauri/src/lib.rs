use rodio::{Decoder, OutputStream, Sink, Source};
use serde::Serialize;
use std::{
    fs::File,
    io::BufReader,
    path::Path,
    sync::{
        mpsc::{self, Receiver, Sender, SyncSender},
        Mutex,
    },
    thread,
    time::Duration,
};
use tauri::State;
use velopack::{
    sources::GithubSource,
    UpdateCheck,
    UpdateInfo,
    UpdateManager,
};

const UPDATE_REPOSITORY: &str = "https://github.com/p1kaczowyyy-alt/PulsePlayer-Releases";

#[derive(Serialize)]
struct PlaybackStatus {
    playing: bool,
    paused: bool,
    volume: f32,
    current_path: Option<String>,
    position_ms: u64,
    duration_ms: Option<u64>,
}

// Rodio's OutputStream is deliberately created and owned by the audio worker.
// It is !Send on some platforms, so it must never be stored in Tauri-managed state
// or moved between threads. Tauri only keeps this message sender.
enum AudioCommand {
    Play {
        path: String,
        reply: Sender<Result<(), String>>,
    },
    TogglePause {
        reply: Sender<Result<bool, String>>,
    },
    Stop {
        reply: Sender<Result<(), String>>,
    },
    SetVolume {
        volume: f32,
        reply: Sender<Result<(), String>>,
    },
    Seek {
        position_ms: u64,
        reply: Sender<Result<(), String>>,
    },
    Status {
        reply: Sender<Result<PlaybackStatus, String>>,
    },
}

struct AudioState {
    commands: Sender<AudioCommand>,
}

impl AudioState {
    fn start() -> Result<Self, String> {
        let (commands, receiver) = mpsc::channel();
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);

        thread::Builder::new()
            .name("pulseplayer-audio".into())
            .spawn(move || audio_worker(receiver, ready_tx))
            .map_err(|e| format!("Nie można uruchomić wątku audio: {e}"))?;

        ready_rx
            .recv()
            .map_err(|_| "Wątek audio zakończył działanie podczas uruchamiania.".to_string())??;

        Ok(Self { commands })
    }

    fn request<T>(
        &self,
        build: impl FnOnce(Sender<Result<T, String>>) -> AudioCommand,
        receive: impl FnOnce(Receiver<Result<T, String>>) -> Result<T, String>,
    ) -> Result<T, String> {
        let (reply_tx, reply_rx) = mpsc::channel();
        self.commands
            .send(build(reply_tx))
            .map_err(|_| "Silnik audio nie odpowiada.".to_string())?;
        receive(reply_rx)
    }
}

fn audio_worker(receiver: Receiver<AudioCommand>, ready: SyncSender<Result<(), String>>) {
    // Keep the output stream alive for the entire lifetime of this thread.
    // Neither the stream nor its handle ever leaves this thread.
    let (_stream, stream_handle) = match OutputStream::try_default() {
        Ok(output) => output,
        Err(error) => {
            let _ = ready.send(Err(format!(
                "Nie można uruchomić urządzenia audio: {error}"
            )));
            return;
        }
    };

    let _ = ready.send(Ok(()));
    let mut sink: Option<Sink> = None;
    let mut volume = 0.8_f32;
    let mut current_path: Option<String> = None;
    let mut duration_ms: Option<u64> = None;

    loop {
        match receiver.recv_timeout(Duration::from_millis(200)) {
            Ok(AudioCommand::Play { path, reply }) => {
                let result = (|| {
                    if !Path::new(&path).is_file() {
                        return Err("Nie znaleziono pliku.".to_string());
                    }

                    let file = File::open(&path)
                        .map_err(|e| format!("Nie można otworzyć pliku: {e}"))?;
                    let source = Decoder::new(BufReader::new(file))
                        .map_err(|e| format!("Nieobsługiwany format lub uszkodzony plik: {e}"))?;
                    let duration = source.total_duration().map(|d| d.as_millis() as u64);
                    let next_sink = Sink::try_new(&stream_handle)
                        .map_err(|e| format!("Nie można utworzyć odtwarzacza: {e}"))?;
                    next_sink.set_volume(volume);
                    next_sink.append(source);

                    if let Some(previous) = sink.replace(next_sink) {
                        previous.stop();
                    }
                    current_path = Some(path);
                    duration_ms = duration;
                    Ok(())
                })();
                let _ = reply.send(result);
            }
            Ok(AudioCommand::TogglePause { reply }) => {
                let result = match sink.as_ref() {
                    Some(active_sink) => {
                        if active_sink.is_paused() {
                            active_sink.play();
                            Ok(false)
                        } else {
                            active_sink.pause();
                            Ok(true)
                        }
                    }
                    None => Err("Najpierw wybierz utwór.".to_string()),
                };
                let _ = reply.send(result);
            }
            Ok(AudioCommand::Stop { reply }) => {
                if let Some(active_sink) = sink.take() {
                    active_sink.stop();
                }
                current_path = None;
                duration_ms = None;
                let _ = reply.send(Ok(()));
            }
            Ok(AudioCommand::SetVolume { volume: next_volume, reply }) => {
                volume = next_volume.clamp(0.0, 1.0);
                if let Some(active_sink) = sink.as_ref() {
                    active_sink.set_volume(volume);
                }
                let _ = reply.send(Ok(()));
            }
            Ok(AudioCommand::Seek { position_ms, reply }) => {
                let result = match sink.as_ref() {
                    Some(active_sink) => active_sink.try_seek(Duration::from_millis(position_ms))
                        .map_err(|e| format!("Nie można przewinąć utworu: {e}")),
                    None => Err("Nie odtwarza się żaden utwór.".to_string()),
                };
                let _ = reply.send(result);
            }
            Ok(AudioCommand::Status { reply }) => {
                let (playing, paused) = match sink.as_ref() {
                    Some(active_sink) => {
                        (!active_sink.empty() && !active_sink.is_paused(), active_sink.is_paused())
                    }
                    None => (false, false),
                };
                let _ = reply.send(Ok(PlaybackStatus {
                    playing,
                    paused,
                    volume,
                    current_path: current_path.clone(),
                    position_ms: sink.as_ref().map(|s| s.get_pos().as_millis() as u64).unwrap_or(0),
                    duration_ms,
                }));
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                if sink.as_ref().is_some_and(Sink::empty) {
                    sink = None;
                    current_path = None;
                    duration_ms = None;
                }
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => break,
        }
    }

    if let Some(active_sink) = sink {
        active_sink.stop();
    }
}

#[tauri::command]
fn play_file(path: String, audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::Play { path, reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command]
fn toggle_pause(audio: State<'_, AudioState>) -> Result<bool, String> {
    audio.request(
        |reply| AudioCommand::TogglePause { reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command]
fn stop(audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::Stop { reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command]
fn set_volume(volume: f32, audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::SetVolume { volume, reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command]
fn seek(position_ms: u64, audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::Seek { position_ms, reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command]
fn playback_status(audio: State<'_, AudioState>) -> Result<PlaybackStatus, String> {
    audio.request(
        |reply| AudioCommand::Status { reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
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
    let audio = AudioState::start().expect("nie udało się uruchomić silnika audio PulsePlayer");

    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .manage(audio)
        .manage(Mutex::new(UpdateState::default()))
        .invoke_handler(tauri::generate_handler![
            play_file,
            toggle_pause,
            stop,
            set_volume,
            seek,
            playback_status,
            check_for_updates,
            install_update
        ])
        .run(tauri::generate_context!())
        .expect("błąd podczas uruchamiania PulsePlayer");
}
