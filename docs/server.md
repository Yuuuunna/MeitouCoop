# Server identity and transport contracts

Runtime diagnostic console controls and paired private incident collection: [diagnostics](diagnostics.md).
Launcher mod downloads, `ShareMods`, startup snapshots and client profiles: [mod-sync](mod-sync.md).

Engine extension. `Meitou.Server` provides account services, a shared world loop and TLS listener/session
handling, creation and invitation endpoints. The executable and configuration/account CLI support experimental
real-machine sessions; this does not establish complete multiplayer acceptance.

## Content deployment

**Observed** (source review: `GameInstall`, `HeadlessWorld`, `WorldContent`, `GameLanguage`, `OgreScriptResources`):
the built-in dedicated server reads content directly, without Steam login/client APIs or launching Kenshi.
A conservative content copy keeps `data/` (base-game DDS omission checked below), `resources.cfg`,
`settings.cfg`, `locale/` and enabled mod folders, preserving relative paths. Headless simulation reads
terrain, collision, meshes, skeletons,
animation and particle definitions; database files alone are insufficient. Language settings and locale files
preserve the selected translation and resource overlay ([localisation](formats/localisation.md)).
Workshop mods can retain the `steamapps/common/<install>` / `steamapps/workshop/content/233860/<id>` layout,
or be copied whole to `mods/<name>/<name>.mod`; keep the enabled order in `data/mods.cfg` (or `ModsCfg`).
Discovery is filesystem-only; see [mod lookup](formats/overview.md#load-order).
**Observed** (2026-11-07, local Steam installation; recursive sum of file lengths): `data/`, `locale/`
and the two root configs total 12,117,459,749 bytes (11.29 GiB), excluding mods; `data/` accounts for
11,993,191,822 bytes, including 7,968,057,984 bytes (7.42 GiB) of DDS files. These are uncompressed
file sizes, not archive sizes.
**Verified** (2026-11-07, existing `HeadlessContentTests.InstalledWorldLoadsAndTicksWithoutAnyRenderingAssembly`
and `InstalledCreationAndReconnectKeepAuthorizedViewsAcrossTwentyPublications`, Release, 2 passed / 0 skipped):
an isolated copy with all 1,907 DDS files omitted and no enabled mods loads, prepares navigation, ticks,
places construction, creates characters, restores checkpoints and reconnects over TLS. The copy has zero DDS,
13,410 files / 4,149,401,765 bytes (3.86 GiB); core database/mod-list SHA-256 values match the full install.
The copied heightmap timestamp was changed to invalidate navigation/foliage caches. Keep TIFF height,
PNG biome/overlay and TGA region maps; these supply gameplay inputs, not just appearance.
**Observed** (`ServerCompatibility.CreateHello`): `GameplayAssets` includes the declared installation files in admission, including any listed DDS.
**Unknown:** the smallest safe subset, whole-world/mod coverage and VPS acceptance.

## Dedicated executable

**Verified** (2026-10-31, published win-x64 executables: TLS account creation/entry, GPU screenshot and graceful save): `Meitou.Server --config server.json`
creates default configuration and a persistent self-signed `server-data/server.pfx`. Installation discovery uses
`KENSHI_PATH`/`meitou.local.json`. Relative `DataDirectory` resolves beside the config; accounts, certificate,
private connection profiles and checkpoints stay there. Defaults: loopback port 27800, 32 connections,
Wanderer as the first offered start, persistent random world seed, pause without an Active player, five-minute saves.
**Observed** (executable source): the initial ruleset offers every loaded `NEW_GAME_STARTOFF`, including mods;
`DefaultStart` controls ordering, while `CharacterLimit` and server validation still constrain creation.

**Observed** (source review): `ServerConfiguration.Gameplay` owns global `GameplayRules`, applied to every fresh or restored world
before mod save-data restoration. Clients receive the effective rules as a read-only projection. Authorized [DM edits](#dm-mod-settings)
use the control stream. Compatibility hashes `gameplay/*` at startup after checkpoint restoration, not on every live edit.
`Gameplay.AutoSaveSeconds` is 0 (periodic saving disabled) or 10..86400; manual and shutdown saves still run. Legacy
`SaveIntervalSeconds`, when present, wins during loading, is normalized into `Gameplay.AutoSaveSeconds`, and is omitted from new
configuration output. Gameplay values use the same bounded finite ranges as their game settings; invalid values reject configuration.

**Observed** (dedicated population and recipient capture): `Gameplay.FastZoneHopping` requests an extra ring of full simulation around
living, non-dormant player roles. Work, combat, base and preparation demand do not get an extra ring. Areas still wait for normal
navigation readiness. The server publishes public character presentation out to 8,000 world units (800 m) from authorized player roles
in ready areas, without extending inspection, interaction or other world-data scope. Client NPC draw distance, fog and camera height
still govern what is drawn. `diagnostics regions` separates `outer-sim` from navigation-only `preload`.

**Observed** (source): `Gameplay.SquadXp` and `Gameplay.OthersXp` default to 1 and accept finite values from 0 through 1000;
`Gameplay.SquadSkillXp` is empty (every skill follows Squad XP) or has `StatsInfo.Count` finite entries in [-0.25, 1000];
negative entries follow Squad XP, zero stops that skill's XP, and positive entries override the shared multiplier.
`CounterTalk`, `TurretAssault`, `KeepDowned` and `BagSearchFix` default to true. These rules are included in the compatibility digest
and read-only client projection. Squad XP applies to every player faction. Before compatibility is published, enabled legacy
Player-Only XP mods are adopted into Squad XP and per-skill overrides; `AdoptedMods` records the initial and per-skill adoption separately.
Later starts preserve administrator changes.
Covered code mods are disabled to prevent double multiplication. Both hosts use the same adoption logic without executing those DLLs.

`--create-account NAME [--output FILE]` issues a random credential and writes a private connection JSON,
then exits without loading a world; tokens never enter logs. Do not include these files in release archives.
Set `BindAddress` and `AdvertisedHost` for LAN/remote access before issuing profiles. `--help` needs no assets.
The process rejects a second world owner using the same data directory. Enter `help` for console commands, `save`/`stop` or use Ctrl+C;
`--run-for-seconds N` provides a bounded graceful manual run after loading.

**Observed** (`ServerGameSpeed`, `RemotePlayerSession`): upgrade both client and server to protocol 23.
Active players vote with the HUD time buttons or the usual bindings (Space, F2–F4 by default). Each new
connection starts at normal; joining before activation and disconnected players do not count. Any normal
vote wins, then any fast vote. Pause and fastest each require unanimity; mixing only those two means normal.
A pushed button shows server speed; a different personal choice stays highlighted. Space toggles the personal
pause choice and restores that player's previous running preset. Opening a menu does not vote.

`speed` reports the mode and effective speed; `speed 0|1|2|5` overrides votes until `speed auto` restores them.
Votes may still change during an override. `倍速` and `游戏倍速` are aliases. As with the [time buttons](game/game-loop.md#speed-and-pause),
2 and 5 select `Gameplay.FastSpeed` (1.5–4) and `Gameplay.FastestSpeed` (5–20), defaulting to 2 and 5.
`PauseWhenEmpty` overrides both modes with no Active players; otherwise automatic mode runs empty at normal.
Startup selects auto; neither votes nor overrides persist. Invalid speeds leave the mode unchanged.

Startup restores the checkpoint named by `current.json`. Corruption fails startup.
With the server stopped, `--list-checkpoints` prints the configured world's published checkpoint history as JSON without loading Kenshi.
`--restore-checkpoint ID` starts from a published snapshot and replaces `current.json` after the world and multiplayer metadata load
successfully. A rejected snapshot leaves the pointer intact. Older snapshots stay subject to the configured retention policy.
New accounts use private initial-start qualifications and durable creation, never `StartPlayer`. Failed critical
persistence prevents a final snapshot and reports failure. The last complete checkpoint remains authoritative.

**Verified** by `CheckpointStoreTests` and `WorldCheckpointCoordinatorTests`. New checkpoints contain `manifest.json`
and a single independent Brotli quality 6 stream, `snapshot.br`. Servers can restore both old directories and new
archives. Older binaries need a loose checkpoint. Keep the complete directory when copying a checkpoint.
The world thread captures a detached save. A dedicated worker writes and verifies it while ticks continue.
An autosave skips a busy worker. Manual and final saves wait for publication.

**Observed** (`CheckpointStore`, `CheckpointRetention`): top-level `MaxCheckpointSizeGiB` in `server.json` defaults to `2`
(`0` disables pruning). After ordinary startup restore and each successful save, the server totals managed directories under
`world/checkpoints` and deletes the oldest removable ones only while over the target. It always keeps the current checkpoint
and the latest published checkpoint of each server-local calendar date, using manifest modification times. Legacy sealed
bundles without a temporary pointer count as published. Abandoned staging directories may be removed; unrelated names are
ignored. Expired bundles move to pending before deletion. Windows cleanup clears read-only bits on expired files only.
An unreadable bundle is reported and kept; other eligible bundles can still be pruned while their known total exceeds the target.
If the current bundle cannot be inspected, pruning stops. A blocked deletion reports its checkpoint ID and error code.
Pruning holds the save writer lock and never touches `world/current.json`. The target is soft: protected snapshots
and an incoming save can put usage above it. Keep independent backups outside `world/checkpoints`.

Profiles contain endpoint, account/token, expected Hello, rules and explicit relative
`GameplayAssets`. Both executables call `ServerCompatibility.CreateHello` against their own installation.
See [networking](networking.md) for the content included in admission. Explicit assets are resolved from the installation without mod rebinds.
The required shared build identity is recorded in [networking](networking.md); it is a compatibility boundary, not a reproducible release fingerprint.

## DM mod settings

**Observed** (`ServerDmSettings`, `DmSettingsDraft`): on the dedicated server console, enter `dm grant <login name>`, `dm list`, or
`dm revoke <login name>`. In a launcher-hosted server use **Send command**. Names are case-insensitive and may contain spaces; the grant
is stored by account ID, not by name or character. Grants and revocations take effect for existing sessions without reconnecting.

**Observed** (`GameplayMenu`, `ServerGameplay`): **Controls**, **Advanced**, **Gameplay** and **Fixes** each have an independent
**Apply to server** and **Cancel** for DMs. Page-wide switches stage only server settings. The server checks account, revision, page keys
and gameplay ranges before atomically writing `Gameplay` and updating the world. Terrain repair takes effect on server restart.
Local presentation preferences remain local. The control groups `meitou.server.controls`, `meitou.server.advanced`,
`meitou.server.gameplay` and `meitou.server.fixes` are reserved.

A DM can edit the server-side switches, sliders, choices and text fields of enabled, trusted code mods whose settings are loaded on the
client. In **Settings → Mods**, open the mod and select **Apply to server** after editing. The server checks the authenticated account,
that mod's revision and its declared settings before writing `ModSettings.<mod ID>` in the active server JSON and publishing the new
values to connected clients. Other players see the server values as read-only. Client-local settings and action buttons are outside the
DM channel. Each mod's settings snapshot fits in one bounded control message (64 settings and 15 KiB of serialized data).
Both endpoints need the matching engine build.

## Accounts and legacy claims

**Observed** (`LauncherAccounts`, `TokenAccountStore`, `Program`): the launcher signs in by account name
(case insensitive) and password over TCP TLS. Registration is explicit: `AllowAccountRegistration` defaults
to the old `AllowDeviceRegistration` setting (true by default); the game cannot auto-register on the dedicated
server. Accounts keep their internal GUID. The store keeps the salt and SHA-256 digest of the password-derived
bearer token, never the password or raw token. Upgrading proves the old token, then adds a name and password to
that same GUID; it neither removes the old digest nor changes its world bindings. Existing legacy tokens and
CLI profiles still authenticate. Revocation advances the credential revision; the peer closes revoked sessions.

The server prints the SHA-256 fingerprint of its persistent `server.pfx`. When moving IP, domain or port,
keep that file and `accounts.json`. To switch saves, stop the server and set `WorldDirectory` (default `world`,
relative to `DataDirectory` unless absolute), leaving `DataDirectory` unchanged. Account-to-player bindings
live in each world's own checkpoint, not in `accounts.json`.

`AllowLegacyClaims` defaults to true. Profiles with roles are claimable if unbound or still bound to an old
GUID without password login. A named account claims the entire profile, first come first served, without the
old token. Upgrading the old login in place removes its profiles from the list. A successful claim replaces
the binding only in the active save, closes the old connection and preserves roles, squads and permissions.
If checkpoint publication fails, the old binding stays. Claiming can replace the claimant's own placeholder
only if disconnected, without memberships and never assigned a role. Each save retains its own bindings.

The bounded/versioned store rejects malformed/duplicate records and JSON fields. Changes hold a writer
file lock, flush a temporary file and rename it over the prior file; a failed pre-publication write leaves
the prior credential valid. Corrupt existing data fails closed. Atomic replacement is a process-interruption
contract, not a hardware/power-loss durability guarantee. Store files and certificate private keys belong
in server state outside source control.

Gameplay `AuthenticationProtocol` accepts only account GUID/token, at most 512 bytes, with no PlayerId.
The game peer accepts it after TLS and compatibility. Launcher connections verify the pinned TCP certificate
before sending credentials; the game uses that same certificate to bootstrap QUIC or both TCP sockets. Public discovery and legacy
profile bootstrap can still use encrypted TLS without a previously pinned identity.
PFX loading uses a temporary user-key container on Windows (Schannel rejects ephemeral keys), ephemeral
keys elsewhere. Callers own/dispose certificates and streams.

`ServerAccountSessions.Open` runs on the serialized world owner. The verified local-token account subject
resolves through World.Players, not client identity or nickname. Unknown subjects receive a new unprivileged
player when entering gameplay, not when signing in at the launcher. One subject cannot bind two players in a world. New bindings require a successful world checkpoint before Open
returns an authority connection. Pending status lives on the world, so recreating the resolver after a save
failure cannot bypass it. The public constructor requires a checkpoint coordinator and verifies that it owns
the same active runtime before committing; it does not accept an optional/no-op persistence callback.
Repeated login resets transient trade/dialogue/container/loot windows and opens a replacement generation;
old handles become invalid. Old disconnect cleanup cannot close the replacement's windows. Role ownership,
position and background orders remain in the world. Authentication awards no faction, role or start entitlement.
The tick-boundary [offline hunger policy](multiplayer.md#squads-and-automatic-behaviour) protects controlled
roles until their current connection becomes Active, including after checkpoint restoration.

Bindings are checkpoint metadata schema 9/authority schema 4. Older metadata restores unbound identities;
downgrading the schema cannot introduce bindings. Credentials remain outside world checkpoints, so restoring
an old world does not restore a revoked token. Ordinary world/checkpoint rollback semantics still apply.

**Verified** by `ServerAccountTests`, `GameTlsTests` and the three-faction disk-save test: digest-only storage,
rotation/revocation, failed replacement, corruption rejection, save-failure retry across resolver replacement,
persistent account-to-player mapping (including an empty world's first account), authenticated login after a
complete checkpoint restore, conservative migration, duplicate binding rejection, and encrypted discovery/credential
frames with self-signed server certificates.

## Connection host

`ServerWorldLoop` serializes synchronous runtime operations through a bounded 256-job channel, draining at
most 64 per scheduler pass. It calls shared Runtime.Advance with a one-tick budget and retains tick debt,
servicing command/ACK work between owed ticks; a durable mutation
suspends stepping while queued recovery work remains possible. Request failure does not stop the loop;
simulation failure stops it and cancels peers. Cancellation prevents queued work starting; running synchronous
mutations finish before returning. Network IO and arrival geometry preparation run outside the owner.
Stop resolves pending callers; concurrent disposal awaits the same task. Caller owns final save/runtime disposal.

**Observed** (`ServerWorldLoop`): each pass can step once. Step credit accrues at 105% of selected speed and caps at two ticks
(three at 5x). An owed tick with credit skips the timer wait. Without credit, commands and acknowledgements still run,
and all outstanding game time stays in the runtime. Headless navigation uses the uncovered play budget for mesh and foliage builds.

**Observed** (installed-content CPU profiling and weather-only comparison): global weather ground queries
thrash a 256-tile terrain cache, repeatedly reading full TIFF rows. `TerrainSource` defaults to 4096 tiles
(~33 MiB of samples), retaining full-resolution interpolation and bounded LRU eviction. Parallel edge/eviction
correctness is covered by `HeadlessContentTests.TerrainCachePreservesHeightsAtTileBoundariesAndEvictionUnderParallelReads`.
Local latency results and remaining graphical measurement limits are in
[networking acceptance](networking.md#local-latency-results-protocol-20-baseline-historical). Slow owner passes and peer exceptions are logged.
**Observed** (source): owner jobs also log call-site, queue and execution time when execution reaches
100 ms or waiting reaches 500 ms; labels contain code locations, not account or command values.


**Observed** (source review): `Program` disables local whole-world display snapshots; network capture
independently projects each recipient. Queued work wakes the owner immediately. A tick's runtime-service
boundary is not repeated by the loop. `SecureServerPeer` captures/detaches on the owner and runs transport
work off-loop; publication checks recipient grants before sending. One bounded encoding job per peer limits
worker backlog. This describes current source, not measured throughput or end-to-end acceptance.
Ordinary saves serialize capture and commit. A worker prepares the immutable loaded base. The owner captures mutable
state once at a tick boundary. A worker finalizes derived fields, detached mod encoders, weather and disk IO.
Fresh faction relations are captured on the owner. World replacement, disposal and durable creation retain their coordinator
fences. Shutdown awaits saves. Capture still costs world-thread time.

`QuicGameServer` shares the gameplay admission limit across QUIC and paired TCP/TLS sessions from
`TcpDiscoveryServer`. Discovery, mod downloads and launcher account operations remain on TCP. The client
validates discovery metadata and certificate policy before connecting, then `SecureServerPeer` requires
compatibility, authentication and private admission in order. Wrong credentials close without a world view.
The listener defaults to 32 concurrent connections. Control, lifecycle, bulk and state use bounded application queues.
Transport-specific limits and framing are in
[networking-next](networking-next.md#protocol-and-transport-boundaries). Source review does not establish
VPS capacity, accepted-throughput targets or graphical gameplay acceptance; see
[networking acceptance](networking-next.md#acceptance-gates-requirements-not-measured-achievements).

**Observed** (source): native QUIC shutdown with zero transport status and zero application error
ends a peer session without logging a failure or incrementing `FailedConnections`. Reads unwrap channel
completion errors, and pending sends retain the same shutdown reason. Nonzero transport/application errors,
malformed frames and queue failures still reach failure diagnostics; session cleanup runs on either path.

**Observed** (source): peer failures include UTC and a process-local peer ID. Presentation-event diagnostics are specified in
[networking-next](networking-next.md#game-connection-integration).

Admission messages have a monotonic connection-local sequence, private roles/qualifications and command
high-water. Busy durable transactions expose no speculative roles/qualifications. Entry names an owned
persistent role; the host loader runs outside the loop, then ownership/liveness are checked again before
Synchronizing. ACKs use the protocol 23 view/epoch grant fence in [networking-next](networking-next.md#replication-model); stale admission state requires a fresh view. Clients ignore older admission sequences and require both Active and a usable replica to enable controls. Role loss withdraws the replica. Reconnect invalidates old commands/connections.

`HeadlessEntryPreparation` retains the selected role's 3x3 neighbourhood and the distinct landing zones
of all living stored squad members and linked carry groups. Carried roles use the carrier position.
Navigation and the first observation's resource zones prepare together off-loop. Resource preparation
uses server-known role or creation positions and does not expand the simulation lease or grant visibility.
The world owner rechecks grants and readiness before restoring the group.
**Verified** by `EntryRetainsOnlyTheArrivalRingAndDistantRestoreDependencies` for zones 26.13 and 21.19,
including a carrier in another squad. `SlowEntryAnswersAdmissionQueriesBeyondTheQueueLimit` checks that
one preparation per connection leaves the reader available for 80 status queries. Pending queries coalesce.
An interrupted preparation logs its stage, focus role, missing zones and planned stored role locations. Grant changes, replacement, death or
leaving the prepared region fail without relocation/new roles; leases always release. Stored player records
are restored only after their regions are ready, and population/fixture/carry dependencies precede admission.

**Verified** by `SecureServerTests`, `ServerWorldLoopTests` and the installed headless test: three simultaneous
TLS clients with separate factions/funds/details, pre-baseline command denial, deduplication, reconnect,
roleless restrictions, preparation concurrent with gameplay, revocation/disconnect during preparation, connection-limit
rejection/recovery, queued cancellation/shutdown and real-content navigation preparation. Graphical-client
and final server-release acceptance remain outstanding.

## Creation sessions

`ServerCreationEndpoint` is shared by connections to one active world. Its immutable rulesets allow specific
starts/templates and roster limits. Catalogue qualification zero requests an initial grant only when the
configured policy permits it and history/membership prove eligibility. Existing revoked/consumed grants
are not renewed. Issuance follows ordinary checkpoint persistence; consumption and created output commit
together. Faction-approved grants use their approved budget and never award the start's independent resources.

The preparation session supports catalogue, preview, commit, lookup and persistence resumption. Query IDs
and draft revisions correlate UI replies; the creation request GUID/fingerprint identifies the durable action.
Requests contain start/name/typed appearance choices, never issuer, seed, funds, attributes or equipment.
Preview and spawn share member assembly and deterministic seeds. Preview allocates no world characters or
factions and spends nothing; it returns generated stats/kit/appearance and server-derived editor controls,
picker choices and race restrictions. Static records in appearance use the existing ID-only display codec.

`HeadlessCreationPreparation` loads the approved deterministic birth region without a pre-existing role.
Qualification, capacity and connection are checked again after preparation. Only successful checkpoint
commit returns Committed/role IDs. A pending write returns PendingPersistence without speculative roles;
already-durable accounts may reconnect during this barrier, while new bindings and gameplay remain blocked.
Empty-ID lookup finds only that player's pending request; Resume persists the frozen result without needing
the lost draft. Exact replays return historical results, changed payloads conflict, and another player cannot
retrieve or resume them. Creation failures use typed result codes and preserve the same qualification unless
it was committed. Creation replies are bounded to one 1 MiB frame; oversized previews fail explicitly.

**Verified** by creation service/protocol tests and TLS creation cases: preview/committed member parity,
server-field spoof rejection, private result lookup, independent/sponsored resources, save-failure reconnect
and resumption, and deduplication. `InstalledCreationAndReconnectKeepAuthorizedViewsAcrossTwentyPublications`
verifies real installed content over TLS from an empty server through creation, checkpoint, baseline and Active
without creating a legacy local player. Graphical editor/menu integration remains pending.

## Invitations and assignments

`FactionInvitations` stores immutable offers and historical outcomes in metadata schema 9 (invitation schema
1); older checkpoints get an empty ledger and cannot inject offers. An offer explicitly grants membership
permissions, transfers selected existing roles, or approves faction-funded creation. InviteMembers is required;
new-member permissions cannot exceed the inviter's own rights. Transfers additionally require AssignCharacters;
creation approvals require CreateCharacters and SpendFunds when charged, plus an allowed server ruleset.
Membership-only acceptance grants no roles, creation qualification or independent start resources.

Existing members can receive later assignment/creation offers. These use Permissions.None to preserve their
membership, capture its revision and reject intervening changes. Offers also capture inviter membership and
role-control revisions. Acceptance rechecks all roles/rights/expiry before any mutation. Batch transfer changes
only control grants and prunes old selection; position, squad, injury, inventory and jobs remain in place.

`PlayerInvitationService` commits membership, transfers, optional creation qualification and accepted outcome
in one checkpoint. Disk failure retains a frozen operation; only its recipient can resume it after reconnect.
Another service cannot acknowledge in-memory success. Accepted replay is historical and cannot rejoin a player
who later left or reclaim transferred roles. Offer/decline/revoke use ordinary checkpoint persistence.

`ServerInvitationEndpoint` handles offers, acceptance, close, private lookup/resumption and paged lists.
Assignable-role metadata requires AssignCharacters for that faction. Invitation details are visible only to
inviter/recipient; no account credentials or arbitrary world view are disclosed. Pages contain at most 128
entries. Ledger safety limits: 128 pending offers per inviter, 16384 records, 65536 original role references;
automatic history pruning remains pending. Graphical invitation/assignment UI is not wired.

**Verified** by invitation service tests and TLS scenarios: membership-only waiting then later assignment,
existing-member permission preservation, private lookup, delegation restrictions, stale batch rejection,
independent faction-funded creation, old-order rejection, paired checkpoint restoration, historical replay,
write-failure recovery and malformed/downgraded metadata rejection.

## Stored-role recovery

`SaveLoadOptions.DeferPlayerRoles` keeps multiplayer player records in `StoredPlayerRoles`; the default
eager/single-player path is retained. Saved squads/IDs are registered immediately. Pending live roles count
toward faction limits and region demand, and their records survive recapture; unloaded squads cannot be
deleted or have their roster changed while recovery is pending. Restoration reads a complete squad/carry
dependency group before spawning, uses saved stats/medical/inventory/jobs and exact positions, and consumes
source records once. Missing readiness/content/partners preserves those records instead of inventing new roles.

WorldRegionNavigation restores ready groups at serialized boundaries independently of client admission.
The server loop also synchronizes outside ticks while paused. Hosts must prepare startup regions before
advancing their intended gameplay clock; this is not an offline medical catch-up implementation.
HeadlessWorld.RestoreCheckpoint uses the existing coordinator and fresh mutable PopulationData with shared CPU
content, returning the new coordinator; services must be rebound to that world. HeadlessWorld.Population
names the active world's data after replacement.
Weather is also world-owned: replacements create an independent SimulationWeather instance. Runtime
boundaries initialize/synchronize it even while paused, before players receive a view. Checkpoints store
an exact versioned regional WeatherFrame in CAMERA alongside legacy BIOMES fields. Restore validates it in
the candidate and preserves the old weather on failure; older checkpoints use BIOMES when available.
Regional save restoration retains the existing fresh-seeded future-random behavior. Affecting effect groups
preserve their generations, timers, nodes, particle tails and portable random states; forced gameplay weather
is also saved. CAMERA's versioned `meitou weather effects` payload is Brotli/base64, bounded to 48 Mi characters
and 512 MiB expanded JSON (regional JSON remains 8 Mi characters). Permanently resting particle emitters encode
their infinite cycle as null. Regional document v2 requires the effect payload; v1/legacy checkpoints recreate effects.
Restore validates catalogue/pool shapes before candidate activation and does not advance effect schedulers.
**Observed** (particle checkpoint codec): particle state v2 appends each live particle's mass as channel 22;
v1's 21 channels remain readable with unit mass. New captures retain gravity-affector state across restart.
**Verified** by ParticleCheckpointTests, WeatherHazardCheckpointTests, WeatherScheduleTests and
WorldCheckpointCoordinatorTests.Weather: subsequent movement, wrapping, tail expiry and respawning agree;
malformed payloads preserve the live world. Installed-content restore/re-entry also exercises checkpoints.

Role availability distinguishes Available, Stored, Dead, Unavailable and Unknown. Metadata schema 9/authority
4 preserves death/permanent-removal tombstones for retained grants; legacy data has none and uses saved archive
evidence conservatively. Removing a dead body no longer turns it into an unresolved living role. Unload is
explicit and does not retire a living grant. Retired roles never regain control through slot/entity rebinding.
A carried role still needs its carrier. Admission retains the activation zones of linked NPC platoons,
even if the body is far from its platoon anchor. A carrier's outbound reference to an absent or recycled
character slot is cleared on materialization. Valid unloaded records keep their links. Verified by
`AbsentOrRecycledBodyDoesNotBlockTheCarrierOrItsSquad` and `MissingCarryPartnerKeepsTheStoredRoleUncontrollableWithoutDeletingItsSavedRecords`. Dead player archives remain unmaterialized.

**Verified** by stored-role save tests, admission/identity tests and installed-content restore/re-entry:
quota and record retention before readiness, unchanged position/blood/stats/kit/jobs, slot reuse isolation,
once-only restoration, dead archive/removed-corpse classification, carry dependencies, missing-link denial
and automatic restoration without any connection. Graphical status/recovery presentation remains pending.

**Observed** (source review; no new tests): connection replacement/teardown releases personal loot, custody,
editor and barter sessions. Thread-side Close queues owner-boundary cleanup; stale connections cannot close
replacement interactions. Checkpoint capture returns all held custody before world/metadata capture.
Metadata schema 9 adds persistent-base campaign clocks and per-leader arrival memory; older schemas migrate
with empty collections and reject injected newer fields.
