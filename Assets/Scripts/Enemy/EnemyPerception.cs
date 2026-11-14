using UnityEngine;

/// <summary>
/// 敌人感知组件（阶段6 S2 → 联机 M3 多目标版）：FOV 视锥 + 视线 Linecast + 节流轮询。
/// M3 改造：不再是"被注入的单一玩家"，而是每个 tick 遍历 <see cref="PlayerRegistry"/> 的全部存活玩家——
///   视觉：任一玩家进入视锥且视线通畅 → 看见，并记录**最近的那个**为可见目标（多目标索敌）；
///   听觉：任一玩家的当前噪音半径覆盖到本敌 → 听见（每个玩家各有自己的噪音发射器，天然按 PlayerId 区分）；
///   爆炸：订阅 <see cref="GameplayEvents.OnExplosionNoise"/>，按爆炸点到本敌的距离判定——噪音源是爆炸点而不是玩家。
/// 兼容：仍保留 Init(Transform, PlayerNoiseEmitter) 旧入口（无注册表场景回退单玩家判定，行为等价改造前）。
/// 行为分层约定（D8）不变：看见 → Chase/Attack；听到 → Search。
/// </summary>
public class EnemyPerception : MonoBehaviour
{
    [Header("视觉参数")]
    public float sightRange = 20f;                    // 视觉距离（米）
    [Range(10f, 180f)] public float fovAngle = 80f;   // 视锥全角（度，以自身 forward 为轴）

    [Header("节流")]
    public float perceptionTick = 0.2f;               // 感知计算间隔（秒），防 14 敌 raycast 风暴

    private readonly RaycastHit[] _hitBuffer = new RaycastHit[8];   // 非分配射线缓冲（防 GC）

    // 旧入口（单玩家回退）：注册表不可用时仍按单一玩家判定，保证历史场景/裸测试可用
    private Transform _legacyPlayer;
    private PlayerNoiseEmitter _legacyNoise;

    private float _timer;
    private bool _visible;
    private Transform _visibleTarget;    // 最近可见玩家（M3 多目标）
    private Vector3 _lastKnownPos;
    private float _lastSeenTime;
    private bool _hasSeen;
    private bool _heard;
    private bool _hasIntel;              // 是否获得过任何情报（看见/听到/爆炸）——Search 锚点选择用
    private Vector3 _blastIntelPos;      // 爆炸噪音情报（优先于玩家位置，一次性消费）
    private bool _hasBlastIntel;

    /// <summary>当前是否看见任意玩家（视锥内 + 视线通）</summary>
    public bool CanSeePlayer => _visible;
    /// <summary>最近可见玩家（多目标索敌用；不可见时为 null）</summary>
    public Transform VisibleTarget => _visibleTarget;
    /// <summary>本 tick 是否听见任意玩家（距离 &lt; 该玩家噪音半径）</summary>
    public bool HeardPlayer => _heard;
    /// <summary>是否获得过任何情报（看见/听到/爆炸）</summary>
    public bool HasIntel => _hasIntel;
    /// <summary>最后已知位置（可见/听到时刷新；爆炸时取爆炸点）</summary>
    public Vector3 LastKnownPlayerPos => _lastKnownPos;
    /// <summary>上次看见玩家至今的秒数（从未见过为 ∞）</summary>
    public float TimeSinceSeen => _hasSeen ? Time.time - _lastSeenTime : float.PositiveInfinity;

    /// <summary>旧入口：由 EnemyBase.Start 注入单玩家引用与噪音发射器（无注册表时回退用）</summary>
    public void Init(Transform player, PlayerNoiseEmitter noise)
    {
        _legacyPlayer = player;
        _legacyNoise = noise;
    }

    private void OnEnable()
    {
        // M3：爆炸噪音按位置判定（服务器侧才有敌人，客户端此组件被 EnemyNetworkSync 禁用）
        GameplayEvents.OnExplosionNoise += HandleExplosionNoise;
    }

    private void OnDisable()
    {
        GameplayEvents.OnExplosionNoise -= HandleExplosionNoise;
    }

    private void HandleExplosionNoise(Vector3 pos, float radius)
    {
        if (Vector3.Distance(transform.position, pos) > radius) return;
        _blastIntelPos = pos;
        _hasBlastIntel = true;
        _hasIntel = true;
    }

    private void Update()
    {
        _timer -= Time.deltaTime;
        if (_timer > 0f)
            return;
        _timer = perceptionTick;

        _heard = false;
        _visibleTarget = null;
        _visible = false;

        var registry = PlayerRegistry.Instance;
        if (registry != null && registry.Players.Count > 0)
        {
            float nearestVisibleSqr = float.MaxValue;
            float nearestHeardSqr = float.MaxValue;
            Vector3 heardPos = Vector3.zero;
            foreach (var player in registry.Players)
            {
                if (player == null || !player.IsAlive) continue;

                // 听觉：该玩家自己的噪音半径（每人一个发射器，天然按 PlayerId 区分）
                var noise = player.NoiseEmitter;
                if (noise != null)
                {
                    float radius = noise.CurrentNoiseRadius;
                    float sqr = (player.transform.position - transform.position).sqrMagnitude;
                    if (radius > 0f && sqr < radius * radius)
                    {
                        _heard = true;
                        _hasIntel = true;
                        // 多人同时被听见时取**最近**的那名为情报点（不是注册表顺序里的最后一个，审查 S10）
                        if (sqr < nearestHeardSqr)
                        {
                            nearestHeardSqr = sqr;
                            heardPos = player.transform.position;
                        }
                    }
                }

                // 视觉：取最近的可视玩家作为当前目标
                if (!CheckSight(player.transform)) continue;
                float vsqr = (player.transform.position - transform.position).sqrMagnitude;
                if (vsqr < nearestVisibleSqr)
                {
                    nearestVisibleSqr = vsqr;
                    _visibleTarget = player.transform;
                }
            }
            _visible = _visibleTarget != null;
            if (_heard) _lastKnownPos = heardPos;
        }
        else if (_legacyPlayer != null)
        {
            // 回退：单玩家判定（与改造前一致）
            if (_legacyNoise != null)
            {
                float radius = _legacyNoise.CurrentNoiseRadius;
                if (radius > 0f && (transform.position - _legacyPlayer.position).magnitude < radius)
                {
                    _heard = true;
                    _hasIntel = true;
                    _lastKnownPos = _legacyPlayer.position;
                }
            }
            if (CheckSight(_legacyPlayer))
            {
                _visible = true;
                _visibleTarget = _legacyPlayer;
            }
        }

        if (_visible && _visibleTarget != null)
        {
            _lastKnownPos = _visibleTarget.position;
            _lastSeenTime = Time.time;
            _hasSeen = true;
            _hasIntel = true;
        }
    }

    /// <summary>取一次爆炸情报（消费式：取走后清空，避免敌人反复被同一枚手雷钉在同一搜索中心）</summary>
    public bool TryTakeBlastIntel(out Vector3 pos)
    {
        pos = _blastIntelPos;
        if (!_hasBlastIntel) return false;
        _hasBlastIntel = false;
        return true;
    }

    /// <summary>视觉判定：距离 ≤ sightRange 且目标在 FOV 视锥内（水平夹角）且视线无遮挡</summary>
    private bool CheckSight(Transform target)
    {
        if (target == null) return false;

        Vector3 toPlayer = target.position - transform.position;
        toPlayer.y = 0f;   // 水平化，避免俯仰角干扰视锥判定
        float dist = toPlayer.magnitude;
        if (dist > sightRange)
            return false;

        if (dist > 0.01f)
        {
            float angle = Vector3.Angle(transform.forward, toPlayer.normalized);
            if (angle > fovAngle * 0.5f)
                return false;
        }

        // 视线：敌人胸口(+1.5m) → 玩家低胸位(脚底+0.5m)。
        // 目标取低位的原因：蹲伏时玩家胶囊仅 0.08~1.08m，取 +1.2m 会从蹲姿头顶掠过打空；
        // 射线用 RaycastNonAlloc + 跳过自身碰撞体——动画中头球可能包住射线起点，
        // 普通.Raycast 会"打中自己头部@0m"而误判遮挡（诊断实录 DIAG_1），必须排除自身
        Vector3 origin = transform.position + Vector3.up * 1.5f;
        Vector3 aim = target.position + Vector3.up * 0.5f;
        Vector3 dir = aim - origin;
        float losDist = dir.magnitude;
        if (losDist < 0.05f)
            return true;

        int count = Physics.RaycastNonAlloc(origin, dir / losDist, _hitBuffer, losDist);

        // M3 多目标：只有"最近的非自身命中就是目标本人"才算看得见。
        // 旧写法只要第一个非自身命中是"某个玩家"就判可见 —— A 挡在敌人与 B 之间时会把 B 判成可见（审查 B1）。
        // RaycastNonAlloc 不保证按距离排序，必须自己取最近。
        int nearest = -1;
        float nearestDist = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            var col = _hitBuffer[i].collider;
            if (col == null) continue;
            if (col.transform.IsChildOf(transform)) continue;   // 自身碰撞体（头球/胶囊）不算遮挡
            if (_hitBuffer[i].distance < nearestDist)
            {
                nearestDist = _hitBuffer[i].distance;
                nearest = i;
            }
        }
        // 没有任何非自身命中：目标点在玩家胶囊内的前提下正常必命中——异常几何保守判不可见
        if (nearest < 0) return false;

        var hitHealth = _hitBuffer[nearest].collider.GetComponentInParent<PlayerHealth>();
        var targetHealth = target.GetComponent<PlayerHealth>();
        return hitHealth != null && hitHealth == targetHealth;
    }
}
