using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Velopack;
using Velopack.Sources;

namespace PulsePlayer;

public sealed class PlaylistEntry
{
    public string Title { get; set; }
    public List<Track> Tracks { get; set; }
    public string? SourceUrl { get; set; }
    public string Icon { get; set; }
    public string Artist => $"{Tracks.Count} songs";
    public string DurationText => "PLAYLIST";

    public PlaylistEntry(string title, List<Track> tracks, string? sourceUrl = null, string icon = "♫")
    {
        Title = title;
        Tracks = tracks;
        SourceUrl = sourceUrl;
        Icon = icon;
    }
}

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    readonly AppSettings cfg = AppSettings.Load();
    AudioEngine? engine;
    long fallbackMs;
    bool importOpen;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    readonly DispatcherTimer seekDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer volDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer settingsSaveDebounce = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly Dictionary<string, IProvider> providers = new();
    CancellationTokenSource? searchCts;
    int searchRequestId, playRequestId;
    readonly Dictionary<string, Track> spotifyMatchCache = LoadSpotifyMatchCache();
    IProvider? provider;
    Spotify? spotify;
    bool updating, playing, advanced, polling, settingsOpen, crossfadeAdvanceStarted, crossfadeTransitionPending;

    // Spotify remote state: non-null while a Spotify track is the one playing
    Spotify? activeSp;
    readonly DiscordPresenceService discordPresence = new();
    Track? nowPlaying;
    readonly List<Track> library = LoadLibrary();
    readonly List<PlaylistEntry> playlists = LoadPlaylists();
    static readonly string LibraryFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PulsePlayer", "library.json");
    static readonly string PlaylistsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PulsePlayer", "playlists.json");
    static readonly string SpotifyMatchCacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PulsePlayer", "spotify-matches.json");
    static readonly HttpClient LyricsHttp = new();
    bool lyricsVisible;
    PlaylistEntry? currentPlaylist;
    Point dragStartPoint;
    int rProgress, rDuration;
    DateTime rStamp, lastPoll, playStart;
    bool rPlaying;
    UpdateManager? updateManager;
    UpdateInfo? availableUpdate;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await CheckForUpdatesAsync();

        _ = Task.Run(Cache.Cleanup);
        Spotify.AutoLaunch = cfg.LaunchSpotify;
        foreach (IProvider p in new IProvider[] { new YouTubeMusic(), new SoundCloud(), new Spotify(), new LocalFiles() })
            providers[p.Name] = p;
        spotify = (Spotify)providers["Spotify"];
        spotify.Web = new WebPlayer(Web, spotify);
        // WebView2 is started lazily by Spotify.PlayAsync only when Spotify is actually used.

        AutoplayToggle.IsChecked = cfg.Autoplay;
        LaunchToggle.IsChecked = cfg.LaunchSpotify;
        VolumeToggle.IsChecked = cfg.RememberVolume;
        NormalizeVolumeToggle.IsChecked = cfg.NormalizeVolume;
        GlowToggle.IsChecked = cfg.AmbientGlow;
        DiscordPresenceToggle.IsChecked = cfg.DiscordPresenceEnabled;
        DiscordAppIdBox.Text = cfg.DiscordApplicationId;
        if (cfg.DiscordPresenceEnabled && !string.IsNullOrWhiteSpace(cfg.DiscordApplicationId))
        {
            try { discordPresence.Start(cfg.DiscordApplicationId); }
            catch (Exception ex) { cfg.DiscordPresenceEnabled = false; DiscordPresenceToggle.IsChecked = false; DiscordPresenceDetail.Text = "Couldn't connect to Discord: " + ex.Message; }
        }
        if (!cfg.AmbientGlow) Ambient.Opacity = 0;
        if (cfg.RememberVolume) Volume.Value = cfg.Volume;
        if (cfg.EqualizerBands == null || cfg.EqualizerBands.Length != 10) cfg.EqualizerBands = new double[10];
        var eqSliders = GetEqSliders();
        for (int i = 0; i < eqSliders.Length; i++) eqSliders[i].Value = Math.Clamp(cfg.EqualizerBands[i], -12, 12);
        BassBoostToggle.IsChecked = cfg.BassBoost;
        CrossfadeSlider.Value = Math.Clamp(cfg.CrossfadeSeconds, 0, 8);
        CrossfadeValue.Text = cfg.CrossfadeSeconds == 0 ? "Off" : $"{cfg.CrossfadeSeconds}s";

        SoundCloudBtn.IsChecked = true; // works with no keys

        StartEngine(); // VLC loads in the background so the window opens instantly
        ApplyEqualizer();

        seekDebounce.Tick += async (_, _) => { seekDebounce.Stop(); await Safe(() => activeSp?.SeekAsync((int)(Seek.Value * 1000)) ?? Task.CompletedTask); };
        volDebounce.Tick += async (_, _) => { volDebounce.Stop(); await Safe(() => activeSp?.VolumeAsync((int)(Volume.Value * 100)) ?? Task.CompletedTask); };
        settingsSaveDebounce.Tick += (_, _) => { settingsSaveDebounce.Stop(); cfg.Save(); };

        timer.Tick += async (_, _) =>
        {
            if (activeSp != null) { await RemoteTickAsync(activeSp); return; }
            if (engine == null) return;
            long len = engine.LengthMs > 0 ? engine.LengthMs : fallbackMs;
            if (len <= 0) return;
            long pos = Math.Max(0, engine.TimeMs);
            if (cfg.Autoplay && cfg.CrossfadeSeconds > 0 && !crossfadeAdvanceStarted && List.SelectedIndex >= 0 && len - pos <= cfg.CrossfadeSeconds * 1000L)
            {
                crossfadeAdvanceStarted = true;
                crossfadeTransitionPending = true;
                Step(1);
                return;
            }
            updating = true;
            Seek.Maximum = len / 1000.0;
            if (!Seek.IsMouseCaptureWithin) Seek.Value = pos / 1000.0;
            Cur.Text = Fmt(TimeSpan.FromMilliseconds(pos));
            Dur.Text = Fmt(TimeSpan.FromMilliseconds(len));
            updating = false;
        };
        timer.Start();

        PreviewKeyDown += (_, e) => { if (e.Key != Key.Escape) return; if (importOpen) ToggleImport(false); else if (settingsOpen) ToggleSettings(false); };
    }


    async Task CheckForUpdatesAsync()
    {
        try
        {
            updateManager ??= new UpdateManager(
                new GithubSource("https://github.com/p1kaczowyyy-alt/PulsePlayer-Releases", null, false));

            // Updates are available only to users running the Velopack-installed build.
            // A normal dotnet run / ZIP build is intentionally left untouched.
            if (!updateManager.IsInstalled) return;

            availableUpdate = await updateManager.CheckForUpdatesAsync();
            if (availableUpdate == null) return;

            UpdateButton.Content = $"Update {availableUpdate.TargetFullRelease.Version} · Install";
            UpdateButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("PulsePlayer update check: " + ex);
        }
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (updateManager == null || availableUpdate == null) return;

        UpdateButton.IsEnabled = false;
        UpdateButton.Content = "Downloading update…";
        try
        {
            await updateManager.DownloadUpdatesAsync(availableUpdate, progress =>
                Dispatcher.BeginInvoke(() => UpdateButton.Content = $"Downloading {progress}%…"));
            UpdateButton.Content = "Installing…";
            updateManager.ApplyUpdatesAndRestart(availableUpdate.TargetFullRelease);
        }
        catch (Exception ex)
        {
            UpdateButton.IsEnabled = true;
            UpdateButton.Content = "Update available · Retry";
            MessageBox.Show("PulsePlayer couldn't install the update.\n\n" + ex.Message,
                "PulsePlayer update", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
        int dark = 1, round = 2, acrylic = 3;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);    // immersive dark mode
        DwmSetWindowAttribute(hwnd, 33, ref round, 4);   // rounded window corners
        DwmSetWindowAttribute(hwnd, 38, ref acrylic, 4); // acrylic backdrop (Windows 11 22H2+)
    }

    bool closing;
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!closing)
        {
            e.Cancel = true; // play the exit animation first, then close for real
            closing = true;
            Anim(Root, OpacityProperty, 0, 240);
            Anim(Ambient, OpacityProperty, 0, 240);
            Anim(Overlay, OpacityProperty, 0, 240);
            Anim(RootScale, ScaleTransform.ScaleXProperty, .95, 260);
            Anim(RootScale, ScaleTransform.ScaleYProperty, .95, 260);
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
            t.Tick += (_, _) => { t.Stop(); Close(); };
            t.Start();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        // XAML startup can fail before named controls (such as Volume) are initialized.
        if (Volume != null) cfg.Volume = Volume.Value;
        settingsSaveDebounce.Stop();
        cfg.Save();
        discordPresence.Dispose();
        base.OnClosed(e);
        Environment.Exit(0); // make sure no background audio/web processes keep PulsePlayer alive
    }

    static string Fmt(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    async Task Safe(Func<Task> action)
    {
        try { await action(); } catch (Exception ex) { Status.Text = ex.Message; }
    }

    void StartEngine()
    {
        var eng = new AudioEngine(Dispatcher, Volume.Value);
        eng.SetNormalizeVolume(cfg.NormalizeVolume);
        eng.Ended += () =>
        {
            if (activeSp != null || engine?.IsCrossfading == true || crossfadeAdvanceStarted) return;
            if ((DateTime.UtcNow - playStart).TotalSeconds < 3) { Status.Text = "Couldn't play this track. Try another one."; SetPlaying(false); return; }
            if (cfg.Autoplay) Step(1); else SetPlaying(false);
        };
        eng.Failed += msg => { Status.Text = msg; SetPlaying(false); };
        engine = eng;
    }

    // ---- animation helpers ----
    static void Anim(IAnimatable target, DependencyProperty prop, double to, int ms = 350, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (done != null) a.Completed += (_, _) => done();
        target.BeginAnimation(prop, a);
    }

    static void Fade(UIElement el, double from, double to, int ms)
        => el.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    async Task AnimateResultsAsync()
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        for (int i = 0; i < Math.Min(List.Items.Count, 14); i++)
        {
            if (List.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem c) continue;
            var tt = new TranslateTransform(0, 18);
            c.RenderTransform = tt;
            var begin = TimeSpan.FromMilliseconds(i * 45);
            c.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { BeginTime = begin, EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(420)) { BeginTime = begin, EasingFunction = ease });
        }
    }

    // ---- smooth wheel scrolling for the song list ----
    ScrollViewer? listScroll;
    double scrollTarget;
    bool scrolling;

    static ScrollViewer? FindScroll(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is ScrollViewer sv) return sv;
            var r = FindScroll(c);
            if (r != null) return r;
        }
        return null;
    }

    void List_PreviewMouseWheel(object s, MouseWheelEventArgs e)
    {
        listScroll ??= FindScroll(List);
        if (listScroll == null) return;
        e.Handled = true;
        if (!scrolling) scrollTarget = listScroll.VerticalOffset;
        scrollTarget = Math.Clamp(scrollTarget - e.Delta * 0.9, 0, listScroll.ScrollableHeight);
        if (!scrolling) { scrolling = true; CompositionTarget.Rendering += ScrollStep; }
    }

    void ScrollStep(object? s, EventArgs e)
    {
        var sv = listScroll!;
        double diff = scrollTarget - sv.VerticalOffset;
        if (Math.Abs(diff) < 0.5)
        {
            sv.ScrollToVerticalOffset(scrollTarget);
            CompositionTarget.Rendering -= ScrollStep;
            scrolling = false;
            return;
        }
        sv.ScrollToVerticalOffset(sv.VerticalOffset + diff * 0.18);
    }

    // ---- Spotify progress: poll the API about every 1.5s and interpolate in between ----
    async Task RemoteTickAsync(Spotify sp)
    {
        var now = DateTime.UtcNow;
        if (!polling && (now - lastPoll).TotalMilliseconds > 1500)
        {
            polling = true; lastPoll = now;
            try
            {
                if (await sp.StateAsync() is { } st && (st.Uri == nowPlaying?.OpenUri || (DateTime.UtcNow - playStart).TotalSeconds > 3))
                {
                    rPlaying = st.Playing; rProgress = st.Progress; rDuration = st.Duration; rStamp = DateTime.UtcNow;
                    SetPlaying(st.Playing);
                }
            }
            catch (Exception ex) { Status.Text = ex.Message; }
            polling = false;
        }
        if (rDuration <= 0) return;
        int pos = rPlaying ? Math.Min(rProgress + (int)(DateTime.UtcNow - rStamp).TotalMilliseconds, rDuration) : rProgress;
        updating = true;
        Seek.Maximum = rDuration / 1000.0;
        if (!Seek.IsMouseCaptureWithin) Seek.Value = pos / 1000.0;
        Cur.Text = Fmt(TimeSpan.FromMilliseconds(pos));
        Dur.Text = Fmt(TimeSpan.FromMilliseconds(rDuration));
        updating = false;
        if (rPlaying && pos >= rDuration - 1500 && !advanced) { advanced = true; if (cfg.Autoplay) Step(1); }
    }

    // ---- search ----
    void Provider_Checked(object s, RoutedEventArgs e)
    {
        if (s is RadioButton { Tag: string name } && providers.TryGetValue(name, out var p)) provider = p;
        if (SearchBox.Text.Length > 0) _ = SearchAsync();
    }

    void Search_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) _ = SearchAsync(); }

    async Task SearchAsync()
    {
        if (provider == null || string.IsNullOrWhiteSpace(SearchBox.Text)) return;

        // Ignore stale searches: a slow response must never replace newer results.
        searchCts?.Cancel();
        searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        searchCts = cts;
        int requestId = ++searchRequestId;
        var selectedProvider = provider;
        var query = SearchBox.Text.Trim();

        Status.Text = selectedProvider is Spotify { SignedIn: false }
            ? "Approve PulsePlayer in your browser to connect Spotify…"
            : "Searching…";
        try
        {
            await Task.Delay(250, cts.Token);
            var results = await selectedProvider.SearchAsync(query);
            if (cts.IsCancellationRequested || requestId != searchRequestId || selectedProvider != provider) return;
            List.ItemsSource = results;
            Status.Text = results.Count == 0 ? "No results. Try different words." : "";
            _ = AnimateResultsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (requestId == searchRequestId) Status.Text = "Search failed: " + ex.Message;
        }
    }

    void List_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is Track t) _ = PlayAsync(t);
        else if (List.SelectedItem is PlaylistEntry p)
        {
            currentPlaylist = p;
            List.ItemsSource = p.Tracks.ToList();
            List.SelectedIndex = -1;
            Status.Text = $"{p.Icon}  {p.Title} — {p.Tracks.Count} songs";
            _ = AnimateResultsAsync();
        }
    }

    void List_PreviewMouseLeftButtonDown(object s, MouseButtonEventArgs e)
        => dragStartPoint = e.GetPosition(List);

    void List_PreviewMouseMove(object s, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(List);
        if (Math.Abs(p.X - dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (List.SelectedItem is Track track)
            DragDrop.DoDragDrop(List, track, DragDropEffects.Copy);
    }

    static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T found) return found;
            child = VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    void List_DragOver(object s, DragEventArgs e)
    {
        var item = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject ?? List);
        e.Effects = e.Data.GetDataPresent(typeof(Track)) &&
            (item?.DataContext is PlaylistEntry || currentPlaylist != null)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void List_Drop(object s, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(Track))) return;
        var item = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject ?? List);
        var playlist = item?.DataContext as PlaylistEntry ?? currentPlaylist;
        if (playlist == null || e.Data.GetData(typeof(Track)) is not Track track) return;
        if (playlist.Tracks.Any(t => t.Id == track.Id && t.Source == track.Source))
        {
            Status.Text = "That song is already in this playlist.";
            return;
        }
        playlist.Tracks.Add(track);
        SavePlaylists();
        Status.Text = $"Added “{track.Title}” to {playlist.Title}.";
    }

    // Match Spotify metadata to a genuine YouTube Music result. Be deliberately strict:
    // never silently substitute a remix, cover, or another artist with a similar title.
    static string NormalizeTrackMatch(string value)
        => Regex.Replace(value.ToLowerInvariant(), @"[^a-z0-9]+", "");

    async Task<Track?> FindYouTubeMatchForSpotifyAsync(Track spotifyTrack)
    {
        // Spotify playlist metadata does not contain a playable stream. Cache the strict
        // YouTube Music match so the same song is not searched again on every replay.
        if (spotifyMatchCache.TryGetValue(spotifyTrack.Id, out var cached))
            return cached;

        var yt = providers["YouTube Music"];
        var query = $"{spotifyTrack.Title} {spotifyTrack.Artist}";
        var candidates = await yt.SearchAsync(query);
        var wantedTitle = NormalizeTrackMatch(spotifyTrack.Title);
        var wantedArtist = NormalizeTrackMatch(spotifyTrack.Artist.Split(',', ';')[0]);
        if (wantedTitle.Length < 2 || wantedArtist.Length < 2) return null;

        var match = candidates
            .Where(candidate => NormalizeTrackMatch(candidate.Title) == wantedTitle)
            .Where(candidate =>
            {
                var artist = NormalizeTrackMatch(candidate.Artist);
                return artist.Contains(wantedArtist) || wantedArtist.Contains(artist);
            })
            .Where(candidate => spotifyTrack.DurationMs <= 0 || candidate.DurationMs <= 0 ||
                Math.Abs(candidate.DurationMs - spotifyTrack.DurationMs) <= Math.Max(12000, spotifyTrack.DurationMs / 12))
            .OrderBy(candidate => spotifyTrack.DurationMs > 0 && candidate.DurationMs > 0
                ? Math.Abs(candidate.DurationMs - spotifyTrack.DurationMs) : 0)
            .FirstOrDefault();

        if (match != null)
        {
            spotifyMatchCache[spotifyTrack.Id] = match;
            SaveSpotifyMatchCache();
        }
        return match;
    }

    // ---- playback ----
    async Task PlayAsync(Track t)
    {
        // Each selection owns one request. Stop current audio immediately and prevent
        // older, slower lookups/downloads from starting after a newer selection.
        int requestId = ++playRequestId;
        bool keepCrossfade = crossfadeTransitionPending;
        crossfadeTransitionPending = false;
        if (!keepCrossfade) engine?.Stop();
        crossfadeAdvanceStarted = false;
        SetPlaying(false);

        nowPlaying = t; advanced = false;
        fallbackMs = t.DurationMs;
        updating = true; Seek.Maximum = 1; Seek.Value = 0; Cur.Text = "0:00"; Dur.Text = t.DurationMs > 0 ? Fmt(TimeSpan.FromMilliseconds(t.DurationMs)) : "0:00"; updating = false;
        TitleText.Text = t.Title;
        ArtistText.Text = t.Artist;
        LyricsText.Text = "Loading lyrics…";
        if (lyricsVisible) _ = LoadLyricsAsync(t);
        Fade(TitleText, 0, 1, 450); Fade(ArtistText, 0, 1, 600); Fade(ArtBox, .25, 1, 550);
        if (t.Art != null)
        {
            var img = new BitmapImage(new Uri(t.Art));
            ArtBrush.ImageSource = img;
            Glow.Source = img;
            Fade(Glow, 0, .6, 1000);
        }
        else { ArtBrush.ImageSource = null; Glow.Source = null; }
        try
        {
            Status.Text = "";
            if (activeSp != null) { var old = activeSp; activeSp = null; await Safe(old.PauseAsync); }
            if (requestId != playRequestId) return;

            Track playbackTrack = t;
            if (t.Source == "Spotify")
            {
                Status.Text = "Finding the exact version on YouTube Music…";
                var match = await FindYouTubeMatchForSpotifyAsync(t);
                if (requestId != playRequestId) return;
                if (match == null)
                {
                    crossfadeAdvanceStarted = false;
                    Status.Text = "Nie znaleziono pewnego dopasowania na YouTube Music. Nie odtworzono podobnego remixu ani coveru.";
                    SetPlaying(false);
                    return;
                }
                playbackTrack = match;
            }

            Status.Text = "Loading…";
            var url = await providers[playbackTrack.Source].ResolveAsync(playbackTrack);
            if (requestId != playRequestId) return;
            if (url == null) { crossfadeAdvanceStarted = false; Status.Text = "This track can't be streamed."; return; }
            // Crossfade only for automatic end-of-track transitions. Manual song changes start cleanly.
            engine!.Open(url, keepCrossfade ? cfg.CrossfadeSeconds * 1000 : 0);
            crossfadeAdvanceStarted = false;
            playStart = DateTime.UtcNow;
            SetPlaying(true);
            Status.Text = t.Source == "Spotify" ? $"Playing YouTube match: {playbackTrack.Title} — {playbackTrack.Artist}" : "";
        }
        catch (Exception ex)
        {
            if (requestId != playRequestId) return;
            crossfadeAdvanceStarted = false;
            Status.Text = ex.Message;
            SetPlaying(false);
        }
    }

    void SetPlaying(bool on)
    {
        playing = on;
        PlayBtn.Content = on ? "\uE769" : "\uE768";
        double scale = on ? 1.0 : 0.88; // cover art swells while playing, settles when paused
        Anim(ArtScale, ScaleTransform.ScaleXProperty, scale, 500);
        Anim(ArtScale, ScaleTransform.ScaleYProperty, scale, 500);
        if (nowPlaying != null && cfg.DiscordPresenceEnabled)
            discordPresence.Update(nowPlaying.Title, nowPlaying.Artist, !on);
        else if (!on)
            discordPresence.Clear();
    }

    async void PlayPause_Click(object s, RoutedEventArgs e)
    {
        if (List.SelectedItem == null) return;
        bool resume = !playing;
        SetPlaying(resume);
        if (activeSp != null)
        {
            rPlaying = resume; rStamp = DateTime.UtcNow; lastPoll = DateTime.UtcNow;
            var sp = activeSp;
            await Safe(() => resume ? sp.ResumeAsync() : sp.PauseAsync());
        }
        else engine?.SetPaused(!resume);
    }

    void Step(int d)
    {
        int n = List.Items.Count;
        if (n == 0) return;
        List.SelectedIndex = ((List.SelectedIndex + d) % n + n) % n;
    }
    void Next_Click(object s, RoutedEventArgs e) => Step(1);
    void Prev_Click(object s, RoutedEventArgs e) => Step(-1);

    void Seek_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updating) return;
        if (activeSp != null)
        {
            rProgress = (int)(e.NewValue * 1000); rStamp = DateTime.UtcNow; lastPoll = DateTime.UtcNow;
            seekDebounce.Stop(); seekDebounce.Start();
        }
        else if (engine != null) engine.TimeMs = (long)(e.NewValue * 1000);
    }

    void Volume_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (engine != null) engine.Volume = e.NewValue;
        if (activeSp != null) { volDebounce.Stop(); volDebounce.Start(); }
    }

    Slider[] GetEqSliders() => new[] { Eq60, Eq170, Eq310, Eq600, Eq1k, Eq3k, Eq6k, Eq12k, Eq14k, Eq16k };

    void ApplyEqualizer()
    {
        var bands = GetEqSliders().Select(slider => slider.Value).ToArray();
        cfg.EqualizerBands = bands;
        cfg.BassBoost = BassBoostToggle.IsChecked == true;
        engine?.SetEqualizer(bands, cfg.BassBoost);
        ScheduleSettingsSave();
    }

    void ScheduleSettingsSave()
    {
        settingsSaveDebounce.Stop();
        settingsSaveDebounce.Start();
    }

    void Eq_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (engine == null || !IsLoaded) return;
        ApplyEqualizer();
    }

    void NormalizeVolume_Click(object s, RoutedEventArgs e)
    {
        cfg.NormalizeVolume = NormalizeVolumeToggle.IsChecked == true;
        engine?.SetNormalizeVolume(cfg.NormalizeVolume);
        ScheduleSettingsSave();
        Status.Text = cfg.NormalizeVolume
            ? "Volume normalization enabled for newly started tracks."
            : "Volume normalization disabled.";
    }

    void BassBoost_Click(object s, RoutedEventArgs e) => ApplyEqualizer();

    void Crossfade_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || CrossfadeValue == null) return;
        cfg.CrossfadeSeconds = (int)Math.Round(e.NewValue);
        CrossfadeValue.Text = cfg.CrossfadeSeconds == 0 ? "Off" : $"{cfg.CrossfadeSeconds}s";
        ScheduleSettingsSave();
    }

    void EqReset_Click(object s, RoutedEventArgs e)
    {
        foreach (var slider in GetEqSliders()) slider.Value = 0;
        BassBoostToggle.IsChecked = false;
        ApplyEqualizer();
    }

    void TitleBar_MouseLeftButtonDown(object s, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    static Dictionary<string, Track> LoadSpotifyMatchCache()
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Track>>(File.ReadAllText(SpotifyMatchCacheFile))
                ?? new(StringComparer.Ordinal);
        }
        catch { return new(StringComparer.Ordinal); }
    }

    void SaveSpotifyMatchCache()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SpotifyMatchCacheFile)!);
            File.WriteAllText(SpotifyMatchCacheFile, JsonSerializer.Serialize(spotifyMatchCache));
        }
        catch (Exception ex) { Status.Text = "Spotify cache save failed: " + ex.Message; }
    }

    static List<Track> LoadLibrary()
    {
        try { return JsonSerializer.Deserialize<List<Track>>(File.ReadAllText(LibraryFile)) ?? new(); }
        catch { return new(); }
    }

    static List<PlaylistEntry> LoadPlaylists()
    {
        try { return JsonSerializer.Deserialize<List<PlaylistEntry>>(File.ReadAllText(PlaylistsFile)) ?? new(); }
        catch { return new(); }
    }

    void SaveLibrary()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryFile)!);
            File.WriteAllText(LibraryFile, JsonSerializer.Serialize(library));
        }
        catch (Exception ex) { Status.Text = "Library save failed: " + ex.Message; }
    }

    void SavePlaylists()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PlaylistsFile)!);
            File.WriteAllText(PlaylistsFile, JsonSerializer.Serialize(playlists));
        }
        catch (Exception ex) { Status.Text = "Playlist save failed: " + ex.Message; }
    }

    void Library_Click(object s, RoutedEventArgs e)
    {
        currentPlaylist = null;
        var playlistTracks = playlists.SelectMany(p => p.Tracks).Select(t => t.Source + "|" + t.Id).ToHashSet();
        var standalone = library.Where(t => !playlistTracks.Contains(t.Source + "|" + t.Id)).ToList();
        List.ItemsSource = playlists.Cast<object>().Concat(standalone).ToList();
        List.SelectedIndex = -1;
        Status.Text = playlists.Count == 0 && standalone.Count == 0 ? "Your library is empty. Save a song or import a playlist." : $"{playlists.Count} playlist(s) · {standalone.Count} saved song(s)";
        _ = AnimateResultsAsync();
    }

    void CreatePlaylist_Click(object s, RoutedEventArgs e)
    {
        var details = AskPlaylistDetails();
        if (details == null || string.IsNullOrWhiteSpace(details.Value.Title)) return;
        playlists.Add(new PlaylistEntry(details.Value.Title, new List<Track>(), null, details.Value.Icon));
        SavePlaylists();
        Library_Click(s, e);
        Status.Text = $"Created empty playlist “{details.Value.Title}”. Drag songs onto it to add them.";
    }

    (string Title, string Icon)? AskPlaylistDetails()
    {
        var dialog = new Window
        {
            Title = "Create playlist", Width = 380, Height = 220, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(32, 32, 44)), Foreground = Brushes.White
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Playlist name", Margin = new Thickness(0, 0, 0, 6) });
        var input = new TextBox { Text = "My playlist", Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(input);
        panel.Children.Add(new TextBlock { Text = "Playlist icon", Margin = new Thickness(0, 0, 0, 6) });
        var icons = new ComboBox { ItemsSource = new[] { "♫", "♥", "★", "🎧", "🔥", "🌙", "🎮", "⚡", "☁", "🎵" }, SelectedIndex = 0, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(icons);
        var create = new Button { Content = "Create empty playlist", Width = 170, Padding = new Thickness(10, 5, 10, 5), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        create.Click += (_, _) => dialog.DialogResult = true;
        panel.Children.Add(create);
        dialog.Content = panel;
        input.SelectAll(); input.Focus();
        return dialog.ShowDialog() == true ? (input.Text.Trim(), icons.SelectedItem?.ToString() ?? "♫") : null;
    }

    void List_PreviewMouseRightButtonDown(object s, MouseButtonEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(List, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (item?.DataContext is not PlaylistEntry playlist) return;

        var menu = new ContextMenu
        {
            DataContext = playlist,
            PlacementTarget = item,
            Placement = PlacementMode.MousePoint
        };

        var changeIcon = new MenuItem { Header = "Change playlist icon...", DataContext = playlist };
        changeIcon.Click += PlaylistContextChangeIcon_Click;

        var delete = new MenuItem { Header = "Delete playlist", DataContext = playlist };
        delete.Click += PlaylistContextDelete_Click;

        menu.Items.Add(changeIcon);
        menu.Items.Add(delete);
        item.ContextMenu = menu;
        menu.IsOpen = true;
        e.Handled = true;
    }

    void PlaylistContextDelete_Click(object s, RoutedEventArgs e)
    {
        if ((s as MenuItem)?.DataContext is not PlaylistEntry playlist) return;
        var name = playlist.Title;
        if (MessageBox.Show(this, $"Delete playlist “{name}”?", "PulsePlayer", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        playlists.Remove(playlist);
        if (currentPlaylist == playlist) currentPlaylist = null;
        SavePlaylists();
        Library_Click(s, e);
        Status.Text = $"Deleted playlist “{name}”.";
    }

    void PlaylistContextChangeIcon_Click(object s, RoutedEventArgs e)
    {
        if ((s as MenuItem)?.DataContext is not PlaylistEntry playlist) return;
        currentPlaylist = playlist;
        ChangePlaylistIcon_Click(s, e);
    }

    void ChangePlaylistIcon_Click(object s, RoutedEventArgs e)
    {
        if (currentPlaylist == null) { Status.Text = "Open a playlist first, then choose Icon."; return; }
        var playlistName = currentPlaylist.Title;
        var icons = new[] { "♫", "♥", "★", "🎧", "🔥", "🌙", "🎮", "⚡", "☁", "🎵" };
        var dialog = new Window { Title = "Playlist icon", Width = 280, Height = 130, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(32, 32, 44)), Foreground = Brushes.White };
        var panel = new StackPanel { Margin = new Thickness(18) };
        var choice = new ComboBox { ItemsSource = icons, SelectedItem = currentPlaylist.Icon, Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(choice);
        var save = new Button { Content = "Save icon", Width = 100, HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        save.Click += (_, _) => dialog.DialogResult = true;
        panel.Children.Add(save);
        dialog.Content = panel;
        if (dialog.ShowDialog() == true)
        {
            currentPlaylist.Icon = choice.SelectedItem?.ToString() ?? "♫";
            SavePlaylists();
            Library_Click(s, e);
            Status.Text = $"Updated icon for “{playlistName}”.";
        }
    }

    async Task LoadLyricsAsync(Track t)
    {
        try
        {
            string url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(t.Title) +
                "&artist_name=" + Uri.EscapeDataString(t.Artist) +
                (t.DurationMs > 0 ? "&duration=" + (t.DurationMs / 1000) : "");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("PulsePlayer/1.0");
            using var res = await LyricsHttp.SendAsync(req);
            if (!res.IsSuccessStatusCode) { LyricsText.Text = "Lyrics not found for this track."; return; }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            string? lyrics = doc.RootElement.TryGetProperty("plainLyrics", out var p) ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(lyrics) && doc.RootElement.TryGetProperty("syncedLyrics", out var synced))
                lyrics = Regex.Replace(synced.GetString() ?? "", @"\[\d{2}:\d{2}(?:\.\d{2,3})?\]", "");
            if (nowPlaying != t) return;
            LyricsText.Text = string.IsNullOrWhiteSpace(lyrics) ? "Lyrics not found for this track." : lyrics;
        }
        catch { LyricsText.Text = "Couldn't load lyrics. Check your internet connection."; }
    }

    async void Lyrics_Click(object s, RoutedEventArgs e)
    {
        lyricsVisible = !lyricsVisible;
        LyricsPanel.Visibility = lyricsVisible ? Visibility.Visible : Visibility.Collapsed;
        LyricsButton.Content = lyricsVisible ? "Hide lyrics" : "Show lyrics";
        ArtBox.Width = ArtBox.Height = lyricsVisible ? 190 : 280;
        if (lyricsVisible && nowPlaying != null) await LoadLyricsAsync(nowPlaying);
    }

    void SaveCurrent_Click(object s, RoutedEventArgs e)
    {
        if (nowPlaying == null) { Status.Text = "Play a song first."; return; }
        if (library.Any(t => t.Id == nowPlaying.Id && t.Source == nowPlaying.Source))
        { Status.Text = "Already in your library."; return; }
        library.Add(nowPlaying);
        SaveLibrary();
        Status.Text = "Added to your library.";
    }

    // ---- import ----
    void ShowTracks(List<Track> tracks, string message)
    {
        List.ItemsSource = tracks;
        Status.Text = message;
        listScroll?.ScrollToTop();
        _ = AnimateResultsAsync();
    }

    void Import_Click(object s, RoutedEventArgs e) => ToggleImport(true);
    void ImportDim_Click(object s, MouseButtonEventArgs e) => ToggleImport(false);
    void Import_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) ImportGo_Click(s, e); }

    void ToggleImport(bool open)
    {
        importOpen = open;
        if (open)
        {
            ImportOverlay.Visibility = Visibility.Visible;
            ImportStatus.Text = "";
            Anim(ImportCard, OpacityProperty, 1, 300);
            Anim(ImportScale, ScaleTransform.ScaleXProperty, 1, 380);
            Anim(ImportScale, ScaleTransform.ScaleYProperty, 1, 380);
            ImportBox.Focus();
        }
        else
        {
            Anim(ImportCard, OpacityProperty, 0, 200);
            Anim(ImportScale, ScaleTransform.ScaleXProperty, .94, 220);
            Anim(ImportScale, ScaleTransform.ScaleYProperty, .94, 220, () => { if (!importOpen) ImportOverlay.Visibility = Visibility.Collapsed; });
        }
    }

    void ImportFiles_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Audio files|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.ogg;*.opus;*.wma|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var tracks = dlg.FileNames.Select(LocalFiles.ToTrack).ToList();
        ShowTracks(tracks, $"Imported {tracks.Count} file{(tracks.Count == 1 ? "" : "s")}");
        ToggleImport(false);
    }

    async void ImportGo_Click(object s, RoutedEventArgs e)
    {
        var link = ImportBox.Text.Trim();
        if (link.Length == 0) return;
        ImportGo.IsEnabled = false;
        ImportStatus.Text = "Importing…";
        try
        {
            List<Track> tracks;
            bool spotifyPlaylist = false;
            string? spotifyPlaylistTitle = null;
            if (link.Contains("spotify", StringComparison.OrdinalIgnoreCase))
            {
                var playlistId = Spotify.ExtractPlaylistId(link);
                if (playlistId == null) throw new Exception("Couldn't find a playlist in that Spotify link. Paste the full public playlist URL.");
                ImportStatus.Text = "Reading tracks from Spotify's public playlist embed…";
                var publicPlaylist = await Spotify.PublicEmbedPlaylistAsync(playlistId);
                tracks = publicPlaylist.Tracks;
                spotifyPlaylist = true;
                spotifyPlaylistTitle = publicPlaylist.Title;
                ImportStatus.Text = $"Loaded {tracks.Count} tracks from Spotify.";
            }
            else if (Regex.IsMatch(link, "youtube\\.com|youtu\\.be|soundcloud\\.com", RegexOptions.IgnoreCase))
                tracks = await Importer.FromLinkAsync(link);
            else
                throw new Exception("Paste a link from YouTube, YouTube Music, SoundCloud or Spotify.");

            if (tracks.Count == 0) ImportStatus.Text = "Nothing found at that link.";
            else
            {
                bool youtubePlaylist = Regex.IsMatch(link, @"[?&]list=|youtube\.com/playlist", RegexOptions.IgnoreCase) && tracks.Count > 0;
                if (youtubePlaylist || spotifyPlaylist)
                {
                    string playlistName = youtubePlaylist
                        ? await Importer.PlaylistTitleAsync(link) ?? "YouTube playlist"
                        : spotifyPlaylistTitle ?? "Spotify playlist";
                    playlists.RemoveAll(p => p.SourceUrl == link);
                    playlists.Add(new PlaylistEntry(playlistName, tracks, link, youtubePlaylist ? "▶" : "♫"));
                    SavePlaylists();
                    Library_Click(s, e);
                    Status.Text = $"Imported playlist “{playlistName}” with {tracks.Count} songs.";
                }
                else ShowTracks(tracks, $"Imported {tracks.Count} song{(tracks.Count == 1 ? "" : "s")}");
                ImportBox.Text = "";
                ToggleImport(false);
            }
        }
        catch (Exception ex) { ImportStatus.Text = ex.Message; }
        ImportGo.IsEnabled = true;
    }

    // ---- settings sheet ----
    void Settings_Click(object s, RoutedEventArgs e) => ToggleSettings(!settingsOpen);
    void CloseSettings_Click(object s, RoutedEventArgs e) => ToggleSettings(false);
    void Dim_Click(object s, MouseButtonEventArgs e) => ToggleSettings(false);

    async void ToggleSettings(bool open)
    {
        settingsOpen = open;
        if (open)
        {
            Overlay.Visibility = Visibility.Visible;
            Anim(Dim, OpacityProperty, 1, 300);
            Anim(Sheet, OpacityProperty, 1, 350);
            Anim(SheetScale, ScaleTransform.ScaleXProperty, 1, 450);
            Anim(SheetScale, ScaleTransform.ScaleYProperty, 1, 450);
            await RefreshAccountsAsync();
        }
        else
        {
            Anim(Dim, OpacityProperty, 0, 250);
            Anim(Sheet, OpacityProperty, 0, 250);
            Anim(SheetScale, ScaleTransform.ScaleXProperty, .94, 280);
            Anim(SheetScale, ScaleTransform.ScaleYProperty, .94, 280, () => { if (!settingsOpen) Overlay.Visibility = Visibility.Collapsed; });
        }
    }

    void SetAvatar(string? url, string initial)
    {
        AvatarInitial.Text = initial;
        if (url != null)
        {
            try { AvatarBrush.ImageSource = new BitmapImage(new Uri(url)); AvatarInitial.Visibility = Visibility.Collapsed; return; }
            catch { }
        }
        AvatarBrush.ImageSource = null;
        AvatarInitial.Visibility = Visibility.Visible;
    }

    async Task RefreshAccountsAsync()
    {
        SoundCloudDetail.Text = "Work out of the box. No sign-in or keys needed.";

        if (spotify == null || !spotify.Enabled)
        {
            SpotifyName.Text = "Spotify";
            SpotifyDetail.Text = "Add SPOTIFY_CLIENT_ID to config.json to turn it on.";
            SpotifyAction.Visibility = Visibility.Collapsed;
            SetAvatar(null, "S");
            return;
        }
        SpotifyAction.Visibility = Visibility.Visible;
        if (!spotify.SignedIn)
        {
            SpotifyName.Text = "Not connected";
            SpotifyDetail.Text = "Connect your Premium account to play full tracks.";
            SpotifyAction.Content = "Connect";
            SetAvatar(null, "S");
            return;
        }

        SpotifyAction.Content = "Sign out";
        SpotifyName.Text = "Loading…";
        SpotifyDetail.Text = "";
        try
        {
            var pr = await spotify.ProfileAsync();
            if (pr == null)
            {
                SpotifyName.Text = "Connected";
                SpotifyDetail.Text = "Couldn't load your profile. Sign out and connect again.";
                SetAvatar(null, "S");
                return;
            }
            SpotifyName.Text = pr.Name;
            string plan = pr.Plan switch
            {
                "premium" => "Spotify Premium",
                null => "Connected",
                _ => "Free plan. Playback needs Premium"
            };
            SpotifyDetail.Text = pr.Country != null ? $"{plan} ({pr.Country})" : plan;
            SetAvatar(pr.Image, pr.Name.Length > 0 ? pr.Name[..1].ToUpper() : "S");
        }
        catch (Exception ex) { SpotifyName.Text = "Connected"; SpotifyDetail.Text = ex.Message; }
    }

    async void SpotifyAction_Click(object s, RoutedEventArgs e)
    {
        if (spotify == null) return;
        if (spotify.SignedIn)
        {
            if (activeSp != null) { await Safe(spotify.PauseAsync); activeSp = null; SetPlaying(false); }
            spotify.SignOut();
            await RefreshAccountsAsync();
            return;
        }
        SpotifyAction.IsEnabled = false;
        SpotifyDetail.Text = "Approve PulsePlayer in your browser…";
        try { await spotify.ConnectAsync(); }
        catch (Exception ex) { SpotifyDetail.Text = ex.Message; SpotifyAction.IsEnabled = true; return; }
        SpotifyAction.IsEnabled = true;
        await RefreshAccountsAsync();
    }

    void Setting_Click(object s, RoutedEventArgs e)
    {
        if (s is not ToggleButton { Tag: string key } tb) return;
        bool on = tb.IsChecked == true;
        switch (key)
        {
            case "Autoplay": cfg.Autoplay = on; break;
            case "Launch": cfg.LaunchSpotify = on; Spotify.AutoLaunch = on; break;
            case "Volume": cfg.RememberVolume = on; break;
            case "Glow": cfg.AmbientGlow = on; Anim(Ambient, OpacityProperty, on ? 1 : 0, 600); break;
            case "DiscordPresence":
                cfg.DiscordPresenceEnabled = on;
                if (on)
                {
                    try
                    {
                        discordPresence.Start(cfg.DiscordApplicationId);
                        if (nowPlaying != null) discordPresence.Update(nowPlaying.Title, nowPlaying.Artist, !playing);
                        DiscordPresenceDetail.Text = "Connected. Your current track will appear in Discord.";
                    }
                    catch (Exception ex)
                    {
                        cfg.DiscordPresenceEnabled = false;
                        DiscordPresenceToggle.IsChecked = false;
                        discordPresence.Stop();
                        DiscordPresenceDetail.Text = ex.Message;
                    }
                }
                else
                {
                    discordPresence.Stop();
                    DiscordPresenceDetail.Text = "Discord Rich Presence is turned off.";
                }
                break;
        }
        cfg.Save();
    }

    void DiscordAppId_TextChanged(object s, TextChangedEventArgs e)
    {
        if (DiscordAppIdBox == null) return;
        cfg.DiscordApplicationId = DiscordAppIdBox.Text.Trim();
        cfg.Save();
    }

    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}
