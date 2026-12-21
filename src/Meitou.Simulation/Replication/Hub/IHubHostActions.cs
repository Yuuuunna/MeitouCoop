using Meitou.Simulation.Replication.Protocol;
using Meitou.Simulation.Saving;

namespace Meitou.Simulation.Replication.Hub;

/// <summary>
/// What the host of the server hosts for the hub's host requests (docs/replication.md "Host and join"): the saves live in the game's process, not the
/// simulation's, so the game gives the hub these. Called on the tick thread; a save or a load is queued for the loop's next frame, and the host's save
/// is answered when its write ends (<see cref="Save(string, Action{HostResult})"/>).
/// </summary>
public interface IHubHostActions
{
    /// <summary>
    /// Queues a save of the world named <paramref name="name"/> (empty: the quicksave).
    /// </summary>
    HostResult Save(string name);

    /// <summary>
    /// Queues a save of the world named <paramref name="name"/> (empty: the quicksave) for the host's menu. <see cref="HostResult.Ok"/>: queued, and
    /// <paramref name="done"/> is called once, from any thread, with how its write ended (<see cref="HostResult.Ok"/> or <see cref="HostResult.Failed"/>);
    /// anything else: refused now, and <paramref name="done"/> is never called. By default <see cref="Save(string)"/>, said to have ended once queued.
    /// </summary>
    HostResult Save(string name, Action<HostResult> done)
    {
        var result = Save(name);
        if (result == HostResult.Ok) done(HostResult.Ok);

        return result;
    }

    /// <summary>
    /// Queues a load of the save named <paramref name="name"/> (empty: the quicksave).
    /// </summary>
    HostResult Load(string name);

    /// <summary>
    /// Queues an import of the save named <paramref name="name"/> (empty: the quicksave) with <paramref name="options"/>.
    /// </summary>
    HostResult Import(string name, ImportOptions options) => HostResult.Busy;

    /// <summary>
    /// The saves the server can load, the newest first.
    /// </summary>
    IReadOnlyList<HostSave> Saves();

    /// <summary>
    /// Queues a save of the world for a player's feedback report and its upload to the report whose upload token is <paramref name="token"/>
    /// (<see cref="HostRequestKind.FeedbackSave"/>). <see cref="HostResult.Ok"/>: queued, and <paramref name="done"/> is called once, from any
    /// thread, with how it ended; anything else: refused now, and <paramref name="done"/> is never called.
    /// </summary>
    HostResult FeedbackSave(string token, Action<HostResult> done) => HostResult.Off;

    /// <summary>
    /// Updates a server code-mod setting live on the tick thread, persists it to <c>multiplayer/mod-settings.json</c>, and updates
    /// <see cref="World.ServerModSettings"/> so connected seats receive the new value without reconnecting.
    /// </summary>
    HostResult SetModSetting(string modId, string key, string value, string actor) => HostResult.Off;

    /// <summary>
    /// Returns the server's current code-mod settings groups for <see cref="QueryKind.HostModSettings"/>.
    /// </summary>
    IReadOnlyList<Session.ServerModSettingGroup> ModSettings() => [];

    /// <summary>
    /// Lists the live built-in pages, even when no mods are installed.
    /// </summary>
    IReadOnlyList<ServerRulePageView> ServerSettingsPages() => [];

    /// <summary>
    /// Validates, persists and applies a single versioned built-in settings page.
    /// </summary>
    HostResult SetServerSettingsPage(ServerRulePageEdit edit, string actor) => HostResult.Off;
}
