# HANDOFF —— 换对话继续用的交接说明

> 最后更新：2026-11-26 18:05 | 分支 `feature/multiplayer` | 工作区干净
> 配套细节见 `Assets/DEVLOG.md`（M0~M5 每阶段都有「架构落地 / 验证记录 / 坑 / 已知限制」），本文件只讲**状态与怎么继续**。

---

## 1. 项目是什么

Unity 2022.3.62f2c1 + URP 的第三人称战术射击（TPS）小项目。原为单机（4A~4F、阶段5、阶段6 已完成），
2026-11-14 起改装成**局域网联机**：Netcode for GameObjects 1.12.2 + Unity Transport **直连**（Listen Server 模型），
不使用 Relay/Lobby/云服务。

**安全基线（不要破坏）**：默认只监听 `127.0.0.1`；局域网需在大厅显式勾选（绑 `0.0.0.0`）；
无外联、无账号、无自动下载；构建/联机测试收尾必须「优雅退出 → 退出 Play → 确认端口释放 → 无残留客户端进程」。

---

## 2. 当前状态：联机 M0~M5 全部完成

| 阶段 | 内容 | 提交 |
|------|------|------|
| M0 | 解耦地基（注册表/事件总线/静态缓存治理） | 早期提交 |
| M1 | 会话与移动（Host/Join、ClientNetworkTransform、动画同步） | 早期提交 |
| M2 | 战斗同步（服务器权威射击/血量/弹药/武器槽 + 玩家快照） | `2a8d6cb` `1e675ba` |
| M3 | AI 与波次（敌人 NetworkObject 化/多目标感知/手雷服务器物理/拾取仲裁） | `ffa8f08` `f1be7fb` `703309d` |
| M4 | 流程与 UX（大厅 UI/去 timeScale 暂停/D15 倒地救援/记分板/断线重连） | `f70e16e` `ef05266` |
| M5 | 强化收官（优雅离开/重连实证/本地曳光预演/敌人步态/带宽审计/回归矩阵） | `3af1247` |

每阶段都跑过 **explore 子代理独立审查**，阻塞项单独提交修复（M2 2 项、M3 3 项、M4 5 项）。

---

## 3. 本机双窗口测试（最快路径）

1. **主机**：Unity 打开 `Assets/Scenes/MainMenu.unity` → Play → 「开始」→ 大厅点 **创建房间**（端口 7777，不勾局域网）。
2. **客户端**：双击 `K:\Unity\UnityProject\AI Test\Builds\M5\TPSDemo_M5.exe` → 「开始」→ 点 **加入房间**（IP 保持 `127.0.0.1`）。
3. 可验证：互相看到角色/枪械动作、命中反馈与击杀数、`M` 键记分板、倒地后队友靠近按住 `F` 救援、`Tab`→「返回主菜单」优雅离开。

注意：
- 第二个窗口**不要**点「创建房间」（会抢 7777）。
- 首次运行弹防火墙 → 点**取消**即可（只走回环）。系统里已存在两条 `tpsdemo_m5` 的**阻止**规则（公用/UDP+TCP），对回环无影响。
- 测试结束务必优雅退出（暂停菜单返回主菜单，或 `-autoleave N`）；**强杀**会让服务器侧 UTP 报 `Failed to send Disconnect message`（DEVLOG 坑 103）。
- 构建自动改动的 URP/Burst 设置，提交前用 `git checkout -- Assets/Settings ProjectSettings/BurstAotSettings_StandaloneWindows.json ProjectSettings/CommonBurstAotSettings.json` 还原。

---

## 4. 遗留问题（按优先级）

| # | 问题 | 说明 / 建议做法 |
|---|------|----------------|
| 1 | **客户端看不到波次横幅与倒计时** | 波次是服务器独占模拟；客户端没有流程态复制通道。建议：服务器经 `PlayerCombatNetwork` 广播 `WaveStateRpc(wave, phase, countdown)`，客户端填一个只读镜像并 raise `GameEvents.OnWaveStarted/OnWaveCleared`；`WaveBannerController` 在生成器不可用时改读镜像 |
| 2 | **M5 主体未单独跑 explore 审查** | M4 评审时顺带覆盖了部分 M5 改动；建议补一次独立审查（曳光预测/步态/带宽/回归矩阵口径） |
| 3 | **6 人 + 14 敌压力未实测** | 本机只有 2 实例；带宽是"估算口径"（NGO 1.12 无公开字节计数 API），结论：每客户端下行 ≈27 KB/s、主机上行 ≈1.1 Mbps（详见 DEVLOG M5 表） |
| 4 | 观感项 | 倒地无专门动画（复用受击）、记分板不分队伍、大厅是代码构建的纯色 UI |
| 5 | **4B 音效** | fal.ai Key 未配置，长期挂起（需联网，未获批不得启用） |
| 6 | 设计限制 | 主机掉线=本局结束（NGO 无主机迁移）；公网联机需自备 NAT/内网穿透（未做） |

---

## 5. 关键实现位置（省去重新摸索）

| 关注点 | 文件 |
|--------|------|
| 会话/传输/连接审批/稳定身份键/大厅意图 | `Assets/Scripts/Net/NetworkSessionManager.cs`、`LobbyIntent.cs` |
| 玩家战斗权威（8 个 NV + 8 个 ServerRpc + 表现 Rpc）、倒地/救援、快照恢复 | `Assets/Scripts/Net/PlayerCombatNetwork.cs` |
| 敌人网络同步（状态/血量/速度/前向横移）、尸体 Despawn | `Assets/Scripts/Net/EnemyNetworkSync.cs` |
| 拾取仲裁索引 | `Assets/Scripts/Net/PickupRegistry.cs` |
| 快照结构/仓库 | `Assets/Scripts/Net/PlayerSnapshot*.cs` |
| 大厅/记分板/倒地 HUD | `Assets/Scripts/UI/LobbyPanel.cs`、`CombatOverlayUI.cs` |
| 流程状态机（暂停/结算/判负） | `Assets/Scripts/Data/GameManager.cs` |

---

## 6. 下轮对话可直接粘贴的提示词

> 接着 Unity 联机改造收尾：先读项目根 `HANDOFF.md` 与 `Assets/DEVLOG.md` 的 M4/M5 章节确认状态。
> 第一件事：补「客户端波次 UI 同步」（服务器广播波号/阶段/倒计时，客户端显示横幅与倒计时），补完编译 0 错 0 警、重建客户端、双实例验证。
> 第二件事：派 explore 子代理独立审查 M5，阻塞项单独提交修复。
> 之后按需要推进遗留项（6 人压力实测、倒地动画、记分板队伍区分、大厅美术）。
> 保持安全基线：只监听 127.0.0.1，局域网需显式勾选，不新增外联/下载；每次测试收尾优雅退出+确认端口释放+无残留进程。
