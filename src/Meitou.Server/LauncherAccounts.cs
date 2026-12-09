using System.Security.Cryptography;
using System.Text.Json;
using Meitou.Connections;
using Meitou.Runtime;
using Meitou.Simulation;

namespace Meitou.Server;

/// <summary>
/// The launcher signs in without opening a game session or creating a world player.
/// </summary>
internal sealed class LauncherAccounts(TokenAccountStore accounts, ServerWorldLoop loop, WorldCheckpointCoordinator checkpoints,
    bool registrationOpen, bool claimsOpen)
{
    /// <summary>
    /// Serializes legacy upgrades with claims so an account cannot be upgraded midway through claiming its profile.
    /// </summary>
    internal async Task<LauncherAccountReply> HandleAsync(LauncherAccountRequest request, CancellationToken token)
    {
        var (result, credential) = request.Action == AccountAction.Upgrade
            ? await loop.InvokeAsync(() => ResolveCredential(request), token).ConfigureAwait(false)
            : ResolveCredential(request);
        if (result != AccountResult.Ok) return new(result);

        var (principal, name) = accounts.AuthenticateNamed(new(credential!.Account, credential.Token));
        if (principal is null) return new(AccountResult.LoginFailed);

        return await loop.InvokeAsync(() => Inspect(request, principal, name!, credential), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Only explicit registration or verified legacy upgrade can write an account record.
    /// </summary>
    (AccountResult Result, LauncherCredential? Credential) ResolveCredential(LauncherAccountRequest request)
    {
        if (request.Action is AccountAction.Status or AccountAction.List or AccountAction.Claim)
            return request.Credential is { IsValid: true } ? (AccountResult.Ok, request.Credential) : (AccountResult.LoginFailed, null);
        if (!LauncherAccountProtocol.ValidLogin(request.Name, request.Password)) return (AccountResult.InvalidInput, null);

        return request.Action switch
        {
            AccountAction.Login => accounts.Login(request.Name!, request.Password!) is { } credential
                ? (AccountResult.Ok, credential) : (AccountResult.LoginFailed, null),
            AccountAction.Register when registrationOpen => accounts.SetPassword(request.Name!, request.Password!, null),
            AccountAction.Register => (AccountResult.Closed, null),
            AccountAction.Upgrade when request.Credential is { IsValid: true } => accounts.SetPassword(request.Name!, request.Password!, request.Credential),
            AccountAction.Upgrade => (AccountResult.LoginFailed, null),
            _ => (AccountResult.InvalidInput, null)
        };
    }

    /// <summary>
    /// Reads status in the active world; claims are serialized with other mutations and saved before success is sent.
    /// </summary>
    LauncherAccountReply Inspect(LauncherAccountRequest request, AuthenticatedAccount principal, string name, LauncherCredential credential)
    {
        if (!accounts.IsCurrent(principal)) return new(AccountResult.LoginFailed);

        var world = loop.Runtime.World;
        var identity = principal.Identity;
        var player = world.Players.FindAccount(identity);
        bool hasRoles = player is not null && world.Players.KnownRoles(player.Id).Any();
        var named = accounts.NamedAccounts();
        bool canClaim = claimsOpen && named.Contains(identity) && world.Players.CanClaimAccount(identity);
        if (request.Action is not (AccountAction.List or AccountAction.Claim)) return new(AccountResult.Ok, name, credential, hasRoles, canClaim);
        if (world.HasPendingDurableMutation) return new(AccountResult.Busy);
        if (!canClaim) return new(claimsOpen ? AccountResult.NotClaimable : AccountResult.Closed);
        if (request.Action == AccountAction.List) return List(world, named, request.Profile);

        return Claim(world, named, identity, request);
    }

    /// <summary>
    /// A profile is old when it has no account or still points to a GUID without password login.
    /// </summary>
    static bool IsLegacy(WorldPlayer player, HashSet<AccountIdentity> named) => player.Account is not { } account ||
        account.Provider == AuthenticatedAccount.Provider && !named.Contains(account);

    /// <summary>
    /// Pages by stable player ID without building a second copy of the profile registry.
    /// </summary>
    static LauncherAccountReply List(World world, HashSet<AccountIdentity> named, ulong after)
    {
        const int pageSize = 8;
        var profiles = world.Players.All.Where(p => p.Id.Value > after && IsLegacy(p, named))
            .Select(p => Describe(world, p))
            .OfType<LegacyProfile>()
            .Take(pageSize + 1)
            .ToArray();
        if (profiles.Length <= pageSize) return new(AccountResult.Ok, Profiles: profiles);

        return new(AccountResult.Ok, Profiles: profiles[..pageSize], Next: profiles[pageSize - 1].Id);
    }

    /// <summary>
    /// Rejects a stale preview, then persists the whole original player profile without transferring individual roles.
    /// </summary>
    LauncherAccountReply Claim(World world, HashSet<AccountIdentity> named, AccountIdentity account, LauncherAccountRequest request)
    {
        var player = world.Players.Find(new(request.Profile));
        if (player is null || !IsLegacy(player, named) || Describe(world, player) is not { } profile || profile.Preview != request.Preview)
            return new(AccountResult.NotClaimable);

        try
        {
            checkpoints.VerifyOwner(loop.Runtime);
            return world.Players.ClaimAccount(player.Id, player.Account, account, () => checkpoints.Commit(checkpoints.Capture()))
                ? new(AccountResult.Ok, HasRoles: true) : new(AccountResult.NotClaimable);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine("Legacy profile checkpoint failed: " + error.Message);
            return new(AccountResult.SaveFailed);
        }
    }

    /// <summary>
    /// Includes every owned role, even if it is stored or retired, and fences approval against world or roster changes.
    /// </summary>
    static LegacyProfile? Describe(World world, WorldPlayer player)
    {
        var grants = world.Players.KnownRoles(player.Id).ToArray();
        if (grants.Length == 0) return null;

        var roles = grants.Select(g => DescribeRole(world, g)).ToArray();
        var version = new { World = world.Authority.Incarnation, player.Id, Grants = grants, Roles = roles,
            Memberships = player.Memberships.Select(m => player.MembershipRevision(m.Key)).ToArray() };
        string preview = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(version)));
        return new(player.Id.Value, preview, roles);
    }

    /// <summary>
    /// Named fields come from the live or saved role, never a client-supplied description.
    /// </summary>
    static LegacyRole DescribeRole(World world, CharacterControl role)
    {
        string faction = world.Factions.Find(role.Faction)?.Name ?? EventLog.FactionName(world, role.Faction);
        if (world.Entities.TryResolve(role.Entity, out var entity) && world.Characters.Cold(entity.Slot) is { } character)
            return new(character.Name, faction, world.Squads.Find(character.SquadId)?.Name ?? "");
        if (world.StoredPlayerRoles?.DescribeLegacyRole(role.Entity) is { } stored) return new(stored.Name, faction, stored.Squad);

        return new("", faction, "");
    }
}
