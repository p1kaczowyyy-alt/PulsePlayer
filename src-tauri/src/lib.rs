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
use discord_rich_presence::{activity, DiscordIpc, DiscordIpcClient};
use tauri::State;
use velopack::{
    sources::GithubSource,
    UpdateCheck,
    UpdateInfo,
    UpdateManager,
};

const UPDATE_REPOSITORY: &str = "https://github.com/p1kaczowyyy-alt/PulsePlayer-Releases";

#[derive(Clone, Copy, Serialize, serde::Deserialize, PartialEq)]
struct EqualizerSettings {
    gains_db: [f32; 10],
    bass_boost: bool,
}

impl EqualizerSettings {
    fn is_flat(&self) -> bool {
        !self.bass_boost && self.gains_db.iter().all(|gain| *gain == 0.0)
    }
}

impl Default for EqualizerSettings {
    fn default() -> Self {
        Self { gains_db: [0.0; 10], bass_boost: false }
    }
}

#[derive(Clone, Copy)]
struct Biquad {
    b0: f32, b1: f32, b2: f32,
    a1: f32, a2: f32,
    x1: f32, x2: f32,
    y1: f32, y2: f32,
}

impl Biquad {
    fn peaking(sample_rate: f32, frequency: f32, q: f32, gain_db: f32) -> Self {
        let safe_frequency = frequency.min(sample_rate * 0.45).max(10.0);
        let a = 10.0_f32.powf(gain_db / 40.0);
        let omega = 2.0 * std::f32::consts::PI * safe_frequency / sample_rate;
        let alpha = omega.sin() / (2.0 * q);
        let cos = omega.cos();
        let a0 = 1.0 + alpha / a;
        Self {
            b0: (1.0 + alpha * a) / a0,
            b1: (-2.0 * cos) / a0,
            b2: (1.0 - alpha * a) / a0,
            a1: (-2.0 * cos) / a0,
            a2: (1.0 - alpha / a) / a0,
            x1: 0.0, x2: 0.0, y1: 0.0, y2: 0.0,
        }
    }

    #[inline]
    fn process(&mut self, input: f32) -> f32 {
        let output = self.b0 * input + self.b1 * self.x1 + self.b2 * self.x2
            - self.a1 * self.y1 - self.a2 * self.y2;
        self.x2 = self.x1;
        self.x1 = input;
        self.y2 = self.y1;
        self.y1 = output;
        output
    }
}

struct EqualizerSource<S: Source + Iterator<Item = f32>> {
    source: S,
    settings: std::sync::Arc<Mutex<EqualizerSettings>>,
    applied: EqualizerSettings,
    filters: Vec<Vec<Biquad>>,
    channel_index: usize,
    samples_until_refresh: usize,
}

impl<S: Source + Iterator<Item = f32>> EqualizerSource<S> {
    fn new(source: S, settings: std::sync::Arc<Mutex<EqualizerSettings>>) -> Self {
        let initial = settings.lock().map(|value| *value).unwrap_or_default();
        let mut result = Self {
            source,
            settings,
            applied: initial,
            filters: Vec::new(),
            channel_index: 0,
            samples_until_refresh: 1024,
        };
        result.rebuild_filters(initial);
        result
    }

    fn rebuild_filters(&mut self, settings: EqualizerSettings) {
        if settings.is_flat() {
            // Nothing to apply: skip the 10-band filter chain entirely (saves CPU).
            self.filters = Vec::new();
            self.applied = settings;
            return;
        }
        let sample_rate = self.source.sample_rate() as f32;
        let channels = self.source.channels().max(1) as usize;
        let frequencies = [31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0];
        self.filters = (0..channels).map(|_| {
            let mut chain = Vec::with_capacity(10);
            for (index, frequency) in frequencies.iter().enumerate() {
                let mut gain = settings.gains_db[index].clamp(-12.0, 12.0);
                if settings.bass_boost {
                    if index == 0 { gain += 3.0; }
                    if index == 1 { gain += 3.0; }
                    if index == 2 { gain += 1.5; }
                }
                chain.push(Biquad::peaking(sample_rate, *frequency, 1.15, gain));
            }
            chain
        }).collect();
        self.applied = settings;
    }
}

impl<S: Source + Iterator<Item = f32>> Iterator for EqualizerSource<S> {
    type Item = f32;

    fn next(&mut self) -> Option<Self::Item> {
        let mut sample = self.source.next()?;
        if self.samples_until_refresh == 0 {
            let latest = self.settings.lock().map(|s| *s).unwrap_or(self.applied);
            if latest != self.applied {
                self.rebuild_filters(latest);
            }
            self.samples_until_refresh = 1024;
        }
        self.samples_until_refresh -= 1;
        if !self.filters.is_empty() {
            let channel = self.channel_index % self.filters.len();
            for filter in &mut self.filters[channel] {
                sample = filter.process(sample);
            }
            self.channel_index = (self.channel_index + 1) % self.filters.len();
        }
        Some(sample.clamp(-1.0, 1.0))
    }

    fn size_hint(&self) -> (usize, Option<usize>) {
        self.source.size_hint()
    }
}

impl<S: Source + Iterator<Item = f32>> Source for EqualizerSource<S> {
    fn current_frame_len(&self) -> Option<usize> { self.source.current_frame_len() }
    fn channels(&self) -> u16 { self.source.channels() }
    fn sample_rate(&self) -> u32 { self.source.sample_rate() }
    fn total_duration(&self) -> Option<Duration> { self.source.total_duration() }
    fn try_seek(&mut self, position: Duration) -> Result<(), rodio::source::SeekError> {
        self.source.try_seek(position)?;
        self.channel_index = 0;
        self.filters.iter_mut().flatten().for_each(|filter| {
            filter.x1 = 0.0;
            filter.x2 = 0.0;
            filter.y1 = 0.0;
            filter.y2 = 0.0;
        });
        Ok(())
    }
}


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
    equalizer: std::sync::Arc<Mutex<EqualizerSettings>>,
    /// Set when the audio engine could not start (e.g. no output device).
    unavailable: Option<String>,
}

impl AudioState {
    fn start() -> Result<Self, String> {
        let (commands, receiver) = mpsc::channel();
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);
        let equalizer = std::sync::Arc::new(Mutex::new(EqualizerSettings::default()));
        let worker_equalizer = equalizer.clone();

        thread::Builder::new()
            .name("pulseplayer-audio".into())
            .spawn(move || audio_worker(receiver, ready_tx, worker_equalizer))
            .map_err(|e| format!("Nie można uruchomić wątku audio: {e}"))?;

        ready_rx
            .recv()
            .map_err(|_| "Wątek audio zakończył działanie podczas uruchamiania.".to_string())??;

        Ok(Self { commands, equalizer, unavailable: None })
    }

    /// Placeholder used when the engine failed to start: the UI keeps working
    /// and every audio command reports the original error instead of crashing the app.
    fn unavailable(error: String) -> Self {
        let (commands, _receiver) = mpsc::channel();
        Self {
            commands,
            equalizer: std::sync::Arc::new(Mutex::new(EqualizerSettings::default())),
            unavailable: Some(error),
        }
    }

    fn request<T>(
        &self,
        build: impl FnOnce(Sender<Result<T, String>>) -> AudioCommand,
        receive: impl FnOnce(Receiver<Result<T, String>>) -> Result<T, String>,
    ) -> Result<T, String> {
        if let Some(error) = &self.unavailable {
            return Err(error.clone());
        }
        let (reply_tx, reply_rx) = mpsc::channel();
        self.commands
            .send(build(reply_tx))
            .map_err(|_| "Silnik audio nie odpowiada.".to_string())?;
        receive(reply_rx)
    }
}

fn audio_worker(
    receiver: Receiver<AudioCommand>,
    ready: SyncSender<Result<(), String>>,
    equalizer: std::sync::Arc<Mutex<EqualizerSettings>>,
) {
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
                    let decoded = Decoder::new(BufReader::new(file))
                        .map_err(|e| format!("Nieobsługiwany format lub uszkodzony plik: {e}"))?;
                    let duration = decoded.total_duration().map(|d| d.as_millis() as u64);
                    // Normalize decoder output to f32 before applying the DSP chain.
                    // Keep the original channel count and sample rate unchanged.
                    let channels = decoded.channels();
                    let sample_rate = decoded.sample_rate();
                    let source = rodio::source::UniformSourceIterator::<_, f32>::new(
                        decoded,
                        channels,
                        sample_rate,
                    );
                    let next_sink = Sink::try_new(&stream_handle)
                        .map_err(|e| format!("Nie można utworzyć odtwarzacza: {e}"))?;
                    next_sink.set_volume(volume);
                    next_sink.append(EqualizerSource::new(source, equalizer.clone()));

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

#[tauri::command(async)]
fn play_file(path: String, audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::Play { path, reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command(async)]
fn toggle_pause(audio: State<'_, AudioState>) -> Result<bool, String> {
    audio.request(
        |reply| AudioCommand::TogglePause { reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command(async)]
fn stop(audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::Stop { reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command(async)]
fn set_volume(volume: f32, audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::SetVolume { volume, reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[tauri::command(async)]
fn seek(position_ms: u64, audio: State<'_, AudioState>) -> Result<(), String> {
    audio.request(
        |reply| AudioCommand::Seek { position_ms, reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}


#[tauri::command]
fn set_equalizer(gains_db: Vec<f32>, bass_boost: bool, audio: State<'_, AudioState>) -> Result<(), String> {
    if gains_db.len() != 10 {
        return Err("Equalizer requires exactly 10 frequency bands.".to_string());
    }
    let mut gains = [0.0_f32; 10];
    for (index, value) in gains_db.into_iter().enumerate() {
        if !value.is_finite() {
            return Err("Equalizer values must be finite numbers.".to_string());
        }
        gains[index] = value.clamp(-12.0, 12.0);
    }
    let mut settings = audio.equalizer.lock().map_err(|_| "Equalizer settings are unavailable.")?;
    *settings = EqualizerSettings { gains_db: gains, bass_boost };
    Ok(())
}

#[tauri::command]
fn get_equalizer(audio: State<'_, AudioState>) -> Result<EqualizerSettings, String> {
    audio.equalizer.lock()
        .map(|settings| *settings)
        .map_err(|_| "Equalizer settings are unavailable.".to_string())
}

#[tauri::command(async)]
fn playback_status(audio: State<'_, AudioState>) -> Result<PlaybackStatus, String> {
    audio.request(
        |reply| AudioCommand::Status { reply },
        |reply| reply.recv().map_err(|_| "Silnik audio nie odpowiedział.".to_string())?,
    )
}

#[derive(Default)]
struct DiscordState(Mutex<Option<DiscordIpcClient>>);

fn limit_text(value: &str, max: usize) -> String {
    let value = value.trim();
    if value.is_empty() {
        return "Unknown".to_string();
    }
    value.chars().take(max).collect()
}

#[tauri::command(async)]
fn discord_start(application_id: String, discord: State<'_, DiscordState>) -> Result<(), String> {
    let id = application_id.trim();
    if id.is_empty() || !id.chars().all(|c| c.is_ascii_digit()) {
        return Err("Podaj poprawny numeryczny Application ID z Discord Developer Portal.".to_string());
    }
    let mut client = DiscordIpcClient::new(id);
    client
        .connect()
        .map_err(|e| format!("Nie można połączyć z Discordem (czy aplikacja Discord jest uruchomiona?): {e}"))?;
    let mut guard = discord.0.lock().map_err(|_| "Błąd blokady Discord RPC.")?;
    if let Some(mut previous) = guard.take() {
        let _ = previous.close();
    }
    *guard = Some(client);
    Ok(())
}

#[tauri::command(async)]
fn discord_update(title: String, paused: bool, discord: State<'_, DiscordState>) -> Result<(), String> {
    let mut guard = discord.0.lock().map_err(|_| "Błąd blokady Discord RPC.")?;
    let Some(client) = guard.as_mut() else { return Ok(()) };
    let state = if paused { "Local audio · Paused" } else { "Local audio" };
    let details = limit_text(&title, 128);
    let result = client.set_activity(activity::Activity::new().details(&details).state(state));
    if result.is_err() {
        // Discord was closed or the pipe broke: drop the client so the UI can reconnect.
        *guard = None;
        return Err("Utracono połączenie z Discordem.".to_string());
    }
    Ok(())
}

#[tauri::command(async)]
fn discord_stop(discord: State<'_, DiscordState>) -> Result<(), String> {
    let mut guard = discord.0.lock().map_err(|_| "Błąd blokady Discord RPC.")?;
    if let Some(mut client) = guard.take() {
        let _ = client.clear_activity();
        let _ = client.close();
    }
    Ok(())
}

const MAX_STORE_BYTES: usize = 16 * 1024 * 1024;

fn store_path(app: &tauri::AppHandle) -> Result<std::path::PathBuf, String> {
    use tauri::Manager;
    let dir = app
        .path()
        .app_data_dir()
        .map_err(|e| format!("Nie można ustalić katalogu danych: {e}"))?;
    Ok(dir.join("library.json"))
}

fn read_store_file(path: &Path) -> Result<Option<String>, String> {
    match std::fs::read_to_string(path) {
        Ok(data) => Ok(Some(data)),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(format!("Nie można odczytać biblioteki: {e}")),
    }
}

/// Atomic write: data goes to a temp file first, then replaces the target,
/// so a crash mid-write cannot corrupt the existing library.
fn write_store_file(path: &Path, data: &str) -> Result<(), String> {
    if data.len() > MAX_STORE_BYTES {
        return Err("Dane biblioteki są zbyt duże.".to_string());
    }
    serde_json::from_str::<serde_json::Value>(data)
        .map_err(|e| format!("Nieprawidłowy format danych biblioteki: {e}"))?;
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(|e| format!("Nie można utworzyć katalogu danych: {e}"))?;
    }
    let tmp = path.with_extension("json.tmp");
    std::fs::write(&tmp, data).map_err(|e| format!("Nie można zapisać biblioteki: {e}"))?;
    std::fs::rename(&tmp, path).map_err(|e| format!("Nie można zapisać biblioteki: {e}"))
}

#[tauri::command(async)]
fn read_store(app: tauri::AppHandle) -> Result<Option<String>, String> {
    read_store_file(&store_path(&app)?)
}

#[tauri::command(async)]
fn write_store(data: String, app: tauri::AppHandle) -> Result<(), String> {
    write_store_file(&store_path(&app)?, &data)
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

#[tauri::command(async)]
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

#[tauri::command(async)]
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
    let audio = AudioState::start().unwrap_or_else(AudioState::unavailable);

    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .manage(audio)
        .manage(Mutex::new(UpdateState::default()))
        .manage(DiscordState::default())
        .invoke_handler(tauri::generate_handler![
            play_file,
            toggle_pause,
            stop,
            set_volume,
            seek,
            playback_status,
            set_equalizer,
            get_equalizer,
            read_store,
            discord_start,
            discord_update,
            discord_stop,
            write_store,
            check_for_updates,
            install_update
        ])
        .run(tauri::generate_context!())
        .expect("błąd podczas uruchamiania PulsePlayer");
}

#[cfg(test)]
mod tests {
    use super::*;
    use rodio::buffer::SamplesBuffer;

    fn sine(frequency: f32, sample_rate: u32, len: usize) -> Vec<f32> {
        (0..len)
            .map(|n| 0.2 * (2.0 * std::f32::consts::PI * frequency * n as f32 / sample_rate as f32).sin())
            .collect()
    }

    fn rms(samples: &[f32]) -> f32 {
        (samples.iter().map(|x| x * x).sum::<f32>() / samples.len() as f32).sqrt()
    }

    #[test]
    fn biquad_with_zero_gain_is_transparent() {
        let mut filter = Biquad::peaking(44_100.0, 1000.0, 1.15, 0.0);
        for sample in sine(1000.0, 44_100, 2000) {
            assert!((filter.process(sample) - sample).abs() < 1e-4);
        }
    }

    #[test]
    fn biquad_boost_amplifies_centre_frequency() {
        let mut filter = Biquad::peaking(44_100.0, 1000.0, 1.15, 12.0);
        let input = sine(1000.0, 44_100, 8000);
        let output: Vec<f32> = input.iter().map(|x| filter.process(*x)).collect();
        // +12 dB is roughly 4x; require clearly more than 3x after settling.
        assert!(rms(&output[4000..]) > 3.0 * rms(&input[4000..]));
    }

    #[test]
    fn flat_equalizer_bypasses_filters() {
        let input = sine(440.0, 44_100, 3000);
        let source = SamplesBuffer::new(1, 44_100, input.clone());
        let settings = std::sync::Arc::new(Mutex::new(EqualizerSettings::default()));
        let eq = EqualizerSource::new(source, settings);
        assert!(eq.filters.is_empty());
        let output: Vec<f32> = eq.collect();
        assert_eq!(output, input);
    }

    #[test]
    fn equalizer_output_is_clamped() {
        let input = vec![0.9_f32; 4000];
        let source = SamplesBuffer::new(1, 44_100, input);
        let settings = std::sync::Arc::new(Mutex::new(EqualizerSettings { gains_db: [12.0; 10], bass_boost: true }));
        let mut eq = EqualizerSource::new(source, settings);
        assert!(!eq.filters.is_empty());
        assert!(eq.all(|sample| (-1.0..=1.0).contains(&sample)));
    }

    #[test]
    fn limit_text_trims_and_truncates_by_chars() {
        assert_eq!(limit_text("   ", 10), "Unknown");
        assert_eq!(limit_text("  abc  ", 10), "abc");
        assert_eq!(limit_text("żółć żółć", 4), "żółć");
    }

    #[test]
    fn store_roundtrip_and_validation() {
        let dir = std::env::temp_dir().join(format!("pulseplayer-test-{}", std::process::id()));
        let file = dir.join("library.json");
        assert_eq!(read_store_file(&file).unwrap(), None);
        write_store_file(&file, r#"{"version":1,"tracks":[]}"#).unwrap();
        write_store_file(&file, r#"{"version":1,"tracks":[1]}"#).unwrap();
        assert_eq!(read_store_file(&file).unwrap().as_deref(), Some(r#"{"version":1,"tracks":[1]}"#));
        assert!(write_store_file(&file, "not json").is_err());
        // a rejected write must not damage the existing data
        assert!(read_store_file(&file).unwrap().unwrap().contains("[1]"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn unavailable_audio_reports_error_instead_of_panicking() {
        let audio = AudioState::unavailable("brak urządzenia audio".to_string());
        let result = audio.request(
            |reply| AudioCommand::Status { reply },
            |reply| reply.recv().map_err(|_| "x".to_string())?,
        );
        assert_eq!(result.err().as_deref(), Some("brak urządzenia audio"));
    }
}
