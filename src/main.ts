import { invoke } from "@tauri-apps/api/core";
import { open } from "@tauri-apps/plugin-dialog";
import "./style.css";

type Track = { path: string; name: string };
type PlaybackStatus = {
  playing: boolean;
  paused: boolean;
  volume: number;
  current_path: string | null;
  position_ms: number;
  duration_ms: number | null;
};
type UpdateStatus = {
  installed: boolean;
  available: boolean;
  current_version: string;
  target_version: string | null;
};

const STORAGE_KEY = "pulseplayer.library.v1";
const tracks: Track[] = (() => {
  try {
    const saved = JSON.parse(localStorage.getItem(STORAGE_KEY) || "[]");
    return Array.isArray(saved) ? saved.filter((x): x is Track =>
      x && typeof x.path === "string" && typeof x.name === "string"
    ) : [];
  } catch { return []; }
})();
let activeIndex = -1;
let paused = false;

document.querySelector<HTMLDivElement>("#app")!.innerHTML = `
  <div class="shell">
    <aside class="sidebar">
      <div class="brand"><div class="brand-mark">P</div><span>pulse<span class="brand-light">player</span></span></div>
      <div class="nav-label">LIBRARY</div>
      <button class="nav-item active"><span>▤</span> Local music</button>
      <button class="nav-item" id="open-files"><span>＋</span> Add music</button>
      <div class="sidebar-bottom"><div class="profile-dot">P</div><div><strong>PulsePlayer 2.0</strong><small>Rust Edition · Preview</small></div></div>
    </aside>
    <main class="main">
      <header class="topbar">
        <div class="crumb">Library <span>/</span> Local music</div>
        <div class="top-actions">
          <button class="update-btn" id="update-btn" hidden>Update available</button>
          <span class="status-dot"></span> AUDIO ENGINE READY
        </div>
      </header>
      <section class="content">
        <div class="welcome"><div><p class="eyebrow">YOUR SOUND. YOUR SPACE.</p><h1>Your music<span>.</span></h1><p class="subheading">Twoja muzyka, bez zbędnego bałaganu.</p></div><button class="primary-btn" id="add-track"><span>＋</span> Add tracks</button></div>
        <div class="library-card">
          <div class="section-heading"><div><h2>Recently added</h2><p id="track-count">Twoja biblioteka jest jeszcze pusta</p></div><span class="list-tag">LOCAL LIBRARY</span></div>
          <div class="track-header"><span>#</span><span>TITLE</span><span>LOCATION</span><span></span></div>
          <div id="track-list" class="track-list"><div class="empty-state"><div class="empty-icon">♫</div><strong>Nothing playing yet</strong><p>Dodaj pliki audio, aby rozpocząć.</p><button class="text-btn" id="empty-add">Choose audio files</button></div></div>
        </div>
      </section>
      <footer class="player">
        <div class="now-playing"><div class="cover">♫</div><div class="track-meta"><strong id="now-title">Nothing playing</strong><small id="now-subtitle">Choose a track from your library</small></div></div>
        <div class="transport"><div class="controls"><button class="icon-btn" id="previous" title="Previous">◀</button><button class="play-btn" id="play" title="Play">▶</button><button class="icon-btn" id="next" title="Next">▶</button></div><div class="progress-wrap"><span>♪</span><span id="current-time">0:00</span><input id="seek" class="seek" type="range" min="0" max="1000" value="0" aria-label="Seek"><span id="duration">0:00</span><span>♫</span></div></div>
        <div class="volume-wrap"><span>◖</span><input id="volume" type="range" min="0" max="100" value="80"><span>◗</span></div>
      </footer>
    </main>
  </div>
  <div id="toast" class="toast"></div>
`;

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
const toast = (message: string) => {
  $("toast").textContent = message;
  $("toast").classList.add("visible");
  window.setTimeout(() => $("toast").classList.remove("visible"), 2800);
};
const basename = (path: string) => path.split(/[\\/]/).pop() || path;

async function addFiles() {
  const selected = await open({
    multiple: true,
    filters: [{ name: "Audio", extensions: ["mp3", "wav", "flac", "ogg", "oga", "opus", "m4a", "aac"] }]
  });
  if (!selected) return;
  const paths = Array.isArray(selected) ? selected : [selected];
  for (const path of paths) {
    if (!tracks.some(track => track.path === path)) tracks.push({ path, name: basename(path) });
  }
  localStorage.setItem(STORAGE_KEY, JSON.stringify(tracks));
  renderTracks();
  if (activeIndex < 0 && tracks.length) selectTrack(0, false);
}

function renderTracks() {
  $("track-count").textContent = tracks.length ? `${tracks.length} ${tracks.length === 1 ? "track" : "tracks"} in your library` : "Twoja biblioteka jest jeszcze pusta";
  const list = $("track-list");
  if (!tracks.length) {
    list.innerHTML = `<div class="empty-state"><div class="empty-icon">♫</div><strong>Nothing playing yet</strong><p>Dodaj pliki audio, aby rozpocząć.</p><button class="text-btn" id="empty-add">Choose audio files</button></div>`;
    $("empty-add").addEventListener("click", addFiles);
    return;
  }
  list.innerHTML = tracks.map((track, i) => `
    <button class="track-row ${i === activeIndex ? "selected" : ""}" data-index="${i}">
      <span class="track-number">${String(i + 1).padStart(2, "0")}</span>
      <span class="track-title"><span class="mini-cover">♫</span><strong>${escapeHtml(track.name)}</strong></span>
      <span class="track-location">This device</span><span class="row-play">▶</span>
    </button>`).join("");
  list.querySelectorAll<HTMLButtonElement>(".track-row").forEach(row => {
    row.addEventListener("click", () => selectTrack(Number(row.dataset.index)));
  });
}

function formatTime(ms: number) {
  const seconds = Math.floor(Math.max(0, ms) / 1000);
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;
}

function escapeHtml(value: string) {
  return value.replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]!);
}

async function selectTrack(index: number, start = true) {
  if (!tracks[index]) return;
  activeIndex = index;
  const track = tracks[index];
  $("now-title").textContent = track.name;
  $("now-subtitle").textContent = "Local audio · This device";
  renderTracks();
  if (start) {
    try {
      await invoke("play_file", { path: track.path });
      paused = false;
      $("play").textContent = "Ⅱ";
    } catch (error) {
      toast(String(error));
    }
  }
}

async function checkForUpdates() {
  try {
    const status = await invoke<UpdateStatus>("check_for_updates");
    if (!status.available || !status.target_version) return;
    const button = $("update-btn") as HTMLButtonElement;
    button.hidden = false;
    button.textContent = `Update ${status.target_version} · Install`;
    button.title = `Current version: ${status.current_version}`;
  } catch (error) {
    console.warn("PulsePlayer update check failed:", error);
  }
}

$("open-files").addEventListener("click", addFiles);
$("add-track").addEventListener("click", addFiles);
$("empty-add").addEventListener("click", addFiles);
$("play").addEventListener("click", async () => {
  if (activeIndex < 0 && tracks.length) {
    await selectTrack(0);
    return;
  }
  try {
    paused = await invoke<boolean>("toggle_pause");
    $("play").textContent = paused ? "▶" : "Ⅱ";
  } catch (error) {
    toast(String(error));
  }
});
let seeking = false;
$("seek").addEventListener("pointerdown", () => { seeking = true; });
$("seek").addEventListener("pointerup", async event => {
  const duration = Number(($("seek") as HTMLInputElement).dataset.duration || 0);
  const fraction = Number((event.target as HTMLInputElement).value) / 1000;
  try { await invoke("seek", { positionMs: Math.round(duration * fraction) }); }
  catch (error) { toast(String(error)); }
  seeking = false;
});
$("seek").addEventListener("change", async event => {
  const duration = Number(($("seek") as HTMLInputElement).dataset.duration || 0);
  const fraction = Number((event.target as HTMLInputElement).value) / 1000;
  try { await invoke("seek", { positionMs: Math.round(duration * fraction) }); }
  catch (error) { toast(String(error)); }
  seeking = false;
});
window.setInterval(async () => {
  try {
    const status = await invoke<PlaybackStatus>("playback_status");
    const duration = status.duration_ms || 0;
    $("current-time").textContent = formatTime(status.position_ms);
    $("duration").textContent = formatTime(duration);
    const seek = $("seek") as HTMLInputElement;
    seek.dataset.duration = String(duration);
    if (!seeking) seek.value = duration > 0 ? String(Math.min(1000, status.position_ms / duration * 1000)) : "0";
    if (status.current_path && activeIndex >= 0 && !status.playing && !status.paused && duration > 0 && status.position_ms >= duration) {
      // Keep the UI state deterministic when the track naturally ends.
      $("play").textContent = "▶";
    }
  } catch (error) {
    console.debug("Playback status unavailable:", error);
  }
}, 500);

$("volume").addEventListener("input", async event => {
  const volume = Number((event.target as HTMLInputElement).value) / 100;
  await invoke("set_volume", { volume });
});
$("previous").addEventListener("click", () => {
  if (tracks.length) selectTrack((activeIndex - 1 + tracks.length) % tracks.length);
});
$("next").addEventListener("click", () => {
  if (tracks.length) selectTrack((activeIndex + 1) % tracks.length);
});
$("update-btn").addEventListener("click", async () => {
  const button = $("update-btn") as HTMLButtonElement;
  button.disabled = true;
  button.textContent = "Downloading update…";
  try {
    await invoke("install_update");
    button.textContent = "Restarting…";
  } catch (error) {
    toast(String(error));
    button.disabled = false;
    button.textContent = "Update available · Retry";
  }
});

renderTracks();
void checkForUpdates();
