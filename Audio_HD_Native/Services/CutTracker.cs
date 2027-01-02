using System;
using System.Collections.Generic;
using System.IO;
using Audio_HD.Models;

namespace Audio_HD.Services;

/// <summary>
/// El motor cuenta los cortes desde que se inició la ruta. Aquí se separan los del último minuto,
/// para que la luz se recupere sola, y se anota cada uno con su hora en cuts.log.
/// </summary>
public sealed class CutTracker(string route)
{
    private readonly Queue<(DateTime When, int Count)> _recent = new();
    private ulong? _total;

    public RouteStatusModel Track(RouteStatusModel state, DateTime nowUtc)
    {
        // Al conectarse a un motor que ya corría no se sabe cuándo fueron los cortes anteriores.
        ulong before = _total ?? state.TotalCuts;
        if (state.TotalCuts > before)
        {
            int added = (int)Math.Min(state.TotalCuts - before, 1000);
            _recent.Enqueue((nowUtc, added));
            Log(state, added);
        }
        _total = state.TotalCuts;
        while (_recent.Count > 0 && nowUtc - _recent.Peek().When > TimeSpan.FromMinutes(1)) _recent.Dequeue();
        int sum = 0;
        foreach (var (_, count) in _recent) sum += count;
        return state with { RecentCuts = sum };
    }

    private void Log(RouteStatusModel s, int added)
    {
        try
        {
            string folder = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "AudioHD");
            string file = Path.Combine(folder, "cuts.log");
            if (File.Exists(file) && new FileInfo(file).Length > 200_000) File.Delete(file);
            File.AppendAllText(file, FormattableString.Invariant(
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {route} +{added} total={s.TotalCuts} p95={s.EngineP95Ms:0.0}ms bloque_max={s.DspBlockMaxMs:0.00}ms reserva={s.ReserveMs:0.0}ms dispositivo={s.DeviceState}{Environment.NewLine}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
