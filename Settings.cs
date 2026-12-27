using System;
using System.IO;
using System.Text.Json;

namespace PulsePlayer;

class AppSettings
{
    public bool Autoplay { get; set; } = true;
    public bool LaunchSpotify { get; set; } = false;
    public bool AmbientGlow { get; set; } = false;
    public bool RememberVolume { get; set; } = true;
    public double Volume { get; set; } = 0.8;
    public double[] EqualizerBands { get; set; } = new double[10];
    public bool BassBoost { get; set; } = false;
    public bool NormalizeVolume { get; set; } = false;
    public bool DiscordPresenceEnabled { get; set; } = false;
    public string DiscordApplicationId { get; set; } = "";
    public int CrossfadeSeconds { get; set; } = 3;

    static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PulsePlayer", "settings.json");

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(File_)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            File.WriteAllText(File_, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}
