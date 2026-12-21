namespace Audio_HD.Models;

/// <summary>
/// Estado honesto de disponibilidad de una capacidad de Audio HD.
/// </summary>
public enum CapabilityStatus
{
    Operative,
    Partial,
    NotConfigured,
    InDevelopment
}

/// <summary>
/// Contrato de capacidades reales para que la UI no prometa funciones inexistentes.
/// </summary>
public sealed record FeatureCapability(
    string Key,
    string DisplayName,
    CapabilityStatus Status,
    string Note);
