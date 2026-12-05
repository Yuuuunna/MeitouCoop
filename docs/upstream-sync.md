# 上游同步基准

**Verified**（最终核对截止 2026-12-01 UTC+8；Git 提交区间及 GitHub 远端）：当前对齐
[VlcekM/MeitouClient](https://github.com/VlcekM/MeitouClient) 的
[`025776760`](https://github.com/VlcekM/MeitouClient/commit/025776760)（含 `v0.25.0` 发布与启动器 `v1.24.0` 更新日志），
相对上一同步基线 `05924da69735de1f6eeb9d5290396bd730b9248a` 共纳入 54 个非合并提交。

**Observed**（当前实现）：客户端与服务器共同使用 `meitou-upstream-02577676-authority-2`；旧构建拒绝准入，
两端须同时更新。传输 framing 仍为 protocol 21。权限、接收者隔离和编码见[网络契约](networking.md)
及 [wire 契约](networking-next.md)。

## 联机适配范围

**Observed**（源代码）：

| 功能 | 权威执行与同步 |
| --- | --- |
| 制作站名称目录 | 按接收者所选派系、友好关系及管理权限投影；字段 1073 按 canonical site ID 独立差量更新，撤权和迟到基线遵守 collection 修订规则。 |
| 取下已开锁枷锁 | 命令 156 绑定穿戴者的控制及 membership grant；执行时重验锁与装备。私有字段 2111 提供可操作状态，物品变化走现有库存同步，声音只交给该角色控制者。 |
| 背包暂停与 Drop from loot | 暂停、焦点、关闭后 0.5 秒 jobs 恢复延迟及 held-item custody 均使用实际玩家会话；服务器规则进入兼容摘要、保存恢复及远端只读设置。 |
| 城墙连线与接点 | 一条线只携带一次意图；服务器依据实时节点、研究和地形再生并核对片段，拒绝伪造 snap、错序及无效地形。仅当前命令已成功放置的工地参与 queued-ghost 规则。 |
| Extra Extensions 变量与物品动作 | 世界状态变量、条件及角色 mod 标签在权威端计算并保存；对话身份、余额和权限预检先于扣物及变量变化。可见结果复用库存、对话及世界状态组件。 |
| 流式导航 | 未加载区域请求保留已验证前缀；严格权威模式等待导航发布后继续原命令，旧 world incarnation 查询不能覆盖新世界的加载提示。 |
| 战斗、逮捕与胜利事件 | 战斗 getter、原始武器技能、动物缩放、dodge、XP、隐匿与锁门伤害由服务器计算；胜利声音与对话沿现有可见事件通道同步。 |
| 按角色及位置的显示名称 | 远程 UI 使用客户端数据及已同步 lasting ID，按角色／显示位置分别缓存；首次给 smith 分配 ID 会更新名字缓存。服务器已生成的提示、对话及商店文字保留既有文本发布语义。 |
| Code Mod API v4（移动载具甲板／搭载建筑／乘客／视觉锚点） | 无头 `Meitou.Modding` 与图形端 `Meitou.Game/Mods` 解耦；字段 `1077`（`CarrierFloors` 二进制增量与 1mm/1e-4 静止抖动抑制）、键控字段 `1002`（`Buildings` 按站点 ID 独立差量与默认值省略）、角色二进制字段 `2095`（`Lean` 1B/17B）与 `2114`（`HeldBy` 1B/9B）、`ModVisuals` `1068` 的 `Tracked` 动态位姿增量（不重发字符串定义）及 `SceneLit` 同步；服务端 `WorldPlacement`／`ContentPlacement` 权威校验甲板开放状态、FloorNode 吸附及模组放置豁免／拒绝。 |
| 小队标签危险告警与服务端规则 `CoveredUpgradeFix` | 角色二进制字段 `2115`（`Threatened` 1B）仅向成员阵营玩家投影，非成员 NPC 零流量；`CoveredUpgradeFix` 纳入权威 `GameplayRules`、存档恢复与远端只读设置，连同全部世界修复开关在 `HeadlessWorld` 同步生效。 |
| 多阵营视野共享、工坊配方解锁与己方哨站覆盖 | `SharedSightings` 按派系隔离桶存储，制作工坊配方按工坊所属派系解锁过滤；己方哨站在 `TownsWithOutposts` 中覆盖较远城镇阻挡，同时不将其他玩家阵营哨站视为敌对 NPC 城镇阻挡。 |

上游 AI 代理队长、医疗连续患者选择、生产、交易、存档、导航网格、CJK 字体、live portraits、模组物品图标、
显存管理、天空云层、FSR、SMAA 查表／质量预设、编辑器、启动器及本地化更新已纳入。纯图形选项由客户端本地呈现；权威玩法结果继续通过
现有角色、建筑、库存、事件及保存链传递。保留 Coop 应用身份、发行源、权限模型和多客户端开局。

## 带宽

500 KiB/s/玩家仍为平均优化目标；无新增硬限速、降频、量化或事件丢弃。

**Verified**（2026-11-27 UTC+8，生产 publisher／replica／codec 合成诊断）：128 个制作站每秒改名一次，keyed 目录将
该项增量由 0.7694 降至 0.1177 KiB/s，减少约 84.7%。在每秒 100 个已有 turret 声音的背景上，再加入
每秒一次站点改名、10 次枷锁状态变化及 10 个新声音，合计增量为 1.0973 KiB/s。100 次静态捕获无组件重发。
单次枷锁命令含 reliable framing 为 279 B；四片城墙附一条线意图增加 168 B/次确认。
SMAA 设置只影响本地画面；名称上下文复用既有角色 ID 字段，客户端文字刷新不增加状态组件。

该合成组合的完整速率为 280.7000 应用 KiB/s，或 320.5250 KiB/s（逐应用消息另加 96 B 的预算模型）；
它没有复现旧基准的完整模组视觉、标签及库存负载，不能替代旧 498.00 KiB/s 场景的重新测量，也不能直接相加后
宣称真实链路达标。负载、边界和完整计量见[交互增量测量](networking.md#crafting-and-interaction-increment)。

## Coop 保留修复

**Observed**（Coop 本地实现）：以下行为继续保留，后续上游提供等价覆盖时再移除相应补丁：

- [服从奴隶的逮捕保护](game/economy.md#118-bounty-spotting-and-bounty-hunters)：涵盖 NPC 攻击、排队订单及进行中的逮捕。
- [暗杀感知与显示／执行一致性](game/combat.md#stealth-knock-out)。
- [笼内拾取地面物品](game/carry-loot.md#ground-items-from-a-cage)：保留与原版一致的允许行为。

## 验证与本地验收

**Verified**（2026-11-27 UTC+8，Linux，.NET SDK 11.0.100）：默认 Release 和 `MeitouMetal=true` Release
全解决方案构建各覆盖 16 个项目，均为 0 warning、0 error。完整默认测试串行执行，不过滤 Slow／Bench：

| 测试结果 | 数量 |
| --- | ---: |
| 总数 | 1,960 |
| 通过 | 1,719 |
| 跳过 | 241 |
| 失败／框架错误／未运行 | 0／0／0 |

**Verified**（本地化及源文件检查）：九种语言的 1,949 条消息完整，模板与源代码一致；基准页面脚本通过 Node 语法检查，
`git diff --check` 无错误，`AGENTS.md` 与 `CLAUDE.md` 相同。

**Verified**（仓库回归）：覆盖多玩家窗口／custody 隔离、规则开关、枷锁重锁／撤权／重放、制作站撤权、城墙权威再生、
流式导航前缀末端继续等待及发布后恢复、变量／标签检查点、拒绝对话不得产生副作用、战斗 stat getter，以及
ShownText 双角色／双位置缓存、64 位 ID 远程 UI 往返、文字刷新无组件流量、撤回后迟到基线和 smith 首次分配 ID。

**Verified**（生产网络诊断）：每个十秒场景均保留 100,000 条逐位一致运动记录、500 个可靠检查点及 100 次完整发布，
无 reduced-cadence；声音背景组合中的 1,100 个事件各消费一次，保留新声音类型及枷锁物品身份。

**Remaining acceptance**：本环境没有真实 Kenshi 安装、Vulkan 设备及已配置的原生传输集成产物；Windows 固定哈希用例也不在 Linux 执行。相关跳过不视为通过。
Metal 完成编译检查，未运行 macOS 图形；SMAA 等着色器与真实画面仍需对应设备验收。
真实环境需要验收同／不同派系多客户端的背包暂停、Drop from loot、枷锁、制作站改名与撤权，城墙接点／续线／撤销，
流式导航、战斗与逮捕、Extra Extensions 变量及角色标签的保存恢复，以及断线重入和迟到命令。
逐玩家链路记录应覆盖首次同步、稳态、峰值、丢包重传及重连，并计入加密、ACK 和 UDP/IP 开销；96 B/消息仅为预算模型。
