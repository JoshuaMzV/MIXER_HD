using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace Audio_HD.Services;

/// <summary>Un mensaje del chat, con el color de quien lo escribió ya legible sobre fondo oscuro.</summary>
public sealed record ChatLine(string Service, string Name, Brush Color, string Text);

/// <summary>Lee el chat público de Twitch y Kick. Solo lectura: no usa cuentas ni claves.</summary>
public sealed class LiveChat
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private CancellationTokenSource? _stop;

    /// <summary>Mensajes por mostrar. Los recoge la pantalla a su ritmo, aunque el chat vaya muy rápido.</summary>
    public ConcurrentQueue<ChatLine> Pending { get; } = new();
    public string TwitchState { get; private set; } = "";
    public string KickState { get; private set; } = "";

    /// <summary>Acepta el nombre del canal o su dirección completa. Vacío si no es válido.</summary>
    public static string Channel(string typed)
    {
        string name = typed.Trim().TrimEnd('/').Split('/')[^1].Split('?')[0].TrimStart('@', '#').ToLowerInvariant();
        return Regex.IsMatch(name, "^[a-z0-9_-]{1,40}$") ? name : "";
    }

    public void Start(string twitch, string kick)
    {
        Stop();
        var stop = _stop = new CancellationTokenSource();
        if (twitch != "") _ = Task.Run(() => KeepAsync("Twitch", s => TwitchState = s, (say, t) => TwitchAsync(twitch, say, t), stop.Token));
        if (kick != "") _ = Task.Run(() => KeepAsync("Kick", s => KickState = s, (say, t) => KickAsync(kick, say, t), stop.Token));
    }

    public void Stop()
    {
        _stop?.Cancel();
        _stop = null;
        Pending.Clear();
        TwitchState = KickState = "";
    }

    /// <summary>Mantiene la conexión: si se cae, vuelve a entrar esperando cada vez un poco más.</summary>
    private static async Task KeepAsync(string service, Action<string> say, Func<Action<string>, CancellationToken, Task> run, CancellationToken stop)
    {
        for (int fails = 0; !stop.IsCancellationRequested;)
        {
            void Tell(string state)
            {
                if (stop.IsCancellationRequested) return;
                if (state == "conectado") fails = 0;
                say($"{service} {state}");
            }
            Tell("conectando");
            try { await run(Tell, stop); Tell("reconectando"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (ArgumentException ex) { Tell(ex.Message); return; }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException or IndexOutOfRangeException)
            {
                Tell("sin conexión, reintentando");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 3 << Math.Min(fails++, 5))), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static Task SendAsync(ClientWebSocket ws, string text, CancellationToken stop) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, stop);

    private static async Task<string?> ReceiveAsync(ClientWebSocket ws, byte[] buffer, CancellationToken stop)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var part = await ws.ReceiveAsync(buffer.AsMemory(), stop);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            if (message.Length > 1 << 20) throw new IOException("Mensaje demasiado grande");
        }
    }

    // ---------------------------------------------------------------- Twitch

    private async Task TwitchAsync(string channel, Action<string> say, CancellationToken stop)
    {
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri("wss://irc-ws.chat.twitch.tv:443"), stop);
        await SendAsync(ws, "CAP REQ :twitch.tv/tags", stop);
        // Nombre de invitado: permite leer sin iniciar sesión.
        await SendAsync(ws, $"NICK justinfan{Random.Shared.Next(10000, 99999)}", stop);
        await SendAsync(ws, $"JOIN #{channel}", stop);
        var buffer = new byte[16384];
        while (await ReceiveAsync(ws, buffer, stop) is { } text)
            foreach (string line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("PING")) await SendAsync(ws, "PONG" + line[4..], stop);
                else if (line.Contains(" 366 ")) say("conectado");
                else if (ParseTwitch(line) is { } chat) Pending.Enqueue(chat);
            }
    }

    public static ChatLine? ParseTwitch(string line)
    {
        var m = Regex.Match(line, @"^@(\S*) :([^!\s]+)!\S+ PRIVMSG #\S+ :(.*)$");
        if (!m.Success) return null;
        string name = m.Groups[2].Value, color = "";
        foreach (string tag in m.Groups[1].Value.Split(';'))
        {
            if (tag.StartsWith("display-name=") && tag.Length > 13) name = tag[13..];
            else if (tag.StartsWith("color=")) color = tag[6..];
        }
        string text = m.Groups[3].Value;
        // "/me" llega envuelto en un marcador antiguo de IRC.
        if (text.StartsWith("\u0001ACTION ")) text = text[8..].TrimEnd('\u0001');
        return new ChatLine("Twitch", name, NameBrush(color, name), text);
    }

    // ---------------------------------------------------------------- Kick

    private async Task KickAsync(string channel, Action<string> say, CancellationToken stop)
    {
        long room, id;
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"https://kick.com/api/v2/channels/{channel}"))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Http.SendAsync(request, stop);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new ArgumentException("no encuentra ese canal");
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(stop));
            id = doc.RootElement.GetProperty("id").GetInt64();
            room = doc.RootElement.GetProperty("chatroom").GetProperty("id").GetInt64();
        }
        // Kick dice en cada momento a qué servidor conectarse, igual que a su propia página.
        string key, cluster;
        using (var request = new HttpRequestMessage(HttpMethod.Post, $"https://web.kick.com/api/v1/realtime/channels/{id}/chat/connection"))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            string body = JsonSerializer.Serialize(new { client = new { id = Guid.NewGuid().ToString(), type = "web" }, capabilities = new { accepted_providers = new[] { new { provider = "pusher" } } } });
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request, stop);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(stop));
            var server = doc.RootElement.GetProperty("data").GetProperty("connections")[0].GetProperty("credentials");
            key = server.GetProperty("app_key").GetString() ?? "";
            cluster = server.GetProperty("cluster").GetString() ?? "";
            if (!Regex.IsMatch(key, "^[A-Za-z0-9]+$") || !Regex.IsMatch(cluster, "^[a-z0-9-]+$")) throw new IOException("Respuesta inesperada de Kick");
        }
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"wss://ws-{cluster}.pusher.com/app/{key}?protocol=7&client=js&version=8.4.0&flash=false"), stop);
        await SendAsync(ws, JsonSerializer.Serialize(new { @event = "pusher:subscribe", data = new { auth = "", channel = $"chatrooms.{room}.v2" } }), stop);
        var buffer = new byte[16384];
        while (await ReceiveAsync(ws, buffer, stop) is { } text)
        {
            using var doc = JsonDocument.Parse(text);
            string kind = doc.RootElement.GetProperty("event").GetString() ?? "";
            if (kind == "pusher:ping") await SendAsync(ws, "{\"event\":\"pusher:pong\",\"data\":{}}", stop);
            else if (kind == "pusher_internal:subscription_succeeded") say("conectado");
            else if (kind.EndsWith("ChatMessageEvent") && ParseKick(doc.RootElement.GetProperty("data").GetString() ?? "") is { } chat) Pending.Enqueue(chat);
        }
    }

    public static ChatLine? ParseKick(string data)
    {
        using var doc = JsonDocument.Parse(data);
        var sender = doc.RootElement.GetProperty("sender");
        string name = sender.GetProperty("username").GetString() ?? "";
        string color = sender.TryGetProperty("identity", out var id) && id.TryGetProperty("color", out var c) ? c.GetString() ?? "" : "";
        string text = Regex.Replace(doc.RootElement.GetProperty("content").GetString() ?? "", @"\[emote:\d+:([^\]]*)\]", "$1");
        return new ChatLine("Kick", name, NameBrush(color, name), text);
    }

    private static readonly string[] Fallback = { "#E9B44C", "#7FC8A9", "#6CA6E0", "#D98BB5", "#B7A3E0" };

    /// <summary>Color elegido por la persona, aclarado si no se leería sobre el fondo.</summary>
    private static Brush NameBrush(string hex, string name)
    {
        if (!Regex.IsMatch(hex, "^#[0-9A-Fa-f]{6}$"))
        {
            int sum = 0;
            foreach (char ch in name) sum += ch;
            hex = Fallback[sum % Fallback.Length];
        }
        double r = int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber), g = int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber), b = int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber);
        double light = 0.299 * r + 0.587 * g + 0.114 * b;
        double mix = light < 150 ? (150 - light) / (255 - light) : 0;
        byte Up(double v) => (byte)(v + (255 - v) * mix);
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(Up(r), Up(g), Up(b)));
        brush.Freeze();
        return brush;
    }
}
