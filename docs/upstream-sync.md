# 上游同步基准

**Verified**（最终核对截止 2026-12-10 UTC+8；Git 提交区间及 GitHub 远端）：当前对齐
[VlcekM/MeitouClient](https://github.com/VlcekM/MeitouClient) 的
[`140c8e58a`](https://github.com/VlcekM/MeitouClient/commit/140c8e58a236764afe44a99cc14c99083982d374)（含 `v0.26.2`、`v0.27.0`、`v0.28.0` 及后续主干提交），
相对上一同步基线 `dd5cf1cdb84d3d2ce6acf4ba47cc132ab7675591` 共纳入 338 个非合并提交，并对齐 Coop 远端 `master`（`1487369c5`）。

**Observed**（当前实现）：客户端与服务器共同使用 `meitou-upstream-140c8e58-authority-1`；旧构建拒绝准入，
两端须同时更新。传输 framing 仍为 protocol 21。权限、接收者隔离和编码见[网络契约](networking.md)
及 [wire 契约](networking-next.md)。

## 联机适配范围

**Observed**（源代码）：

| 功能 | 权威执行与同步 |
| --- | --- |
| 运行时地表贴图／生态域／区域补丁（Code Mod API v6–v8 `GroundMaps` / `MapPatches`） | 服务端 `HeadlessWorld` 与本地 `WorldSession` 将 `World.Maps` 实时投递至世界专属 `TerrainEditLayer`，检查点持久化 `meitou-maps.dat`；网络新增键控集合字段 `1079`（按 `"p:<id>"`、`"b:<id>"`、`"a:<id>"` 键控，采用 2D ClampedGrad 平面预测残差 + Brotli Fastest 无损压缩 + 局部 `Owns` 位掩码与 `Biome` 头 + `ExpandedSize` 解压边界防护），远程客户端由 `RemotePlayerSession` 自动同步至 `TerrainEditLayer.Shared` 并在断开连接时清空。 |
| 模组自定义容器分区与多容器检视（Code Mod API v6–v8 `ContainerSections` / `ShowContainers`） | `CommandProtocol` 注册会话视角命令 `186`（`ShowContainers`，上限 `64` 个唯一非空站点 ID），`PlayerWorldView` 按玩家会话与可见性投影 `ContainerSections`（字段 `1080`）、`OpenContainer`（`1081`）、`ContainerOpenings`（`1082`）与 `TheftContainers`（`1083`）；`ClientCommandBinding` 为非网格模组容器分区的 `LiftItem`／`PlaceHeld` 自动绑定 `ContainerSections.Revision` 并经 `ProductionSystem.StorageOwner` 校验派系权限。 |
| 已建建筑平移旋转与制作队列拖拽重排（`MoveBuilding` / `MoveCraft`） | `CommandProtocol` 注册命令 `104`（`MoveBuilding`，单位四元数与有限坐标线校验，绑定 `SiteRevision` + `RootRevision` + `FactionPermission.Build`）与命令 `89`（`MoveCraft`，绑定 `ControlRevision` + `ExpectedRevision` 与预期配方快照）；`WorldPlacement.Check(..., ignoreSite)` 保持纯只读校验，客户端 `BuildGizmo`、`BuildMode` 与 `ProductionWindows` 全量走 `IPlayerSession.Submit` 权威提交。 |
| 多模组物品标签（`ItemTags`）与远端动画归一化一致性 | `WorldViewCodec` 同时抑制内联 `ModTag` 与多模组 `\u001e/\u001f` 分隔 `Tags`，统一映射至 `ModTagDigest` 与 `ItemTagCollection`（`1069`）去重字典；`AnimationWeightNormalization.Fill` 与上游 `AnimationSystem.Fill` 对齐，确保远端姿态混合与服务端逐帧一致。 |
| 新增服务端世界规则与多派系权威隔离 | `ArmOutKickFix`、`BedNodeFix`、`KidnapRescueFix`、`FollowerDefenceFix`、`AnimalBedFix`、`RelaxWithLeaderFix`、`FreedThanksFix`、`FullHaulLoads`、`TakeIntoBackpack` 全量接入 `GameplayRules`、兼容握手摘要、`HeadlessWorld` 与 `ServerRuleValues`；`SquadMemory`、`CarrySystem`（`Arm`／`Scavenge`／`StealthKoChance`）及新原生 HUD Dock（`CommandDock`、`SquadDock`、`OutpostDock`、`HudBanners`）均按多玩家派系与 `IPlayerSession` 权威隔离。 |
| 运行时地形高度补丁（Code Mod API v5 `TerrainPatches`）与小队阵型 | 继续保留字段 `1078`（`TerrainPatches` 2D 预测残差 + 高低字节分离 Brotli）、命令 `62`（`SquadShapeCommand`）、`MoveOrder.Points/Facings`、`ModFrame.InteriorAt`（兼容 `MountCombat`）与 `ModFrame.InteriorVolumeAt`。 |

上游 `GameHost` 重构、原生自绘 HUD Dock（命令栏／小队栏／哨站栏／横幅）、建筑平移 Gizmo、游戏内工坊队列排序、Code Mod API v6–v8、图形管线优化、编辑器、启动器及九语种本地化更新已全部纳入。纯本地开发／编辑宿主（`LevelEditorHost`、`CharacterEditorHost`、`DevConsoleHost`、`AgentWorld`）与设置联动在远端联机会话下均已施加权威守卫。

## 带宽

500 KiB/s/玩家仍为平均优化目标；无新增硬限速、全局降频、有损量化或事件丢弃。

**Verified**（2026-12-10 UTC+8，生产 `GameStatePublisher`／`GameStateReplica`／`CommandProtocol` 实测）：

- **`MapPatches`（字段 `1079`，含 `Paint` + `Biome` + `Area` 三层地表补丁）**：
  - 典型三层复合补丁（4 通道道路混合贴图 `32x16x4` + 局部 `Owns` 掩码、生态域补丁 `32x16`、区域着色补丁 `64x64x3`，原始像素负载 **`14,848 B` / `14.50 KiB`**）：经 2D ClampedGrad 平面预测与 Brotli 压缩后，单次增量线上负载仅 **`464 B`（`0.45 KiB`，体积缩减 `96.9%`，压缩比约 `32.0x`）**。
  - 稳态无补丁变化时：`GameStatePublisher` 基于 `MapPatch.Hash` O(1) 比对跳过重编码，稳态带宽为 **`0 B/s`**。
  - 极端高频涂刷保护：针对同一补丁键连续 30 Hz 写入的不可压缩随机噪声 `128x128` 4 通道画笔（原始输入高达 `1,920 KiB/s`），`MapPatchPublication` 启用 500 ms（2 Hz）单调窗口合并并在静默后补发最终帧，实测最坏情况平均带宽为 **`192.41 KiB/s`**，稳定控制在 **500 KiB/s/玩家** 预算的 `38.5%` 以内，且最终状态逐位一致。
- **`ContainerSections`（字段 `1080`）与新增权威指令**：
  - 携带多模组 `ItemTags` 的模组自定义容器分区单次打开增量仅 **`585 B`**，稳态无变化时 **`0 B/s`**（多模组标签经 `1069` 内容寻址字典去重）。
  - 事件驱动权威指令单包负载：`MoveBuilding`（`104`）= **`359 B`**，`MoveCraft`（`89`）= **`238 B`**，`ShowContainers`（`186`）= **`178 B`**，仅在玩家交互瞬间发送一次，稳态 **`0 B/s`**。
- **`TerrainPatches`（字段 `1078`）与移动载具甲板（既有基线保持）**：
  - `257x257` + `65x65` 地形高度补丁单次增量 **`959 B`**（原始 `137.25 KiB`），30 Hz 随机噪声极端雕刻合并后 **`100.19 KiB/s`**，稳态 **`0 B/s`**；10 Hz 移动载具甲板场景 **`8.52 KiB/s`**。

既有合成交互诊断与预算边界说明见[交互增量测量](networking.md#crafting-and-interaction-increment)。

## Coop 保留修复

**Observed**（Coop 本地实现）：以下行为继续保留，后续上游提供等价覆盖时再移除相应补丁：

- [服从奴隶的逮捕保护](game/economy.md#118-bounty-spotting-and-bounty-hunters)：涵盖 NPC 攻击、排队订单及进行中的逮捕。
- [暗杀感知与显示／执行一致性](game/combat.md#stealth-knock-out)。
- [笼内拾取地面物品](game/carry-loot.md#ground-items-from-a-cage)：保留与原版一致的允许行为。

## 验证与本地验收

**Verified**（2026-12-10 UTC+8，Linux，.NET SDK 11.0.100）：默认 Vulkan Release 和 `MeitouMetal=true` Metal Release
全解决方案构建各覆盖 18 个项目，均为 **0 warning、0 error**。CI 快速回归测试套件（`Category!=Slow&Category!=Bench`）：

| 测试结果 | 数量 |
| --- | ---: |
| 总数 | 2,216 |
| 通过 | 2,161 |
| 跳过 | 55 |
| 失败／框架错误／未运行 | 0／0／0 |

**Verified**（本地化、数学确定性与源文件检查）：九种语言目录与模板检查全部通过；`SimulationMathTests` 验证 `Meitou.Simulation` 零平台相关超越函数引用；`GoldenHashTests` 全部场景在多线程下逐位一致并通过固定哈希校验；`Upstream140c8e58SyncTests` 全部通过；`git diff --check` 无错误，`AGENTS.md` 与 `CLAUDE.md` 完全一致。

**Remaining acceptance**：本环境没有真实 Kenshi 安装、Vulkan／Metal 图形设备及已编译的原生 `msquic` 传输二进制；相关跳过项不视为通过。合并前需在具备真实 Kenshi 资产与 GPU 的本地环境中进一步验收：多客户端建筑平移旋转（`MoveBuilding`）与制作队列重排（`MoveCraft`）、模组自定义容器分区（`ShowContainers`／`ContainerSections`）跨玩家存取、模组运行时地表补丁（`GroundMaps`：`Paint`／`Biome`／`Area`）渲染一致性、新原生 HUD Dock 在多派系联机会话下的交互，以及断线重连与检查点恢复。
