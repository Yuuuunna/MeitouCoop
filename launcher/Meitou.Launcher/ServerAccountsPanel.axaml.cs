using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Meitou.Connections;

namespace Meitou.Launcher;

/// <summary>
/// Maintains remembered multiplayer logins from Settings without starting the game.
/// </summary>
public sealed partial class ServerAccountsPanel : UserControl
{
    /// <summary>
    /// Builds the inline Settings controls.
    /// </summary>
    public ServerAccountsPanel() => InitializeComponent();

    /// <summary>
    /// Imports legacy credentials for addresses known to this launcher and refreshes the picker.
    /// </summary>
    internal void Reload(LauncherConfig config) => EditPool(() =>
    {
        ServerAccountPool.Import([config.ServerAddress, .. config.RecentServers ?? []]);
        ShowAccounts(AccountsBox.SelectedItem as SavedServerLogin);
        if (string.IsNullOrWhiteSpace(EndpointBox.Text)) EndpointBox.Text = config.ServerAddress;
    });

    /// <summary>
    /// Preserves the current selection where possible and otherwise shows the first saved login.
    /// </summary>
    void ShowAccounts(SavedServerLogin? selection)
    {
        var accounts = ServerAccountPool.List();
        AccountsBox.ItemsSource = accounts;
        AccountsBox.SelectedItem = selection;
        if (AccountsBox.SelectedItem is null && accounts.Count > 0) AccountsBox.SelectedIndex = 0;

        RefreshActions();
    }

    /// <summary>
    /// Shows the selected login's current address for editing.
    /// </summary>
    void Account_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (AccountsBox.SelectedItem is SavedServerLogin login) EndpointBox.Text = login.Address;

        RefreshActions();
    }

    /// <summary>
    /// The first remembered login for each address is already the default.
    /// </summary>
    void RefreshActions()
    {
        var login = AccountsBox.SelectedItem as SavedServerLogin;
        SaveAddressButton.IsEnabled = RemoveAccountButton.IsEnabled = login is not null;
        UseDefaultButton.IsEnabled = login is not null && AccountsBox.ItemsSource is IEnumerable<SavedServerLogin> accounts &&
            accounts.First(row => ServerAccountPool.MatchesAddress(row, login.Address)) != login;
    }

    /// <summary>
    /// Signs in or registers at the typed address and keeps the credentials without starting a client.
    /// </summary>
    async void Add_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;

        IsEnabled = false;
        try
        {
            string address = ServerAddress.Normalize(EndpointBox.Text ?? "");
            var login = await new ServerSignIn(window, address).AddAsync();
            if (login is not null) ShowAccounts(login);

            ShowProblem("");
        }
        catch (AuthenticationException)
        {
            ShowProblem("Could not verify the server identity. No credentials were sent.");
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException)
        {
            ShowProblem("Could not reach the account service. Check the server address and try again.");
        }
        catch (EndOfStreamException)
        {
            ShowProblem("The server ended sign-in early. Update the server or try again.");
        }
        catch (Exception error) when (IsAccountError(error))
        {
            ShowProblem(error.Message);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    /// <summary>
    /// Uses the selected login by default at its current address.
    /// </summary>
    void Default_Click(object? sender, RoutedEventArgs e) => EditSelected(login => Remember(login));

    /// <summary>
    /// Moves the selected login to the newly entered address.
    /// </summary>
    void Save_Click(object? sender, RoutedEventArgs e) => EditSelected(login =>
        Remember(login with { Address = ServerAddress.Normalize(EndpointBox.Text ?? "") }));

    /// <summary>
    /// Removes the saved login without touching the server's accounts or characters.
    /// </summary>
    void Remove_Click(object? sender, RoutedEventArgs e) => EditSelected(login =>
    {
        ServerAccountPool.Forget(login);
        ShowAccounts(null);
    });

    /// <summary>
    /// Handles a local edit only when a login is selected.
    /// </summary>
    void EditSelected(Action<SavedServerLogin> change)
    {
        if (AccountsBox.SelectedItem is SavedServerLogin login) EditPool(() => change(login));
    }

    /// <summary>
    /// Stores an address or default-account choice and then displays the saved state.
    /// </summary>
    void Remember(SavedServerLogin login)
    {
        ServerAccountPool.Remember(login);
        ShowAccounts(login);
    }

    /// <summary>
    /// Publishes local errors on Settings instead of discarding the last state or aborting the launcher.
    /// </summary>
    void EditPool(Action edit)
    {
        try
        {
            edit();
            ShowProblem("");
        }
        catch (Exception error) when (IsAccountError(error))
        {
            ShowProblem(error.Message);
        }
    }

    /// <summary>
    /// Displays the current action's error below the account controls.
    /// </summary>
    void ShowProblem(string text) => AccountProblem.Text = LauncherText.Translate(text);

    /// <summary>
    /// Errors the player can fix by changing inputs, server or local account storage.
    /// </summary>
    static bool IsAccountError(Exception error) => error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException;
}
