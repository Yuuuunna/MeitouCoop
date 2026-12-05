namespace Meitou.Simulation;

/// <summary>
/// Verified external subject, not a display name or a client-selected player ID.
/// </summary>
public sealed record AccountIdentity(string Provider, string Subject)
{
    public static bool IsValid(AccountIdentity? account) => account is not null && account.Provider is { Length: > 0 and <= 64 }
        && account.Provider.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')
        && account.Subject is { Length: > 0 and <= 256 } && account.Subject == account.Subject.Trim() && !account.Subject.Any(char.IsControl);
}

public sealed partial class WorldPlayers
{
    readonly Dictionary<AccountIdentity, PlayerId> _accounts = [];
    readonly HashSet<AccountIdentity> _uncommittedAccounts = [];
    public WorldPlayer? FindAccount(AccountIdentity account) => _accounts.TryGetValue(account, out var id) ? Find(id) : null;
    public bool AccountRequiresCheckpoint(AccountIdentity account) => _uncommittedAccounts.Contains(account);

    /// <summary>
    /// Trusted world owner only after the current binding's checkpoint commit succeeds. Loaded bindings are already durable.
    /// </summary>
    public void ConfirmAccountCheckpoint(AccountIdentity account) { EnsureMutable(); _uncommittedAccounts.Remove(account); }

    /// <summary>
    /// Trusted host only after authentication. The binding is part of the same checkpoint as roles and resources.
    /// </summary>
    public (WorldPlayer Player, bool Created) ResolveAccount(AccountIdentity account)
    {
        EnsureMutable();
        if (!AccountIdentity.IsValid(account)) throw new ArgumentException("Invalid account subject.", nameof(account));
        if (FindAccount(account) is { } existing) return (existing, false);
        var id = new PlayerId(checked(_players.Keys.Last() + 1));
        var player = Register(id); BindAccount(id, account); return (player, true);
    }

    /// <summary>
    /// Whether an account can take over a legacy profile instead of an unused, disconnected placeholder.
    /// </summary>
    public bool CanClaimAccount(AccountIdentity account) => FindAccount(account) is not { } player ||
        player.RoleHistory == PlayerRoleHistory.NeverAssigned && !player.Memberships.Any() &&
        !AccountRequiresCheckpoint(account) && !_world.Authority.HasConnection(player.Id);

    /// <summary>
    /// Binds the entire original profile at the world boundary and rolls back if checkpoint publication fails.
    /// </summary>
    public bool ClaimAccount(PlayerId target, AccountIdentity account, Action persist)
    {
        if (!_world.AtTickBoundary || _world.HasPendingDurableMutation || !CanClaimAccount(account)) return false;
        if (Find(target) is not { Account: null } || !KnownRoles(target).Any()) return false;

        var previous = FindAccount(account);
        if (previous is not null) RemoveClaimBinding(previous, account);
        try
        {
            BindAccount(target, account);
            persist();
        }
        catch
        {
            RemoveClaimBinding(Required(target), account);
            if (previous is not null)
            {
                previous.Account = account;
                _accounts.Add(account, previous.Id);
            }
            throw;
        }

        ConfirmAccountCheckpoint(account);
        return true;
    }

    /// <summary>
    /// Removes only the account index, leaving the profile's character and permission records unchanged.
    /// </summary>
    void RemoveClaimBinding(WorldPlayer player, AccountIdentity account)
    {
        player.Account = null;
        _accounts.Remove(account);
        _uncommittedAccounts.Remove(account);
    }

    /// <summary>
    /// Explicit administrative binding for an unbound/imported player. Never matches by nickname, and never overwrites a binding.
    /// </summary>
    public void BindAccount(PlayerId playerId, AccountIdentity account)
    {
        EnsureMutable();
        if (!AccountIdentity.IsValid(account)) throw new ArgumentException("Invalid account subject.", nameof(account));
        var player = Required(playerId);
        if (player.Account == account) return;
        if (player.Account is not null || _accounts.ContainsKey(account)) throw new InvalidOperationException("Player or account is already bound.");
        NextRevision(); EnableExplicitControl(); player.Account = account; _accounts.Add(account, playerId); _uncommittedAccounts.Add(account);
    }
}