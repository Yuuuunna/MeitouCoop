using System.Globalization;

namespace Meitou.Localisation;

/// <summary>
/// What kind of structured text node a <see cref="LocText"/> represents.
/// </summary>
public enum LocTextKind : byte
{
    Plain,
    Msg,
    Raw,
    Join,
    Record,
    Int,
    Float,
}

/// <summary>
/// Structured localisable text emitted by the simulation and resolved on the client using the client's active
/// <see cref="Loc"/> catalog and <see cref="ShownText"/> / game database records.
/// </summary>
public sealed record LocText(
    LocTextKind Kind,
    string Key,
    IReadOnlyList<LocText>? Args = null,
    string? Context = null,
    string? Fallback = null)
{
    public const int MaxDepth = 8;
    public const int MaxNodes = 64;
    public const int MaxArgs = 32;
    public const int MaxKeyLength = 4096;
    public const int MaxContextLength = 256;
    public const string UnexploredField = "unexplored name";
    public const string DisplayNameField = "display name";

    public static LocText Plain(string text) => new(LocTextKind.Plain, text);

    public static LocText Tr(string msgid) => new(LocTextKind.Msg, msgid);

    public static LocText Tr(string msgid, params LocText[] args) =>
        new(LocTextKind.Msg, msgid, args.Length > 0 ? args : null);

    public static LocText TrIn(string context, string msgid) =>
        new(LocTextKind.Msg, msgid, Context: context);

    public static LocText TrIn(string context, string msgid, params LocText[] args) =>
        new(LocTextKind.Msg, msgid, args.Length > 0 ? args : null, context);

    public static LocText Raw(string pattern, params LocText[] args) =>
        new(LocTextKind.Raw, pattern, args.Length > 0 ? args : null);

    public static LocText Join(string separator, IReadOnlyList<LocText> parts) =>
        new(LocTextKind.Join, separator, parts.Count > 0 ? parts : null);

    public static LocText Record(string id, string fallback, string? field = null) =>
        new(LocTextKind.Record, id, Context: field, Fallback: fallback);

    public static LocText Int(long value) =>
        new(LocTextKind.Int, value.ToString(CultureInfo.InvariantCulture));

    public static LocText Float(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "Value must be finite.");
        return new(LocTextKind.Float, value.ToString("R", CultureInfo.InvariantCulture));
    }

    public bool Equals(LocText? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Kind != other.Kind) return false;
        if (!string.Equals(Key, other.Key, StringComparison.Ordinal)) return false;
        if (!string.Equals(Context, other.Context, StringComparison.Ordinal)) return false;
        if (!string.Equals(Fallback, other.Fallback, StringComparison.Ordinal)) return false;
        return ArgsEqual(Args, other.Args);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Key, StringComparer.Ordinal);
        hash.Add(Context, StringComparer.Ordinal);
        hash.Add(Fallback, StringComparer.Ordinal);
        if (Args is { Count: > 0 } args)
            for (int i = 0; i < args.Count; i++) hash.Add(args[i]);
        return hash.ToHashCode();
    }

    static bool ArgsEqual(IReadOnlyList<LocText>? a, IReadOnlyList<LocText>? b)
    {
        int countA = a?.Count ?? 0, countB = b?.Count ?? 0;
        if (countA != countB) return false;
        for (int i = 0; i < countA; i++)
            if (!Equals(a![i], b![i])) return false;
        return true;
    }

    /// <summary>
    /// Checks structural bounds, enum validity, string lengths and numeric payloads.
    /// </summary>
    public static bool IsValid(LocText? text)
    {
        int nodes = 0;
        return text is not null && ValidNode(text, 0, ref nodes);
    }

    static bool ValidNode(LocText node, int depth, ref int nodes)
    {
        if (depth > MaxDepth || ++nodes > MaxNodes || !Enum.IsDefined(node.Kind)) return false;
        if (node.Key is null || node.Key.Length > MaxKeyLength) return false;
        if (node.Context is { Length: > MaxContextLength } || node.Fallback is { Length: > MaxKeyLength }) return false;
        if (!ValidNumber(node)) return false;
        if (node.Args is null) return true;
        if (node.Args.Count > MaxArgs) return false;

        for (int i = 0; i < node.Args.Count; i++)
        {
            if (node.Args[i] is not { } child || !ValidNode(child, depth + 1, ref nodes)) return false;
        }
        return true;
    }

    static bool ValidNumber(LocText node) => node.Kind switch
    {
        LocTextKind.Int => long.TryParse(node.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        LocTextKind.Float => double.TryParse(node.Key, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d),
        _ => true,
    };

    /// <summary>
    /// Renders this structured text in the active <see cref="Loc"/> language, optionally resolving game records via <paramref name="resolveRecord"/>.
    /// </summary>
    public string Render(Func<string, string?, string?>? resolveRecord = null) => RenderNode(resolveRecord, 0);

    string RenderNode(Func<string, string?, string?>? resolveRecord, int depth)
    {
        if (depth > MaxDepth) return Key ?? "";
        return Kind switch
        {
            LocTextKind.Plain or LocTextKind.Int or LocTextKind.Float => Key,
            LocTextKind.Record => RenderRecord(resolveRecord),
            LocTextKind.Msg => RenderMsg(resolveRecord, depth),
            LocTextKind.Raw => Args is { Count: > 0 } ? Loc.Format(Key, RenderArgs(Args, resolveRecord, depth + 1)) : Key,
            LocTextKind.Join => RenderJoin(resolveRecord, depth),
            _ => Key,
        };
    }

    string RenderRecord(Func<string, string?, string?>? resolveRecord)
    {
        if (resolveRecord?.Invoke(Key, Context) is { Length: > 0 } resolved) return resolved;
        if (string.IsNullOrEmpty(Key)) return Fallback ?? "";
        string field = Context == "unexplored" ? UnexploredField : Context == DisplayNameField ? DisplayNameField : ShownText.RecordName;
        return ShownText.Record(Key, Fallback ?? Key, field: field);
    }

    string RenderMsg(Func<string, string?, string?>? resolveRecord, int depth)
    {
        string pattern = string.IsNullOrEmpty(Context) ? Loc.Tr(Key) : Loc.TrIn(Context, Key);
        return Args is { Count: > 0 } ? Loc.Format(pattern, RenderArgs(Args, resolveRecord, depth + 1)) : pattern;
    }

    string RenderJoin(Func<string, string?, string?>? resolveRecord, int depth)
    {
        if (Args is not { Count: > 0 } args) return "";
        var parts = new string[args.Count];
        for (int i = 0; i < args.Count; i++) parts[i] = args[i].RenderNode(resolveRecord, depth + 1);
        return string.Join(Key, parts);
    }

    static object?[] RenderArgs(IReadOnlyList<LocText> args, Func<string, string?, string?>? resolveRecord, int depth)
    {
        var values = new object?[args.Count];
        for (int i = 0; i < args.Count; i++) values[i] = args[i].RenderArg(resolveRecord, depth);
        return values;
    }

    object? RenderArg(Func<string, string?, string?>? resolveRecord, int depth) => Kind switch
    {
        LocTextKind.Int when long.TryParse(Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) => n,
        LocTextKind.Float when double.TryParse(Key, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) => d,
        _ => RenderNode(resolveRecord, depth),
    };
}
