# Server mod synchronization

**Observed** (source: `ServerModPackage`, `ServerModProtocol`, `ServerModClient`, `ServerModLibrary`, launcher `ServerModSync`):
Connect defaults to querying and synchronizing the server's exact enabled mod set before starting the selected client.
The Coop checkbox can disable synchronization and keep the client's local mod list, including for servers with server-only mods.
Play and Continue retain their local mod list.
Clients advertise `serverModSyncFormat: 1` in `settings-schema.json`; unsupported clients are refused before downloads.

## Server snapshot

`server.json` has `ShareMods` (default `true`). Startup snapshots every file in enabled mod folders, in the effective `ModsCfg` order,
including Workshop folders and code dependencies. Base-game files, disabled mods, accounts, certificates and world saves are not packaged.
Mod folders must contain only files intended for players: sharing exposes the complete enabled folders to unauthenticated downloaders.
Links/junctions, case-colliding names and nonportable paths are refused. `ShareMods: false` disables file sharing.
Restart after changing mods; an active snapshot never changes beneath a downloader. Temporary ZIPs live under `server-data/mod-downloads/`
and are removed on normal shutdown. Interrupted processes can leave orphan ZIPs there; they are not reused or served by later instances.

The existing TCP/TLS discovery port serves these additive MTN1 bootstrap messages (no gameplay protocol/version change):

| ID | Message | Payload |
|---|---|---|
| 80 | Mod manifest query | Empty |
| 81 | Mod manifest | Format 1 JSON inventory, order, code permissions/settings, archive size/SHA-256 |
| 82 | Mod archive query | The advertised SHA-256 as 64 ASCII bytes; never a path |
| 83 | Mod archive | The same manifest, followed by exactly `ArchiveBytes` raw ZIP bytes |
| 86 | Mod versions query | 32-byte manifest digest, then strictly increasing little-endian UInt16 mod slots |
| 87 | Mod versions | The same digest, then a deflate stream of the selected file bodies, by slot and ordinal path |

TLS ALPN `meitou-mods/1` negotiates selective transfer without changing the legacy manifest. A connection without the capability uses the
full ZIP only if it needs a missing version; a failed selective transfer does not retry as a full ZIP.

Manifest JSON is capped at 16 MiB, 1,024 mods and 100,000 files. Both compressed and expanded content are capped at 64 GiB.
Queries have a 20-second client deadline; downloads have 30 minutes and at most two concurrent server uploads. The usual discovery connection
limit still applies. TLS follows existing [self-signed discovery policy](server.md); content hashes do not authenticate an operator.
These descriptors use a separate bounded reader/writer because inventories can exceed the normal 1 MiB gameplay frame limit.

## Client isolation and verification

The launcher's persistent Mod library is `server-mods/library/<name>/<version SHA-256>/`. A version hashes its sorted paths, lengths and file
hashes, not the archive encoding, server, load order or settings. Same-name versions coexist. Connect looks up each exact version from the
server manifest and materializes it in `server-mods/sessions/<id>/`; only one version per name is selected. Verified files from an exact legacy
snapshot can seed the library. The local mod list and Workshop are not part of the server library.

Each cached file is verified as it is copied. A selective download publishes a version only after all its files verify; a legacy download checks
the full archive and inventory before import. Members must stay under their advertised mod folder; links and unexpected files are not reused.
Cancellation removes the unfinished selection and retains completed versions. The launcher removes an abandoned selection or the exited game's
session, not its installed versions. If the game outlives the launcher, the next synchronization cleans up that session once the game has exited.

**Observed** (source: `ServerModCache`, `ModList`): the profile's `mods.cfg` uses the client's [game name encoding](formats/overview.md#name-encoding).
Names unavailable in the client's code page are refused before downloading, rather than replaced with `?`.

Only the child process receives `MEITOU_MODS_DIRECTORY` (replaces all local/Workshop discovery), `MEITOU_MODS_CFG` (exact server order)
and `MEITOU_SERVER_MOD_PROFILE` (session code trust/settings). No original `mods.cfg`, Steam subscription, installed mod folder or saved code trust
is changed. Empty server sets also isolate out local extras. A conflicting explicit `--mods-cfg` is refused for Connect.

Executable code requires launcher consent for the normalized address plus exact manifest identity, remembered in `TrustedServerModSets` (last 100).
Updated manifests prompt again. Data-only mods synchronize automatically. The manifest marks code approved by the server's
[`TrustedCodeMods`](modding.md#multiplayer-authority); the client's consented profile applies those permissions and settings to `GameMods` for that session.
RE_Kenshi native plugins remain unsupported. Admission checks the engine, rules, original content and configured `GameplayAssets`.

**Verified** (`ServerModSyncTests`, Windows/.NET 11, 20 synthetic cases): real TLS query/download, legacy discovery coexistence, immutable snapshots,
order/assets, cache reuse and corruption/injection repair, cancellation/interruption, ZIP traversal/symlink refusal, independent archive/member hashes,
invalid inventories, disabled sharing, empty-set isolation, code-consent refusal, session trust/settings and discovery with differing mods.
