# AGENTS.md

vnavmesh is a Dalamud plugin for Final Fantasy XIV that builds Recast/Detour navigation meshes and 3D voxel navvolumes from live game collision geometry, exposes pathfinding and movement IPC, and drives automated character movement. Read `vnavmesh/Plugin.cs`, `vnavmesh/NavmeshManager.cs`, and the relevant module before changing behavior.

## Architecture and lifecycle

- **Single-concurrency mesh pipeline.** `NavmeshManager` chains load and query tasks onto `_lastLoadQueryTask` via `Service.Framework` so only one mesh load or query executes at a time, and completes state mutations on the main thread. Cancel pending work via `_currentCTS` (`ClearState()`) rather than accessing `Navmesh` or `Query` concurrently across threads.
- **Interop and disposal order.** `Plugin` initializes `InteropGenerator.Runtime.Resolver` and `FFXIVClientStructs.Interop.Generated.Addresses` before creating plugin services, and disposes subsystems in reverse initialization order (`_ipcProvider`, `_wndMain`, `_dtrProvider`, `_asyncMove`, `_followPath`, `_navmeshManager`) after detaching `Framework.Update`, command handlers, and `UiBuilder.Draw`.
- **Cache versioning.** `NavmeshSettings` assumes fixed world bounds of `-1024` to `1024` per axis and power-of-2 `NumTiles` in `[1, 32]`. When changing default `NavmeshSettings`, bump the global navmesh version; when changing a per-territory customization, bump only that derived class's `Version` override so unaffected zones keep their `meshcache/` entries. Custom user settings hash into the effective version via `NavmeshSettings.ComputeEffectiveVersion`.
- **IPC surface.** `IPCProvider` registers all `vnavmesh.*` endpoints (`Nav.*`, `Query.Mesh.*`, `Path.*`, `SimpleMove.*`, `Window.*`, `DTR.*`). Treat existing IPC names and signatures as public contracts consumed by other plugins; keep every `RegisterFunc`/`RegisterAction` paired with its unregister callback in `_disposeActions`.

## Repository layout

```
vnavmesh.sln                     Solution targeting vnavmesh + 4 DotRecast projects
vnavmesh/                        Dalamud plugin (Dalamud.NET.Sdk/15.0.0, .NET 10)
  Plugin.cs                      Entry point, DI wiring, /vnav & /vnavmesh commands
  Config.cs                      Versioned JSON config (_version = 1) and ImGui settings
  NavmeshSettings.cs             Recast/Detour parameters, sanitization, delta overrides, hashing
  NavmeshCustomization.cs        Base class and reflection registry for territory overrides
  Customizations/                Per-territory customizations ([CustomizationTerritory(id)])
  NavmeshManager.cs              Cache management, async build/load, pruning, query scheduling
  IPCProvider.cs                 vnavmesh.* Dalamud IPC registrations
  Movement/                      FollowPath and camera/movement/AFK overrides
  NavVolume/                     3D voxelization, pathfinding, search, and string-pulling
  Render/                        SharpDX D3D11 helpers and analytic debug meshes
  Debug/                         ImGui debug views and OBJ export
DotRecast/                       Git submodule (pinned fork: xanunderscore/DotRecast)
.github/workflows/               Self-hosted release workflow (release.yml)
.github/scripts/                 Release pipeline scripts (release.sh, release_tools.py)
CHANGELOG.md                     English changelog (Keep a Changelog)
CHANGELOG.zh.md                  Simplified Chinese changelog
pluginmaster.json                Generated Dalamud plugin repository catalog
docs/                            Reference PDFs (Recast slides, MCP paper)
TODO                             Open design notes and planned optimizations
```

## Commands

```sh
dotnet restore vnavmesh.sln
dotnet build vnavmesh/vnavmesh.csproj --configuration Debug
dotnet build vnavmesh/vnavmesh.csproj --configuration Release
git submodule update --init --recursive   # required if DotRecast/ is uninitialized
```

There is no automated unit-test project in `vnavmesh.sln`. Match verification to the change:

- Build the affected configuration (`Debug` during iteration, `Release` when verifying packaging or CI parity).
- For navigation, movement, rendering, or ImGui changes, verify in-game with `/vnav` (`reload`, `rebuild`, `rebuildall`, `moveto`, `flyto`, `stop`, `collider`) since collision extraction, `FFXIVClientStructs`, and SharpDX D3D11 paths require a live client.
- Never report a build or runtime check you did not execute.

## Secrets and releases

Never commit secrets. Releases are published only by the manual `.github/workflows/release.yml` workflow (`workflow_dispatch`, run from `master`) using the repository `GITHUB_TOKEN`. On each run, `release.sh prepare-version` derives a date version from the current `Asia/Shanghai` date and the current `<Version>` in `vnavmesh/vnavmesh.csproj`: `<year>.<month*100+day>.<sequence>` (zero-padded month and day read as one number, sequence starting at `0` and incremented for another release on the same day, e.g. `2026.1217.0`), tags it `v<version>`, and keeps it greater than the published catalog version. This distinguishes fork releases from upstream `1.2.x.x` versions. The pipeline restores with `--locked-mode`, builds Release, injects the bilingual changelog and `LastUpdate` into the packaged `vnavmesh.json`, uploads `latest.zip` and a copy as `update.zip`, verifies the public assets, computes total download counts, writes `pluginmaster.json`, and commits the version, changelog, and catalog updates as `chore(release): v<version>`.

Do not edit `pluginmaster.json` by hand; it is generated from the verified release manifest. The release script updates `<Version>` in `vnavmesh/vnavmesh.csproj`; keep manifest metadata in `vnavmesh/vnavmesh.json` (including the fork `IconUrl`, `RepoUrl`, and `Tags`) current.

Record user-visible changes in both `CHANGELOG.md` and `CHANGELOG.zh.md` under `## [Unreleased]` using Keep a Changelog categories (`Added`, `Changed`, `Deprecated`, `Removed`, `Fixed`, `Security`, and Chinese equivalents). Mark breaking changes with `**Breaking:**` / `**破坏性变更：**`. Release headings and compare links are rolled automatically by `.github/scripts/release_tools.py`. Because these entries are injected into `vnavmesh.json` as Dalamud plugin release notes, keep them concise, user-facing, and free of internal implementation details (omit class/method/field names, internal flags, file extensions, or low-level algorithms; mention only user-visible behavior, commands, UI controls, or public IPC changes).

## Conventions

- **Per-territory customizations.** Add new zone overrides under `vnavmesh/Customizations/` named `Z<4-digit-territory-id><ZoneName>.cs`, subclass `NavmeshCustomization`, decorate with `[CustomizationTerritory(<id>)]`, and set a non-zero `Version`. `NavmeshCustomizationRegistry` discovers subclasses automatically via reflection.
- **Config persistence.** Always call `Service.Config.NotifyModified()` after mutating persisted fields on `Config` or `CustomNavmeshSettings`, and guard new fields against missing/null values when loading older configs in `Config.Load` / `ConvertConfig`.
- **Settings invariants.** Call `Sanitize()` after mutating `NavmeshSettings` (`CellSize`/`CellHeight > 0` and finite, `PolyMaxVerts >= 3`, `NumTiles` length 3 with power-of-2 values in `[1, 32]`). Use `WithTerritoryOverrides` when layering per-territory fixes onto custom user settings.
- **Commands.** Keep `/vnav` as the primary visible command and `/vnavmesh` as the hidden legacy alias sharing `OnCommand`.
- **Formatting and style.** Match the indentation (tabs vs. 4 spaces) and conventions of the file you are editing; avoid reformatting unrelated code. Files end with a single trailing newline (`git diff --check`).
- **Generated/binary assets.** Do not commit `.vs/`, `obj/`, `bin/`, or `*.user` (`.gitignore`). Do not modify `vnavmesh/packages.lock.json` unless NuGet dependencies change.
- **Documentation and comments.** State contracts, invariants, failure modes, and safe-use requirements concisely. Do not narrate control flow or restate code. Keep `TODO` and `README.md` accurate when behavior changes materially.
- **Conventional Commit message.** After completing the coding task, use the `caveman-commit` skill to generate a concise Conventional Commit message.

## Vendoring / submodule policy

`DotRecast/` is a pinned git submodule pointing to `https://github.com/xanunderscore/DotRecast`. Avoid editing files inside `DotRecast/` directly when implementing plugin features; if an upstream change is genuinely required, update the fork first and bump the submodule commit deliberately, then rebuild `vnavmesh.sln`.

## Editing these instructions

Keep each rule self-contained and grounded in actual repository files and workflows. Remove stale rules rather than accumulating workarounds.
