using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meitou.Content;

namespace Meitou.Networking;

/// <summary>Result of a server-side mod settings submission.</summary>
public enum DmSettingsResult { Snapshot, Saved, Denied, Stale, Invalid, StorageFailed }

/// <summary>Authoritative settings for the authenticated session, with an optional submission receipt.</summary>
public sealed record DmSettingsState(string ModId, ulong Revision, bool CanEdit, IReadOnlyDictionary<string, string> Values,
    Guid Query = default, DmSettingsResult Result = DmSettingsResult.Snapshot);

/// <summary>A settings-only patch against the revision shown to the DM.</summary>
public sealed record DmSettingsPatch(string ModId, Guid Query, ulong Revision, IReadOnlyDictionary<string, string> Values);

/// <summary>Bounded, per-mod messages on the authenticated control stream.</summary>
public static class DmSettingsProtocol
{
    /// <summary>Maximum number of settings per snapshot or patch.</summary>
    public const int MaximumSettings = 64;

    /// <summary>Keep messages well within a single control frame.</summary>
    const int MaximumBytes = 15 * 1024;

    /// <summary>Patch and state fields are mandatory except for the snapshot receipt fields.</summary>
    static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 4, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false
    };

    /// <summary>Creates a settings snapshot or receipt.</summary>
    public static WireFrame State(DmSettingsState state) => Encode(WireMessage.DmSettingsState, Check(state));

    /// <summary>Checks the whole snapshot with room for any revision and receipt.</summary>
    public static bool CanPublish(string modId, IReadOnlyDictionary<string, string> values)
    {
        var state = Check(new DmSettingsState(modId, ulong.MaxValue, false, values));
        return JsonSerializer.SerializeToUtf8Bytes(state, Json).Length <= MaximumBytes;
    }

    /// <summary>Creates a settings patch.</summary>
    public static WireFrame Patch(DmSettingsPatch patch) => Encode(WireMessage.DmSettingsPatch, Check(patch));

    /// <summary>Reads a state and freezes the values shared with the game thread.</summary>
    public static DmSettingsState ReadState(WireFrame frame)
    {
        var state = Check(Decode<DmSettingsState>(frame, WireMessage.DmSettingsState));
        return state with { Values = state.Values.ToFrozenDictionary(StringComparer.Ordinal) };
    }

    /// <summary>Reads a patch before the server checks permission and validates each setting.</summary>
    public static DmSettingsPatch ReadPatch(WireFrame frame) => Check(Decode<DmSettingsPatch>(frame, WireMessage.DmSettingsPatch));

    /// <summary>Validates snapshot and receipt identity.</summary>
    static DmSettingsState Check(DmSettingsState state)
    {
        bool snapshot = state.Result == DmSettingsResult.Snapshot;
        if (state.Revision == 0 || !Enum.IsDefined(state.Result) || snapshot != (state.Query == Guid.Empty))
            throw new InvalidDataException("Invalid DM settings state.");
        CheckValues(state.ModId, state.Values, allowEmpty: !snapshot);
        return state;
    }

    /// <summary>Validates the patch envelope.</summary>
    static DmSettingsPatch Check(DmSettingsPatch patch)
    {
        if (patch.Query == Guid.Empty || patch.Revision == 0) throw new InvalidDataException("Invalid DM settings patch.");
        CheckValues(patch.ModId, patch.Values, allowEmpty: false);
        return patch;
    }

    /// <summary>Rejects payloads outside the narrow settings schema.</summary>
    static void CheckValues(string modId, IReadOnlyDictionary<string, string> values, bool allowEmpty)
    {
        if (modId is null || !CodeModManifest.IsValidId(modId)) throw new InvalidDataException("Invalid DM settings mod ID.");
        if (values is null || values.Count > MaximumSettings || !allowEmpty && values.Count == 0)
            throw new InvalidDataException("Invalid DM settings count.");
        foreach (var (key, value) in values)
            if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || key.Any(char.IsControl) || value is null || value.Length > 4096)
                throw new InvalidDataException("Invalid DM settings field.");
    }

    /// <summary>Writes one bounded JSON DTO to the authenticated control stream.</summary>
    static WireFrame Encode<T>(WireMessage kind, T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("DM settings message exceeds its limit.");
        return new(kind, bytes);
    }

    /// <summary>Reads one bounded JSON DTO.</summary>
    static T Decode<T>(WireFrame frame, WireMessage kind) where T : class
    {
        if (frame.Kind != kind || frame.Payload.Length > MaximumBytes) throw new InvalidDataException("Invalid DM settings message.");
        try
        {
            return JsonSerializer.Deserialize<T>(frame.Payload.Span, Json) ?? throw new InvalidDataException("Empty DM settings message.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Malformed DM settings message.", error);
        }
    }
}
