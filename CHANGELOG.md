**English** | [简体中文](CHANGELOG.zh.md)

# Changelog

This file records notable changes to vnavmesh. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and version headings use [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [v2026.1220.0] - 2026-12-20

### Changed

- Faster flight planning, especially over long distances. Flights can climb over obstacles when there is enough clearance.
- Route variety now also changes the altitude and sideways offset of direct flights and climbs where space permits. Set it to 0% for consistent routes.
- Adapted to the latest version of the upstream DotRecast repository. Offline tests on two cached zone maps showed that ground pathfinding time decreased by approximately 88% and 89%, respectively (64 routes were tested per map; both the old and new versions could reach the destinations completely, and the time taken is the median of 22 batch tests). Navigation data will be rebuilt upon first entering each zone after the update.

### Fixed

- Flight routes now turn in open space before passing through narrow openings instead of clipping adjacent obstacles.
- Ground and flight routes now respect avoidance zones along every detour, including when the direct line is clear.
- Ground routes now reject unreachable destinations and stop on reachable terrain within the requested range.
- Flight routes no longer continue through obstacles to unreachable destinations or repeat the final waypoint.
- Fixed flight path searches getting stuck at fine grid boundaries.
- Custom grid settings now use compatible cell sizes to prevent failed builds and misaligned flight paths.
- Normal builds release intermediate tile data earlier. Custom debug builds still keep it for inspection.
- Reloading resumes a newer interrupted rebuild even when a complete older mesh is cached.
- Recorded seed points persist across restarts. Failed saves show an error and keep the previous file.
- Unloading the plugin no longer blocks on pending movement requests.
- Fixed out-of-bounds writes during flight mesh generation. Existing meshes will rebuild on next load.
- `movedir` and `flydir` now follow the player's facing direction.
- Custom builds no longer replace the active mesh after a zone change or reload.
- Manual reload and rebuild work with automatic loading disabled.
- `SimpleMove` requests now return `false` while navigation is loading or after cancellation, consistent with `Nav.IsReady`.
- The four coordinate commands show usage unless given exactly three finite numbers.
- Pausing movement prevents automatic takeoff and keeps the route from timing out as stuck.

## [v2026.1218.0] - 2026-12-18

### Added

- Add English, Simplified Chinese, and Traditional Chinese localization for the UI, DTR bar, command help, and settings, with automatic Dalamud language detection.
- Add `Heuristic (Natural)` navigation mode alongside `Classic (Shortest)`, with configurable `Route variety (%)` for alternate ground roads, open-area bends, smooth lookahead steering, and flying variation, plus an option to apply route variety to IPC pathfinding.
- Add optional humanized ground movement (separately toggleable for local and third-party movement) with earlier turns, jumps, weaving, steering drift, pauses, optional temporary manual takeoff for mounted jumps, and personality generation/reset.
- Add cancellable and resumable navmesh builds via the top-bar `Cancel` button, `/vnav cancel`, or `Nav.CancelBuild` IPC; interrupted or zone-switched builds resume automatically and rebuild from scratch when mesh settings change.
- Add persistent custom navmesh settings with presets (`Default`, `Stable Direct`, `Natural Variety`, `High Variety`), per-zone override preservation, outdated-mesh rebuild prompts, and `/vnav rebuildall` to clear cache and rebuild.

### Changed

- Consolidate zone status, build progress, and `Reload` / `Rebuild` / `Clear cache & rebuild` / `Cancel` controls into a unified top bar in the main window.
- Replace `Randomness Multiplier` with the unified `Navigation mode` and `Route variety (%)` controls, and improve settings tooltips.
- Clarify that edits in the `Navmesh custom` tab are temporary debug builds with `Import from config` / `Save to config` buttons, and move game collision visualization into the `Collision` debug tab.
- Keep basic mesh status (`Ready` / `Cancelled` / build percentage) visible in the DTR bar when detailed query status is disabled, appending `Pathfinding` / `Moving` as needed.

### Fixed

- Fix stuck detection timing and default speed threshold so movement recovery triggers reliably.
- Prevent `Nav.PathfindCancelAll` IPC from triggering a full navmesh reload.
- Prevent debug-only custom navmesh builds from overwriting the active navmesh or freezing the UI when cancelled, add 3D preview lines for the `Pathfind` test button, and properly disable custom property controls when custom settings are turned off.
- Replace the hardcoded bitmap export path in `Navmesh manager` with an editable path defaulting to the plugin config folder.
- Enforce valid ranges and automatic alignment for custom navmesh settings to prevent broken meshes or disconnected zones.

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/compare/v2026.1220.0...master
[v2026.1220.0]: https://github.com/LolipopJ/ffxiv_navmesh/compare/v2026.1218.0...v2026.1220.0
[v2026.1218.0]: https://github.com/LolipopJ/ffxiv_navmesh/commits/v2026.1218.0
