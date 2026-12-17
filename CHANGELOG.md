**English** | [简体中文](CHANGELOG.zh.md)

# Changelog

This file records notable changes to vnavmesh. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and version headings use [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Add permanent custom navmesh property settings with optional per-territory overrides, automatic cache invalidation, and rebuild/clear-cache controls, including the `/vnav rebuildall` command.
- Add periodic random replanning for active paths, plus optional ground path perturbation through polygon edge cost noise and intermediate waypoint offsets.

### Fixed

- Prevent custom extract-only rebuilds from overwriting the runtime navmesh, marshal optional runtime mesh replacement onto the main thread, and cancel custom builds asynchronously without blocking the UI thread.
- Align the default `StuckTolerance` (`0.5f`) with its slider range, guard `FollowPath` stuck speed calculations against zero/negative frame deltas using `TotalSeconds`, and clarify the tooltip as a per-second speed threshold.
- Replace the hardcoded `D:\navmesh.bmp` export path in the Navmesh Manager debug tab with an editable path defaulting to the plugin config directory, with directory creation and chat/log feedback.

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/commits/master
