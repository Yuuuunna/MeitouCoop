using System.Text.Json.Serialization;

namespace Meitou;

/// <summary>
/// One published snapshot reported by the dedicated server's local checkpoint catalogue.
/// </summary>
public sealed record ServerCheckpointInfo(Guid Id, DateTimeOffset SavedAt, bool IsCurrent);

/// <summary>
/// JSON contract for the server catalogue command and the Native AOT launcher.
/// </summary>
[JsonSerializable(typeof(ServerCheckpointInfo[]))]
public sealed partial class ServerCheckpointJson : JsonSerializerContext;
