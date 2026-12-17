[English](CHANGELOG.md) | **简体中文**

# 更新日志

本文件记录 vnavmesh 的主要变更。格式遵循 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本 2.0.0](https://semver.org/lang/zh-CN/spec/v2.0.0.html)。

## [Unreleased]

### 新增

- 新增永久生效的自定义导航网格属性设置，可保留按区域定制的覆盖项、在属性变化后自动失效旧缓存，并提供重建当前区域与清空全部缓存的按钮，同时新增 `/vnav rebuildall` 命令。
- 新增移动路径的周期性随机重规划，并支持通过多边形边成本扰动与地面路径中间路点偏移实现可选的地面路径扰动。

### 修复

- 禁止“仅重建场景提取”覆盖当前运行时导航网格，新增可选的“应用到当前运行时网格”开关并通过主线程调度替换网格，同时改为基于 `CancellationToken` 异步取消自定义构建以避免阻塞 UI 线程。
- 将 `StuckTolerance` 默认值调整为 `0.5f` 以对齐滑块区间，在 `FollowPath` 中改用 `TotalSeconds` 并增加 `delta > 0f` 保护，同时将提示文案修正为每秒最小移动距离（速度阈值）。
- 移除 Navmesh Manager 调试页中硬编码的 `D:\navmesh.bmp` 导出路径，改为默认指向插件配置目录的可编辑路径输入框，并补充目录创建与聊天栏/日志反馈。

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/commits/master
