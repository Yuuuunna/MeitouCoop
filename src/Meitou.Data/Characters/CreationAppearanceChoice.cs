using Meitou.Data.Fcs;
using System.Security.Cryptography;
using System.Text;

namespace Meitou.Data.Characters;

public sealed record CreationSlider(EditorTab Tab, EditorControlKind Kind, string Label, int Value);
public sealed record CreationPicker(EditorControlKind Kind, string? Record);
public sealed record CreationAppearanceChoice(string Race, bool Female, IReadOnlyList<CreationSlider> Sliders, IReadOnlyList<CreationPicker> Pickers);
public sealed record CreationEditorControl(EditorTab Tab, EditorControlKind Kind, string Label, int Min, int Max, int Value);
public sealed record CreationEditorOption(string? Record, string Label);
public sealed record CreationEditorPicker(EditorControlKind Kind, string? Selected, CreationEditorOption[] Options);
public sealed record CreationEditorView(string Race, bool Female, bool CanChangeGender, string[] AllowedRaces,
    CreationEditorControl[] Controls, CreationEditorPicker[] Pickers)
{
    /// <summary>
    /// The ordered stance IDs must match before an ordinal from a remote snapshot is used.
    /// </summary>
    public string? StanceSchema { get; init; }
}

/// <summary>Only editor controls are accepted. All record keys and bounds come from server content.</summary>
public static class CreationAppearanceEditing
{
    /// <summary>
    /// Reconstructs an editable appearance from the authority's race, gender and control values.
    /// </summary>
    public static FcsRecord ToRecord(GameDatabase db, string installRoot, CreationEditorView view)
    {
        var record = new FcsRecord { Type = (int)FcsRecordType.CharacterAppearance };
        record.References["race"] = [new(view.Race, 0, 0, 0)];
        record.Bools["sex female"] = view.Female;
        var choice = new CreationAppearanceChoice(view.Race, view.Female,
            view.Controls.Select(c => new CreationSlider(c.Tab, c.Kind, c.Label, c.Value)).ToArray(),
            view.Pickers.Select(p => new CreationPicker(p.Kind, p.Selected)).ToArray());
        return Apply(db, installRoot, record, choice, 1);
    }

    /// <summary>
    /// Reconstructs a remote surgery preview only if the local controls agree with the server.
    /// </summary>
    public static FcsRecord SurgeryPreview(GameDatabase db, string installRoot, CreationEditorView view)
    {
        var record = new FcsRecord { Type = (int)FcsRecordType.CharacterAppearance };
        record.References["race"] = [new(view.Race, 0, 0, 0)];
        record.Bools["sex female"] = view.Female;
        var local = Describe(db, installRoot, record);
        if (local is null || local.Race != view.Race || local.StanceSchema != view.StanceSchema || local.Controls.Length != view.Controls.Length
            || !local.Controls.Select(c => (c.Tab, c.Kind, c.Label, c.Min, c.Max)).ToHashSet()
                .SetEquals(view.Controls.Select(c => (c.Tab, c.Kind, c.Label, c.Min, c.Max)))
            || local.Pickers.Length != view.Pickers.Length
            || view.Pickers.Any(p => !local.Pickers.Any(q => q.Kind == p.Kind
                && q.Options.Select(o => o.Record).SequenceEqual(p.Options.Select(o => o.Record)))))
            throw new InvalidDataException("Surgery editor content does not match.");
        return ToRecord(db, installRoot, view with
        {
            Controls = view.Controls.Select(c => c with { Value = Math.Clamp(c.Value, c.Min, c.Max) }).ToArray()
        });
    }

    public static CreationEditorView? Describe(GameDatabase db, string installRoot, FcsRecord original)
    {
        var draft = new CharacterDraft(db, installRoot, original, "");
        if (draft.Limits is null) return null;
        var controls = Enum.GetValues<EditorTab>().SelectMany(tab => draft.Controls(tab).Where(c => !c.IsPicker)
            .Select(c => new CreationEditorControl(tab, c.Kind, c.Label, c.Min, c.Max, draft.Value(c)))).ToArray();
        var pickers = Enum.GetValues<EditorTab>().SelectMany(draft.Controls).Where(c => c.IsPicker).Select(c => c.Kind).Distinct().Select(kind =>
        {
            var choices = draft.Options(kind);
            return new CreationEditorPicker(kind, choices.ElementAtOrDefault(draft.OptionIndex(kind))?.StringId,
                choices.Select(r => new CreationEditorOption(r?.StringId, r?.Name ?? "None")).ToArray());
        }).ToArray();
        return new(draft.Race.StringId, draft.Female, !draft.Race.GetBool("single gender"),
            PlayableRaces.Of(db).SelectMany(g => g.Races).Select(r => r.StringId).Prepend(draft.Race.StringId).Distinct(StringComparer.Ordinal).ToArray(), controls, pickers)
        {
            StanceSchema = draft.IdleStances.Count == 0 ? null : Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\0", draft.IdleStances))))
        };
    }

    public static FcsRecord Apply(GameDatabase db, string installRoot, FcsRecord original, CreationAppearanceChoice choice, int seed)
        => ApplyControls(db, installRoot, original, choice, seed, sanitize: true);

    /// <summary>
    /// Applies only changed, server-validated surgery controls to the current original.
    /// </summary>
    public static FcsRecord ApplySurgery(GameDatabase db, string installRoot, FcsRecord original, CreationAppearanceChoice choice, int seed)
        => choice.Sliders.Count == 0 && choice.Pickers.Count == 0
            ? original
            : ApplyControls(db, installRoot, original, choice, seed, sanitize: false);

    /// <summary>
    /// Validates control identities, limits, and picker choices before applying them.
    /// </summary>
    static FcsRecord ApplyControls(GameDatabase db, string installRoot, FcsRecord original, CreationAppearanceChoice choice, int seed, bool sanitize)
    {
        var race = db.Find(choice.Race);
        if (race is not { Type: FcsRecordType.Race } || choice.Female && race.GetBool("single gender"))
            throw new InvalidDataException("Invalid creation race/gender.");
        var draft = new CharacterDraft(db, installRoot, original, "");
        draft.SetRace(race, seed); draft.SetFemale(choice.Female, seed);
        if (draft.Limits is null) throw new InvalidDataException("Creation editor limits are unavailable.");
        var sliders = new HashSet<(EditorTab, EditorControlKind, string)>();
        foreach (var value in choice.Sliders)
        {
            if (!Enum.IsDefined(value.Tab) || !Enum.IsDefined(value.Kind) || !sliders.Add((value.Tab, value.Kind, value.Label)))
                throw new InvalidDataException("Invalid or duplicate creation control.");
            var control = draft.Controls(value.Tab).SingleOrDefault(c => !c.IsPicker && c.Kind == value.Kind && c.Label == value.Label);
            if (control is null || value.Value < control.Min || value.Value > control.Max)
                throw new InvalidDataException("Creation control is unavailable or outside its limits.");
            draft.Set(control, value.Value);
        }
        var pickers = new HashSet<EditorControlKind>();
        foreach (var value in choice.Pickers)
        {
            if (value.Kind is not (EditorControlKind.Head or EditorControlKind.HairStyle or EditorControlKind.Beard) || !pickers.Add(value.Kind) ||
                choice.Female && value.Kind == EditorControlKind.Beard && !string.IsNullOrEmpty(value.Record))
                throw new InvalidDataException("Invalid creation picker.");
            var options = draft.Options(value.Kind);
            int index = options.ToList().FindIndex(r => (r?.StringId ?? "") == (value.Record ?? ""));
            if (index < 0) throw new InvalidDataException("Creation picker option is not allowed for this race.");
            draft.SetOption(value.Kind, index);
        }
        return sanitize ? CharacterDraft.Sanitize(db, installRoot, draft.Record, race) : draft.Record;
    }
}
