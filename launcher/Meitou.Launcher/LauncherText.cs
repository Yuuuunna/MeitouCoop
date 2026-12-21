using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Meitou.Content;
using Meitou.Localisation;

namespace Meitou.Launcher;

/// <summary>
/// The launcher's own texts in the chosen language: Meitou's catalog for the locale code (<see cref="MeitouTranslations"/>: built in, plus
/// <c>locale/&lt;code&gt;/meitou.po</c> in the Kenshi folder), exact lookups of the English source strings.
/// </summary>
static class LauncherText
{
    /// <summary>
    /// Combo boxes whose items the layout writes as labels rather than dynamic data.
    /// </summary>
    static readonly HashSet<string> LabelCombos =
    [
        "RendererBox",
        "MetalBudgetBox",
        "ModSortBox",
        "ClientSourceBox",
        "JoinTransportBox",
        "ServerModeBox",
        "ServerTransportBox",
    ];

    static GettextCatalog s_catalog = GettextCatalog.Empty;
    static readonly Dictionary<string, string> Sources = new(StringComparer.Ordinal);

    /// <summary>
    /// The active locale code (<c>en_GB</c>, <c>zh_CN</c>, ...).
    /// </summary>
    public static string Code { get; private set; } = GameLanguage.DefaultCode;

    /// <summary>
    /// Loads <paramref name="code"/>'s catalog (none for English); <paramref name="install"/> is where the override file is looked for.
    /// </summary>
    public static void Use(string code, GameInstall? install)
    {
        Code = code;
        s_catalog = code == GameLanguage.DefaultCode ? GettextCatalog.Empty : MeitouTranslations.Load(code, LocaleFolder(install, code));
        foreach (var (english, translated) in s_catalog.Messages) Sources.TryAdd(translated, english);
    }

    /// <summary>
    /// <c>locale/&lt;code&gt;</c> of the Kenshi folder, where a <c>meitou.po</c> overrides the built-in texts; null without a folder.
    /// </summary>
    public static string? LocaleFolder(GameInstall? install, string code) => install is null ? null : Path.Combine(install.Root, "locale", code);

    /// <summary>
    /// The English source of <paramref name="text"/> when it is a translation, else <paramref name="text"/> itself.
    /// </summary>
    public static string Source(string text) => Sources.GetValueOrDefault(text, text);

    /// <summary>
    /// <paramref name="text"/> in the active language, or its English when it has no translation.
    /// </summary>
    public static string Translate(string text)
    {
        string english = Source(text);
        return s_catalog.Find(english) ?? english;
    }

    /// <summary>
    /// <see cref="Translate(string)"/> of a text with <c>{1}</c>, <c>{2}</c> placeholders.
    /// </summary>
    public static string Translate(string text, params object?[] args) => Loc.Format(Translate(text), args);

    /// <summary>
    /// A control whose text or items are data (a list, the release notes, the news, the newest save's name), not a label, or that is built
    /// in the current language whenever it is built (the Benchmark and Servers pages).
    /// </summary>
    static bool HoldsData(Control control) => control is ComboBox or ListBox
        or ContentControl { Name: "ReleaseNotes" } or StackPanel { Name: "NewsPanel" } or TextBlock { Name: "ContinueSaveText" }
        or TextBlock { Name: "ActiveIdentityText" } or TextBox { Name: "ServerConsoleOutputBox" }
        or TextBlock { Name: "MigrationReportText" or "ArchiveScheduleText" }
        or Benchmarks.BenchmarkPage or ServersPage;

    static void TranslateItems(ComboBox combo, IDictionary<Control, string> originals)
    {
        if (combo.Name is not { } name || !LabelCombos.Contains(name)) return;
        foreach (var item in combo.Items)
        {
            if (item is not ComboBoxItem { Content: string content } entry) continue;
            if (!originals.ContainsKey(entry)) originals[entry] = Source(content);
            entry.Content = Translate(originals[entry]);
        }
        combo.SelectionBoxItemTemplate = new FuncDataTemplate<string>((text, _) => new TextBlock { Text = Translate(text) });
    }

    /// <summary>
    /// Puts every label under <paramref name="root"/> in the active language.
    /// </summary>
    public static void TranslateTree(Control root, IDictionary<Control, string> originals)
    {
        HashSet<Control> seen = [];

        void Visit(Control control)
        {
            if (!seen.Add(control)) return;

            if (control is TextBox textBox && textBox.PlaceholderText is { } placeholder)
                textBox.PlaceholderText = Translate(placeholder);
            else if (control is ComboBox combo)
            {
                if (combo.PlaceholderText is { } hint) combo.PlaceholderText = Translate(hint);
                TranslateItems(combo, originals);
            }
            if (HoldsData(control)) return;
            if (control is TextBlock text && text.Text is { Length: > 0 } value)
            {
                if (!originals.ContainsKey(control)) originals[control] = Source(value);
                text.Text = Translate(originals[control]);
            }
            else if (control is Button button && button.Content is string content)
            {
                if (!originals.ContainsKey(control)) originals[control] = Source(content);
                button.Content = Translate(originals[control]);
            }
            if (ToolTip.GetTip(control) is string tip) ToolTip.SetTip(control, Translate(tip));
            foreach (var child in control.GetVisualChildren())
                if (child is Control nested) Visit(nested);
            foreach (var child in control.GetLogicalChildren())
                if (child is Control nested) Visit(nested);
        }
        Visit(root);
    }
}
