using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Audio_HD.Core.Engine;
using Audio_HD.Models;

namespace Audio_HD.Services;

/// <summary>Enciende, apaga y cambia los dispositivos de las rutas de juego y micrófono. Lo usan Rutas y Ajustes.</summary>
public sealed class RouteControl(IEngineService engine, SettingsService settings)
{
    public const string GameCable = "CABLE-A", ChatCable = "CABLE-B";

    public IReadOnlyList<EngineDeviceInfo> Capture { get; private set; } = [];
    public IReadOnlyList<EngineDeviceInfo> Render { get; private set; } = [];
    public IReadOnlyList<EngineDeviceInfo> Outputs => Render.Where(d => !IsCable(d.Name)).ToList();
    public IReadOnlyList<EngineDeviceInfo> Mics => Capture.Where(d => !IsCable(d.Name)).ToList();
    public ConfirmedEngineState State => engine.CurrentState;

    /// <summary>Salida predeterminada de Windows: la primera opción si el usuario no ha elegido otra.</summary>
    public Func<string> DefaultOutput { get; set; } = () => "";

    public static bool IsCable(string name) => name.StartsWith("CABLE", StringComparison.Ordinal);

    /// <summary>Por dónde se escribe en un cable: "CABLE-A Input" es una salida para los programas.</summary>
    public EngineDeviceInfo? CableInput(string cable) => Render.FirstOrDefault(d => d.Name.StartsWith(cable + " ", StringComparison.Ordinal));

    public async Task<bool> RefreshDevicesAsync()
    {
        var (ok, capture, render) = await engine.ListDevicesAsync();
        if (ok) (Capture, Render) = (capture, render);
        return ok;
    }

    private static EngineDeviceInfo? Pick(IEnumerable<EngineDeviceInfo> list, string activeId, string savedId, Func<EngineDeviceInfo, bool> fallback)
    {
        var all = list.ToList();
        return all.FirstOrDefault(d => d.Id == activeId) ?? all.FirstOrDefault(d => d.Id == savedId) ?? all.FirstOrDefault(fallback);
    }

    public EngineDeviceInfo? GameInput => Pick(Capture, State.GameRoute.InputId, settings.Load().GameInputId, d => d.Name.StartsWith(GameCable + " ", StringComparison.Ordinal));
    public EngineDeviceInfo? GameOutput => Pick(Render, State.GameRoute.OutputId, settings.Load().GameOutputId, d => d.Name == DefaultOutput() && !IsCable(d.Name))
        ?? Outputs.FirstOrDefault();
    public EngineDeviceInfo? MicInput => Pick(Capture, State.MicRoute.InputId, settings.Load().MicInputId, d => !IsCable(d.Name));
    public EngineDeviceInfo? MicOutput => Pick(Render, State.MicRoute.OutputId, settings.Load().MicOutputId, d => d.Name.StartsWith("CABLE ", StringComparison.Ordinal));

    /// <summary>Enciende la ruta, o la reinicia con otros dispositivos. Devuelve el error, o vacío si salió bien.</summary>
    public async Task<string> StartAsync(string route, EngineDeviceInfo? input = null, EngineDeviceInfo? output = null)
    {
        if (Render.Count == 0 && !await RefreshDevicesAsync()) return "El motor de audio no responde.";
        bool game = route == "game";
        input ??= game ? GameInput : MicInput;
        output ??= game ? GameOutput : MicOutput;
        if (input == null) return game ? "No encuentro CABLE-A. Instala VB-CABLE A+B para separar el juego." : "No encuentro ningún micrófono.";
        if (output == null) return game ? "No encuentro tus audífonos." : "No encuentro CABLE. Instala VB-CABLE para enviar tu voz limpia.";
        var (ok, error) = await engine.StartRouteAsync(route, input.Name, output.Name, input.Id, output.Id, State.Preset);
        if (!ok) return "No se pudo encender: " + (string.IsNullOrEmpty(error) ? "el motor no respondió." : error);
        Save(game, input, output);
        return "";
    }

    public async Task<string> StopAsync(string route) => await engine.StopRouteAsync(route) ? "" : "El motor de audio no responde.";

    /// <summary>Cambia un dispositivo. Con la ruta apagada solo lo recuerda.</summary>
    public async Task<string> ChooseAsync(string route, EngineDeviceInfo? input, EngineDeviceInfo? output)
    {
        bool game = route == "game";
        if ((game ? State.GameRoute : State.MicRoute).Active) return await StartAsync(route, input, output);
        Save(game, input, output);
        return "";
    }

    private void Save(bool game, EngineDeviceInfo? input, EngineDeviceInfo? output)
    {
        var ui = settings.Load();
        if (game) (ui.GameInputId, ui.GameOutputId) = (input?.Id ?? ui.GameInputId, output?.Id ?? ui.GameOutputId);
        else (ui.MicInputId, ui.MicOutputId) = (input?.Id ?? ui.MicInputId, output?.Id ?? ui.MicOutputId);
        settings.Save(ui);
    }
}
