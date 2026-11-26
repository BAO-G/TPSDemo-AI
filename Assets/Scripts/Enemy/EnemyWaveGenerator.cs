using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// 敌人波次生成器（阶段5）：WaveConfig 驱动刷怪
/// 状态机：Preparing(首波10s) → Spawning(interval 逐刷) → Fighting(等全灭) → Intermission(startDelay 倒计时) → 下一波 | Victory
/// 敌人 Instantiate 直出（不入对象池：尸体 10s 延迟销毁使池化复杂度不值）
/// 出生点：距玩家 > minSpawnDistance 的点随机，无满足则取最远；NavMesh.SamplePosition 容差微调（不重烘焙）
/// 存活判定：List 登记 + IsDead 轮询（不能用 activeInHierarchy——尸体延迟销毁期间仍 active）
/// </summary>
public class EnemyWaveGenerator : MonoBehaviour
{
    private enum WavePhase { Preparing, Spawning, Fighting, Intermission, Finished }

    [Header("波次配置（SO）")]
    [SerializeField] private WaveConfig waveConfig;

    [Header("出生点（岛屿边缘，拖入 Transform）")]
    [SerializeField] private Transform[] spawnPoints;
    [SerializeField] private float minSpawnDistance = 20f;   // 距玩家小于此距离的点不选（除非全不满足取最远）
    [SerializeField] private float spawnSampleRadius = 2f;   // NavMesh.SamplePosition 容差（米）

    [Header("节奏")]
    [SerializeField] private float firstWaveDelay = 10f;     // 首波准备时间（秒）

    [Header("补给（D7）")]
    [SerializeField] private bool restockGrenadePerWave = true; // 每波开始补 1 雷（上限钳制在 GrenadeThrower）
    [SerializeField] private GrenadeThrower grenadeThrower;     // 玩家手雷组件引用（兼作玩家位置来源）

    private WavePhase _phase = WavePhase.Preparing;
    private int _waveIndex;                     // 0-based
    private float _phaseTimer;
    private float _spawnTimer;
    private int _spawnedCount;
    private readonly List<GameObject> _spawnQueue = new List<GameObject>();
    private readonly List<EnemyBase> _aliveEnemies = new List<EnemyBase>();

    /// <summary>当前波号（1-based）</summary>
    public int CurrentWaveNumber => _waveIndex + 1;
    /// <summary>总波数</summary>
    public int TotalWaves => waveConfig != null && waveConfig.waves != null ? waveConfig.waves.Length : 0;
    /// <summary>当前阶段名（WaveBanner/调试用）</summary>
    public string PhaseName => _phase.ToString();
    /// <summary>准备/波间倒计时剩余秒数（WaveBanner 显示用）</summary>
    public float CountdownRemaining => (_phase == WavePhase.Preparing || _phase == WavePhase.Intermission) ? _phaseTimer : 0f;

    private void Start()
    {
        _phaseTimer = firstWaveDelay;
        if (GameManager.Instance != null)
            GameManager.Instance.SetMaxWave(TotalWaves);
    }

    /// <summary>
    /// 联机 M3：波次是服务器独占模拟——纯客户端不推进波次、不刷怪。
    /// 【不要在这里 enabled=false】一次性禁用不可逆：F8 面板 Leave 再 Host 之后波次会永久失效，
    /// 且 Start 与 NetworkSessionManager.Start（StartHost）执行顺序不确定，可能把主机自己误判成客户端（审查 B2）。
    /// 改为每次 Update 复查，天然可逆。
    /// </summary>
    private static bool IsPureClient()
    {
        var nm = Unity.Netcode.NetworkManager.Singleton;
        return nm != null && nm.IsListening && !nm.IsServer;
    }

    private void Update()
    {
        if (IsPureClient()) return;   // 纯客户端不推进波次（可逆，见 IsPureClient 注释）
        if (waveConfig == null || waveConfig.waves == null || waveConfig.waves.Length == 0) return;
        // M4：暂停不再冻结世界（timeScale 恒为 1），所以只有"结算"才停波次；
        // 若仍按 State!=Playing 拦截，主机一按暂停整个战局就不推进了
        if (GameManager.Instance != null &&
            (GameManager.Instance.State == GameManager.GameState.GameOver ||
             GameManager.Instance.State == GameManager.GameState.Victory)) return;

        switch (_phase)
        {
            case WavePhase.Preparing:
                _phaseTimer -= Time.deltaTime;
                if (_phaseTimer <= 0f)
                    StartWave();
                break;

            case WavePhase.Spawning:
                _spawnTimer -= Time.deltaTime;
                if (_spawnTimer <= 0f && _spawnQueue.Count > 0)
                {
                    SpawnNext();
                    _spawnTimer = waveConfig.waves[_waveIndex].spawnInterval;
                }
                if (_spawnQueue.Count == 0)
                    _phase = WavePhase.Fighting;
                break;

            case WavePhase.Fighting:
                // 清理已销毁/已死亡条目（尸体 Destroy 后为 null；IsDead 期间也不计入存活）
                _aliveEnemies.RemoveAll(e => e == null || e.IsDead);
                if (_aliveEnemies.Count == 0)
                    OnWaveCleared();
                break;

            case WavePhase.Intermission:
                _phaseTimer -= Time.deltaTime;
                if (_phaseTimer <= 0f)
                {
                    _waveIndex++;
                    StartWave();
                }
                break;
        }
    }

    /// <summary>开始当前波：广播 WaveStarted + 每波补雷（D7）+ 展开刷怪队列</summary>
    private void StartWave()
    {
        var wave = waveConfig.waves[_waveIndex];
        _spawnQueue.Clear();
        if (wave.entries != null)
        {
            foreach (var entry in wave.entries)
                for (int i = 0; i < entry.count; i++)
                    _spawnQueue.Add(entry.enemyPrefab);
        }

        _spawnedCount = 0;
        _spawnTimer = 0f;
        _aliveEnemies.Clear();

        if (GameManager.Instance != null)
            GameManager.Instance.SetCurrentWave(CurrentWaveNumber);
        GameEvents.RaiseWaveStarted(CurrentWaveNumber);

        // M3：每波补雷发给**所有玩家**（旧写法只发 LocalPlayer = 主机自己，2 人局远程玩家永不被补给，审查 S3）
        if (restockGrenadePerWave)
        {
            var registry = PlayerRegistry.Instance;
            if (registry != null && registry.Players.Count > 0)
            {
                foreach (var player in registry.Players)
                {
                    if (player == null) continue;
                    var t = player.GetComponent<GrenadeThrower>();
                    if (t != null) t.AddGrenades(1);
                }
            }
            else
            {
                var thrower = ResolvePlayerThrower();
                if (thrower != null) thrower.AddGrenades(1);
            }
        }

        _phase = WavePhase.Spawning;
    }

    /// <summary>从队列刷一个敌人：选出生点 → NavMesh 微调 → 直出并注入初始追击目标（阶段6 D8）→ NetworkObject.Spawn</summary>
    private void SpawnNext()
    {
        var prefab = _spawnQueue[0];
        _spawnQueue.RemoveAt(0);
        if (prefab == null) return;

        var pos = PickSpawnPosition();
        var go = Instantiate(prefab, pos, Quaternion.identity);
        go.name = prefab.name + "_W" + CurrentWaveNumber + "_" + (++_spawnedCount);

        var enemy = go.GetComponent<EnemyBase>();
        if (enemy != null)
        {
            // 坑 67：初始目标是无 Start 重置的运行时字段，Instantiate 后直赋安全
            // M3：Hunt 锚点按存活玩家随机分派（多目标：不同敌人冲不同玩家，不挤同一人）
            enemy.SetInitialHuntTarget(PickHuntAnchor());
            _aliveEnemies.Add(enemy);
        }
        else
        {
            // P2①（explore 审查）：预制体缺 EnemyBase 时明确报错并跳过，不再静默吞掉
            Debug.LogError($"[EnemyWaveGenerator] 预制体 {prefab.name} 缺少 EnemyBase 组件，该条目已跳过", prefab);
            Destroy(go);
            return;
        }

        // 联机 M3：服务器 Spawn 后客户端才会收到副本（敌人无 NetworkObject 时明确报错，避免"只有主机看得到敌人"）
        var netObj = go.GetComponent<Unity.Netcode.NetworkObject>();
        if (netObj != null)
            netObj.Spawn();
        else
            Debug.LogError($"[EnemyWaveGenerator] 预制体 {prefab.name} 缺少 NetworkObject，客户端将看不到该敌人", prefab);
    }

    /// <summary>随机取一名存活玩家的位置作为 Hunt 锚点（多目标分派）</summary>
    private Vector3 PickHuntAnchor()
    {
        var registry = PlayerRegistry.Instance;
        if (registry != null)
        {
            PlayerIdentity pick = null;
            int seen = 0;
            foreach (var p in registry.Players)
            {
                if (p == null || !p.IsAlive) continue;
                seen++;
                if (Random.Range(0, seen) == 0) pick = p;   // 蓄水池抽样：一次遍历等概率取一个
            }
            if (pick != null) return pick.transform.position;
        }
        return transform.position;
    }

    /// <summary>
    /// 选出生点：到**所有存活玩家**的最小距离 &gt; minSpawnDistance 的点随机；无满足则取最远；SamplePosition 贴合 NavMesh。
    /// M3：多玩家时按"离最近玩家的距离"筛选，避免在某个玩家背后刷怪。
    /// </summary>
    private Vector3 PickSpawnPosition()
    {
        Transform farthest = null;
        float farthestDist = -1f;
        List<Transform> candidates = new List<Transform>();
        if (spawnPoints != null)
        {
            foreach (var p in spawnPoints)
            {
                if (p == null) continue;
                float d = MinDistanceToAlivePlayers(p.position);
                if (d > farthestDist) { farthestDist = d; farthest = p; }
                if (d > minSpawnDistance) candidates.Add(p);
            }
        }
        Transform pick = candidates.Count > 0
            ? candidates[Random.Range(0, candidates.Count)]
            : farthest;
        if (pick == null)
            return transform.position;

        // 容差内吸附到 NavMesh（不重烘焙，坑 61/65 约束）
        Vector3 pos = pick.position;
        if (NavMesh.SamplePosition(pos, out NavMeshHit hit, spawnSampleRadius, NavMesh.AllAreas))
            pos = hit.position;
        return pos;
    }

    /// <summary>到所有存活玩家的最小距离（无玩家时返回极大值）</summary>
    private float MinDistanceToAlivePlayers(Vector3 pos)
    {
        var registry = PlayerRegistry.Instance;
        float min = float.MaxValue;
        if (registry == null) return min;
        foreach (var p in registry.Players)
        {
            if (p == null || !p.IsAlive) continue;
            float d = Vector3.Distance(pos, p.transform.position);
            if (d < min) min = d;
        }
        return min;
    }

    /// <summary>
    /// M1：解析玩家手雷组件（兼作玩家位置来源）。优先注册表本地玩家，退回首个登记玩家，
    /// 最后回退旧序列化引用（兼容玩家仍是场景物体的旧场景）。
    /// </summary>
    private GrenadeThrower ResolvePlayerThrower()
    {
        var registry = PlayerRegistry.Instance;
        if (registry != null)
        {
            var player = registry.LocalPlayer;
            if (player == null && registry.Players.Count > 0)
                player = registry.Players[0];
            if (player != null)
            {
                var thrower = player.GetComponent<GrenadeThrower>();
                if (thrower != null) return thrower;
            }
        }
        return grenadeThrower;
    }

    /// <summary>波清空：广播 WaveCleared；末波 → Victory（D5），否则进入波间倒计时</summary>
    private void OnWaveCleared()
    {
        GameEvents.RaiseWaveCleared(CurrentWaveNumber);

        if (_waveIndex >= waveConfig.waves.Length - 1)
        {
            _phase = WavePhase.Finished;
            // D5：末波清空 → 胜利流程（GameManager 延迟 1s 后广播 OnGameVictory 弹结算）
            if (GameManager.Instance != null)
                GameManager.Instance.TriggerVictory();
            else
                GameEvents.RaiseGameVictory();
        }
        else
        {
            _phaseTimer = waveConfig.waves[_waveIndex].startDelay;
            _phase = WavePhase.Intermission;
        }
    }
}
