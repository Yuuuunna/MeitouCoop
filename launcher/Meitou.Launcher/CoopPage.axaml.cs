using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Meitou.Launcher;

/// <summary>
/// Parameters assembled by <see cref="CoopPage"/> when launching <c>MeitouClient --connect</c>.
/// </summary>
public sealed record DirectJoinRequest(
    string ConnectAddress,
    string? Transport,
    string PlayerKeyPath,
    string PlayerIdentity,
    string? PlayerDisplayName,
    bool SyncMods);

/// <summary>
/// Multiplayer quick-join page combining server address, transport, pre-connect mod sync, and <see cref="ServerAccountsPanel"/> multi-key selection.
/// </summary>
public sealed partial class CoopPage : UserControl
{
    LauncherConfig? _config;
    Action<string>? _status;
    Func<DirectJoinRequest, Task>? _joinHandler;
    bool _updatingRecent;
    internal Func<string, Task<CoopClaimInput?>>? ClaimDialog { get; set; }

    /// <summary>
    /// Creates the Multiplayer quick-join page.
    /// </summary>
    public CoopPage()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Embedded multi-account manager panel.
    /// </summary>
    public ServerAccountsPanel Accounts => AccountsPanel;

    /// <summary>
    /// Connects the page to launcher configuration, status updates, dialog prompts, and the client launch callback.
    /// </summary>
    public void Attach(
        LauncherConfig config,
        Action<string> status,
        Func<string, string, string, string, Task<bool>> confirm,
        Func<DirectJoinRequest, Task> joinHandler)
    {
        _config = config;
        _status = status;
        _joinHandler = joinHandler;

        ServerAddressBox.Text = config.LastJoinAddress;
        JoinPlayerNameBox.Text = config.JoinPlayerName;
        JoinTransportBox.SelectedIndex = string.Equals(config.JoinTransport, "tcp", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        PreConnectModSyncBox.IsChecked = config.PreConnectModSync;
        RefreshRecentServers();

        AccountsPanel.Attach(config, status, confirm);
    }

    /// <summary>
    /// Updates the header badge showing which client binary source will be started.
    /// </summary>
    public void UpdateClientBadge(string clientSummary)
    {
        ActiveClientSourceBadge.Text = clientSummary;
    }

    /// <summary>
    /// Populates the address box and triggers a direct join (used by <c>ServerPanel</c>'s "Join local server" button).
    /// </summary>
    public async Task JoinAddressAsync(string address, string transport)
    {
        ServerAddressBox.Text = address;
        JoinTransportBox.SelectedIndex = string.Equals(transport, "tcp", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        await StartJoinAsync();
    }

    void RefreshRecentServers()
    {
        if (_config is null) return;

        _updatingRecent = true;
        RecentServersBox.ItemsSource = _config.RecentServers.ToList();
        RecentServersBox.SelectedItem = null;
        _updatingRecent = false;
    }

    void ServerAddress_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        _config.LastJoinAddress = ServerAddressBox.Text?.Trim() ?? "";
        _config.Save();
    }

    void RecentServers_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingRecent || _config is null || RecentServersBox.SelectedItem is not string chosen)
            return;

        ServerAddressBox.Text = chosen;
        _config.LastJoinAddress = chosen;
        _config.Save();
    }

    void ClearRecent_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        _config.RecentServers.Clear();
        _config.Save();
        RefreshRecentServers();
        _status?.Invoke(LauncherText.Translate("Cleared recent multiplayer servers."));
    }

    void JoinTransport_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_config is null || JoinTransportBox.SelectedItem is not ComboBoxItem { Tag: string transport })
            return;

        _config.JoinTransport = transport;
        _config.Save();
    }

    void JoinPlayerName_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        _config.JoinPlayerName = JoinPlayerNameBox.Text?.Trim() ?? "";
        _config.Save();
    }

    void PreConnectModSync_Click(object? sender, RoutedEventArgs e)
    {
        if (_config is null) return;
        _config.PreConnectModSync = PreConnectModSyncBox.IsChecked == true;
        _config.Save();
    }

    async void JoinServer_Click(object? sender, RoutedEventArgs e) => await StartJoinAsync();

    async void ClaimLegacy_Click(object? sender, RoutedEventArgs e)
    {
        if (ClaimDialog is null || _config is null || sender is not Button button) return;
        if (!TryNormalizeServerAddress(ServerAddressBox.Text ?? "", out var address, out _))
        {
            _status?.Invoke(LauncherText.Translate("Enter a valid server address (host:port, udp://host:port or tcp://host:port)."));
            return;
        }

        button.IsEnabled = false;
        try
        {
            var input = await ClaimDialog(address);
            if (input is null) return;
            var key = AccountsPanel.ActiveAccount ?? PlayerAccountStore.ResolveActive(_config.ActiveAccountName);
            var reply = await LegacyCoopClaimClient.ClaimAsync(address, input, key);
            if (reply.Ok)
            {
                _status?.Invoke(LauncherText.Translate("Legacy Coop faction bound to your player identity."));
                if (string.IsNullOrWhiteSpace(JoinPlayerNameBox.Text)) JoinPlayerNameBox.Text = input.Name;
                await StartJoinAsync();
                return;
            }

            _status?.Invoke(LauncherText.Translate("Legacy Coop claim failed: {1}", ClaimFailure(reply.Reason)));
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException
            or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or ArgumentException or OperationCanceledException)
        {
            _status?.Invoke(LauncherText.Translate("Legacy Coop claim failed: {1}", ex.Message));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    static string ClaimFailure(string reason) => reason switch
    {
        "credentials" => LauncherText.Translate("The old account or password could not be verified."),
        "claimed" or "key_used" => LauncherText.Translate("This old account or player key has already been bound."),
        _ => LauncherText.Translate("The server could not save the faction binding."),
    };

    async Task StartJoinAsync()
    {
        if (_config is null || _joinHandler is null) return;

        string rawAddress = ServerAddressBox.Text?.Trim() ?? "";
        if (!TryNormalizeServerAddress(rawAddress, out string connectAddress, out bool hasExplicitScheme))
        {
            _status?.Invoke(LauncherText.Translate("Enter a valid server address (host:port, udp://host:port or tcp://host:port)."));
            return;
        }

        var account = AccountsPanel.ActiveAccount ?? PlayerAccountStore.ResolveActive(_config.ActiveAccountName);
        string? transport = hasExplicitScheme
            ? null
            : string.Equals(_config.JoinTransport, "tcp", StringComparison.OrdinalIgnoreCase)
                ? "tcp"
                : "udp";
        string? playerName = string.IsNullOrWhiteSpace(JoinPlayerNameBox.Text) ? null : JoinPlayerNameBox.Text.Trim();

        _config.JoinPlayerName = playerName ?? "";
        _config.RememberServer(connectAddress);
        _config.Save();
        RefreshRecentServers();

        await _joinHandler(new DirectJoinRequest(
            connectAddress,
            transport,
            account.KeyFilePath,
            account.Identity,
            playerName,
            PreConnectModSyncBox.IsChecked == true));
    }

    internal static bool TryNormalizeServerAddress(string input, out string normalized, out bool hasScheme)
    {
        normalized = "";
        hasScheme = false;
        if (string.IsNullOrWhiteSpace(input)) return false;

        string trimmed = input.Trim();
        string rest = trimmed;

        if (trimmed.StartsWith("udp://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            hasScheme = true;
            rest = trimmed[6..];
        }

        if (rest.Length == 0 || rest.Any(char.IsWhiteSpace) || rest.Contains('/'))
            return false;

        int colon = rest.LastIndexOf(':');
        if (colon <= 0 || colon == rest.Length - 1) return false;
        if (!int.TryParse(rest.AsSpan(colon + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65535)
        {
            return false;
        }

        normalized = hasScheme ? trimmed[..6].ToLowerInvariant() + rest : rest;
        return true;
    }
}
