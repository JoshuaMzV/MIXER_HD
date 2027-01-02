using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Audio_HD.Services;

/// <summary>Servicio al que se puede transmitir. La clave se guarda cifrada para el usuario de Windows y nunca se registra.</summary>
public sealed class StreamService
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; }
    public string Server { get; set; } = "";
    public string ProtectedKey { get; set; } = "";

    [JsonIgnore]
    public string Key
    {
        get
        {
            if (ProtectedKey == "") return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey), null, DataProtectionScope.CurrentUser)); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { return ""; }
        }
        set => ProtectedKey = value == "" ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }
}

/// <summary>Datos fijos de cada servicio. Server vacío: lo escribe el usuario.</summary>
public sealed record StreamServiceInfo(string Id, string Name, string Server, bool ServerEditable, string KeyPage, int MaxKbps);

public sealed class StreamSettings
{
    public static readonly StreamServiceInfo[] Known =
    {
        new("twitch", "Twitch", "rtmps://ingest.global-contribute.live-video.net/app", false, "https://dashboard.twitch.tv/settings/stream", 6000),
        new("kick", "Kick", "rtmps://fa723fc1b171.global-contribute.live-video.net/app", true, "https://dashboard.kick.com/channel/stream", 8000),
        new("youtube", "YouTube", "rtmps://a.rtmps.youtube.com/live2", false, "https://www.youtube.com/live_dashboard", 0),
        new("custom", "Otro servicio (RTMP)", "", true, "", 0)
    };

    public int Quality { get; set; }
    public List<StreamService> Services { get; set; } = new();

    public StreamService Get(StreamServiceInfo info)
    {
        var s = Services.Find(x => x.Id == info.Id);
        if (s == null) Services.Add(s = new StreamService { Id = info.Id });
        if (!info.ServerEditable || s.Server == "") s.Server = info.Server;
        return s;
    }

    public static StreamSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<StreamSettings>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return new();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, true);
    }
}
