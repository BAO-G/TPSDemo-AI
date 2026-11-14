# 多人联机改造方案

> **文档版本**：v1.2（**已确认**，D14~D17 于 2026-11-14 落定；D14 于当日晚修订为直连模式） | **起草日期**：2026-11-14 | **性质**：联网改造唯一实施基准
> **上游文档**：[DEVELOPMENT_PLAN.md](DEVELOPMENT_PLAN.md)（总规划，D1~D17） | [DEVLOG.md](DEVLOG.md)（开发历史与坑库）
> **范围变更记录**：DEVELOPMENT_PLAN §2.3 原列"多人联机"为 Out of Scope——用户 2026-11-14 决定转向联机改造（学习目的），§2.3 已同步修订；开发分支 `feature/multiplayer`

---

## 1. 现状架构评估（改造起点）

### 1.1 代码规模

41 个 C# 脚本、约 5100 行，单机单场景（SampleScene + MainMenu）。

### 1.2 对联网有利的基础（保持，勿倒退）

- **GameEvents 静态事件总线**：跨系统解耦良好，逻辑层与表现层（特效/音效/UI）基本分离
- **SO 数据驱动**：WeaponData / WaveConfig，战斗与波次参数不在代码里
- **敌人 AI 已是状态机**（Patrol/Hunt/Chase/Attack/Search/Dead）：天然适合服务器独占模拟，客户端只跟随状态
- **对象池/特效全部表现层化**：曳光、弹痕、命中粒子本就是"事件驱动的本地表现"，联网后几乎不用动

### 1.3 联网阻碍点（单玩家假设清单，已逐条核对源码）

| # | 阻碍点 | 位置 |
|---|--------|------|
| B1 | 全项目唯一玩家 `GameObject.FindWithTag("Player")` | `EnemyBase.Start` |
| B2 | 射击/投掷方向取自 `Camera.main`（服务器端拿不到相机） | `FirearmWeapon.Shoot`、`GrenadeThrower.Throw` |
| B3 | 客户端本地直接结算伤害（直接调 TakeDamage） | `FirearmWeapon.ApplyHit`、`Grenade.Explode` |
| B4 | 感知/噪音一对一绑定（单个玩家 Transform） | `EnemyPerception`、`PlayerNoiseEmitter`、`EnemyWaveGenerator`（经 `grenadeThrower` 取玩家位置） |
| B5 | 事件无玩家身份（OnPlayerShot 不带 shooter） | `GameEvents` 全部 24+ 事件 |
| B6 | `timeScale=0` 暂停（多人下不可能冻结世界） | `GameManager.Pause` 及全链路 WaitForSeconds |
| B7 | 场景重载式重开（整局重置=整场景重载） | `GameManager.Restart` / `ReturnToMenu` |
| B8 | 单例/静态：GameManager.Instance、ObjectPool 静态、GameSettings 静态 | 前者需重构；后两者定性为"每客户端本地设施"可保留 |

---

## 2. 联网架构选型

### 2.1 结论

**客户端-服务器（C/S）+ Listen Server（主机即服务器）+ Netcode for GameObjects（NGO）+ Unity Transport 直连（IP 直连）**，游戏模式定位 **合作 PvE，2~6 人**（在现有波次生存模式上扩展）。

> **D14 修订（2026-11-14 晚）**：原方案含 Unity Relay/Lobby。因国内网络访问 UGS 云服务存在不确定性，且本项目为学习用途——Relay/Lobby 只解决 NAT 穿透与房间列表，与学习目标无关——**改为 Unity Transport 直连**（本机双实例 127.0.0.1 + 局域网 IP 直连）。公网联机留作后期可选项（内网穿透或 VPS 专用服务器），届时再评估。

### 2.2 选型理由

1. **不选 P2P 网状互联**：无唯一权威，状态一致性、作弊面、NAT 穿透全是坑；波次生存本就只需一份 AI 模拟。
2. **不选独立专用服务器（首阶段）**：运维成本高；NGO 同一套代码后续可直接编译 dedicated server build 平滑迁移，不留死路。
3. **PvE 合作天然适合主机权威**：AI/NavMesh/波次/伤害结算都由主机一份模拟，其余客户端渲染跟随；敌人是 AI 而非真人，延迟补偿压力远小于 PvP。
4. **NGO 选型**：Unity 官方、免费、2022.3 LTS 支持良好；NetworkVariable / RPC / NetworkTransform / NetworkAnimator 与现有组件结构贴合；**Unity Transport 直连零依赖**——无需账号、无需云服务、无需外网，本机双实例即可开发调试（D14 修订后不采用 Relay/Lobby）。
   - 备选：Mirror（社区成熟）、Photon Fusion（内置延迟补偿，适合未来转 PvP，收费）——当前合作 PvE 用 NGO 足够。

### 2.3 权威划分

| 系统 | 权威方 | 说明 |
|------|--------|------|
| 玩家移动 | 客户端权威 + 服务器宽松校验 | 合作游戏信任度高；NetworkTransform ClientAuth |
| 射击伤害 | **服务器** | 客户端报弹（origin+direction），服务器验证并结算 |
| 敌人 AI / 波次 / 生成 | **服务器** | 客户端只收状态，不跑感知 |
| 血量 / 弹药 / 手雷数 | **服务器** | NetworkVariable |
| 手雷物理 | **服务器** | 客户端插值跟随 |
| 拾取 | **服务器** | 先到先得仲裁 |
| 特效 / 音效 / UI / 相机 | 各客户端本地 | 现有表现层体系基本不动 |

---

## 3. 需要重构的模块清单

| 模块 | 现状问题 | 改造方向 | 工作量 |
|------|---------|---------|--------|
| **GameEvents** | 事件无玩家身份（B5） | 拆两层：`GameplayEvents`（带 PlayerId/NetworkObjectId，服务器逻辑）+ 表现事件（客户端本地）；延续"只增不改"纪律 | 中 |
| **PlayerController** | 本地直控 | owner 客户端权威移动 + NetworkTransform(ClientAuth)；远程玩家 replica 禁用输入/相机组件 | 中 |
| **PlayerInputHandler** | 无归属概念 | `IsOwner` 门控，仅本地玩家实例启用 | 小 |
| **FirearmWeapon** | 本地直接结算伤害、取 Camera.main（B2/B3） | 客户端预测表现（枪口焰/曳光立即播）→ `ShootServerRpc(origin, dir)` → 服务器射线结算 → 命中回执 | 大 |
| **WeaponManager** | 本地切枪/弹药 | 切枪走 ServerRpc + NetworkVariable 同步；弹药服务器记账 | 中 |
| **PlayerHealth** | 本地血量 | NetworkVariable 血量，服务器结算；死亡规则需 D15 决策 | 中 |
| **EnemyBase / EnemyPerception** | 单玩家目标（B1/B4） | 服务器独占模拟；感知遍历玩家列表，目标选择（最近可见 + 噪音源 + 仇恨）；位置 NetworkTransform + 状态 NetworkVariable | 大 |
| **PlayerNoiseEmitter** | 单发射器被单感知引用（B4） | 改为"感知查询玩家注册表"，每个敌人对所有玩家做听觉判定 | 中 |
| **EnemyWaveGenerator** | 单玩家位置、直接 Instantiate | 服务器独占；Hunt 锚点按存活玩家分派；`NetworkObject.Spawn()` | 中 |
| **GameManager** | timeScale 暂停、场景重载重开（B6/B7） | 状态机服务器权威；**删除 timeScale 暂停**（多人中"暂停"= 仅本地打开菜单，世界照跑）；GameOver 改 per-player；重开改服务器回合重置 | 大 |
| **GrenadeThrower / Grenade** | 本地物理 + 本地伤害（B2/B3） | 投掷 ServerRpc → 服务器生成 NetworkObject 手雷并模拟物理 → 服务器 OverlapSphere 结算爆炸 | 中 |
| **Pickups**（Ammo/Health/Grenade） | 本地 Trigger 即拾取 | 服务器端判定 + 先到先得 | 小 |
| **UI**（UIManager 等） | 绑定唯一玩家 | 绑定本地玩家 + 新增多人记分板 | 中 |
| **MainMenu** | 纯单机入口 | 新增联机入口：Host / Join（输入主机 IP）；房间列表（Lobby 类功能）留待后期可选 | 中 |
| ObjectPool / GameSettings / AudioManager | 静态单例（B8） | **保持不动**——明确定性为"每客户端本地表现层设施" | 无 |

---

## 4. 网络同步机制设计

### 4.1 状态同步

- **带宽估算**：峰值实体 ≈ 6 玩家 + 14 敌人 + 少量手雷 ≈ 20+ 个 NetworkTransform，10~15Hz + 插值，约 30~60 KB/s——**全量同步即可，无需 AOI 分片**（敌数/人数上涨后再引入分级更新率）。
- **玩家**：ClientAuth NetworkTransform（位置/朝向/pitch）+ 远程端 ~100ms 插值缓冲；动画参数走 NetworkAnimator 或自定义同步。
- **敌人**：服务器独占模拟；NetworkTransform 同步位置/朝向 + `NetworkVariable<EnemyState>` 同步状态（客户端做表现适配）+ 血条读 NetworkVariable 血量。
- **流程态**：CurrentWave / 波阶段 / 倒计时 / 每人击杀数 → NetworkVariable；倒计时对齐用 NGO 的 NetworkTime。
- **可靠性分层**：高频变换走 NetworkTransform（不可靠通道）；事件性消息（开枪/命中/拾取/波次）走可靠有序 RPC。

### 4.2 射击与延迟补偿（hitscan）

- **方案 A（起步，推荐）**：客户端上报 `origin + direction`，服务器按自己眼中的世界做 Raycast 并结算；命中判定给容差（敌人判定体按 ping 适度膨胀）。合作 PvE 下够用。
- **方案 B（后续增强）**：服务器为敌人保存最近 250ms 位置环形缓冲，按客户端上报时间戳**回滚（rewind）**再做射线——标准延迟补偿，接近 PvP 手感。
- **客户端预测 vs 服务器确认**：
  - 本地立即播：枪口焰 / 曳光 / 命中粒子（手感）
  - **HitMarker 等服务器回执再显示**（防假命中）
  - 伤害数字 / 死亡：只信服务器广播

### 4.3 断线重连

- NGO 原生不支持中途重连恢复，**需自建快照**：服务器内存维护每玩家快照（血量/弹药/手雷/击杀数），掉线 60s 内凭原主机地址/会话标识重连 → 按 PlayerId 找回快照 → 重新 Spawn 玩家对象并还原。**M2 阶段就要埋快照结构，不能事后补。**
- **主机掉线 = 会话终结**（Listen Server 固有限制，NGO 不支持主机迁移）：全员提示并结算战绩；长期解法 = 迁移专用服务器。

### 4.4 单机模式共存策略

单机 = 1 人 Listen Server（host 模式），**同一套代码路径**，避免 SP/MP 双分支维护。

---

## 5. 分阶段实施步骤与优先级

| 阶段 | 内容 | 验收 | 依赖 |
|------|------|------|------|
| **M0 解耦地基**（不含任何网络代码） | GameEvents 事件加身份参数（只增不改）；消灭 Camera.main / FindWithTag("Player") 单玩家假设（改引用注入）；表现层/逻辑层分层审计 | 单机行为零回归（现有回归清单全过） | 无，最优先 |
| **M1 会话与移动** | 接入 NGO/UTP **直连**（本机双实例 127.0.0.1 + 局域网 IP）；NetworkManager + 玩家 NetworkObject 预制体；主菜单 Host / Join（输入 IP）；移动同步 + 远程玩家渲染与动画。**M0 审查补充（2026-11-14）**：① PlayerIdentity 目前只挂在场景预制体实例覆盖上，制作 NetworkObject 玩家预制体时必须把该组件移入预制体本体，否则动态生成的玩家无身份、注册表为空、索敌全灭；② 复核本地玩家相机与 Camera.main 的唯一性关系（GrenadeThrower 瞄准已切至 identity.AimCamera）。**M1 实施偏差（2026-11-14 晚，已记录）**：入口先用游戏内 F8 调试面板 + 命令行（无参数自动 Host 保证单人可玩），正式大厅 UI 顺延 M4；客户端在 M1 采用"关闭波次/敌人"的最小化门控，服务器独占 AI 属 M3 | 双端互见移动/视角/动画（本机双实例 + 局域网双机；局域网双机待用户环境验证） | M0 |
| **M2 战斗同步** | 射击 ServerRpc + 服务器结算；血量/弹药/死亡 NetworkVariable；武器切换同步；**玩家快照结构落地**。**M0 审查补充（2026-11-14）**：PlayerNoiseEmitter 仍订阅不带身份的 GameEvents.OnPlayerShot（注释直言"枪声源就是玩家自身"），联机后远程玩家开枪会误膨胀本地玩家噪音半径——本阶段先切订阅 GameplayEvents.OnPlayerShot（带 PlayerId 过滤）作过渡，M3 彻底重构为感知查询注册表 | 双端互射目标、伤害一致 | M1 |
| ~~M2 完成记录（2026-11-14 深夜）~~ | 见 DEVLOG「联机 M2：战斗同步」。`PlayerCombatNetwork` 承担全部战斗权威（8 个 NetworkVariable + ServerRpc/ClientRpc 双通道 + 快照采集）；PlayerNoiseEmitter 身份订阅与 DamageIndicatorUI 身份过滤同步关闭；**M2 遗留到 M3**：手雷投掷物仍本地物理（服务器只记数）、客户端仍无敌人目标；**遗留到 M4**：出生点分派、断线恢复流程与稳定身份键 | ✅ 0 错 0 警 + 双实例双向伤害一致 + 快照采集实证 | — |
| **M3 AI 与波次多人化** | 敌人服务器独占 + 多目标感知/噪音；波次 NetworkObject.Spawn + Hunt 锚点分派；手雷服务器物理；拾取仲裁 | 2 人完整打完一局波次 | M2 |
| ~~M3 完成记录（2026-11-15 凌晨）~~ | 见 DEVLOG「联机 M3：AI 与波次多人化」。敌人加 NetworkObject/NetworkTransform/EnemyNetworkSync 并注册到 DefaultNetworkPrefabs；客户端禁 AI/感知/NavMeshAgent 只做跟随；多目标索敌 + 位置化爆炸噪音；手雷服务器生成与模拟；PickupRegistry 索引 + 服务器距离校验的先到先得仲裁。**M3 遗留到 M4**：客户端波次 UI（波号/阶段/倒计时）未同步；**遗留到 M5**：客户端本地曳光预测、敌人按状态切动画层、手雷/敌人的带宽实测 | ✅ 0 错 0 警 + 客户端可见敌人移动/血量/状态 + 波次推进 + 手雷服务器生成 + 拾取仲裁 | — |
| **M4 流程与 UX** | 联机大厅 UI；暂停菜单改造（去 timeScale）；**倒地/救援系统（D15：倒地状态+队友交互扶起+全员倒地判负）**；记分板；断线重连 | 全流程多人闭环 | M3 |
| **M5 强化收官** | 插值调优、带宽审计、服务器校验加固、双实例回归矩阵（Multiplayer Play Mode） | 性能与稳定性达标 | M4 |

**每步收尾铁律**（同阶段 5/6）：read_console 0 错 0 警 → 对照验收自测 → manage_camera 截图 → DEVLOG 追加记录 → git 提交 → 下一步。

---

## 6. 已确认决策（2026-11-14 用户确认，并入总规划 D 表，coder 不可更改）

| 编号 | 决策项 | 结论 | 状态 |
|------|--------|------|------|
| D14 | 联机拓扑 | **Listen Server + Netcode for GameObjects 1.12.2 + Unity Transport 直连**，合作 PvE；**不采用 Relay/Lobby**（2026-11-14 晚修订：国内访问不确定性 + 学习用途无需 NAT 穿透/房间列表；公网联机留后期可选） | ✅ 已确认（v1.2 修订） |
| D15 | 多人死亡规则 | **击倒可救**：血量归零进入倒地状态，队友靠近扶起；全员倒地才判负——M4 需新增倒地/救援交互系统 | ✅ 已确认 |
| D16 | 单机保留策略 | **单机 = 1 人房间（host 模式），单代码路径**，不做 SP/MP 双分支 | ✅ 已确认 |
| D17 | 人数上限 | **6 人**（带宽估算基准：20+ 实体全量同步） | ✅ 已确认 |

上游决策 D1~D13 继续有效；与联机冲突处以本方案 D14+ 为准并在 DEVLOG 记录。

---

## 7. 潜在技术难点与风险

| # | 风险 | 说明与对策 |
|---|------|-----------|
| R1 | **AI 多目标改造工作量集中** | 感知/噪音/状态机/Hunt 锚点全部一对一假设，是改造最重的点；M0 先把玩家引用抽象为注册表可摊平风险 |
| R2 | **timeScale 暂停体系废弃** | AudioManager、协程 WaitForSeconds、死亡/胜利延迟全链路受 timeScale 影响，需逐一审计改为 unscaled 或状态门控 |
| R3 | **命中手感折衷** | HitMarker 等服务器回执会引入 ping 延迟（局域网直连约 1~5ms 几乎无感；公网直连视路由可达数十毫秒）；对策：本地粒子即时 + 回执确认，容差参数实测调校 |
| R4 | **主机双重负载** | 主机同时跑渲染 + 14 敌 NavMesh/感知模拟；当前基线 CPU 8.46ms 有余量，但低端机当主机需限敌数/降 tick |
| R5 | **手雷物理不确定性** | Rigidbody 不可预测，必须服务器模拟；客户端看到插值轨迹，爆炸位置以服务器为准（视觉小偏差可接受） |
| R6 | **主机迁移不支持** | NGO 无主机迁移，主机掉线=本局结束；需在产品层面告知玩家，长期走专用服务器 |
| R7 | ~~依赖 Unity Gaming Services~~ **已消解（D14 修订）** | 不采用 Relay/Lobby，改用 Unity Transport 直连，无账号/云服务依赖；代价转为：公网联机需自行解决 NAT（内网穿透/VPS，留后期可选） |
| R8 | **测试复杂度** | 多人回归需 Multiplayer Play Mode / ParrelSync 双实例，现有 execute_code 单端验证套路要扩展为双端；验证成本显著上升 |
| R9 | **项目方向变更的连锁影响** | 4B 音效（仍挂起）与阶段6 可选包（S7 掩体切角）优先级需重排；DEVLOG 坑库中多条单机假设的修复结论在多人下要重新审视 |
| R10 | **包共存兼容** | NGO 与现有 MCP for Unity、Cinemachine 3.1.7、新 Input System 共存需在 M1 先行验证 |

---

## 8. 总体结论

改造**可行且基础不算差**（事件总线解耦 + 敌人状态机 + SO 数据驱动是三大助力），但属于项目级方向变更。核心工作量集中在三处：

1. **M0 单玩家假设清除**（B1~B8）
2. **M2 射击结算服务器化**（B2/B3 + 快照结构）
3. **M3 AI 多目标化**（B1/B4）

建议先确认 D14~D17 四个决策点，再启动 M0。

---

## 附录：已知坑的联机相关性备忘（实施时回查）

| 坑号 | 联机下的新影响 |
|------|---------------|
| 61/65 | NavMesh 只在主机烘焙/模拟——客户端不需要 NavMesh，但服务器 build 必须含 NavMesh 资产 |
| 67 | 生成器注入模式（实例化后直赋）在 NetworkObject.Spawn 后同样适用，但注入时机要在 Spawn 完成回调内 |
| 84/85 | static 生命周期教训——联机新增的玩家注册表/快照表同样不得用 static 存会话数据，一律挂 NetworkManager 场景对象 |
| 82 | Play 模式改 SO 会落盘——双实例调试时同样适用，测后还原 |
