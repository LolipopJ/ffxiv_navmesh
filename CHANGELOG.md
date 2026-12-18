**English** | [简体中文](CHANGELOG.zh.md)

# Changelog

This file records notable changes to vnavmesh. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and version headings use [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Add optional humanized ground movement with earlier turns, jumps, weaving and pauses.
- Add cancellable navmesh builds via the top-bar Cancel button, `/vnav cancel`, or IPC; cancelled zones stay idle until manually reloaded/rebuilt or entering another zone.
- Add resumable build progress so interrupted or zone-switched builds continue where they left off on next load, automatically rebuilding from scratch when mesh settings change.
- Add persistent custom navmesh settings with presets (`Default`, `Stable Direct`, `Natural Variety`, `High Variety`), per-zone override support, outdated-mesh rebuild prompts, and `/vnav rebuildall` to clear cache and rebuild.
- Add path randomization and smoothing options: periodic replanning, ground route variation, corner clearance, flying cruise altitude bias, corner-cut smoothing, turn-rate smoothing, and an option to apply route variation to IPC pathfinding.

### Changed

- Consolidate zone status, build progress, and `Reload` / `Rebuild` / `Clear cache & rebuild` controls into a unified top bar in the main window.
- Clarify that edits in the Navmesh Custom tab are temporary debug overrides, with quick buttons to import from or save to Config settings.
- Keep basic mesh status (`Ready` / build percentage) visible in the DTR bar when detailed query status is disabled, appending `Pathfinding` / `Moving` as needed.
- Rename `Randomness Multiplier` to `Flying randomness multiplier` and move game collision visualization into the Collision debug tab.
- Improve ground path randomization for smoother, more natural routes without abrupt zigzags or shortcuts.

### Fixed

- Reduce wall-hugging and unnecessary turns on open ground. Characters can now skip detour points when there is enough room to pass safely.
- Prevent debug-only custom navmesh builds from unintentionally overwriting the active navmesh or freezing the UI when cancelled.
- Fix stuck detection timing and default speed threshold so movement recovery triggers reliably.
- Replace the hardcoded bitmap export path in Navmesh Manager with an editable path defaulting to the plugin config folder.
- Enforce valid ranges and automatic snapping for custom navmesh settings to prevent broken meshes or disconnected tiles, and improve Recast parameter tooltips.
- Render 3D preview lines for the `Pathfind` test button in the Navmesh Custom tab, and properly disable custom property controls when custom settings are turned off.
- Prevent background path replanning from affecting external pathfinding status counters or cutting corners into walls, and keep `PathfindCancelAll` IPC from triggering a full navmesh reload.

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/commits/master
