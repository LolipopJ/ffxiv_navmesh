[English](CHANGELOG.md) | **简体中文**

# 更新日志

本文件记录 vnavmesh 的主要变更。格式遵循 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本 2.0.0](https://semver.org/lang/zh-CN/spec/v2.0.0.html)。

## [Unreleased]

### 新增

- 新增永久生效的自定义导航网格属性设置，可保留按区域定制的覆盖项、在属性变化后自动失效旧缓存，并提供重建当前区域与清空全部缓存的按钮，同时新增 `/vnav rebuildall` 命令。
- 新增移动路径的周期性随机重规划，并支持通过多边形边成本扰动与地面路径中间路点偏移实现可选的地面路径扰动。

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/commits/master
