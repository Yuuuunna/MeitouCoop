<p align="center">
  <img src="assets/branding/header.png" alt="MeitouClient" width="100%">
</p>

Personal Mod API, launcher, and server-operations fork of [VlcekM/MeitouClient](https://github.com/VlcekM/MeitouClient) (C#/.NET 11 reimplementation of [Kenshi](https://lofigames.com/)). **No game assets are shipped; an installed legal copy is required.**

Multiplayer transport and coop gameplay rules use upstream's native `Replication` (`FreeClans` / `SharedCoop`) directly, while retaining personal C# Mod API extensions, private server mod distribution, Brotli save archiving, legacy `MeitouCoop` checkpoint migration, and multi-identity launcher management. The retired custom QUIC coop implementation is archived on branch `archive/legacy-quic-coop`.

## Fork Extensions

- **Mod API & Replication Bridges (`MountCombat`, `WorldContinuity`)**:
  - Headless `Meitou.Simulation` primitives: manual combat/upper-body technique masks, direct motion & jump phases, stretched windup scaling, `PhysicalWorld` queries (G1-G9), runtime NPC factions (`AddRuntimeFaction`), order/lifecycle hooks, dialogue/slave observers, speech bubbles & transient speech previews, starter avatars, and encounter spawners.
  - Client `Meitou.Game` extensions: Harmony reverse-order `UnpatchAll(modId)` on world/session teardown, `ClientLocal` mod settings, `AddCapturedKeyAction`, `ModFrame` extensions & `QueryInteraction`, `ModCameraPose` & `ModCharacterPresentation`, `Raycast`, `ModAnimationStage` 3D preview (Vulkan & Metal), non-modal dialogue hook, `NativeDrop`, and `AddMapPlaceTooltipLines`.
  - Upstream `Replication` bridges: `ModClientInput` (`CommandAccess.Seat`), per-seat `WorldSnapshot.ModViews`, replicated `UpperBodyTechniques` / `SwingWindupUnit` / `TransientSpeechPreviewUnit`, authority `ModVisuals` (effects, trails, glows) and loose WAV / anchored mod audio.
- **Private Mod Sync & Server-Only Code Mods**:
  - Direct server-to-client mod transfer (`--share-mods` / `"shareMods": true`) into isolated `<data>/server-mods/` and `<data>/mp-session/` folders without requiring Steam Workshop or modifying local `mods/` and `data/mods.cfg`.
  - Server-only code mods (`"serverOnly": true` in `meitou.json` or `--server-only-mods`) run exclusively on authority and are exempted from client `ModParity`.
- **Save Archiving & Legacy Coop Save Migration**:
  - Brotli quality-6 save snapshots (`snapshot.br` + `manifest.json` with SHA-256 verification), atomic rollback extraction, and size-target retention pruning (preserving newest overall and newest per local calendar day).
  - Lossless migration of legacy `MeitouCoop` v1/v2 checkpoints (`snapshot.br` or loose FCS + `metadata.json` Schema 11) into upstream `FreeClans` saves (`meitou-factions/`, `Allied` treaties, `key_<32-hex>` player bindings, funds, custom names, lasting IDs, runtime NPC factions, and mod `.dat` sidecars).
- **Launcher, Dedicated Server & Live DM Controls**:
  - Release and self-update channels isolated to `Yuuuunna/MeitouCoop`, plus a `Client source` switcher (`Installed release` vs `Local client` checkout build).
  - `ServerPanel` driving `MeitouClient --server --no-gpu` + `meitou.server.json` + loopback RCON + Brotli save backups + one-click Coop checkpoint migration.
  - `CoopPage` & `ServerAccountsPanel` managing multiple ECDSA P-256 `player.key` identities (`--player-key <file>`) and direct mod sync (`--sync-mods`).
  - Live DM `ModSettings` editing (`F10` / host-token admin & RCON `modsettings` / `modset`) and built-in server XP multipliers (`--squad-xp`, `--others-xp`, `--squad-skill-xp`).

## CLI Tools & Dedicated Server Options

Launcher 1.26.3 imports the previous Coop launcher profile once. It brings across preferences, mod presets, recent servers, the remembered display name and supported server options. Existing non-default choices take precedence. If the old server config points to a checkpoint, the Server panel fills in its location for manual migration. Players use their new public `key_` identity for the migrated faction binding.

For automatic legacy account claims, select the migrated FreeClans save and enable a TCP claim port in the launcher's Server panel. The launcher uses the old server's `accounts.json` and `server.pfx`; give its old data directory if they cannot be found beside the original checkpoint. Players select **Claim legacy Coop account** on the Multiplayer page before joining. A saved login supplies the old credential and certificate fingerprint. With a password and no saved login, use the old certificate's SHA-256 fingerprint unless its certificate is publicly trusted. The claim saves the binding in the selected world. Disable the claim port after the transition.

Save archiving and legacy Coop migration in `meitou-tools`:

```text
dotnet run --project tools/Meitou.Tools -c Release -- save-compress <save-dir> <archives-root>
dotnet run --project tools/Meitou.Tools -c Release -- save-extract <archive-dir> <target-save-dir>
dotnet run --project tools/Meitou.Tools -c Release -- save-prune <archives-root> [--max-gib 2]
dotnet run --project tools/Meitou.Tools -c Release -- migrate-coop-save <checkpoint-path> <target-save-dir> [--host-account <name>] [--bind <account>=<key_hex>]
```

Additional dedicated server flags (`MeitouClient --server --no-gpu` / `meitou.server.json` camelCase `options`):

- `--share-mods` / `--no-share-mods` (`shareMods`, default `true`)
- `--server-only-mods <id1,id2>` (`serverOnlyMods`)
- `--squad-xp <mult>` (`squadXp`), `--others-xp <mult>` (`othersXp`), `--squad-skill-xp <mult>` (`squadSkillXp`)

Additional client flags:

- `--player-key <path>` (or `MEITOU_PLAYER_KEY`)
- `--sync-mods`

## Compiling Code Mods

Code mods target the merged upstream assembly layout (`MeitouClient`, `Meitou.Simulation`, `Meitou.Data`, `Meitou.Core`). Build a local `Meitou.References` NuGet package for your mods with:

```pwsh
pwsh ./tools/scripts/package-references.ps1 -Version 0.33.1 -Output ./artifacts
```

## Build and Test

Building requires the [.NET 11 SDK](https://dotnet.microsoft.com/download).

```text
dotnet build MeitouClient.slnx -c Release
dotnet test tests/Meitou.Tests/Meitou.Tests.csproj -c Release --filter "Category!=Slow&Category!=Bench"
dotnet run -c Release --project src/Meitou.Game
dotnet run -c Release --project launcher/Meitou.Launcher
```

## Releases and License

On Windows, run `./export-packages.ps1` in PowerShell 7 to make local client and dedicated-server ZIPs with launch scripts and SHA-256 checksums.
The server package runs `MeitouClient --server --no-gpu` from `start-server.cmd`.

Fork releases: [Yuuuunna/MeitouCoop Releases](https://github.com/Yuuuunna/MeitouCoop/releases). Upstream project & architecture docs: [VlcekM/MeitouClient](https://github.com/VlcekM/MeitouClient) and [docs index](docs/README.md).

GPL-3.0-or-later, with [license exception](LICENSE-EXCEPTION.md). Readers and game logic use interoperability facts; proprietary SDKs/original content/decompiled code are not distributed. Contribution rules: [AGENTS.md](AGENTS.md); current choices: [DECISIONS.md](DECISIONS.md).
