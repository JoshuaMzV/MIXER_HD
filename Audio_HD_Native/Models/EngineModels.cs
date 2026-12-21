using System;
using System.Collections.Generic;

namespace Audio_HD.Models;

/// <summary>
/// Secciones de navegación de la arquitectura modular SONDA / Audio_HD.
/// </summary>
public enum NavigationSection
{
    Home,
    Gaming,
    Voice,
    Mixer,
    Capture,
    Settings,
    // Alias de compatibilidad hacia las vistas heredadas mientras se migran
    Signal,
    Plot,
    Routes
}

/// <summary>
/// Estado explícito del modo de limpieza neuronal de micrófono (R41).
/// </summary>
public enum MicCleanState
{
    Standard,
    Loading,
    Max,
    Failed
}

/// <summary>
/// Representa un parámetro que distingue el valor pendiente (UI) del confirmado por el motor.
/// </summary>
public sealed record TrackedParameter<T>(T Pending, T Confirmed)
{
    public bool IsPending => !EqualityComparer<T>.Default.Equals(Pending, Confirmed);
}

/// <summary>
/// Salud y configuración confirmada de una ruta (juego o micrófono).
/// </summary>
public sealed record RouteStatusModel(
    bool Active,
    string InputName,
    string OutputName,
    string InputId,
    string OutputId,
    ulong Underruns,
    ulong HardGaps,
    ulong ConcealedEvents,
    float EngineP50Ms,
    float EngineP95Ms,
    float AlgoLatencyMs,
    float DspBlockMaxMs,
    uint? ReservePercentile,
    float ReserveMs,
    string DeviceState,
    string LastError,
    ulong DfnFallbackBlocks = 0,
    float DfnCpuPct = 0f)
{
    public static RouteStatusModel Empty { get; } = new(
        false, "", "", "", "", 0, 0, 0, 0f, 0f, 0f, 0f, null, 0f, "ok", "");

    public bool HasWarning => ConcealedEvents > 0 || DeviceState == "reopening";
    public bool HasError => HardGaps > 0 || Underruns > 0 || DeviceState == "missing" || !string.IsNullOrEmpty(LastError);
}

/// <summary>
/// Instantánea única y confirmada del estado completo del motor nativo C++.
/// </summary>
public sealed record ConfirmedEngineState(
    bool Connected,
    bool Running,
    string Preset,
    string LatencyMode,
    bool GameBypass,
    bool MicBypass,
    float GameTrimDb,
    float GameFootsteps,
    float MicTrimDb,
    float MicThresholdDb,
    float MicGateHoldMs,
    bool MicEqEnabled,
    float MicHighPassHz,
    float MicBodyDb,
    float MicPresenceDb,
    MicCleanState MicCleanState,
    string MicCleanError,
    float MicModeLatencyMs,
    float MicDfnCpuPct,
    uint PhysicalCpuCores,
    RouteStatusModel GameRoute,
    RouteStatusModel MicRoute,
    DateTime TimestampUtc,
    float GameBass = 0f,
    float GameClarity = 0f,
    float GameGunshots = 0f,
    float GameJumpscare = 0f)
{
    public static ConfirmedEngineState Disconnected { get; } = new(
        false, false, "competitive-fps", "stable", false, false,
        0f, 50f, 0f, -45f, 250f, true, 85f, 0f, 3f,
        MicCleanState.Standard, "", 23.0f, 0f, 0,
        RouteStatusModel.Empty, RouteStatusModel.Empty, DateTime.MinValue);
}

/// <summary>
/// Canal mostrado en Mixer; indica explícitamente si tiene ruta real independiente en el motor.
/// </summary>
public sealed record MixerChannelInfo(
    string Key,
    string Label,
    string Description,
    bool IsNativeEngineRoute,
    bool IsVolumeControlledByWindowsSession,
    bool IsAvailable,
    string AvailabilityNote);

/// <summary>
/// Definición única e inequívoca de un perfil del motor (ID interno, nombre visible y descripción).
/// </summary>
public sealed record PresetDefinition(string Id, string DisplayName, string Description);

/// <summary>
/// Preferencias persistentes de la interfaz (sin duplicar estado DSP).
/// </summary>
public sealed class UiSettingsModel
{
    public string LastSection { get; set; } = nameof(NavigationSection.Signal);
    public string GameInputId { get; set; } = "";
    public string GameOutputId { get; set; } = "";
    public string MicInputId { get; set; } = "";
    public string MicOutputId { get; set; } = "";
}
