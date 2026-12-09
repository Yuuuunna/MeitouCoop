# 上游同步基准

**Verified**（最终核对截止 2026-12-05 UTC+8；Git 提交区间及 GitHub 远端）：当前对齐
[VlcekM/MeitouClient](https://github.com/VlcekM/MeitouClient) 的
[`dd5cf1cdb`](https://github.com/VlcekM/MeitouClient/commit/dd5cf1cdb84d3d2ce6acf4ba47cc132ab7675591)（含 `v0.26.0`、`v0.26.1` 及后续主干提交，启动器对齐 `v1.25.0`），
相对上一同步基线 `02577676010e01a349da84e8178fcc9fbd3a1525` 共纳入 243 个非合并提交，并合并对齐 Coop 远端最新 `master`（`87669d6b7`）。

**Observed**（当前实现）：客户端与服务器共同使用 `meitou-upstream-dd5cf1cd-authority-5`；旧构建拒绝准入，
两端须同时更新。传输 framing 仍为 protocol 21。权限、接收者隔离和编码见[网络契约](networking.md)
及 [wire 契约](networking-next.md)。

## 联机适配范围

**Observed**（源代码）：

| 功能 | 权威执行与同步 |
| --- | --- |
| 跨派系队伍 | 命令 175 与接收者组件 1079。队伍权限、视野和标记见[跨派系组队](multiplayer.md#cross-faction-parties)。 |
| 运行时地形补丁（Code Mod API v5 `TerrainPatches`） | 服务端 `TerrainSource` 与 `HeadlessWorld` 使用世界独占 `TerrainEditLayer`（导航、布娃娃碰撞地面、植被障碍与 `WorldTerrain.Ground` 实时联动），检查点持久化 `meitou-terrain.dat`；网络新增键控集合字段 `1078`（2D 平面预测残差 + mod-65536 ZigZag + 高低字节面分离 + Brotli 无损压缩），客户端 `RemotePlayerSession` 自动投递至 `TerrainEditLayer.Shared` 并在断开连接时清空。 |
| 阵型拖拽移动与小队阵型形状 | `CommandProtocol` 注册命令 `62`（`SquadShapeCommand`），形状／领队前置要求 `FactionPermission.ManageSquads`，拖拽间距允许同派系控制该队至少两名存活成员的玩家调整；`MoveOrder.Points` 与 `MoveOrder.Facings` 支持 `CharacterId` 字典序列化与边界校验（`<= 256` 项、有限坐标、键值归属校验）及检查点保存；`SquadView.Shape`／`LeaderAhead` 按接收者视野投影，默认值省略编码。 |
| 机器人修理指令、副手刀刃特效与交易锁定背包 | `TreatOrder.Robot` 区分修理与急救并通过命令线路完整往返；`ModVisualCodec` 同步 `EffectAnchor.Blade`（`0..MaxBlade`）；`PlayerWorldView` 为交易窗口 `HoldsCustomer` 锁定的客户角色保留 `ItemGrid` 投影，且 `TradeSystem` 按玩家会话消费 `SelectCommand` 解除锁定。 |
| 新增服务端世界规则与跨平台确定性数学 | `FormationDrag`、`SquadFormations`、`AnimalStayCloseFix`、`TalkOverStarterFix`、`HungerFloorFix` 纳入权威 `GameplayRules`、兼容摘要、存档恢复与 `HeadlessWorld`；`Meitou.Simulation` 全部超越函数统一走 `StrictMathF`／`SimRotation`，确保 Linux／Windows／macOS 多端确定性一致。 |
| 室内体查询与 `MountCombat` 兼容 | 保留 Coop `ModFrame.InteriorAt(Vector3)` 原有 `(Floor, BuildingId, Covered)` 签名以兼容 `MountCombat`，同时将上游地下掩体查询暴露为 `ModFrame.InteriorVolumeAt(Vector3)`（返回 `ModInterior?`）。 |
| Code Mod API v4（移动载具甲板／搭载建筑／乘客／视觉锚点） | 无头 `Meitou.Modding` 与图形端 `Meitou.Game/Mods` 解耦；字段 `1077`（`CarrierFloors` 二进制增量与 1mm/1e-4 静止抖动抑制）、键控字段 `1002`（`Buildings` 按站点 ID 独立差量与默认值省略）、角色二进制字段 `2095`（`Lean` 1B/17B）与 `2114`（`HeldBy` 1B/9B）、`ModVisuals` `1068` 的 `Tracked` 动态位姿增量及 `SceneLit` 同步；服务端权威校验甲板开放状态与 FloorNode 吸附。 |
| 制作站名称目录、枷锁、背包暂停与城墙连线 | 字段 `1073` 按站点 ID 独立差量同步；命令 `156` 绑定穿戴者控制权与状态重验；背包暂停与 Drop from loot 按实际玩家会话隔离；城墙连线由服务器依据实时节点、研究和地形权威再生校验。 |
| 多阵营视野、工坊解锁、哨站覆盖与角色显示名称 | `SharedSightings` 按派系隔离，工坊配方按所属派系解锁过滤，己方哨站覆盖较远城镇阻挡而不把其他玩家阵营哨站视为敌对 NPC 城镇；远程 UI 按角色／显示位置缓存 lasting ID 显示文本。 |

上游照片模式（Photo Mode）、室内遮罩与地下相机边界、高空卷云／行星反照／湿滑水洼、VRAM 压力守护、Wayland 支持、反馈报告服务（`Meitou.Reports`）、编辑器、启动器及九语种本地化更新已全部纳入。纯图形与本地照片选项由客户端本地呈现；权威玩法结果继续通过现有角色、建筑、库存、事件及检查点链传递。保留 Coop 应用身份、发行源、权限模型和多客户端开局。

## 带宽

500 KiB/s/玩家仍为平均优化目标；无新增硬限速、全局降频、有损量化或事件丢弃。

**Verified**（2026-12-05 UTC+8，生产 `GameStatePublisher`／`GameStateReplica`／codec 实测）：

- **`TerrainPatches`（字段 `1078`）**：
  - 典型平整基地垫高 `257x257` + 局部遮罩道路 `65x65`（原始高度样本与遮罩共 `140,548 B` / `137.25 KiB`）：经 2D ClampedGrad 平面预测与高低字节分离 Brotli 压缩后，单次全量／增量线上负载仅 **`959 B`（`0.94 KiB`，体积缩减 `99.3%`，压缩比约 `146.5x`）**。
  - 稳态无地形变化时：`GameStatePublisher` 基于 `TerrainPatch.Hash` O(1) 比对跳过重编码，稳态带宽为 **`0 B/s`**。
  - 极端高频雕刻保护：仅针对同一补丁键连续修改且单次压缩包超过 `16 KiB` 的不可压缩随机噪声笔刷（`160x160` 30 Hz 连续写入），启用 500 ms（2 Hz）单调窗口合并并在静默后自动补发最终帧，实测最坏情况平均带宽为 **`100.19 KiB/s`**，远低于 **500 KiB/s/玩家** 预算且最终状态逐位一致。
- **阵型与指令同步**：
  - `SquadView.Shape`／`LeaderAhead`：默认 `Line` 与 `false` 通过 `ShouldSerialize` 完全省略，常规小队增量 **`0 B`**；非默认阵型每个小队仅在变更时发送约 `26 B`。
  - `MoveOrder.Points`／`Facings` 与 `SquadShapeCommand`（`62`）：仅在玩家松开鼠标或点击阵型按钮时事件驱动发送一次（20 人编队拖拽约 `0.8 KiB`/次，`SquadShapeCommand` 约 `120 B`/次），稳态 **`0 B/s`**。
  - `EffectAnchor.Blade`：每个模组视觉锚点定义仅增加 `1 B`，稳态续期 **`0 B/s`**。
  - 10 Hz 移动载具甲板激活场景（`Upstream02577676SyncRoundTripsAndCarrierBandwidthStaysWithinBudget`）：实测 **`8.52 KiB/s`**。

既有合成交互诊断与预算边界说明见[交互增量测量](networking.md#crafting-and-interaction-increment)。

## Coop 保留修复

**Observed**（Coop 本地实现）：以下行为继续保留，后续上游提供等价覆盖时再移除相应补丁：

- [服从奴隶的逮捕保护](game/economy.md#118-bounty-spotting-and-bounty-hunters)：涵盖 NPC 攻击、排队订单及进行中的逮捕。
- [暗杀感知与显示／执行一致性](game/combat.md#stealth-knock-out)。
- [笼内拾取地面物品](game/carry-loot.md#ground-items-from-a-cage)：保留与原版一致的允许行为。

## 验证与本地验收

**Verified**（2026-12-05 UTC+8，Linux，.NET SDK 11.0.100）：默认 Release 和 `MeitouMetal=true` Release
全解决方案构建各覆盖 18 个项目，均为 **0 warning、0 error**。CI 快速回归测试套件（`Category!=Slow&Category!=Bench`）：

| 测试结果 | 数量 |
| --- | ---: |
| 总数 | 2,087 |
| 通过 | 2,036 |
| 跳过 | 51 |
| 失败／框架错误／未运行 | 0／0／0 |

**Verified**（本地化、数学确定性与源文件检查）：九种语言目录与模板检查全部通过；`SimulationMathTests` 验证 `Meitou.Simulation` 零平台相关超越函数引用；`GoldenHashTests` 全部 22 组场景在 1／4／16 线程逐位一致并通过固定哈希校验；`git diff --check` 无错误，`AGENTS.md` 与 `CLAUDE.md` 完全一致。

**Remaining acceptance**：本环境没有真实 Kenshi 安装、Vulkan／Metal 图形设备及已编译的原生 `msquic` 传输二进制；相关跳过项不视为通过。合并前需在具备真实 Kenshi 资产与 GPU 的本地环境中进一步验收：多客户端阵型拖拽移动与小队阵型切换、模组运行时地形补丁（`TerrainPatches`）在客户端地形渲染与服务端导航网格上的一致表现、地下室内视图遮罩、照片模式以及多派系断线重连与检查点恢复。
