using System;
using DiscordRPC;

namespace PulsePlayer;

/// <summary>
/// Publishes the currently playing track to Discord using its local Rich Presence IPC.
/// This sends metadata only; audio remains inside PulsePlayer.
/// </summary>
sealed class DiscordPresenceService : IDisposable
{
    DiscordRpcClient? client;

    public void Start(string applicationId)
    {
        if (!ulong.TryParse(applicationId?.Trim(), out _))
            throw new InvalidOperationException("Enter a valid numeric Discord Application ID first.");

        Stop();
        var next = new DiscordRpcClient(applicationId.Trim());
        try
        {
            next.Initialize();
            client = next;
        }
        catch
        {
            next.Dispose();
            throw;
        }
    }

    public void Update(string title, string artist, bool paused = false)
    {
        if (client == null) return;
        try
        {
            client.SetPresence(new RichPresence
            {
                Details = Limit(title, 128),
                State = Limit(paused ? artist + " · Paused" : artist, 128)
            });
        }
        catch { }
    }

    public void Clear()
    {
        try { client?.ClearPresence(); } catch { }
    }

    public void Stop()
    {
        if (client == null) return;
        try { client.ClearPresence(); } catch { }
        try { client.Dispose(); } catch { }
        client = null;
    }

    static string Limit(string? value, int max)
    {
        value = string.IsNullOrWhiteSpace(value) ? "Unknown" : value.Trim();
        return value.Length <= max ? value : value[..max];
    }

    public void Dispose() => Stop();
}
