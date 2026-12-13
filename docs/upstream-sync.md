# 上游同步基准

**Verified**（Git 祖先关系）：当前上游基准为 [VlcekM/MeitouClient `d6c910840`](https://github.com/VlcekM/MeitouClient/commit/d6c9108409757fcf2d5b4fe9cbf32d258ab6f98e)。

**Observed**（当前实现）：联机双方须使用相同的构建标识，见[网络契约](networking.md)及 [wire 契约](networking-next.md)。

## 联机适配范围

**Observed**（源代码）：

| 功能 | 权威执行与同步 |
| --- | --- |
| 跨派系队伍 | 成员权限、视野和标记见[跨派系组队](multiplayer.md#cross-faction-parties)。 |
| 建筑改名、建造预览与完工通知 | 改名确认使用界面捕获的站点和根节点修订，服务端复核派系权限；高度和坡度通过既有建造计划坐标和旋转提交。完工通知只发给建筑所属派系，且只附带同派系哨站的名称。 |
| 援助、暗杀、闯入与家具地面 | 援助选敌、AI 闯入判定和移动由服务端模拟；暗杀判定与界面复用同一份感知结果。无新增协议字段。 |
| HUD、本地音效及贡献者界面 | HUD 翻译已同步的目标文字；植被音效随已同步的玩家哨站重算。贡献者界面为本地展示。 |
| 运行时地表贴图／生态域／区域补丁（Code Mod API v6–v8 `GroundMaps` / `MapPatches`） | 服务端 `HeadlessWorld` 与本地 `WorldSession` 将 `World.Maps` 实时投递至世界专属 `TerrainEditLayer`，检查点持久化 `meitou-maps.dat`；网络新增键控集合字段 `1079`（按 `"p:<id>"`、`"b:<id>"`、`"a:<id>"` 键控，采用 2D ClampedGrad 平面预测残差 + Brotli Fastest 无损压缩 + 局部 `Owns` 位掩码与 `Biome` 头 + `ExpandedSize` 解压边界防护），远程客户端由 `RemotePlayerSession` 自动同步至 `TerrainEditLayer.Shared` 并在断开连接时清空。 |
| 模组自定义容器分区与多容器检视（Code Mod API v6–v8 `ContainerSections` / `ShowContainers`） | `CommandProtocol` 注册会话视角命令 `186`（`ShowContainers`，上限 `64` 个唯一非空站点 ID），`PlayerWorldView` 按玩家会话与可见性投影 `ContainerSections`（字段 `1080`）、`OpenContainer`（`1081`）、`ContainerOpenings`（`1082`）与 `TheftContainers`（`1083`）；`ClientCommandBinding` 为非网格模组容器分区的 `LiftItem`／`PlaceHeld` 自动绑定 `ContainerSections.Revision` 并经 `ProductionSystem.StorageOwner` 校验派系权限。 |
| 已建建筑平移旋转与制作队列拖拽重排（`MoveBuilding` / `MoveCraft`） | `CommandProtocol` 注册命令 `104`（`MoveBuilding`，单位四元数与有限坐标线校验，绑定 `SiteRevision` + `RootRevision` + `FactionPermission.Build`）与命令 `89`（`MoveCraft`，绑定 `ControlRevision` + `ExpectedRevision` 与预期配方快照）；`WorldPlacement.Check(..., ignoreSite)` 保持纯只读校验，客户端 `BuildGizmo`、`BuildMode` 与 `ProductionWindows` 全量走 `IPlayerSession.Submit` 权威提交。 |
| 多模组物品标签（`ItemTags`）与远端动画归一化一致性 | `WorldViewCodec` 同时抑制内联 `ModTag` 与多模组 `\u001e/\u001f` 分隔 `Tags`，统一映射至 `ModTagDigest` 与 `ItemTagCollection`（`1069`）去重字典；`AnimationWeightNormalization.Fill` 与上游 `AnimationSystem.Fill` 对齐，确保远端姿态混合与服务端逐帧一致。 |
| 新增服务端世界规则与多派系权威隔离 | `ArmOutKickFix`、`BedNodeFix`、`KidnapRescueFix`、`FollowerDefenceFix`、`AnimalBedFix`、`RelaxWithLeaderFix`、`FreedThanksFix`、`FullHaulLoads`、`TakeIntoBackpack` 全量接入 `GameplayRules`、兼容握手摘要、`HeadlessWorld` 与 `ServerRuleValues`；`SquadMemory`、`CarrySystem`（`Arm`／`Scavenge`／`StealthKoChance`）及新原生 HUD Dock（`CommandDock`、`SquadDock`、`OutpostDock`、`HudBanners`）均按多玩家派系与 `IPlayerSession` 权威隔离。 |
| 运行时地形高度补丁（Code Mod API v5 `TerrainPatches`）与小队阵型 | 继续保留字段 `1078`（`TerrainPatches` 2D 预测残差 + 高低字节分离 Brotli）、命令 `62`（`SquadShapeCommand`）、`MoveOrder.Points/Facings`、`ModFrame.InteriorAt`（兼容 `MountCombat`）与 `ModFrame.InteriorVolumeAt`。 |

上游 `GameHost` 重构、原生自绘 HUD Dock（命令栏／小队栏／哨站栏／横幅）、建筑平移 Gizmo、游戏内工坊队列排序、Code Mod API v6–v8、图形管线优化、编辑器、启动器及九语种本地化更新已全部纳入。纯本地开发／编辑宿主（`LevelEditorHost`、`CharacterEditorHost`、`DevConsoleHost`、`AgentWorld`）与设置联动在远端联机会话下均已施加权威守卫。

## 带宽

每玩家稳态双向合计的 [120 秒平均带宽目标](networking-next.md#acceptance-gates-requirements-not-measured-achievements)为 **100 KB/s**（100,000 B/s，约 97.66 KiB/s）。超标如实记录，禁止为达标而硬限速、截断数据、全局降频、有损量化、丢弃事件或延迟操作。

**Verified**（2026-12-10 UTC+8，生产 `GameStatePublisher`／`GameStateReplica`／`CommandProtocol` 实测）：

- **`MapPatches`（字段 `1079`，含 `Paint` + `Biome` + `Area` 三层地表补丁）**：
  - 典型三层复合补丁（4 通道道路混合贴图 `32x16x4` + 局部 `Owns` 掩码、生态域补丁 `32x16`、区域着色补丁 `64x64x3`，原始像素负载 **`14,848 B` / `14.50 KiB`**）：经 2D ClampedGrad 平面预测与 Brotli 压缩后，单次增量线上负载仅 **`464 B`（`0.45 KiB`，体积缩减 `96.9%`，压缩比约 `32.0x`）**。
  - 稳态无补丁变化时：`GameStatePublisher` 基于 `MapPatch.Hash` O(1) 比对跳过重编码，稳态带宽为 **`0 B/s`**。
  - 极端高频涂刷保护：针对同一补丁键连续 30 Hz 写入的不可压缩随机噪声 `128x128` 4 通道画笔（原始输入高达 `1,920 KiB/s`），`MapPatchPublication` 启用 500 ms（2 Hz）单调窗口合并并在静默后补发最终帧，该压力场景的补丁负载为 **`192.41 KiB/s`**，最终状态逐位一致。
- **`ContainerSections`（字段 `1080`）与新增权威指令**：
  - 携带多模组 `ItemTags` 的模组自定义容器分区单次打开增量仅 **`585 B`**，稳态无变化时 **`0 B/s`**（多模组标签经 `1069` 内容寻址字典去重）。
  - 事件驱动权威指令单包负载：`MoveBuilding`（`104`）= **`359 B`**，`MoveCraft`（`89`）= **`238 B`**，`ShowContainers`（`186`）= **`178 B`**，仅在玩家交互瞬间发送一次，稳态 **`0 B/s`**。
- **`TerrainPatches`（字段 `1078`）与移动载具甲板（既有基线保持）**：
  - `257x257` + `65x65` 地形高度补丁单次增量 **`959 B`**（原始 `137.25 KiB`），30 Hz 随机噪声极端雕刻合并后 **`100.19 KiB/s`**，稳态 **`0 B/s`**；10 Hz 移动载具甲板场景 **`8.52 KiB/s`**。

随机涂刷和雕刻两项的补丁负载均已超过单玩家目标。上述数据只计相关组件，完整验收需测量实机双向流量。合成交互诊断见[交互增量测量](networking.md#crafting-and-interaction-increment)。

## Coop 保留修复

**Observed**（Coop 本地实现）：以下行为继续保留，后续上游提供等价覆盖时再移除相应补丁：

- [服从奴隶的逮捕保护](game/economy.md#118-bounty-spotting-and-bounty-hunters)：涵盖 NPC 攻击、排队订单及进行中的逮捕。
- [暗杀感知与显示／执行一致性](game/combat.md#stealth-knock-out)。
- [笼内拾取地面物品](game/carry-loot.md#ground-items-from-a-cage)：保留与原版一致的允许行为。

## 回归覆盖

**Verified**（自动化测试）：`Upstream140c8e58SyncTests` 检查协议往返、修订绑定和带宽；`SimulationMathTests` 检查模拟层的确定性数学调用，`GoldenHashTests` 校验多线程模拟哈希。
