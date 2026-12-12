namespace Meitou.Diagnostics;

/// <summary>Coarse world-grid position, with X and Z represented as the two zone indices.</summary>
public readonly record struct DiagnosticZone(int X, int Y);

/// <summary>One role's observed zone and availability, without its name or exact coordinates.</summary>
public sealed record DiagnosticRoleZone(ulong Entity, string Availability, DiagnosticZone? Zone);

/// <summary>Role locations at a single monotonic timestamp inside a bandwidth window.</summary>
public sealed record DiagnosticRoleZones(long Time, DiagnosticRoleZone[] Roles, int OmittedRoles);

/// <summary>Encoded outgoing bytes for one replication component, optionally attributed to one zone.</summary>
public sealed record DiagnosticComponentTraffic(string Component, long Bytes, DiagnosticZone? Zone = null);

/// <summary>A measured server-side traffic interval. Only automatic captures carry an incident ID.</summary>
public sealed record DiagnosticBandwidthWindow(Guid Run, DiagnosticScope Scope, Guid? Incident, string? Trigger,
    DateTimeOffset EndedUtc, long Start, long End, long Frequency, decimal ThresholdKiBPerSecond, ulong SentBytes, ulong ReceivedBytes,
    long PublicationFrameBytes, DiagnosticComponentTraffic[] Components, DiagnosticComponentTraffic[] ByZone, DiagnosticRoleZones[] RoleZones)
{
    /// <summary>Measured interval duration, including publication-loop sampling jitter.</summary>
    public double DurationSeconds => (End - Start) / (double)Frequency;
    /// <summary>Average server egress and ingress rates for this recipient.</summary>
    public double SentKiBPerSecond => SentBytes / 1024d / DurationSeconds;
    public double ReceivedKiBPerSecond => ReceivedBytes / 1024d / DurationSeconds;
    public string Transport { get; init; } = "QUIC";
    /// <summary>Bytes with a known zone omitted after reaching the interval's attribution capacity.</summary>
    public long OmittedZoneBytes { get; init; }
}
