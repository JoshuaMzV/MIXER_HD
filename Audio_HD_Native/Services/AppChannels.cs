using System;
using System.Collections.Generic;
using System.Linq;
using Audio_HD.Core.AudioSession;

namespace Audio_HD.Services;

/// <summary>Decide a qué canal del mixer pertenece cada programa. Lo que elige el usuario manda sobre las listas.</summary>
public sealed class AppChannels
{
    private static readonly HashSet<string> Music = ["spotify", "applemusic", "itunes", "tidal", "deezer", "qobuz", "amazon music",
        "youtube music", "youtube-music", "youtube-music-desktop-app", "ytmdesktop", "pear-desktop", "cider", "plexamp", "feishin", "nuclear",
        "strawberry", "clementine", "dopamine", "harmonoid", "microsoft.media.player", "wmplayer", "foobar2000", "musicbee", "aimp", "winamp", "vlc"];
    private static readonly HashSet<string> Browser = ["chrome", "chromium", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "zen",
        "librewolf", "waterfox", "floorp", "thorium", "freetube"];
    private static readonly HashSet<string> Chat = ["discord", "discordptb", "discordcanary", "gravecord", "vesktop", "legcord", "equibop", "webcord", "armcord", "dorion", "teamspeak3", "ts3client_win64", "ms-teams", "teams", "skype", "zoom"];

    private volatile Dictionary<string, string> _chosen = [];

    public void Load(Dictionary<string, string>? chosen) => _chosen = new(chosen ?? []);

    /// <summary>Canal que toca sin contar la elección del usuario.</summary>
    public static string Automatic(string process) =>
        // Orchard reparte su trabajo en varios procesos: orchard, orchard-widevine-host…
        Music.Contains(process) || process == "orchard" || process.StartsWith("orchard-", StringComparison.Ordinal) ? "music"
        : Browser.Contains(process) ? "browser"
        : Chat.Contains(process) ? "chat" : "system";

    public string Of(string process) => _chosen.TryGetValue(process, out var channel) ? channel : Automatic(process);

    public bool Belongs(CachedSessionTrack s, string channel)
    {
        string own = Of(s.ProcessName);
        // Enviado al juego, pero ya no pasa por ese cable: vuelve a su canal de siempre.
        if (own == "game" && !s.DeviceName.StartsWith("CABLE-A", StringComparison.Ordinal)) own = Automatic(s.ProcessName);
        if (own != channel) return false;
        // Lo que entra a un cable es el juego o el chat: ya tiene su propio canal.
        return channel != "system" || !s.ProcessName.StartsWith("audiohd", StringComparison.Ordinal) &&
            !s.ProcessName.StartsWith("audio_hd", StringComparison.Ordinal) && !s.DeviceName.StartsWith("CABLE", StringComparison.Ordinal);
    }

    public IEnumerable<CachedSessionTrack> Pick(IEnumerable<CachedSessionTrack> sessions, string channel) => sessions.Where(s => Belongs(s, channel));
}
