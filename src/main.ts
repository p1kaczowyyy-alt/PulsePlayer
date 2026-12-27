import { invoke } from "@tauri-apps/api/core";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { open } from "@tauri-apps/plugin-dialog";
import "./style.css";

type Track = { path: string; name: string };
type EqualizerSettings = { gains_db: number[]; bass_boost: boolean };
const EQ_BANDS = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
const EQ_STORAGE_KEY = "pulseplayer.equalizer.v1";
const EQ_PRESETS: Record<string, number[]> = {
  Flat: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  Bass: [5, 4, 3, 1, 0, 0, 0, 0, 1, 1],
  Vocal: [-2, -1, 0, 2, 3, 3, 2, 1, 0, -1],
  Rock: [4, 2, -1, -2, 1, 2, 3, 3, 2, 2]
};
let equalizer: EqualizerSettings = (() => {
  try {
    const saved = JSON.parse(localStorage.getItem(EQ_STORAGE_KEY) || "null");
    if (saved && Array.isArray(saved.gains_db) && saved.gains_db.length === 10) {
      return { gains_db: saved.gains_db.map((v: unknown) => Number(v) || 0), bass_boost: Boolean(saved.bass_boost) };
    }
  } catch {}
  return { gains_db: Array(10).fill(0), bass_boost: false };
})();
const eqMarkup = EQ_BANDS.map((frequency, index) => `
  <label class="eq-band">
    <span class="eq-value" id="eq-value-${index}">0 dB</span>
    <input type="range" min="-12" max="12" step="1" value="${equalizer.gains_db[index]}" data-band="${index}" aria-label="${frequency} Hz">
    <span class="eq-frequency">${frequency >= 1000 ? frequency / 1000 + "k" : frequency}</span>
  </label>`).join("");
type Playlist = { id: string; name: string; paths: string[]; youtubeId?: string };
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
const PLAYLIST_STORAGE_KEY = "pulseplayer.playlists.v1";
const playlists: Playlist[] = (() => {
  try {
    const saved = JSON.parse(localStorage.getItem(PLAYLIST_STORAGE_KEY) || "[]");
    return Array.isArray(saved) ? saved.filter((x): x is Playlist =>
      x && typeof x.id === "string" && typeof x.name === "string" &&
      Array.isArray(x.paths) && x.paths.every((p: unknown) => typeof p === "string")
    ) : [];
  } catch { return []; }
})();
let activePlaylistId: string | null = null;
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
  <div class="titlebar" data-tauri-drag-region>
    <div class="lights"><button class="light close" id="win-close" aria-label="Close"></button><button class="light min" id="win-min" aria-label="Minimize"></button><button class="light max" id="win-max" aria-label="Maximize"></button></div>
  </div>
  <div class="shell">
    <aside class="sidebar">
      <div class="brand"><div class="brand-mark">P</div><span>pulse<span class="brand-light">player</span></span></div>
      <div class="nav-label">LIBRARY</div>
      <button class="nav-item active" id="all-tracks"><span>▤</span> All tracks</button>
      <button class="nav-item" id="open-files"><span>＋</span> Add music</button>
      <div class="playlist-heading"><span>PLAYLISTS</span><div class="playlist-heading-actions"><button id="import-playlist" title="Import YouTube playlist">↓</button><button id="create-playlist" title="Create playlist">＋</button></div></div>
      <div id="playlist-list" class="playlist-list"></div>
      <div class="sidebar-bottom"><div class="profile-dot">P</div><div><strong>PulsePlayer 2.0</strong><small>Rust Edition · Preview</small></div></div>
    </aside>
    <main class="main">
      <header class="topbar">
        <div class="crumb" id="crumb">Library <span>/</span> All tracks</div>
        <div class="top-actions">
          <button class="eq-toggle" id="eq-toggle">♫ Equalizer</button>
          <button class="update-btn" id="update-btn" hidden>Update available</button>
          <span class="status-dot"></span> AUDIO ENGINE READY
        </div>
      </header>
      <section class="content">
        <div class="welcome"><div><p class="eyebrow">YOUR SOUND. YOUR SPACE.</p><h1 id="page-title">Your music<span>.</span></h1><p class="subheading" id="page-subtitle">Twoja muzyka, bez zbędnego bałaganu.</p></div><div class="welcome-actions"><div class="discord-row"><input id="discord-id" inputmode="numeric" placeholder="Discord Application ID" aria-label="Discord Application ID"><button class="text-btn" id="discord-toggle">Discord: off</button></div><button class="primary-btn" id="add-track"><span>＋</span> Add tracks</button></div></div>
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
  <section class="eq-panel" id="eq-panel" hidden>
    <div class="eq-panel-header"><div><strong>Equalizer</strong><small>10-band audio tuning</small></div><button id="eq-close" aria-label="Close equalizer">×</button></div>
    <div class="eq-presets">${Object.keys(EQ_PRESETS).map(name => `<button class="eq-preset" data-preset="${name}">${name}</button>`).join("")}</div>
    <div class="eq-bands">${eqMarkup}</div>
    <label class="bass-toggle"><input id="bass-boost" type="checkbox" ${equalizer.bass_boost ? "checked" : ""}><span><strong>Bass Boost</strong><small>Extra low-frequency presence</small></span></label>
    <div class="eq-footer"><span>−12 dB</span><span>0 dB</span><span>+12 dB</span><button id="eq-reset">Reset</button></div>
  </section>

  <div class="modal-backdrop" id="playlist-modal" hidden>
    <section class="playlist-dialog" role="dialog" aria-modal="true" aria-labelledby="playlist-dialog-title">
      <div class="playlist-dialog-icon">♫</div>
      <h2 id="playlist-dialog-title">Create playlist</h2>
      <p id="playlist-dialog-copy">Give your new playlist a name.</p>
      <input id="playlist-name" type="text" maxlength="40" placeholder="e.g. Favorites" autocomplete="off">
      <select id="playlist-target" hidden aria-label="Choose playlist"></select>\n      <input id="playlist-url" type="url" hidden placeholder="https://www.youtube.com/playlist?list=..." autocomplete="off">\n      <input id="playlist-import-name" type="text" hidden maxlength="40" placeholder="Playlist name (optional)" autocomplete="off">
      <p class="playlist-dialog-error" id="playlist-dialog-error" aria-live="polite"></p>
      <div class="playlist-dialog-actions">
        <button class="dialog-cancel" id="playlist-dialog-cancel">Cancel</button>
        <button class="dialog-confirm" id="playlist-dialog-confirm">Create playlist</button>
      </div>
    </section>
  </div>
`;

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
const toast = (message: string) => {
  $("toast").textContent = message;
  $("toast").classList.add("visible");
  window.setTimeout(() => $("toast").classList.remove("visible"), 2800);
};

function renderEqualizer() {
  document.querySelectorAll<HTMLInputElement>("[data-band]").forEach(input => {
    const index = Number(input.dataset.band);
    input.value = String(equalizer.gains_db[index] ?? 0);
    $(`eq-value-${index}`).textContent = `${equalizer.gains_db[index] > 0 ? "+" : ""}${equalizer.gains_db[index]} dB`;
  });
  ($("bass-boost") as HTMLInputElement).checked = equalizer.bass_boost;
}

async function saveEqualizer() {
  localStorage.setItem(EQ_STORAGE_KEY, JSON.stringify(equalizer));
  scheduleDiskSave();
  renderEqualizer();
  try {
    await invoke("set_equalizer", { gainsDb: equalizer.gains_db, bassBoost: equalizer.bass_boost });
  } catch (error) {
    toast(`Equalizer error: ${String(error)}`);
  }
}

async function loadEqualizer() {
  try {
    const saved = await invoke<EqualizerSettings>("get_equalizer");
    if (!localStorage.getItem(EQ_STORAGE_KEY)) {
      equalizer = { gains_db: saved.gains_db, bass_boost: saved.bass_boost };
    }
    await saveEqualizer();
  } catch (error) {
    console.warn("Could not load equalizer settings:", error);
  }
}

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
    if (activePlaylistId) {
      const playlist = playlists.find(p => p.id === activePlaylistId);
      if (playlist && !playlist.paths.includes(path)) playlist.paths.push(path);
    }
  }
  saveLibrary();
  renderTracks();
  if (activeIndex < 0 && tracks.length) selectTrack(0, false);
}

function saveLibrary() {
  localStorage.setItem(STORAGE_KEY, JSON.stringify(tracks));
  localStorage.setItem(PLAYLIST_STORAGE_KEY, JSON.stringify(playlists));
  scheduleDiskSave();
}

// Persistent storage in the app data directory (survives WebView data resets).
// localStorage stays as a fast synchronous cache and as the migration source.
let diskSaveTimer: number | undefined;
function scheduleDiskSave() {
  window.clearTimeout(diskSaveTimer);
  diskSaveTimer = window.setTimeout(async () => {
    try {
      await invoke("write_store", { data: JSON.stringify({ version: 1, tracks, playlists, equalizer }) });
    } catch (error) {
      console.warn("Could not save library to disk:", error);
    }
  }, 300);
}

async function hydrateFromDisk() {
  try {
    const raw = await invoke<string | null>("read_store");
    if (!raw) { scheduleDiskSave(); return; } // first run after update: migrate localStorage -> disk
    const saved = JSON.parse(raw);
    if (Array.isArray(saved.tracks)) {
      tracks.splice(0, tracks.length, ...saved.tracks.filter((x: Track) =>
        x && typeof x.path === "string" && typeof x.name === "string"));
    }
    if (Array.isArray(saved.playlists)) {
      playlists.splice(0, playlists.length, ...saved.playlists.filter((x: Playlist) =>
        x && typeof x.id === "string" && typeof x.name === "string" &&
        Array.isArray(x.paths) && x.paths.every((p: unknown) => typeof p === "string")));
    }
    const eq = saved.equalizer;
    if (eq && Array.isArray(eq.gains_db) && eq.gains_db.length === 10) {
      equalizer = { gains_db: eq.gains_db.map((v: unknown) => Number(v) || 0), bass_boost: Boolean(eq.bass_boost) };
      localStorage.setItem(EQ_STORAGE_KEY, JSON.stringify(equalizer));
    }
    localStorage.setItem(STORAGE_KEY, JSON.stringify(tracks));
    localStorage.setItem(PLAYLIST_STORAGE_KEY, JSON.stringify(playlists));
    renderTracks();
  } catch (error) {
    console.warn("Could not load library from disk:", error);
  }
}

function visibleTracks() {
  const playlist = playlists.find(p => p.id === activePlaylistId);
  return playlist ? tracks.filter(track => playlist.paths.includes(track.path)) : tracks;
}

function renderPlaylists() {
  const list = $("playlist-list");
  list.innerHTML = playlists.map(playlist => `
    <button class="playlist-item ${playlist.id === activePlaylistId ? "active" : ""}" data-playlist-id="${escapeHtml(playlist.id)}">
      <span>♫</span><span class="playlist-name">${escapeHtml(playlist.name)}</span><span class="playlist-size">${playlist.youtubeId ? "YT" : playlist.paths.length}</span>
    </button>`).join("");
  list.querySelectorAll<HTMLButtonElement>(".playlist-item").forEach(button => {
    button.addEventListener("click", () => {
      activePlaylistId = button.dataset.playlistId || null;
      activeIndex = -1;
      renderTracks();
    });
  });
}

type PlaylistDialogMode = "create" | "add" | "import";
let playlistDialogMode: PlaylistDialogMode = "create";
let playlistDialogTrackPath: string | null = null;

function openPlaylistDialog(mode: PlaylistDialogMode, trackPath?: string) {
  playlistDialogMode = mode;
  playlistDialogTrackPath = trackPath ?? null;
  const creating = mode === "create";
  const importing = mode === "import";
  $("playlist-dialog-title").textContent = importing ? "Import YouTube playlist" : creating ? "Create playlist" : "Add to playlist";
  $("playlist-dialog-copy").textContent = importing ? "Paste a YouTube playlist link. It will be saved in your library." : creating ? "Give your new playlist a name." : "Choose where this track should go.";
  $("playlist-name").toggleAttribute("hidden", !creating);
  $("playlist-target").toggleAttribute("hidden", creating || importing);
  $("playlist-url").toggleAttribute("hidden", !importing);
  $("playlist-import-name").toggleAttribute("hidden", !importing);
  $("playlist-dialog-confirm").textContent = importing ? "Import playlist" : creating ? "Create playlist" : "Add track";
  $("playlist-dialog-error").textContent = "";
  if (importing) {
    ($("playlist-url") as HTMLInputElement).value = "";
    ($("playlist-import-name") as HTMLInputElement).value = "";
  } else if (!creating) {
    $("playlist-target").innerHTML = playlists.map(p =>
      `<option value="${escapeHtml(p.id)}">${escapeHtml(p.name)}</option>`
    ).join("");
  } else {
    ($("playlist-name") as HTMLInputElement).value = "";
  }
  $("playlist-modal").removeAttribute("hidden");
  window.setTimeout(() => {
    if (creating) $("playlist-name").focus();
    else if (importing) $("playlist-url").focus();
    else $("playlist-target").focus();
  }, 0);
}

function closePlaylistDialog() {
  $("playlist-modal").setAttribute("hidden", "");
  playlistDialogTrackPath = null;
}

function createPlaylist() { openPlaylistDialog("create"); }
function importYouTubePlaylist() { openPlaylistDialog("import"); }

function parseYouTubePlaylistId(raw: string): string | null {
  try {
    const url = new URL(raw.trim());
    const host = url.hostname.toLowerCase().replace(/^www\\./, "");
    if (!["youtube.com", "m.youtube.com", "music.youtube.com", "youtu.be"].includes(host)) return null;
    const id = url.searchParams.get("list");
    return id && /^[A-Za-z0-9_-]{10,}$/.test(id) ? id : null;
  } catch { return null; }
}

function confirmPlaylistDialog() {
  if (playlistDialogMode === "import") {
    const youtubeId = parseYouTubePlaylistId(($("playlist-url") as HTMLInputElement).value);
    if (!youtubeId) {
      $("playlist-dialog-error").textContent = "Paste a valid YouTube playlist link containing a playlist ID.";
      $("playlist-url").focus();
      return;
    }
    if (playlists.some(p => p.youtubeId === youtubeId)) {
      $("playlist-dialog-error").textContent = "This YouTube playlist is already imported.";
      return;
    }
    const customName = ($("playlist-import-name") as HTMLInputElement).value.trim().slice(0, 40);
    const playlist: Playlist = { id: crypto.randomUUID(), name: customName || "YouTube playlist", paths: [], youtubeId };
    playlists.push(playlist);
    activePlaylistId = playlist.id;
  } else if (playlistDialogMode === "create") {
    const cleanName = ($("playlist-name") as HTMLInputElement).value.trim().slice(0, 40);
    if (!cleanName) {
      $("playlist-dialog-error").textContent = "Enter a playlist name.";
      $("playlist-name").focus();
      return;
    }
    if (playlists.some(p => p.name.toLowerCase() === cleanName.toLowerCase())) {
      $("playlist-dialog-error").textContent = "A playlist with this name already exists.";
      return;
    }
    const playlist: Playlist = { id: crypto.randomUUID(), name: cleanName, paths: [] };
    playlists.push(playlist);
    activePlaylistId = playlist.id;
  } else {
    const playlist = playlists.find(p => p.id === ($("playlist-target") as HTMLSelectElement).value);
    if (!playlist || !playlistDialogTrackPath) return;
    if (!playlist.paths.includes(playlistDialogTrackPath)) playlist.paths.push(playlistDialogTrackPath);
  }
  saveLibrary();
  closePlaylistDialog();
  renderTracks();
}

function renderTracks() {
  renderPlaylists();
  const playlist = playlists.find(p => p.id === activePlaylistId);
  const shown = visibleTracks();
  if (playlist?.youtubeId) {
    $("crumb").innerHTML = `Library <span>/</span> ${escapeHtml(playlist.name)}`;
    $("page-title").innerHTML = `${escapeHtml(playlist.name)}<span>.</span>`;
    $("page-subtitle").textContent = "YouTube playlist · Embedded playback";
    $("track-count").textContent = "Imported playlist · saved in your library";
    $("track-list").innerHTML = `<div class="youtube-playlist-frame"><iframe title="${escapeHtml(playlist.name)}" src="https://www.youtube-nocookie.com/embed/videoseries?list=${encodeURIComponent(playlist.youtubeId)}" allow="autoplay; encrypted-media; picture-in-picture; web-share" referrerpolicy="strict-origin-when-cross-origin" allowfullscreen></iframe></div>`;
    return;
  }
  $("crumb").innerHTML = `Library <span>/</span> ${playlist ? escapeHtml(playlist.name) : "All tracks"}`;
  $("page-title").innerHTML = playlist ? `${escapeHtml(playlist.name)}<span>.</span>` : `Your music<span>.</span>`;
  $("page-subtitle").textContent = playlist ? "Your own collection, your own order." : "Twoja muzyka, bez zbędnego bałaganu.";
  $("track-count").textContent = shown.length ? `${shown.length} ${shown.length === 1 ? "track" : "tracks"}${playlist ? " in this playlist" : " in your library"}` : playlist ? "This playlist is empty" : "Twoja biblioteka jest jeszcze pusta";
  const list = $("track-list");
  if (!shown.length) {
    list.innerHTML = `<div class="empty-state"><div class="empty-icon">♫</div><strong>${playlist ? "No tracks in this playlist" : "Nothing playing yet"}</strong><p>${playlist ? "Add audio files to start filling it." : "Dodaj pliki audio, aby rozpocząć."}</p><button class="text-btn" id="empty-add">Choose audio files</button></div>`;
    $("empty-add").addEventListener("click", addFiles);
    return;
  }
  list.innerHTML = shown.map((track, i) => {
    const libraryIndex = tracks.findIndex(item => item.path === track.path);
    return `
    <div class="track-row ${libraryIndex === activeIndex ? "selected" : ""}">
      <button class="track-main" data-index="${libraryIndex}">
        <span class="track-number">${String(i + 1).padStart(2, "0")}</span>
        <span class="track-title"><span class="mini-cover">♫</span><strong>${escapeHtml(track.name)}</strong></span>
        <span class="track-location">This device</span><span class="row-play">▶</span>
      </button>
      <button class="track-action" data-path="${escapeHtml(track.path)}" title="${playlist ? "Remove from playlist" : "Add to playlist"}">${playlist ? "−" : "＋"}</button>
    </div>`;
  }).join("");
  list.querySelectorAll<HTMLButtonElement>(".track-main").forEach(row => {
    row.addEventListener("click", () => selectTrack(Number(row.dataset.index)));
  });
  list.querySelectorAll<HTMLButtonElement>(".track-action").forEach(button => {
    button.addEventListener("click", () => {
      const path = button.dataset.path || "";
      if (activePlaylistId) {
        const playlist = playlists.find(p => p.id === activePlaylistId);
        if (playlist) playlist.paths = playlist.paths.filter(item => item !== path);
      } else {
        if (!playlists.length) {
          toast("Create a playlist first.");
          return;
        }
        openPlaylistDialog("add", path);
        return;
      }
      saveLibrary();
      renderTracks();
    });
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
      void updateDiscord();
    } catch (error) {
      toast(String(error));
    }
  }
}

const DISCORD_STORAGE_KEY = "pulseplayer.discord.v1";
let discordOn = false;

function renderDiscord() {
  $("discord-toggle").textContent = discordOn ? "Discord: on" : "Discord: off";
  ($("discord-id") as HTMLInputElement).disabled = discordOn;
}

async function updateDiscord() {
  if (!discordOn) return;
  const track = tracks[activeIndex];
  try {
    if (track) await invoke("discord_update", { title: track.name, paused });
  } catch (error) {
    discordOn = false;
    renderDiscord();
    toast(String(error));
  }
}

async function toggleDiscord() {
  const input = $("discord-id") as HTMLInputElement;
  try {
    if (discordOn) {
      await invoke("discord_stop");
      discordOn = false;
    } else {
      await invoke("discord_start", { applicationId: input.value });
      discordOn = true;
      try { localStorage.setItem(DISCORD_STORAGE_KEY, JSON.stringify({ id: input.value.trim(), enabled: true })); } catch {}
    }
  } catch (error) {
    toast(String(error));
  }
  if (!discordOn) {
    try { localStorage.setItem(DISCORD_STORAGE_KEY, JSON.stringify({ id: input.value.trim(), enabled: false })); } catch {}
  }
  renderDiscord();
  await updateDiscord();
}

async function restoreDiscord() {
  try {
    const saved = JSON.parse(localStorage.getItem(DISCORD_STORAGE_KEY) || "null");
    if (!saved || typeof saved.id !== "string") return;
    ($("discord-id") as HTMLInputElement).value = saved.id;
    if (saved.enabled) {
      await invoke("discord_start", { applicationId: saved.id });
      discordOn = true;
      renderDiscord();
    }
  } catch { /* Discord not running: stay off silently */ }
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


$("eq-toggle").addEventListener("click", () => $("eq-panel").toggleAttribute("hidden"));
$("eq-close").addEventListener("click", () => $("eq-panel").setAttribute("hidden", ""));
document.querySelectorAll<HTMLInputElement>("[data-band]").forEach(input => {
  input.addEventListener("input", async () => {
    equalizer.gains_db[Number(input.dataset.band)] = Number(input.value);
    await saveEqualizer();
  });
});
$("bass-boost").addEventListener("change", async event => {
  equalizer.bass_boost = (event.target as HTMLInputElement).checked;
  await saveEqualizer();
});
document.querySelectorAll<HTMLButtonElement>("[data-preset]").forEach(button => {
  button.addEventListener("click", async () => {
    equalizer.gains_db = [...(EQ_PRESETS[button.dataset.preset || "Flat"] || EQ_PRESETS.Flat)];
    await saveEqualizer();
  });
});
$("eq-reset").addEventListener("click", async () => {
  equalizer = { gains_db: Array(10).fill(0), bass_boost: false };
  await saveEqualizer();
});
$("open-files").addEventListener("click", addFiles);
$("discord-toggle").addEventListener("click", toggleDiscord);
$("win-close").addEventListener("click", () => void getCurrentWindow().close());
$("win-min").addEventListener("click", () => void getCurrentWindow().minimize());
$("win-max").addEventListener("click", () => void getCurrentWindow().toggleMaximize());
$("create-playlist").addEventListener("click", createPlaylist);\n$("import-playlist").addEventListener("click", importYouTubePlaylist);
$("playlist-dialog-cancel").addEventListener("click", closePlaylistDialog);
$("playlist-dialog-confirm").addEventListener("click", confirmPlaylistDialog);
$("playlist-modal").addEventListener("click", event => {
  if (event.target === $("playlist-modal")) closePlaylistDialog();
});
$("playlist-name").addEventListener("keydown", event => {
  if (event.key === "Enter") confirmPlaylistDialog();
  if (event.key === "Escape") closePlaylistDialog();
});
document.addEventListener("keydown", event => {
  if (event.key === "Escape" && !$("playlist-modal").hasAttribute("hidden")) closePlaylistDialog();
});
$("all-tracks").addEventListener("click", () => { activePlaylistId = null; activeIndex = -1; renderTracks(); });
$("crumb").addEventListener("click", () => { activePlaylistId = null; activeIndex = -1; renderTracks(); });
$("add-track").addEventListener("click", addFiles);
$("empty-add").addEventListener("click", addFiles);
$("play").addEventListener("click", async () => {
  if (activeIndex < 0 && tracks.length) {
    await selectTrack(0);
    return;
  }
  try {
    paused = await invoke<boolean>("toggle_pause");
    void updateDiscord();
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
renderEqualizer();
void (async () => {
  await hydrateFromDisk();
  await loadEqualizer();
})();
void restoreDiscord();
void checkForUpdates();
