using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Meitou.Connections;

namespace Meitou.Launcher;

/// <summary>
/// Signs in and optionally claims a saved profile before starting the game process.
/// </summary>
sealed class ServerSignIn(MainWindow window, string address)
{
    /// <summary>
    /// Uses the remembered account when available, with an explicit option to switch or register.
    /// </summary>
    public async Task<SavedServerLogin?> RunAsync()
    {
        string identity = await IdentifyServerAsync();
        ServerAccountPool.Import([address]);
        var logins = ServerAccountPool.List().Where(login => ServerAccountPool.MatchesAddress(login, address)).ToArray();
        var saved = logins.FirstOrDefault();
        var reply = await RestoreAsync(identity, saved);
        string? notice = reply is { Result: not AccountResult.Ok } ? Caption(reply.Result) : null;
        while (true)
        {
            if (reply is not { Result: AccountResult.Ok, Credential: { IsValid: true } credential, Name: { } name })
            {
                reply = await SignInAsync(identity, saved?.Account.Name, notice);
                if (reply is null) return null;

                notice = null;
                continue;
            }

            var login = new SavedServerLogin(address, identity, new(name, credential));
            ServerAccountPool.Remember(login);
            var action = await ChooseEntryAsync(reply, notice);
            if (action == AccountAction.Status) return login;
            if (action is null) return null;
            if (action == AccountAction.Claim)
            {
                var claim = await ClaimAsync(identity, credential);
                if (claim == AccountResult.Ok) return login;
                notice = claim is { } error ? Caption(error) : null;
                reply = await SendAsync(identity, new(AccountAction.Status, Credential: credential));
                continue;
            }

            var (change, selected) = await PickLoginAsync();
            if (!change) continue;

            saved = selected;
            reply = await RestoreAsync(identity, saved) ?? await SignInAsync(identity, saved?.Account.Name, null);
            if (reply is null) return null;

            notice = reply.Result == AccountResult.Ok ? null : Caption(reply.Result);
        }
    }

    /// <summary>
    /// Adds a persistent login from Settings without launching the game.
    /// </summary>
    internal async Task<SavedServerLogin?> AddAsync()
    {
        string identity = await IdentifyServerAsync();
        ServerAccountPool.Import([address]);
        var reply = await SignInAsync(identity, null, null);
        if (reply is null) return null;

        var login = new SavedServerLogin(address, identity, new(reply.Name!, reply.Credential!));
        ServerAccountPool.Remember(login);
        return login;
    }

    /// <summary>
    /// Gets a certificate for the current connection, not for looking up another address's accounts.
    /// </summary>
    async Task<string> IdentifyServerAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return await LauncherAccountProtocol.IdentifyAsync(address, deadline.Token);
    }

    /// <summary>
    /// A remembered token is only tried against the TLS peer that issued it.
    /// </summary>
    async Task<LauncherAccountReply?> RestoreAsync(string identity, SavedServerLogin? login)
    {
        if (login?.Identity != identity) return null;

        return await SendAsync(identity, new(AccountAction.Status, Credential: login.Account.Credential));
    }

    /// <summary>
    /// Allows a saved account to be selected without re-entering a password, or opens the add-account form.
    /// </summary>
    async Task<(bool Change, SavedServerLogin? Login)> PickLoginAsync()
    {
        var logins = ServerAccountPool.List().Where(login => ServerAccountPool.MatchesAddress(login, address)).ToArray();
        var picker = new ComboBox { ItemsSource = logins, SelectedIndex = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        int choice = await window.ChooseAsync("Switch account", [picker], [("Cancel", 0), ("Add", 1), ("Select", 2)], cancel: 0);
        if (choice == 1) return (true, null);
        if (choice == 2 && picker.SelectedItem is SavedServerLogin login) return (true, login);

        return (false, null);
    }

    /// <summary>
    /// The account form never creates an account unless Register or legacy migration was explicitly selected.
    /// </summary>
    async Task<LauncherAccountReply?> SignInAsync(string identity, string? suggestedName, string? notice)
    {
        bool tryDeviceFile = true;
        (string, AccountAction?)[] choices = [("Cancel", null), ("Upgrade old login", AccountAction.Upgrade),
            ("Register new account", AccountAction.Register), ("Sign in to existing account", AccountAction.Login)];
        while (true)
        {
            var name = new TextBox { PlaceholderText = Tr("Account name"), Text = suggestedName, MaxLength = 64 };
            var password = new TextBox { PlaceholderText = Tr("Password"), PasswordChar = '●', MaxLength = 256 };
            var action = await window.ChooseAsync("Server account", [MainWindow.Wrapped(notice ?? address), name, password], choices, cancel: null);
            string enteredName = name.Text?.Trim() ?? "";
            string enteredPassword = password.Text ?? "";
            suggestedName = enteredName;
            password.Clear();
            if (action is null) return null;
            if (!LauncherAccountProtocol.ValidLogin(enteredName, enteredPassword))
            {
                notice = Caption(AccountResult.InvalidInput);
                continue;
            }

            var legacy = action == AccountAction.Upgrade ? await ReadLegacyAsync(tryDeviceFile) : null;
            if (action == AccountAction.Upgrade && legacy is null) continue;
            if (legacy is not null) tryDeviceFile = false;

            var reply = await SendAsync(identity, new(action.Value, enteredName, enteredPassword, legacy));
            if (reply is { Result: AccountResult.Ok, Credential.IsValid: true, Name.Length: > 0 }) return reply;

            notice = Caption(reply.Result);
        }
    }

    /// <summary>
    /// Prefers a matching old device file; also accepts an old private connection profile by explicit file selection.
    /// </summary>
    async Task<LauncherCredential?> ReadLegacyAsync(bool tryDeviceFile)
    {
        if (tryDeviceFile && LauncherAccountFiles.ReadLegacy(address) is { } credential) return credential;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Tr("Choose an old credential file") });
        return files is [var file] && file.TryGetLocalPath() is { } path ? LauncherAccountFiles.ImportLegacy(path) : null;
    }

    /// <summary>
    /// Shows successful login separately from whether the active save has any roles for the account.
    /// </summary>
    Task<AccountAction?> ChooseEntryAsync(LauncherAccountReply reply, string? notice)
    {
        List<(string, AccountAction?)> actions = [("Cancel", null), ("Switch account", AccountAction.Login)];
        if (reply.CanClaim) actions.Add(("Claim old characters", AccountAction.Claim));
        actions.Add(("Enter game", AccountAction.Status));

        string status = Tr(reply.HasRoles ? "Signed in as {1}." : "Signed in as {1}. No characters in this save.", reply.Name);
        return window.ChooseAsync("Server account", [MainWindow.Wrapped(status), MainWindow.Wrapped(notice ?? "")], actions, cancel: null);
    }

    /// <summary>
    /// Displays complete profiles and requires explicit confirmation for the selected group.
    /// </summary>
    async Task<AccountResult?> ClaimAsync(string identity, LauncherCredential credential)
    {
        List<LegacyProfile> profiles = [];
        ulong next = 0;
        do
        {
            var page = await SendAsync(identity, new(AccountAction.List, Credential: credential, Profile: next));
            if (page.Result != AccountResult.Ok) return page.Result;
            if (page.Profiles is null || page.Next != 0 && page.Next <= next) throw new InvalidDataException("Invalid legacy profile list.");

            profiles.AddRange(page.Profiles);
            next = page.Next;
        } while (next != 0);

        if (profiles.Count == 0) return AccountResult.NotClaimable;
        var profile = await PickProfileAsync(profiles);
        if (profile is null || !await ConfirmProfileAsync(profile)) return null;

        var reply = await SendAsync(identity, new(AccountAction.Claim, Credential: credential, Profile: profile.Id, Preview: profile.Preview));
        return reply.Result;
    }

    /// <summary>
    /// Searches all characters, factions and squads, while any result selects the entire original profile.
    /// </summary>
    async Task<LegacyProfile?> PickProfileAsync(List<LegacyProfile> profiles)
    {
        var search = new TextBox { PlaceholderText = Tr("Search character, faction or squad") };
        var list = new ListBox { Height = 200 };
        void Filter()
        {
            string text = search.Text?.Trim() ?? "";
            list.ItemsSource = profiles.Where(p => p.Roles.Any(r => RoleLabel(r).Contains(text, StringComparison.OrdinalIgnoreCase)))
                .Select(p => new ListBoxItem { Tag = p, Content = RoleLabel(p.Roles.First(r =>
                    RoleLabel(r).Contains(text, StringComparison.OrdinalIgnoreCase))) }).ToArray();
        }

        Filter();
        search.TextChanged += (_, _) => Filter();
        if (!await window.ChooseAsync("Claim old characters", [search, list], [("Cancel", false), ("Review profile", true)], cancel: false)) return null;

        return (list.SelectedItem as ListBoxItem)?.Tag as LegacyProfile;
    }

    /// <summary>
    /// Shows the full group, not only the characters that matched the search.
    /// </summary>
    Task<bool> ConfirmProfileAsync(LegacyProfile profile)
    {
        var members = MainWindow.Wrapped(string.Join('\n', profile.Roles.Select(RoleLabel)));
        var scroll = new ScrollViewer { Content = members, MaxHeight = 230 };
        return window.ChooseAsync("Claim this entire profile?", [scroll], [("Cancel", false), ("Claim and enter game", true)], cancel: false);
    }

    /// <summary>
    /// Uses name, faction and squad as a single searchable label; missing names still leave an explicit row.
    /// </summary>
    static string RoleLabel(LegacyRole role) => string.Join(" · ", new[] { role.Character.Length == 0 ? Tr("Unnamed character") : role.Character,
        role.Faction, role.Squad }.Where(s => s.Length != 0));

    /// <summary>
    /// Bounds each network operation without timing out user interaction with a dialog.
    /// </summary>
    async Task<LauncherAccountReply> SendAsync(string identity, LauncherAccountRequest request)
    {
        using var deadline = new CancellationTokenSource(request.Action == AccountAction.Claim ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(30));
        return await LauncherAccountProtocol.SendAsync(address, identity, request, deadline.Token);
    }

    /// <summary>
    /// Makes account rejection, persistence failure and contention recoverable without falling back to registration.
    /// </summary>
    static string Caption(AccountResult result) => Tr(result switch
    {
        AccountResult.LoginFailed => "Sign-in failed. Check your account name and password.",
        AccountResult.NameUnavailable => "That account name is already in use.",
        AccountResult.InvalidInput => "Enter an account name and password.",
        AccountResult.Closed => "The server has closed this account action.",
        AccountResult.AlreadyUpgraded => "This old login was already upgraded. Sign in with your account name and password.",
        AccountResult.NotClaimable => "No matching unclaimed profile is available. Refresh to see the remaining profiles.",
        AccountResult.Busy => "The server is saving. Try again shortly.",
        _ => "The server could not save the account change. Try again."
    });

    /// <summary>
    /// Uses the same catalog and placeholders as the launcher window.
    /// </summary>
    static string Tr(string text, params object?[] args) => LauncherText.Translate(text, args);
}
