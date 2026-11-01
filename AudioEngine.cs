using System;
using System.IO;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace PulsePlayer;

/// <summary>
/// Plays songs. Uses VLC when it is ready (plays any format) and falls back to Windows' built-in player
/// if VLC is still loading, fails to start, or doesn't produce sound. Problems are logged to %LocalAppData%\PulsePlayer\audio.log.
/// </summary>
class AudioEngine
{
    readonly Dispatcher ui;
    LibVLC? lib;
    LibVLCSharp.Shared.MediaPlayer? vlc;
    LibVLCSharp.Shared.MediaPlayer? vlcNext;
    DispatcherTimer? crossfadeTimer;
    DateTime crossfadeStarted;
    int crossfadeDurationMs;
    LibVLCSharp.Shared.MediaPlayer? crossfadeOld;
    LibVLCSharp.Shared.MediaPlayer? crossfadeNew;
    System.Windows.Media.MediaPlayer? wpf;
    bool vlcReady, usingVlc, paused;
    string? current;
    int openId;
    double volume;
    readonly float[] equalizerBands = new float[10];
    bool bassBoost;
    bool normalizeVolume;
    Equalizer? equalizer;

    public bool IsCrossfading => crossfadeOld != null;

    public event Action? Ended;
    public event Action<string>? Failed;

    public AudioEngine(Dispatcher ui, double volume)
    {
        this.ui = ui;
        this.volume = volume;
        Task.Run(() => // VLC can take a while to load the first time, so never block the window on it
        {
            try
            {
                Core.Initialize();
                var l = new LibVLC("--no-video", "--quiet");
                l.Log += (_, e) => { if (e.Level == LogLevel.Error) Log(e.Message); };
                var p = new LibVLCSharp.Shared.MediaPlayer(l);
                var p2 = new LibVLCSharp.Shared.MediaPlayer(l);
                p2.EndReached += (_, _) => ui.InvokeAsync(() => { if (usingVlc && ReferenceEquals(p2, vlc)) Ended?.Invoke(); });
                p.EndReached += (_, _) => ui.InvokeAsync(() => { if (usingVlc && ReferenceEquals(p, vlc)) Ended?.Invoke(); });
                p.EncounteredError += (_, _) => ui.InvokeAsync(() => { if (usingVlc) Fallback("VLC reported an error"); });
                ui.InvokeAsync(() =>
                {
                    lib = l; vlc = p; vlcNext = p2;
                    p.Volume = (int)Math.Round(this.volume * 100);
                    p2.Volume = 0;
                    vlcReady = true;
                    ApplyEqualizerToVlc();
                });
            }
            catch (Exception ex) { Log("VLC failed to start: " + ex); }
        });
    }

    static void Log(string msg)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulsePlayer");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "audio.log"), $"{DateTime.Now:HH:mm:ss} {msg}\n");
        }
        catch { }
    }

    public void Open(string pathOrUrl, int crossfadeMs = 0)
    {
        current = pathOrUrl;
        paused = false;
        int id = ++openId;
        if (vlcReady && vlc != null && vlcNext != null && lib != null)
        {
            var type = pathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? FromType.FromLocation : FromType.FromPath;
            using var media = new Media(lib, pathOrUrl, type);
            if (normalizeVolume) media.AddOption(":audio-filter=normvol");
            if (crossfadeMs > 0 && usingVlc && vlc.IsPlaying)
            {
                StopCrossfade();
                vlcNext.Stop();
                vlcNext.Volume = 0;
                if (!vlcNext.Play(media)) { Fallback("VLC refused to crossfade"); return; }
                BeginCrossfade(crossfadeMs);
                return;
            }
            StopCurrent();
            usingVlc = true;
            vlc.Volume = (int)Math.Round(volume * 100);
            if (!vlc.Play(media)) { Fallback("VLC refused to play"); return; }
            var t = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromSeconds(6) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                if (id == openId && usingVlc && !paused && vlc != null && !vlc.IsPlaying && vlc.Time <= 0) Fallback("VLC did not start playing");
            };
            t.Start();
        }
        else PlayWpf(pathOrUrl);
    }

    void BeginCrossfade(int durationMs)
    {
        crossfadeOld = vlc; crossfadeNew = vlcNext;
        crossfadeDurationMs = Math.Clamp(durationMs, 500, 8000);
        crossfadeStarted = DateTime.UtcNow;
        crossfadeTimer ??= new DispatcherTimer(DispatcherPriority.Render, ui) { Interval = TimeSpan.FromMilliseconds(40) };
        crossfadeTimer.Stop();
        crossfadeTimer.Tick -= CrossfadeTick;
        crossfadeTimer.Tick += CrossfadeTick;
        crossfadeTimer.Start();
    }

    void CrossfadeTick(object? sender, EventArgs e)
    {
        if (crossfadeOld == null || crossfadeNew == null) { StopCrossfade(); return; }
        double progress = Math.Clamp((DateTime.UtcNow - crossfadeStarted).TotalMilliseconds / crossfadeDurationMs, 0, 1);
        crossfadeOld.Volume = (int)Math.Round(volume * 100 * (1 - progress));
        crossfadeNew.Volume = (int)Math.Round(volume * 100 * progress);
        if (progress < 1) return;
        crossfadeTimer?.Stop();
        crossfadeOld.Stop();
        var old = crossfadeOld;
        vlc = crossfadeNew;
        vlcNext = old;
        vlc.Volume = (int)Math.Round(volume * 100);
        vlcNext.Volume = 0;
        crossfadeOld = crossfadeNew = null;
    }

    void StopCrossfade()
    {
        crossfadeTimer?.Stop();
        if (crossfadeOld != null && !ReferenceEquals(crossfadeOld, vlc)) try { crossfadeOld.Stop(); } catch { }
        if (crossfadeNew != null && !ReferenceEquals(crossfadeNew, vlc)) try { crossfadeNew.Stop(); } catch { }
        crossfadeOld = crossfadeNew = null;
    }

    void Fallback(string why)
    {
        Log("Using Windows player instead: " + why);
        StopCrossfade();
        try { vlc?.Stop(); vlcNext?.Stop(); } catch { }
        if (current != null) PlayWpf(current);
    }

    void PlayWpf(string path)
    {
        usingVlc = false;
        if (wpf == null)
        {
            wpf = new System.Windows.Media.MediaPlayer();
            wpf.MediaEnded += (_, _) => { if (!usingVlc) Ended?.Invoke(); };
            wpf.MediaFailed += (_, e) => { Log("Windows player failed: " + e.ErrorException.Message); Failed?.Invoke("Couldn't play this track: " + e.ErrorException.Message); };
        }
        wpf.Volume = volume;
        wpf.Open(new Uri(path));
        wpf.Play();
    }

    void StopCurrent()
    {
        StopCrossfade();
        try { vlc?.Stop(); vlcNext?.Stop(); } catch { }
        wpf?.Stop();
    }

    public void SetPaused(bool p)
    {
        paused = p;
        if (usingVlc) { vlc?.SetPause(p); if (crossfadeOld != null) crossfadeOld.SetPause(p); if (crossfadeNew != null) crossfadeNew.SetPause(p); }
        else if (p) wpf?.Pause();
        else wpf?.Play();
    }

    public void Stop() { openId++; paused = false; StopCurrent(); }

    public long TimeMs
    {
        get => usingVlc ? (vlc?.Time ?? 0) : (long)(wpf?.Position.TotalMilliseconds ?? 0);
        set
        {
            if (usingVlc) { if (vlc != null) vlc.Time = value; }
            else if (wpf != null) wpf.Position = TimeSpan.FromMilliseconds(value);
        }
    }

    public long LengthMs => usingVlc
        ? (vlc?.Length ?? 0)
        : (wpf != null && wpf.NaturalDuration.HasTimeSpan ? (long)wpf.NaturalDuration.TimeSpan.TotalMilliseconds : 0);

    public void SetNormalizeVolume(bool enabled) => normalizeVolume = enabled;

    public void SetEqualizer(double[] bands, bool enableBassBoost)
    {
        for (int i = 0; i < equalizerBands.Length; i++)
            equalizerBands[i] = (float)Math.Clamp(i < bands.Length ? bands[i] : 0, -12, 12);
        bassBoost = enableBassBoost;
        ApplyEqualizerToVlc();
    }

    void ApplyEqualizerToVlc()
    {
        if (vlc == null || !vlcReady) return;
        try
        {
            equalizer ??= new Equalizer();
            float maxGain = 0;
            for (uint i = 0; i < equalizerBands.Length; i++)
            {
                float gain = equalizerBands[i];
                if (bassBoost) gain += i switch { 0 => 4f, 1 => 3f, 2 => 1.5f, _ => 0f };
                gain = Math.Clamp(gain, -12f, 12f);
                equalizer.SetAmp(gain, i);
                maxGain = Math.Max(maxGain, gain);
            }
            equalizer.SetPreamp(-Math.Min(6f, maxGain * 0.5f));
            vlc.SetEqualizer(equalizer);
            vlcNext?.SetEqualizer(equalizer);
        }
        catch (Exception ex) { Log("Equalizer failed: " + ex.Message); }
    }

    public double Volume
    {
        set
        {
            volume = value;
            if (vlc != null) vlc.Volume = (int)Math.Round(value * 100);
            if (vlcNext != null && crossfadeOld == null) vlcNext.Volume = 0;
            if (wpf != null) wpf.Volume = value;
        }
    }
}
