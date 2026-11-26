using System;
using System.Collections.Generic;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

/// <summary>
/// 联机会话管理（M1）：Host / Join（IP 直连）+ 传输层安全配置 + 调试面板。
/// 【安全设计（默认安全模式）】监听地址默认 127.0.0.1——只接受本机回环连接，
/// 外部设备不可达；只有勾选 "LAN mode" 才绑定 0.0.0.0（限自家局域网），
/// 本组件不做 UPnP、不做端口映射、不连接任何外部服务。
/// 【调试面板】F8 显示/隐藏；正式 UI 由 M4 的大厅界面替代。
/// 【自动化测试】构建版支持命令行：-host / -join &lt;ip&gt; / -lan / -port &lt;n&gt;。
/// 【M3 预告】客户端的波次/AI 门控只是最小化处理，M3 会改为服务器独占模拟。
/// </summary>
public class NetworkSessionManager : MonoBehaviour
{
    [Header("玩家预制体（运行时生成，供 Host/Client 使用）")]
    [SerializeField] private GameObject playerPrefab;

    [Header("连接参数")]
    [SerializeField] private ushort port = 7777;
    [SerializeField] private string defaultJoinAddress = "127.0.0.1";

    [Header("安全开关")]
    [Tooltip("关闭（默认）：只监听 127.0.0.1，仅本机可连；开启：监听 0.0.0.0，局域网可连（会触发防火墙弹窗，仅勾选专用网络）")]
    [SerializeField] private bool lanMode = false;

    [Header("启动行为")]
    [Tooltip("无命令行参数时自动开 Host（D16：单机=1 人房间），保证正常点开始游戏即可游玩")]
    [SerializeField] private bool autoHostWhenNoArgs = true;

    /// <summary>场景单例（PlayerCombatNetwork 取稳定身份键用；不做会话数据存储）</summary>
    public static NetworkSessionManager Instance { get; private set; }

    private NetworkManager _networkManager;
    private UnityTransport _transport;
    private string _ipInput;
    private string _status = "Idle";
    private bool _showPanel = false;   // F8 调试面板：M4 起默认收起（正式入口在主菜单大厅），F8 随时唤出排障
    private bool _probe;   // -probe：每 2 秒输出玩家位置/战斗状态探针日志（自动化测试用）
    private bool _autoShoot;   // -autoshoot：本地玩家每秒朝最近的另一名玩家开一枪（端到端伤害链路验收用）
    private bool _probeStarted;
    private float _autoLeaveAfter;   // -autoleave N：N 秒后主动优雅断开（自动化验证重连/快照用）
    private float _frameMsEma;       // 探针里的帧时间滑动平均（性能预算观测）

    // 客户端 AI 门控缓存（不能用 GameObject.Find：Enemies 根默认未激活，Find 找不到）
    private GameObject _waveSystem;
    private GameObject _enemiesRoot;
    private bool _waveWasActive;
    private bool _enemiesWasActive;

    public bool IsRunning => _networkManager != null && (_networkManager.IsClient || _networkManager.IsServer);
    public bool LanMode => lanMode;

    private void Awake()
    {
        Application.runInBackground = true;   // 双开测试时失去焦点也要继续跑网络循环
        Instance = this;

        _networkManager = GetComponent<NetworkManager>();
        _transport = GetComponent<UnityTransport>();
        _ipInput = defaultJoinAddress;

        if (_networkManager == null || _transport == null)
        {
            Debug.LogError("[NetworkSessionManager] 需要与 NetworkManager + UnityTransport 挂在同一物体", this);
            enabled = false;
            return;
        }

        // NGO 的传输组件是 NetworkConfig 的序列化引用，代码创建时为空，
        // 不做这一步 StartHost 会报 "No transport has been selected!"
        _networkManager.NetworkConfig.NetworkTransport = _transport;

        // 玩家预制体交给 NetworkManager 统一生成（Host 与 Client 同一套代码路径，D16）。
        // 只赋 PlayerPrefab：NGO 初始化时会自动把它计入网络预制体表，
        // 再手动 AddNetworkPrefab 会造成同一 GlobalObjectIdHash 注册两次（duplicate 警告）。
        if (playerPrefab != null)
        {
            _networkManager.NetworkConfig.PlayerPrefab = playerPrefab;
        }
        else
        {
            Debug.LogError("[NetworkSessionManager] playerPrefab 未赋值，玩家无法生成", this);
        }

        _networkManager.OnServerStarted += HandleServerStarted;
        _networkManager.OnClientConnectedCallback += HandleClientConnected;
        _networkManager.OnClientDisconnectCallback += HandleClientDisconnected;

        // 联机 M4：连接审批——用客户端携带的稳定身份键（PlayerPrefs GUID）实现断线重连恢复。
        // 开启后所有连接（含 Host 自身）都必须由回调批准，否则连不上。
        _networkManager.NetworkConfig.ConnectionApproval = true;
        _networkManager.ConnectionApprovalCallback = HandleConnectionApproval;

        // 缓存门控对象（含未激活的根物体——Enemies 根默认是未激活状态）
        _waveSystem = FindRoot("WaveSystem");
        _enemiesRoot = FindRoot("Enemies");
        _waveWasActive = _waveSystem != null && _waveSystem.activeSelf;
        _enemiesWasActive = _enemiesRoot != null && _enemiesRoot.activeSelf;

        // M2：玩家快照仓库随 NetworkManager 常驻（断线重连地基，§4.3）
        PlayerSnapshotStore.EnsureInstance(gameObject);

        // M4：战斗 HUD 叠加层（倒地提示/救援提示/记分板）
        CombatOverlayUI.EnsureExists();
    }

    /// <summary>按名字在场景根物体里查找（包含未激活对象；GameObject.Find 只找激活对象）</summary>
    private static GameObject FindRoot(string name)
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        foreach (var root in scene.GetRootGameObjects())
            if (root.name == name) return root;
        return null;
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;   // 审查 S14：销毁后不留悬挂单例（重进游戏会重建）

        // 安全兜底：会话还在监听就关闭，避免端口监听残留
        if (_networkManager != null && _networkManager.IsListening)
            _networkManager.Shutdown();

        if (_networkManager == null) return;
        _networkManager.OnServerStarted -= HandleServerStarted;
        _networkManager.OnClientConnectedCallback -= HandleClientConnected;
        _networkManager.OnClientDisconnectCallback -= HandleClientDisconnected;
    }

    private void Start()
    {
        // 构建版自动化测试入口（不传参数时保持面板手动操作）
        // 分两遍解析：先读全部开关，再执行连接动作——避免 -join 提前 return 导致 -probe/-lan 被漏读
        var args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-lan") { lanMode = true; continue; }
            if (args[i] == "-probe") { _probe = true; continue; }
            if (args[i] == "-autoshoot") { _autoShoot = true; continue; }
            if (args[i] == "-port" && i + 1 < args.Length && ushort.TryParse(args[i + 1], out var p)) { port = p; continue; }
            if (args[i] == "-autoleave" && i + 1 < args.Length && float.TryParse(args[i + 1], out var leave)) { _autoLeaveAfter = leave; continue; }
        }

        // 探针/自动射击不依赖连接事件：会话还没建立时也要出日志，便于自动化核对。
        // 必须先于连接动作启动——连接分支里有 return，放在后面会永远执行不到（坑 88 的同源问题）
        if (_probe || _autoShoot)
            StartProbe();

        // 自动化：到点优雅离开（验证服务器快照采集与重连恢复）
        if (_autoLeaveAfter > 0f)
            StartCoroutine(AutoLeaveRoutine());

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-host" && !IsRunning) { Host(); return; }
            if (args[i] == "-join" && i + 1 < args.Length && !IsRunning) { Join(args[i + 1]); return; }
        }

        // 联机 M4：主菜单大厅选定的连接方式（Host/Join + IP/端口/LAN），一次性消费
        var lobbyMode = LobbyIntent.Consume(out var lobbyAddress, out var lobbyPort, out var lobbyLan);
        if (lobbyMode != LobbyIntent.Mode.None && !IsRunning)
        {
            port = lobbyPort;
            lanMode = lobbyLan;
            _ipInput = lobbyAddress;
            Debug.Log("[NetworkSessionManager] 大厅意图=" + lobbyMode + " addr=" + lobbyAddress + " port=" + port + " lan=" + lanMode);
            if (lobbyMode == LobbyIntent.Mode.Host) Host();
            else Join(lobbyAddress);
            return;
        }

        // 无参数（正常从主菜单进入）：默认开 Host —— D16 单机=1 人房间，同一套代码路径
        if (autoHostWhenNoArgs && !IsRunning)
            Host();
    }

    private System.Collections.IEnumerator AutoLeaveRoutine()
    {
        yield return new WaitForSecondsRealtime(_autoLeaveAfter);
        LeaveSession();
    }

    /// <summary>启动探针循环（幂等；编辑器侧也可由自动化脚本直接调用）</summary>
    public void StartProbe()
    {
        if (_probeStarted) return;
        _probeStarted = true;
        StartCoroutine(ProbeLoop());
    }

    /// <summary>自动化验收：本地玩家每秒朝最近的另一名玩家开一枪（模拟真实射击请求）</summary>
    public void StartAutoShoot() => _autoShoot = true;

    public void StopAutoShoot() => _autoShoot = false;

    /// <summary>作为主机（同时是服务器与本机的客户端）；单人游戏也走这条路径（D16）</summary>
    public void Host()
    {
        if (IsRunning) return;
        ApplyConnectionData("127.0.0.1", lanMode ? "0.0.0.0" : "127.0.0.1");
        // 主机自身也要过审批回调（ConnectionApproval 开启后 Host 同样走这条），载荷留空由服务器生成键
        if (!_networkManager.StartHost())
        {
            _status = "StartHost failed";
            Debug.LogError("[NetworkSessionManager] StartHost 失败");
            return;
        }
        _status = "Hosting on " + (lanMode ? "0.0.0.0" : "127.0.0.1") + ":" + port;
        ApplyServerClientGating();
    }

    /// <summary>作为客户端加入指定主机</summary>
    public void Join(string address)
    {
        if (IsRunning) return;
        string ip = string.IsNullOrWhiteSpace(address) ? defaultJoinAddress : address.Trim();
        // UTP 不做 DNS 解析，localhost 必须先归一化，否则报 Invalid network endpoint
        if (ip.Equals("localhost", StringComparison.OrdinalIgnoreCase)) ip = "127.0.0.1";

        // 连接前先关掉本地 AI/波次，避免"连接中"最长 60 秒里客户端还在自己刷怪
        ApplyServerClientGating(true);

        // 客户端只 Bind+Connect、不做 Listen，UDP 源端口由系统分配临时端口；
        // listenAddress 对客户端不起作用（UTP 内部固定 AnyIpv4），这里传回环仅为语义清晰
        ApplyConnectionData(ip, "127.0.0.1");
        // M4 重连：把稳定身份键放进连接载荷，服务器据此找到上次的快照
        _networkManager.NetworkConfig.ConnectionData = System.Text.Encoding.UTF8.GetBytes(LocalPlayerKey());
        if (!_networkManager.StartClient())
        {
            _status = "StartClient failed";
            Debug.LogError("[NetworkSessionManager] StartClient 失败");
            ApplyServerClientGating(false);
            return;
        }
        _status = "Connecting to " + ip + ":" + port;
    }

    /// <summary>断开/关闭当前会话（并复位安全性开关与 AI 门控）</summary>
    public void Leave()
    {
        if (_networkManager == null) return;
        _networkManager.Shutdown();
        _status = "Disconnected";
        lanMode = false;                 // 安全：下一次 Host 默认回到只监听回环
        ApplyServerClientGating(false);
    }

    private void ApplyConnectionData(string joinAddress, string listenAddress)
    {
        _transport.SetConnectionData(joinAddress, port, listenAddress);
    }

    private void HandleServerStarted()
    {
        _status = "Server started (port " + port + ")";
        ApplyServerClientGating();
    }

    // ============================================================
    //  连接审批 / 稳定身份键（M4 断线重连地基）
    // ============================================================

    /// <summary>clientId → 稳定身份键（仅服务器侧维护）</summary>
    private readonly Dictionary<ulong, string> _clientKeys = new Dictionary<ulong, string>();

    /// <summary>本机稳定身份键（PlayerPrefs 持久化，重连后不变）</summary>
    public static string LocalPlayerKey()
    {
        const string prefKey = "Net.PlayerKey";
        string key = PlayerPrefs.GetString(prefKey, "");
        if (string.IsNullOrEmpty(key))
        {
            key = System.Guid.NewGuid().ToString("N");
            PlayerPrefs.SetString(prefKey, key);
            PlayerPrefs.Save();
        }
        return key;
    }

    /// <summary>取某客户端的稳定身份键（服务器侧；未知返回空）</summary>
    public string GetPlayerKey(ulong clientId)
        => _clientKeys.TryGetValue(clientId, out var key) ? key : null;

    /// <summary>
    /// 连接审批：解析客户端载荷里的稳定身份键并批准连接。
    /// 开启 ConnectionApproval 后，Host 自身的连接也会走这里（载荷为空 → 用本机键）。
    /// </summary>
    private void HandleConnectionApproval(Unity.Netcode.NetworkManager.ConnectionApprovalRequest request,
        Unity.Netcode.NetworkManager.ConnectionApprovalResponse response)
    {
        string key = null;
        if (request.Payload != null && request.Payload.Length > 0)
        {
            try { key = System.Text.Encoding.UTF8.GetString(request.Payload); }
            catch { key = null; }
        }
        // 长度兜底：非法/超长载荷退回"按 clientId 生成的临时键"。
        // 注意不能用 LocalPlayerKey()——那是**主机自己**的键，会把主机快照错配给新客户端（审查 S2）
        if (string.IsNullOrEmpty(key) || key.Length > 64)
            key = "c:" + request.ClientNetworkId;

        _clientKeys[request.ClientNetworkId] = key;
        response.Approved = true;
        response.CreatePlayerObject = true;
        Debug.Log("[NetworkSessionManager] approve clientId=" + request.ClientNetworkId + " key=" + key);
    }

    /// <summary>
    /// 离开会话（M4/M5）：**优雅断开**——NGO 会先向对端发送 Disconnect 消息再关闭传输，
    /// 服务器因此能立刻判定掉线并落快照；强杀进程只能等 UTP 超时，且会给服务器传输层留下 socket 异常
    /// （M4 重连实证失败即此原因）。切场景前的收尾由 GameManager.ReturnToMenu 负责。
    /// </summary>
    public void LeaveSession()
    {
        if (_networkManager == null || !_networkManager.IsListening) return;
        Debug.Log("[NetworkSessionManager] 主动离开会话（优雅断开）clientId=" + _networkManager.LocalClientId);
        _networkManager.Shutdown();
        _status = "Left";
    }

    private void HandleClientConnected(ulong clientId)
    {        _status = "Connected (clientId=" + clientId + ")";
        Debug.Log("[NetworkSessionManager] Connected clientId=" + clientId + " | server=" + _networkManager.IsServer + " | host=" + _networkManager.IsHost);
        ApplyServerClientGating();
    }

    /// <summary>
    /// 测试探针：输出两端玩家位置/动画参数/战斗状态与 AI 门控，用于自动化核对同步。
    /// autoShoot 开启时以 1 秒节拍同时驱动自动射击（否则 2 秒）。
    /// </summary>
    private System.Collections.IEnumerator ProbeLoop()
    {
        while (true)
        {
            var players = FindObjectsByType<PlayerIdentity>(FindObjectsSortMode.None);
            var sb = new System.Text.StringBuilder("[PROBE] players=" + players.Length + " server=" + _networkManager.IsServer);
            foreach (var p in players)
            {
                var anim = p.GetComponentInChildren<Animator>();
                float animSpeed = anim != null ? anim.GetFloat("Speed") : -1f;
                sb.Append(" | ").Append(p.name)
                  .Append(" local=").Append(p.IsLocalPlayer)
                  .Append(" id=").Append(p.PlayerId)
                  .Append(" pos=").Append(p.transform.position.ToString("F2"))
                  .Append(" animSpeed=").Append(animSpeed.ToString("F2"));

                var combat = p.Combat;
                if (combat != null && combat.IsNetworked)
                {
                    sb.Append(" hp=").Append(combat.Health.ToString("F0"))
                      .Append(" mag=").Append(combat.Magazine)
                      .Append(" res=").Append(combat.Reserve)
                      .Append(" widx=").Append(combat.WeaponIndex)
                      .Append(" dead=").Append(combat.IsDead)
                      .Append(" dn=").Append(combat.IsDowned)
                      .Append(" bleed=").Append(combat.BleedOutRemaining.ToString("F0"))
                      .Append(" gren=").Append(combat.GrenadeCount)
                      .Append(" kills=").Append(combat.Kills);
                }
            }
            // 性能预算（R4）：主机同时跑渲染 + NavMesh/感知，帧时间是最直接的余量指标
            float ms = Time.unscaledDeltaTime * 1000f;
            _frameMsEma = _frameMsEma <= 0f ? ms : Mathf.Lerp(_frameMsEma, ms, 0.2f);
            sb.Append(" | frameMs=").Append(_frameMsEma.ToString("F1"));

            var wave = GameObject.Find("WaveSystem");
            sb.Append(" | waveActive=").Append(wave != null && wave.activeInHierarchy);

            // M3：敌人副本数量 + 一个样本的复制状态（验证"客户端看不到敌人"是否已解决）
            var enemies = FindObjectsByType<EnemyNetworkSync>(FindObjectsSortMode.None);
            sb.Append(" | enemies=").Append(enemies.Length);
            if (enemies.Length > 0 && enemies[0] != null)
            {
                sb.Append(" e0(").Append(enemies[0].name)
                  .Append(" st=").Append(enemies[0].ReplicatedState)
                  .Append(" hp=").Append(enemies[0].ReplicatedHealth.ToString("F2"))
                  .Append(" trig=").Append(enemies[0].TriggerCount)
                  .Append(" pos=").Append(enemies[0].transform.position.ToString("F1"))
                  .Append(')');
            }
            Debug.Log(sb.ToString());

            if (_autoShoot)
                AutoShootTick();
            yield return new WaitForSeconds(_autoShoot ? 1f : 2f);
        }
    }

    /// <summary>自动化验收用的开火节拍：朝最近的另一名玩家打一枪（走正常 RequestShot 链路）</summary>
    private void AutoShootTick()
    {
        var registry = PlayerRegistry.Instance;
        if (registry == null) return;
        var local = registry.LocalPlayer;
        if (local == null || local.Combat == null || !local.Combat.IsNetworked) return;

        PlayerIdentity target = null;
        float nearest = float.MaxValue;
        foreach (var p in registry.Players)
        {
            if (p == null || p == local || !p.IsAlive) continue;
            float sqr = (p.transform.position - local.transform.position).sqrMagnitude;
            if (sqr < nearest) { nearest = sqr; target = p; }
        }

        // 打空自动换弹：让自动化长跑能覆盖"客户端换弹请求 → 服务器结算"整条链路
        if (local.Combat.Magazine <= 0)
        {
            local.Combat.RequestReload();
            return;
        }

        if (target == null) return;

        Vector3 origin = local.transform.position + Vector3.up * 1.35f;
        Vector3 aim = target.transform.position + Vector3.up * 1.0f;
        local.Combat.RequestShot(origin, (aim - origin).normalized);
    }

    private void HandleClientDisconnected(ulong clientId)
    {
        // 清掉身份键表，避免长时间运行时字典无限增长（审查 S1）
        _clientKeys.Remove(clientId);
        HandleDisconnectInternal(clientId);
    }

    private void HandleDisconnectInternal(ulong clientId)
    {
        if (!IsRunning) _status = "Disconnected";
    }

    /// <summary>
    /// 最小化角色门控（M3 服务器化的过渡）：纯客户端不跑波次与敌人 AI，避免双端各刷一套敌人。
    /// 记录进入会话前的原始激活状态，Leave/回到主机态时恢复（Enemies 根在场景里默认未激活）。
    /// </summary>
    private void ApplyServerClientGating()
    {
        ApplyServerClientGating(_networkManager.IsClient && !_networkManager.IsServer);
    }

    private void ApplyServerClientGating(bool clientOnly)
    {
        if (_waveSystem != null)
            _waveSystem.SetActive(clientOnly ? false : _waveWasActive);
        if (_enemiesRoot != null)
            _enemiesRoot.SetActive(clientOnly ? false : _enemiesWasActive);
    }

    private void Update()
    {
        // F8 调试面板开关（正式 UI 由 M4 大厅替代）
        var keyboard = UnityEngine.InputSystem.Keyboard.current;
        if (keyboard != null && keyboard.f8Key.wasPressedThisFrame)
            _showPanel = !_showPanel;
    }

    private void OnGUI()
    {
        if (!_showPanel) return;

        GUILayout.BeginArea(new Rect(10, 10, 340, 230), GUI.skin.box);
        GUILayout.Label("Network Session (M1 test panel, F8 toggle)");
        GUILayout.Label("Status: " + _status);

        if (!IsRunning)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("IP:", GUILayout.Width(24));
            _ipInput = GUILayout.TextField(_ipInput, GUILayout.Width(170));
            GUILayout.EndHorizontal();

            lanMode = GUILayout.Toggle(lanMode, "LAN mode (listen 0.0.0.0 - unsafe outside home LAN)");

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Host (local)")) Host();
            if (GUILayout.Button("Join")) Join(_ipInput);
            GUILayout.EndHorizontal();
        }
        else
        {
            GUILayout.Label("Role: " + (_networkManager.IsServer ? (_networkManager.IsHost ? "Host" : "Server") : "Client"));
            if (GUILayout.Button("Disconnect")) Leave();
        }

        GUILayout.Label("Safety: loopback-only unless LAN mode is on.");
        GUILayout.EndArea();
    }
}
