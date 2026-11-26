using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 游戏流程状态机（阶段5）：接管原 PauseMenuController 的 timeScale/脚本禁用/场景加载职责
/// Playing ⇄ Paused（Tab 暂停链路）；GameOver / Victory 由死亡/胜利流程接入（S3/S5）
/// 死亡/胜利不置 timeScale=0（世界保持活动：Died 动画、敌人走动正常播放），
/// 只禁用玩家操控脚本 + 解锁鼠标
/// </summary>
public class GameManager : MonoBehaviour
{
    public enum GameState { Playing, Paused, GameOver, Victory }

    public static GameManager Instance { get; private set; }

    [Header("暂停/结算时禁用的玩家操控脚本（自 PauseMenuController 迁移，场景拖入）")]
    [SerializeField] private MonoBehaviour[] disableOnPause;

    [Header("场景名（重玩=重载游戏场景；返回=主菜单）")]
    [SerializeField] private string gameplaySceneName = "SampleScene";
    [SerializeField] private string menuSceneName = "MainMenu";

    [Header("结算弹窗延迟（秒）")]
    [SerializeField] private float gameOverDelay = 1.5f;
    [SerializeField] private float victoryDelay = 1.0f;

    public GameState State { get; private set; } = GameState.Playing;
    public int KillCount { get; private set; }
    public int CurrentWave { get; private set; }
    public int MaxWave { get; private set; }
    public float SurvivalTime { get; private set; }

    private float _defeatCheckTimer;   // 全员倒地判负的轮询节拍（0.5s）
    public float GameOverDelay => gameOverDelay;
    public float VictoryDelay => victoryDelay;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
    }

    private void OnEnable()
    {
        // M1：改用带 PlayerId 的玩法总线——远程玩家副本死亡不应结束本端对局
        GameplayEvents.OnPlayerDeath += HandlePlayerDeath;
        GameEvents.OnEnemyKilled += HandleEnemyKilled;
    }

    private void OnDisable()
    {
        GameplayEvents.OnPlayerDeath -= HandlePlayerDeath;
        GameEvents.OnEnemyKilled -= HandleEnemyKilled;
    }

    /// <summary>玩家死亡（带 PlayerId）：按**队伍**判定——还有能行动的人就不结束（D15 击倒可救）</summary>
    private void HandlePlayerDeath(int playerId)
    {
        CheckTeamDefeat();
    }

    /// <summary>
    /// 全员倒地/阵亡即判负（D15）：倒地与死亡都是服务器复制状态（PlayerCombatNetwork._downed/_dead），
    /// 因此每个客户端都能自行收敛判断，不需要额外的"失败"Rpc（避免时序与丢包问题）。
    /// </summary>
    private void CheckTeamDefeat()
    {
        if (State != GameState.Playing) return;
        var registry = PlayerRegistry.Instance;
        if (registry == null || registry.Players.Count == 0) return;

        foreach (var player in registry.Players)
        {
            if (player == null) continue;
            var combat = player.Combat;
            bool incapacitated = combat != null && (combat.IsDowned || combat.IsDead);
            if (!incapacitated) return;   // 还有能行动的人
        }
        TriggerGameOver();
    }

    /// <summary>击杀计数（§4.1）：累加后广播 KillCountChanged（HUD 订阅）</summary>
    private void HandleEnemyKilled(Vector3 position)
    {
        KillCount++;
        GameEvents.RaiseKillCountChanged(KillCount);
    }

    private void Update()
    {
        // 存活时间仅在 Playing 时累计（暂停时不计时；timeScale 恒为 1，靠状态门控）
        if (State == GameState.Playing)
            SurvivalTime += Time.deltaTime;

        // 倒地不触发 OnPlayerDeath（那是真死），"全员倒地判负"靠 0.5s 轮询收敛（D15）
        _defeatCheckTimer -= Time.deltaTime;
        if (_defeatCheckTimer <= 0f)
        {
            _defeatCheckTimer = 0.5f;
            CheckTeamDefeat();
        }
    }

    /// <summary>玩家死亡（OnPlayerDeath 订阅入口）：立即进入 GameOver（不置 timeScale=0，世界保持活动），延迟后广播结算</summary>
    public void TriggerGameOver()
    {
        // 死亡后重复 TakeDamage 会重复触发 OnDeath，状态守卫兜底
        if (State != GameState.Playing) return;
        State = GameState.GameOver;
        SetScriptsEnabled(false);
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        StartCoroutine(GameOverRoutine());
    }

    /// <summary>胜利（末波清空，波次生成器调用，D5）：立即禁操控+解锁鼠标，延迟 victoryDelay 后广播结算</summary>
    public void TriggerVictory()
    {
        if (State != GameState.Playing) return;

        // B4（M4 审查）：胜利没有可依的复制状态（GameOver 靠全员倒地自收敛），必须服务器显式广播
        var nm = Unity.Netcode.NetworkManager.Singleton;
        if (nm != null && nm.IsServer && PlayerRegistry.Instance != null)
        {
            foreach (var player in PlayerRegistry.Instance.Players)
                if (player != null && player.Combat != null) player.Combat.BroadcastVictory();
        }
        State = GameState.Victory;
        SetScriptsEnabled(false);
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        StartCoroutine(VictoryRoutine());
    }

    private System.Collections.IEnumerator GameOverRoutine()
    {
        yield return new WaitForSeconds(gameOverDelay);
        GameEvents.RaiseGameOver();
    }

    private System.Collections.IEnumerator VictoryRoutine()
    {
        yield return new WaitForSeconds(victoryDelay);
        GameEvents.RaiseGameVictory();
    }

    /// <summary>波次生成器设置当前/最大波次（结算界面显示 N/Max）</summary>
    public void SetCurrentWave(int wave) => CurrentWave = wave;

    public void SetMaxWave(int maxWave) => MaxWave = maxWave;

    /// <summary>
    /// 暂停（联机 M4 改造）：**不再置 timeScale=0**。
    /// 多人里"暂停"只是本地打开菜单：世界在服务器上照跑（否则主机会冻结整个战局、客户端会冻结插值/波次进度）。
    /// 本端只是交出操控 + 解锁鼠标，State=Paused 仅用于 UI 与"暂停中不累计存活时间"。
    /// </summary>
    public void Pause()
    {
        if (State != GameState.Playing) return;
        State = GameState.Paused;
        SetScriptsEnabled(false);
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    /// <summary>恢复：还原脚本与鼠标（timeScale 恒为 1，不需要还原）</summary>
    public void Resume()
    {
        if (State != GameState.Paused) return;
        State = GameState.Playing;

        // B1（M4 审查）：倒地/阵亡的玩家恢复游戏时不能顺手把操控脚本打开
        var local = PlayerRegistry.Instance != null ? PlayerRegistry.Instance.LocalPlayer : null;
        bool incapacitated = local != null && local.Combat != null &&
                             (local.Combat.IsDowned || local.Combat.IsDead);
        SetScriptsEnabled(!incapacitated);
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    /// <summary>
    /// 玩家操控类脚本类型清单（M1）：玩家改为运行时网络生成后，场景序列化引用失效，
    /// 暂停/结算改为按类型在本地玩家（含子物体）上解析。
    /// </summary>
    private static readonly System.Type[] PlayerControlScriptTypes =
    {
        typeof(PlayerController), typeof(PlayerADSController), typeof(PlayerCoverController),
        typeof(WeaponManager), typeof(GrenadeThrower), typeof(PlayerIKController),
        typeof(WeaponSway), typeof(HeadBob)
    };

    /// <summary>批量禁用/恢复玩家操控脚本（暂停与死亡/胜利结算共用）</summary>
    public void SetScriptsEnabled(bool enabled)
    {
        // 兼容：场景里非玩家的序列化引用（旧场景手工拖入的其他脚本）
        if (disableOnPause != null)
        {
            foreach (var comp in disableOnPause)
                if (comp != null)
                    comp.enabled = enabled;
        }

        // M1：按类型解析本地玩家上的操控脚本（远程副本不参与，避免误启用他人实例）
        var registry = PlayerRegistry.Instance;
        var local = registry != null ? registry.LocalPlayer : null;
        if (local == null) return;
        foreach (var type in PlayerControlScriptTypes)
        {
            foreach (var comp in local.GetComponentsInChildren(type, true))
                if (comp is Behaviour behaviour)
                    behaviour.enabled = enabled;
        }
    }

    /// <summary>重玩：先关闭联机会话再重载游戏场景，状态随场景重载全清（订阅者随对象销毁退订）</summary>
    public void Restart()
    {
        Time.timeScale = 1f;
        GameSettings.ReloadForNextSession();   // 会话边界：丢弃静态缓存，新一局重读 PlayerPrefs（坑 85）

        // B5（M4 审查）：只有服务器有资格"重开一局"。客户端点重玩如果 Shutdown+重载，
        // 等于把自己从房间踢出去并且自建了一个单机房间（队友那边会看到"玩家消失"）。
        var nm = Unity.Netcode.NetworkManager.Singleton;
        if (nm != null && nm.IsListening && !nm.IsServer)
        {
            Debug.Log("[GameManager] 客户端点击重玩：改为离开房间回主菜单（新一局由主机决定）");
            ReturnToMenu();
            return;
        }
        ResetNetworkThenLoad(gameplaySceneName);
    }

    /// <summary>回主菜单（同样先关闭会话，避免回菜单后端口监听残留）</summary>
    public void ReturnToMenu()
    {
        Time.timeScale = 1f;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        GameSettings.ReloadForNextSession();   // 会话边界：主菜单改完设置后再进游戏能读到新值（坑 85）
        ResetNetworkThenLoad(menuSceneName);
    }

    /// <summary>
    /// M1 修复（审查 B1）：NGO 会把根物体上的 NetworkManager 设为 DontDestroyOnLoad，
    /// 切场景不会自动关闭会话——旧实例会继续占用端口（LAN 模式下等于持续对外开放监听），
    /// 且新场景会重复创建 NetworkManager。故切场景前显式 Shutdown + 销毁常驻实例，等一帧后加载。
    /// </summary>
    private void ResetNetworkThenLoad(string sceneName)
    {
        StartCoroutine(ResetNetworkRoutine(sceneName));
    }

    private System.Collections.IEnumerator ResetNetworkRoutine(string sceneName)
    {
        var manager = Unity.Netcode.NetworkManager.Singleton;
        if (manager != null)
        {
            manager.Shutdown();
            UnityEngine.Object.Destroy(manager.gameObject);
            yield return null;   // 等销毁生效，避免新场景出现第二个 NetworkManager
        }
        SceneManager.LoadScene(sceneName);
    }

    // S3/S5 接入：TriggerGameOver / TriggerVictory / KillCount 计数 / SetCurrentWave
}
