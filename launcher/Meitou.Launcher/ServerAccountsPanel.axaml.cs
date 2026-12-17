using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Meitou.Launcher;

/// <summary>
/// Manages multiple named <c>player.key</c> identities (<c>&lt;launcher-data&gt;/accounts/&lt;name&gt;.key</c>), displays the active <c>key_&lt;32-hex&gt;</c>
/// fingerprint, and copies it to the clipboard for server allowlists and Coop save migration bindings.
/// </summary>
public sealed partial class ServerAccountsPanel : UserControl
{
    LauncherConfig? _config;
    Action<string>? _status;
    Func<string, string, string, string, Task<bool>>? _confirm;
    bool _updating;

    /// <summary>
    /// Raised whenever the selected <see cref="PlayerAccountEntry"/> changes.
    /// </summary>
    public event Action<PlayerAccountEntry>? ActiveAccountChanged;

    /// <summary>
    /// Creates the accounts panel.
    /// </summary>
    public ServerAccountsPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// The currently selected player identity, or null before <see cref="Attach"/>.
    /// </summary>
    public PlayerAccountEntry? ActiveAccount => AccountBox.SelectedItem as PlayerAccountEntry;

    /// <summary>
    /// Connects the panel to the launcher's configuration, status bar, and confirmation overlay.
    /// </summary>
    public void Attach(
        LauncherConfig config,
        Action<string> status,
        Func<string, string, string, string, Task<bool>> confirm)
    {
        _config = config;
        _status = status;
        _confirm = confirm;
        RefreshAccounts(config.ActiveAccountName);
    }

    /// <summary>
    /// Reloads the <c>accounts/</c> folder and selects <paramref name="preferredName"/> (or the saved active account).
    /// </summary>
    public void RefreshAccounts(string? preferredName = null)
    {
        if (_config is null) return;

        var accounts = PlayerAccountStore.ListAccounts();
        string targetName = preferredName ?? _config.ActiveAccountName;
        var chosen = accounts.FirstOrDefault(a => string.Equals(a.Name, targetName, StringComparison.OrdinalIgnoreCase))
            ?? accounts[0];

        _updating = true;
        AccountBox.ItemsSource = accounts;
        AccountBox.SelectedItem = chosen;
        _updating = false;

        ApplySelectedAccount(chosen, saveConfig: !string.Equals(_config.ActiveAccountName, chosen.Name, StringComparison.Ordinal));
    }

    void AccountBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating || _config is null || AccountBox.SelectedItem is not PlayerAccountEntry selected)
            return;

        ApplySelectedAccount(selected, saveConfig: true);
        _status?.Invoke(LauncherText.Translate("Active player identity: {1} ({2}).", selected.Name, selected.Identity));
    }

    void ApplySelectedAccount(PlayerAccountEntry entry, bool saveConfig)
    {
        ActiveIdentityText.Text = entry.Identity;
        if (_config is not null && saveConfig)
        {
            _config.ActiveAccountName = entry.Name;
            _config.Save();
        }

        ActiveAccountChanged?.Invoke(entry);
    }

    async void CopyKey_Click(object? sender, RoutedEventArgs e)
    {
        if (ActiveAccount is not { } account) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetValueAsync(DataFormat.Text, account.Identity);
        _status?.Invoke(LauncherText.Translate("Copied player identity {1}.", account.Identity));
    }

    void CreateAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null) return;

        string name = NewAccountNameBox.Text?.Trim() ?? "";
        if (name.Length == 0)
        {
            _status?.Invoke(LauncherText.Translate("Type a name for the new player identity."));
            return;
        }

        try
        {
            var created = PlayerAccountStore.CreateAccount(name);
            NewAccountNameBox.Text = "";
            RefreshAccounts(created.Name);
            _status?.Invoke(LauncherText.Translate("Created player identity '{1}' ({2}).", created.Name, created.Identity));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _status?.Invoke(LauncherText.Translate("Could not create player identity: {1}", ex.Message));
        }
    }

    async void ImportAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null || TopLevel.GetTopLevel(this) is not { } top) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LauncherText.Translate("Select player.key file"),
            AllowMultiple = false,
        });
        if (files is not [var file] || file.TryGetLocalPath() is not { } sourcePath)
            return;

        string typedName = NewAccountNameBox.Text?.Trim() ?? "";
        string targetName = typedName.Length > 0 ? typedName : Path.GetFileNameWithoutExtension(sourcePath);
        if (string.Equals(targetName, "player", StringComparison.OrdinalIgnoreCase))
            targetName = "imported";

        try
        {
            var imported = PlayerAccountStore.ImportAccount(targetName, sourcePath);
            NewAccountNameBox.Text = "";
            RefreshAccounts(imported.Name);
            _status?.Invoke(LauncherText.Translate("Imported player identity '{1}' ({2}).", imported.Name, imported.Identity));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                       or System.Security.Cryptography.CryptographicException)
        {
            _status?.Invoke(LauncherText.Translate("Could not import player.key: {1}", ex.Message));
        }
    }

    async void DeleteAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null || ActiveAccount is not { } account) return;

        if (_confirm is not null)
        {
            bool confirmed = await _confirm(
                LauncherText.Translate("Delete player identity?"),
                LauncherText.Translate("Delete identity '{1}' ({2})? Servers will no longer recognise this key unless you kept a backup.",
                    account.Name, account.Identity),
                LauncherText.Translate("Delete"),
                LauncherText.Translate("Cancel"));
            if (!confirmed) return;
        }

        try
        {
            PlayerAccountStore.DeleteAccount(account.Name);
            RefreshAccounts();
            _status?.Invoke(LauncherText.Translate("Deleted player identity '{1}'.", account.Name));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _status?.Invoke(LauncherText.Translate("Could not delete player identity: {1}", ex.Message));
        }
    }

    async void OpenAccountsFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        Directory.CreateDirectory(PlayerAccountStore.AccountsDirectory);
        await FileManager.OpenFolderAsync(window, PlayerAccountStore.AccountsDirectory);
    }
}
