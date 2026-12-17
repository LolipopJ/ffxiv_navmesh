[English](CHANGELOG.md) | **简体中文**

# 更新日志

本文件记录 vnavmesh 的主要变更。格式遵循 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本 2.0.0](https://semver.org/lang/zh-CN/spec/v2.0.0.html)。

## [Unreleased]

### 新增

- 新增可中断的导航网格构建功能（`/vnav cancel` 命令、顶部操作栏「中断构建」按钮及 `vnavmesh.Nav.CancelBuild` IPC），取消时会彻底中止在途区块任务并在当前区域保持停止，直到手动重载/重建或切换区域时自动触发。
- 新增按区块增量保存的建图断点续建缓存（`.navmesh.part`），中断或切换区域后下次加载会基于已完成区块继续构建；若网格属性或版本发生变化则自动清除过期缓存并重新构建。
- 新增永久生效的自定义导航网格属性设置，可保留按区域定制的覆盖项、在属性变化后自动失效旧缓存，并提供重建当前区域与清空全部缓存的按钮，同时新增 `/vnav rebuildall` 命令。
- 新增按寻路随机度划分的自定义导航网格属性预设（默认、稳定直达、自然分流、高随机路线），在当前区域网格与自定义配置不一致时显示快捷重建提示。
- 新增移动路径的周期性随机重规划，并支持通过多边形边成本扰动与地面路径中间路点偏移实现可选的地面路径扰动。
- 新增可选的地面拐角离墙余量随机化、飞行巡航高度偏置、中间拐点提前切弯容差、转向角速度平滑，以及将已开启的路径扰动应用到第三方 `Nav.Pathfind*` IPC 查询的开关。

### 变更

- 在主窗口顶部统一展示当前区域状态、构建进度条以及 `Reload`、`Rebuild`、`清除缓存并重建` 操作栏，移除配置页与导航网格管理页中重复的构建按钮。
- 在“自定义导航网格”标签页顶部明确提示参数修改默认仅用于单次调试，新增“从配置导入当前自定义参数”与“保存到配置”按钮，并为“加载现有区域自定义覆写”补充仅加载区域代码钩子的说明。
- 关闭 DTR 详细查询状态时，保留基础网格状态（就绪/构建进度%），仅隐藏查询与排队计数并按实际状态追加“寻路中”/“移动中”后缀。
- 将配置项“随机性倍率”更名为“飞行随机性倍率”，明确其仅作用于飞行（体素）寻路。
- 将“始终可视化游戏碰撞体”（`ForceShowGameCollision`）开关从配置页移至碰撞调试标签页内，且启用后仅在该调试页内生效。
- 将地面多边形代价噪声升级为 2D 空间相干低频噪声（噪声查询期间自动关闭 `DT_FINDPATH_ANY_ANGLE` 射线捷径），将中间路点偏移约束在前向扇区并保持单次行程同侧弧线偏置，并为 `range >= 1.0` 的地面查询补充目标容差内随机落点。

### 修复

- 禁止“仅重建场景提取”覆盖当前运行时导航网格，新增可选的“应用到当前运行时网格”开关并通过主线程调度替换网格，同时改为基于 `CancellationToken` 异步取消自定义构建以避免阻塞 UI 线程。
- 将 `StuckTolerance` 默认值调整为 `0.5f` 以对齐滑块区间，在 `FollowPath` 中改用 `TotalSeconds` 并增加 `delta > 0f` 保护，同时将提示文案修正为每秒最小移动距离（速度阈值）。
- 移除 Navmesh Manager 调试页中硬编码的 `D:\navmesh.bmp` 导出路径，改为默认指向插件配置目录的可编辑路径输入框，并补充目录创建与聊天栏/日志反馈。
- 在 `NavmeshSettings.Draw()` 中实际执行范围裁剪、步进值与 `Sanitize()` 校验，将 `EdgeJumpMaxDrop` 上限提升至 `1000`，并将 `NumTiles` 改为 2 的幂下拉选择框（`1`–`32`）。
- 为 Navmesh Custom 标签页的 `Pathfind` 按钮缓存寻路结果并绘制 3D 调试预览线与路点数量。
- 未启用自定义导航网格属性时，一并禁用“恢复默认属性”按钮和“自定义导航网格属性”折叠区域。
- 修正 Recast 参数本地化说明（`AgentMaxClimb`、`DetailMaxSampleError`、`RegionMergeSize`）并补全 7 个边缘攀爬/跳跃下落链接参数的说明文案。
- 将后台定期重规划查询与对外暴露的 `Nav.PathfindInProgress` / `Nav.PathfindNumQueued` IPC 计数完全隔离，并在 `FollowPath.ReplaceWaypoints` 丢弃前导路点前增加线段垂距与导航网格/体素视线校验以防止切角撞墙。
- 将 `vnavmesh.Nav.PathfindCancelAll` IPC 与全量导航网格重载解耦，通过独立查询取消令牌仅取消排队及进行中的寻路任务。
- 加固自定义 `NavmeshSettings` 参数校验并在提交/加载时自动调优到最近可用值（将 `CellSize` 贴齐为 `tileWidth` 的整除值以避免跨 Tile 断连、限制 `PolyMaxVerts <= 6`、保证 `AgentHeight`/`AgentMaxClimb >= CellHeight`、`DetailSampleDist` 为 `0` 或 `>= 0.9`、`Min <= Max` 区间有效及飞行体素容量上限），并修正 `NavmeshBuilder` 的 Tile 体素取整误差。

[unreleased]: https://github.com/LolipopJ/ffxiv_navmesh/commits/master
