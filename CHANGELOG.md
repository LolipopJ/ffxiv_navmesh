**English** | [简体中文](CHANGELOG.zh.md)

# Changelog

This file records notable changes to vnavmesh. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and version headings use [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Add cancellable navmesh builds (`/vnav cancel`, top-bar Cancel button, and `vnavmesh.Nav.CancelBuild` IPC) that halt in-flight tile workers cleanly and stay idle in the current zone until manually reloaded/rebuilt or entering another zone.
- Add resumable per-tile build checkpoints (`.navmesh.part`) so interrupted or zone-switched builds continue from completed tiles on next load, automatically invalidating and rebuilding from scratch when mesh settings or versions change.
- Add permanent custom navmesh property settings with optional per-territory overrides, automatic cache invalidation, and rebuild/clear-cache controls, including the `/vnav rebuildall` command.
- Add randomness-oriented custom navmesh property presets (`Default`, `Stable Direct`, `Natural Variety`, `High Variety`) with an inline rebuild prompt when the loaded zone mesh is outdated.
- Add periodic random replanning for active paths, plus optional ground path perturbation through polygon edge cost noise and intermediate waypoint offsets.
- Add optional ground corner clearance jitter, flying cruise altitude bias, intermediate waypoint corner-cut tolerance, turn-rate smoothing, and a toggle to apply enabled perturbations to third-party `Nav.Pathfind*` IPC queries.

### Changed

- Consolidate `Reload`, `Rebuild`, `Clear cache & rebuild`, build progress, and active zone key into a unified action bar at the top of the main window, removing duplicate build buttons from the Config and Navmesh Manager tabs.
- Clarify that Navmesh Custom edits are one-off debug overrides, add buttons to import from or save to Config's custom navmesh settings, and add a help marker explaining that `Load existing territory customization` only applies code hooks.
- Keep the base mesh status (`Ready` / build percentage) visible in DTR when detailed query status is disabled, appending concise `Pathfinding` and `Moving` suffixes instead of replacing the entire status.
- Rename the `Randomness Multiplier` setting label to `Flying randomness multiplier` to clarify that it applies only to flying (voxel) pathfinding.
- Move the `ForceShowGameCollision` toggle from the Config tab into the Collision debug tab and scope collision visualization to that tab only.
- Upgrade ground cost noise to 2D spatially coherent noise (disabling `DT_FINDPATH_ANY_ANGLE` raycast shortcutting during noisy queries), constrain waypoint offset relays to a forward sector with per-trip lateral-side consistency, and add goal-tolerance jitter for ground queries with `range >= 1.0`.

### Fixed

- Prevent custom extract-only rebuilds from overwriting the runtime navmesh, marshal optional runtime mesh replacement onto the main thread, and cancel custom builds asynchronously without blocking the UI thread.
- Align the default `StuckTolerance` (`0.5f`) with its slider range, guard `FollowPath` stuck speed calculations against zero/negative frame deltas using `TotalSeconds`, and clarify the tooltip as a per-second speed threshold.
- Replace the hardcoded `D:\navmesh.bmp` export path in the Navmesh Manager debug tab with an editable path defaulting to the plugin config directory, with directory creation and chat/log feedback.
- Enforce min/max clamping, step increments, and sanitization in `NavmeshSettings.Draw()`, raise `EdgeJumpMaxDrop` upper bound to `1000`, and switch `NumTiles` inputs to power-of-2 dropdowns (`1`–`32`).
- Cache and render 3D debug preview lines (with waypoint count) for the `Pathfind` test button in the Navmesh Custom tab.
- Disable the `Restore default properties` button and `Custom Navmesh Properties` section in Config when custom navmesh settings are turned off.
- Correct Recast parameter help tooltips (`AgentMaxClimb`, `DetailMaxSampleError`, `RegionMergeSize`) and document all seven edge climb/jump link parameters across all locales.
- Isolate background periodic replanning queries from externally exposed `Nav.PathfindInProgress` and `Nav.PathfindNumQueued` IPC counters, and require corridor-distance and navmesh/volume line-of-sight checks before pruning leading waypoints in `FollowPath.ReplaceWaypoints`.
- Decouple `vnavmesh.Nav.PathfindCancelAll` IPC from full navmesh reloads by cancelling only queued and in-progress pathfinding queries via a dedicated query cancellation token.
- Auto-tune custom `NavmeshSettings` values to the nearest valid constraint on commit/load (snapping `CellSize` to divide `tileWidth` so inter-tile links stay connected, capping `PolyMaxVerts` at `6`, enforcing `AgentHeight`/`AgentMaxClimb >= CellHeight`, `DetailSampleDist` in `0` or `>= 0.9`, `Min <= Max` bounds, and voxelizer capacity limits) and guard tile voxel rounding in `NavmeshBuilder`.

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/commits/master
