using System;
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

    private NetworkManager _networkManager;
    private UnityTransport _transport;
    private string _ipInput;
    private string _status = "Idle";
    private bool _showPanel = true;
    private bool _probe;   // -probe：每 2 秒输出玩家位置探针日志（自动化测试用）

    public bool IsRunning => _networkManager != null && (_networkManager.IsClient || _networkManager.IsServer);
    public bool LanMode => lanMode;

    private void Awake()
    {
        Application.runInBackground = true;   // 双开测试时失去焦点也要继续跑网络循环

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
    }

    private void OnDestroy()
    {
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
            if (args[i] == "-port" && i + 1 < args.Length && ushort.TryParse(args[i + 1], out var p)) { port = p; continue; }
        }
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-host" && !IsRunning) { Host(); return; }
            if (args[i] == "-join" && i + 1 < args.Length && !IsRunning) { Join(args[i + 1]); return; }
        }
    }

    /// <summary>作为主机（同时是服务器与本机的客户端）；单人游戏也走这条路径（D16）</summary>
    public void Host()
    {
        if (IsRunning) return;
        ApplyConnectionData("127.0.0.1", lanMode ? "0.0.0.0" : "127.0.0.1");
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
        // 安全：连本机时本地 socket 只绑回环；连局域网主机时才绑全地址（客户端不做服务监听）
        bool loopback = ip == "127.0.0.1" || ip.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        ApplyConnectionData(ip, loopback ? "127.0.0.1" : "0.0.0.0");
        if (!_networkManager.StartClient())
        {
            _status = "StartClient failed";
            Debug.LogError("[NetworkSessionManager] StartClient 失败");
            return;
        }
        _status = "Connecting to " + ip + ":" + port;
    }

    /// <summary>断开/关闭当前会话</summary>
    public void Leave()
    {
        if (_networkManager == null) return;
        _networkManager.Shutdown();
        _status = "Disconnected";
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

    private void HandleClientConnected(ulong clientId)
    {
        _status = "Connected (clientId=" + clientId + ")";
        Debug.Log("[NetworkSessionManager] Connected clientId=" + clientId + " | server=" + _networkManager.IsServer + " | host=" + _networkManager.IsHost);
        ApplyServerClientGating();
        if (_probe)
            StartCoroutine(ProbeLoop());
    }

    /// <summary>测试探针：每 2 秒输出两端玩家位置/动画参数与 AI 门控状态，用于自动化核对同步</summary>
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
                  .Append(" pos=").Append(p.transform.position.ToString("F2"))
                  .Append(" animSpeed=").Append(animSpeed.ToString("F2"));
            }
            var wave = GameObject.Find("WaveSystem");
            sb.Append(" | waveActive=").Append(wave != null && wave.activeInHierarchy);
            Debug.Log(sb.ToString());
            yield return new WaitForSeconds(2f);
        }
    }

    private void HandleClientDisconnected(ulong clientId)
    {
        if (!IsRunning) _status = "Disconnected";
    }

    /// <summary>
    /// 最小化角色门控（M3 服务器化的过渡）：纯客户端不跑波次与敌人 AI，避免双端各刷一套敌人。
    /// 敌人与波次的"服务器独占模拟"在 M3 完整实现。
    /// </summary>
    private void ApplyServerClientGating()
    {
        bool clientOnly = _networkManager.IsClient && !_networkManager.IsServer;
        var waveSystem = GameObject.Find("WaveSystem");
        var enemies = GameObject.Find("Enemies");
        if (waveSystem != null) waveSystem.SetActive(!clientOnly);
        if (enemies != null) enemies.SetActive(!clientOnly);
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
