using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// 敌人基类（阶段6 状态机）：血量、NavMesh 移动、状态机驱动的行为（PHASE6_PLAN §2.1/§2.4）
///   Patrol  巡逻路点/原地待命（散装守卫用）
///   Hunt    波次寻敌（D8）：只冲出生时注入的目标点，到达后进 Search；不追踪玩家实时位置
///   Chase   追击玩家（视觉确认中）
///   Attack  交战距离纪律（S4）：过近后撤/偏好带内侧移/超程追击 + 转向开火（决策 D1）；视觉门控（掩体后不开枪）
///   Search  调查（用户反馈v2 扩展环搜索）：以情报点为中心，首圈贴近查看 → 超时每轮环半径 +reHuntExpansionStep 外扩，
///          封顶 reHuntMaxRadius 后回卷内圈往复扫掠；看见恢复追击、新声源（距中心>6m）搬迁重搜；守卫超时回 Patrol、波次敌人持续扫掠
///   Dead    死亡静置期
/// 行为分层（D8）：看见→Chase/Attack；听到（噪音半径内）→Search 调查
/// 挂载时需同时添加 NavMeshAgent 组件，场景需有烘焙的 NavMesh
/// </summary>
public class EnemyBase : MonoBehaviour
{
    /// <summary>敌人状态（阶段6 轻量状态机，D9）</summary>
    public enum EnemyState { Patrol, Hunt, Chase, Attack, Search, Dead }

    [Header("血量参数")]
    public float maxHealth = 100f;

    [Header("战斗参数")]
    public float detectRange = 20f;      // 检测玩家范围
    public float attackRange = 15f;      // 攻击范围
    public float attackDamage = 3f;      // 每次攻击伤害
    public float attackCooldown = 1f;    // 攻击间隔（秒）

    [Header("巡逻参数")]
    public Transform[] patrolPoints;     // 巡逻路点数组（可为空，空则原地待命）
    public float patrolSpeed = 3f;       // 巡逻速度
    public float chaseSpeed = 6f;        // 追击速度

    [Header("远程攻击(4C新增)")]
    [Range(0f, 1f)] public float accuracy = 0.7f;  // 命中率（越低散布角越大）
    public float corpseDuration = 10f;             // 尸体保留时长（秒）
    public float attackTurnSpeed = 360f;           // 攻击站桩时朝向玩家的转速（度/秒）

    [Header("部位(4C新增)")]
    public float headshotMultiplier = 2f;          // 爆头伤害倍率（FirearmWeapon 读取）

    [Header("搜索参数(阶段6 S3/S4，用户反馈v2：扩展环搜索)")]
    public float searchDuration = 6f;              // 到达搜索落点后的环顾时长（秒）
    public float searchTurnSpeed = 90f;            // 环顾转速（度/秒）
    public bool reHuntOnSearchTimeout = true;      // 波次敌人兜底（D8）：搜索永不放弃，扩展环持续扫掠，防全程隐身卡关
    public float reHuntExpansionStep = 7f;         // 每轮搜索超时后环半径递增（米）——搜索范围随时间外扩，不再围着情报点打小转
    public float reHuntMaxRadius = 32f;            // 扩展环封顶半径：到顶回卷内圈重新外扫（往复扫掠，覆盖大范围不呆站）
    public float searchSpeed = 4f;                 // 搜索移动速度（低于追击：观感是"搜"不是"追"，缓解高频打转）

    [Header("交战参数(阶段6 S4)")]
    public float engageMinDistance = 6f;           // 偏好交战距离下限（每敌 Start 随机取值，交战距离分散治贴脸）
    public float engageMaxDistance = 13f;          // 偏好交战距离上限
    public float strafeSpeed = 2f;                 // 交战侧移速度
    public float strafeSwitchInterval = 0.8f;      // 侧移换向间隔（秒）
    public float backOffSpeed = 2.5f;              // 过近后撤速度

    [Header("寻路范围参数(阶段6 用户反馈：目的地松散化)")]
    public float huntSpreadMin = 10f;              // 开波进发：注入点周围随机落点最小半径（米）——保持距离搜索，不贴脸
    public float huntSpreadMax = 16f;              // 开波进发：注入点周围随机落点最大半径（米）
    public float searchSpreadMin = 4f;             // 首圈搜索：情报点周围随机落点最小半径（米）
    public float searchSpreadMax = 8f;             // 首圈搜索：情报点周围随机落点最大半径（米）

    private float _currentHealth;
    private NavMeshAgent _navAgent;
    private Transform _playerTransform;
    private PlayerHealth _playerHealth;
    private int _currentPatrolIndex;
    private float _lastAttackTime;
    private bool _isDead;
    private Animator _animator; // 动画驱动器（可为空，阶段3接入）

    // ===== 阶段6 状态机（D8/D9）=====
    // 初始目标为纯运行时字段且无 Start 重置（坑 67：生成器 Instantiate 后同帧直赋，Start 重置会覆盖）
    private EnemyState _state = EnemyState.Patrol;
    private Vector3 _initialHuntTarget;    // Hunt 情报锚点：波次出生时刻的玩家位置（D8；兜底时刷新为最后已知情报位置）
    private Vector3 _huntDestination;      // Hunt 实际寻路目的地（锚点周围松散落点，用户反馈：不寻路到确切位置）
    private bool _hasInitialTarget;
    private EnemyPerception _perception;   // 感知组件（S2；prefab 未挂时回退纯距离判定，保持兼容）
    private EnemyHealthBar _healthBar;     // 头顶血条（S5，prefab 未挂时静默跳过）
    private bool _searchLooking;           // Search 子阶段：false=跑向搜索落点，true=原地环顾
    private float _searchTimer;
    private Vector3 _searchDestination;    // 当前轮搜索落点（环带上随机取点吸附 NavMesh）
    private Vector3 _searchCenter;         // 搜索中心：丢失视线/开波到达/新声源搬迁时确立，扩展环围绕它外扩
    private float _searchRing;             // 当前扩展环半径（0=首圈贴情报点）
    private int _lastAttackerId = -1;      // 最后攻击者 PlayerId（M0：击杀归属，-1=未知）

    // ===== S4 交战距离纪律（每敌随机，运行时生成无注入问题）=====
    private float _preferredEngage;        // 本敌偏好交战距离
    private int _strafeDir = 1;            // 侧移方向
    private float _strafeTimer;
    private readonly RaycastHit[] _fireHitBuffer = new RaycastHit[8];   // 开火射线非分配缓冲（跳过自身）
    private Vector3 _lastMoveTarget;       // 上次设定的寻路目的地（MoveToPosition 重设门控用）
    private bool _hasMoveTarget;

    /// <summary>当前状态（调试/测试观测用）</summary>
    public EnemyState State => _state;
    /// <summary>是否已死亡（波次生成器存活判定用——尸体延迟销毁期间 activeInHierarchy 仍为 true，不可用）</summary>
    public bool IsDead => _isDead;
    /// <summary>当前血量占比（联机 M3：客户端血条读服务器复制值前，用于服务器侧采集）</summary>
    public float HealthRatio => maxHealth > 0f ? Mathf.Clamp01(_currentHealth / maxHealth) : 0f;

    // 联机 M3：网络同步组件（可为空=单机），负责把状态/血量推给客户端、把触发动画广播出去
    private EnemyNetworkSync _net;

    /// <summary>
    /// 波次生成器注入 Hunt 情报锚点（阶段6 D8，替代已删除的 huntPlayer 字段）：实例化后同帧直赋安全。
    /// 语义：敌人进发到锚点周围 huntSpread 环带的松散落点（不寻路到确切位置），到达后进 Search 环顾；
    /// 搜索超时按 reHuntOnSearchTimeout 向最后已知情报区域重新进发。
    /// </summary>
    public void SetInitialHuntTarget(Vector3 pos)
    {
        BeginHunt(pos, huntSpreadMin, huntSpreadMax);
    }

    /// <summary>开始一段 Hunt：锚点周围随机松散落点为寻路目的地（用户反馈：目的地范围化）</summary>
    private void BeginHunt(Vector3 anchor, float minR, float maxR)
    {
        _initialHuntTarget = anchor;
        _huntDestination = PickLoosePoint(anchor, minR, maxR);
        _hasInitialTarget = true;
        if (!_isDead)
            _state = EnemyState.Hunt;
    }

    private void Awake()
    {
        // M3 审查 S1：血量在 Awake 就置满——OnNetworkSpawn 早于 Start，
        // 否则 EnemyNetworkSync 会把 0 作为血量初值发给客户端（血条空血闪一下）
        _currentHealth = maxHealth;
    }

    private void Start()
    {
        _currentHealth = maxHealth;
        _navAgent = GetComponent<NavMeshAgent>();
        _animator = GetComponentInChildren<Animator>();
        _net = GetComponent<EnemyNetworkSync>();

        // 初始化为负值，避免首帧攻击要等 1 秒冷却
        _lastAttackTime = -attackCooldown;

        // M0：玩家查找走注册表最近存活玩家（替代 FindWithTag("Player") 单玩家假设，B1）；
        // 查不到（玩家尚未登记）时由 Update 每帧重试，不阻塞生成
        TryAcquirePlayer();

        // 感知组件（S2/S3）：玩家引用与噪音发射器由代码注入（prefab 不能持场景引用）
        _perception = GetComponent<EnemyPerception>();
        if (_perception != null && _playerTransform != null)
            _perception.Init(_playerTransform, _playerTransform.GetComponent<PlayerNoiseEmitter>());

        // 头顶血条（S5）
        _healthBar = GetComponent<EnemyHealthBar>();

        // S4：每敌随机偏好交战距离（交战距离分散，杜绝全员贴脸）
        _preferredEngage = Random.Range(engageMinDistance, engageMaxDistance);
        _strafeTimer = strafeSwitchInterval;

        SetupHeadPart();

        // 联机 M3：OnNetworkSpawn 早于 Start，血量初值此时才确定——补推一次给客户端（否则副本血条恒为 0）
        _net?.PushHealth();
    }

    /// <summary>头部部位碰撞体（4C 部位伤害）：人形 Avatar 时在 Head 骨骼挂球形碰撞体 + EnemyPart 标记
    /// 同时收缩根部胶囊体——默认 2m 胶囊把头部包在内部，射线先命中胶囊导致爆头判定失效（4D 热修复）
    /// 二次修复（4D 实测）：胶囊 1.4 + 头球 r=0.22 球心偏移 +0.08 对准视觉头骨（首版 r=0.18 无偏移时，
    /// 下颌段被胶囊遮挡、头顶段超出球体，可判头区域仅 ~1.5~1.77 一条窄带，实战几乎无法触发爆头）</summary>
    private void SetupHeadPart()
    {
        var bodyCap = GetComponent<CapsuleCollider>();
        if (bodyCap != null)
        {
            bodyCap.height = 1.4f;
            bodyCap.center = new Vector3(0f, 0.7f, 0f);
        }

        if (_animator == null || _animator.avatar == null || !_animator.avatar.isHuman)
            return;
        var head = _animator.GetBoneTransform(HumanBodyBones.Head);
        if (head == null || head.GetComponent<EnemyPart>() != null)
            return;
        var col = head.gameObject.AddComponent<SphereCollider>();
        col.center = new Vector3(0f, 0.08f, 0f);   // Head 骨骼枢轴在颈部，球心上移对准头骨
        col.radius = 0.22f;
        var part = head.gameObject.AddComponent<EnemyPart>();
        part.isHead = true;
    }

    /// <summary>
    /// 多目标选择（M3）：感知到的最近可见玩家优先（真人多目标索敌）；
    /// 否则当前目标死亡/丢失时回到注册表的最近存活玩家。
    /// 单机只有一名玩家时该逻辑退化为原行为。
    /// </summary>
    private void RefreshTarget()
    {
        if (_perception != null && _perception.VisibleTarget != null)
        {
            if (_playerTransform != _perception.VisibleTarget)
            {
                _playerTransform = _perception.VisibleTarget;
                _playerHealth = _playerTransform.GetComponent<PlayerHealth>();
            }
            return;
        }

        if (_playerTransform == null || _playerHealth == null || _playerHealth.CurrentHealth <= 0f)
            TryAcquirePlayer();
    }

    /// <summary>
    /// 从注册表获取目标玩家（M0，B1/B4）：取最近存活玩家并缓存引用。
    /// M0 单机仅一名玩家，行为与旧 FindWithTag 等价；M3 由 RefreshTarget 在其上做多目标切换。
    /// </summary>
    private void TryAcquirePlayer()
    {
        var registry = PlayerRegistry.Instance;
        if (registry == null)
            return;
        var target = registry.NearestAlivePlayer(transform.position);
        if (target == null)
            return;
        _playerTransform = target.transform;
        _playerHealth = target.Health;
    }

    /// <summary>是否看见玩家：有感知组件用视觉判定（视锥+视线），未挂时回退旧版纯距离判定保持兼容</summary>
    private bool SeesPlayer(float distance)
    {
        return _perception != null ? _perception.CanSeePlayer : distance <= detectRange;
    }

    private void Update()
    {
        if (_isDead)
        {
            return;
        }

        // M3 多目标：有可见玩家就切到它；当前目标死亡/失效则回到最近存活玩家
        RefreshTarget();

        // 未找到玩家（注册表无存活玩家）时每帧重试获取；仍无则保持巡逻（与旧版一致）
        if (_playerTransform == null)
        {
            TryAcquirePlayer();
            // 首次获取到玩家后补感知注入（Init 幂等：仅赋两个字段；噪音发射器可为空=无听觉）
            if (_perception != null && _playerTransform != null)
                _perception.Init(_playerTransform, _playerTransform.GetComponent<PlayerNoiseEmitter>());
            if (_playerTransform == null)
            {
                _state = EnemyState.Patrol;
                Patrol();
                return;
            }
        }

        float distance = Vector3.Distance(transform.position, _playerTransform.position);
        bool sees = SeesPlayer(distance);
        bool heard = _perception != null && _perception.HeardPlayer;

        // 状态机主循环：行为分层（D8）——看见→Chase/Attack；听到→Search 调查；波次敌人 Hunt 只冲注入点
        switch (_state)
        {
            case EnemyState.Patrol:
                if (distance <= attackRange && sees)
                {
                    SetState(EnemyState.Attack);
                    AttackUpdate(distance);
                }
                else if (sees)
                {
                    SetState(EnemyState.Chase);
                    ChasePlayer();
                }
                else if (heard)
                {
                    // 听到动静：贴声源区域转入扩展环搜索（不直接追击）
                    EnterSearch();
                }
                else if (_hasInitialTarget)
                {
                    // 波次敌人兜底：绝不滞留巡逻（S3 起为冲注入点语义；仍走松散落点不踩确切坐标）
                    SetState(EnemyState.Hunt);
                    ChaseToPosition(_huntDestination);
                }
                else
                {
                    Patrol();
                }
                break;

            case EnemyState.Hunt:
                if (distance <= attackRange && sees)
                {
                    SetState(EnemyState.Attack);
                    AttackUpdate(distance);
                }
                else if (sees)
                {
                    SetState(EnemyState.Chase);
                    ChasePlayer();
                }
                else if (heard)
                {
                    // 听到动静：转入搜索（松散接近声源区域）
                    EnterSearch();
                }
                else
                {
                    // D8：只进发到注入点周围的松散落点（_huntDestination），不追踪玩家实时位置
                    ChaseToPosition(_huntDestination);
                    // 到达判定：落点到达，或部分路径走完停摆（目的地在孤立 NavMesh 上走不完全程）
                    if (!_navAgent.pathPending &&
                        (HorizontalDistance(transform.position, _huntDestination) <= _navAgent.stoppingDistance + 1.5f ||
                         (_navAgent.pathStatus != NavMeshPathStatus.PathComplete && _navAgent.velocity.sqrMagnitude < 0.0025f)))
                    {
                        // 到达进发落点：以到达点为中心开始扩展环搜索（无情报时 GetSearchAnchor=当前位置，
                        // 不会故意走回注入锚点贴脸——用户要求：离远些搜索，直到玩家暴露在视线内）
                        EnterSearch();
                    }
                }
                break;

            case EnemyState.Chase:
                if (distance <= attackRange && sees)
                {
                    SetState(EnemyState.Attack);
                    AttackUpdate(distance);
                }
                else if (sees)
                {
                    ChasePlayer();
                }
                else if (_perception == null)
                {
                    // 无感知组件回退：脱离检测距离即回巡逻（等价旧版）
                    SetState(EnemyState.Patrol);
                    Patrol();
                }
                else
                {
                    // 丢失视线：立即转入搜索（松散接近最后已知区域，不再精确寻路到脚下）
                    EnterSearch();
                }
                break;

            case EnemyState.Attack:
                if (!sees)
                {
                    // 丢失视线（掩体后）→ 直接转搜索，不再站桩隔墙开枪、也不精确寻路追脚下
                    EnterSearch();
                }
                else if (distance > attackRange)
                {
                    SetState(EnemyState.Chase);
                    ChasePlayer();
                }
                else
                {
                    AttackUpdate(distance);
                }
                break;

            case EnemyState.Search:
                if (sees)
                {
                    // 环顾/途中再发现玩家 → 恢复追击链（下次进搜索时扩展环自动归零）
                    _searchLooking = false;
                    if (distance <= attackRange)
                    {
                        SetState(EnemyState.Attack);
                        AttackUpdate(distance);
                    }
                    else
                    {
                        SetState(EnemyState.Chase);
                        ChasePlayer();
                    }
                    break;
                }
                if (heard && HorizontalDistance(_perception.LastKnownPlayerPos, _searchCenter) > 6f)
                {
                    // 新声源明显远离当前搜索中心（如远处开枪）：整体搬迁搜索中心并归零扩展环；
                    // 近距离持续声响（隔墙蹲伏 3m 内）不重置——防敌人被持续听觉钉死在玩家实时位置绕小圈
                    EnterSearch();
                }

                if (!_searchLooking)
                {
                    // 跑向当前轮搜索落点（searchSpeed 搜索节奏，非追击冲刺）
                    MoveToPosition(_searchDestination, searchSpeed);
                    // 到达判定：落点到达，或部分路径走完停摆（环带落点可能在孤立/断崖 NavMesh 上）
                    if (!_navAgent.pathPending &&
                        (HorizontalDistance(transform.position, _searchDestination) <= _navAgent.stoppingDistance + 0.6f ||
                         (_navAgent.pathStatus != NavMeshPathStatus.PathComplete && _navAgent.velocity.sqrMagnitude < 0.0025f)))
                    {
                        _searchLooking = true;
                        _searchTimer = searchDuration;
                    }
                }
                else
                {
                    // 到达：原地环顾（站桩慢速旋转）
                    if (_navAgent != null && !_navAgent.isStopped)
                    {
                        _navAgent.isStopped = true;
                        _navAgent.velocity = Vector3.zero;
                        _navAgent.updateRotation = false;   // 接管转向做环顾
                    }
                    transform.Rotate(0f, searchTurnSpeed * Time.deltaTime, 0f);
                    _searchTimer -= Time.deltaTime;
                    if (_searchTimer <= 0f)
                    {
                        // 本轮环顾无收获：波次敌人扩环继续扫（封顶回卷内圈往复）；守卫回巡逻
                        if (_hasInitialTarget && reHuntOnSearchTimeout)
                        {
                            _searchRing = _searchRing + reHuntExpansionStep > reHuntMaxRadius
                                ? 0f
                                : _searchRing + reHuntExpansionStep;
                            _searchDestination = PickSearchPoint();
                            _searchLooking = false;
                        }
                        else
                        {
                            SetState(EnemyState.Patrol);
                            Patrol();
                        }
                    }
                }
                break;
        }
    }

    /// <summary>搜索锚点：爆炸情报优先（一次性），其次最后已知玩家位置，无情报则当前位置</summary>
    private Vector3 GetSearchAnchor()
    {
        if (_perception != null)
        {
            if (_perception.TryTakeBlastIntel(out var blastPos))
                return blastPos;
            if (_perception.HasIntel)
                return _perception.LastKnownPlayerPos;
        }
        return transform.position;
    }

    /// <summary>
    /// 进入搜索：确立搜索中心（有情报=最后已知位置，无情报=当前位置即到达点），环0（首圈接近落点）开始扩展环搜索。
    /// 丢失视线/听见动静/开波到达都走这里，扩展环只在每轮环顾超时后推进
    /// </summary>
    private void EnterSearch()
    {
        SetState(EnemyState.Search);
        _searchLooking = false;
        _searchTimer = searchDuration;
        _searchCenter = GetSearchAnchor();
        _searchRing = 0f;
        _searchDestination = PickSearchPoint();
        MoveToPosition(_searchDestination, searchSpeed);
    }

    /// <summary>当前轮搜索落点：首圈=情报点周围 searchSpread 环带；扩展轮=中心周围当前环半径（±2m 抖动）</summary>
    private Vector3 PickSearchPoint()
    {
        float r = _searchRing <= 0f
            ? Random.Range(searchSpreadMin, searchSpreadMax)
            : Mathf.Max(2f, _searchRing + Random.Range(-2f, 2f));
        return PickLoosePoint(_searchCenter, r, r);
    }

    /// <summary>
    /// 松散落点：锚点周围 minR~maxR 环带随机取点并吸附 NavMesh。
    /// 多次尝试并逐步放大吸附容差（2/4/6/8m）：扩展环落点可能落在 NavMesh 外（岛缘），全失败回退锚点本身
    /// （锚点必可达——它来自敌人到过的位置或注入情报点），防 SetDestination 不可达导致站桩卡死。
    /// 所有以玩家情报为来源的寻路目的地都必须经此转换——禁止以确切位置为终点（用户反馈：堵门/贴脸根因）
    /// </summary>
    private Vector3 PickLoosePoint(Vector3 anchor, float minR, float maxR)
    {
        for (int i = 0; i < 4; i++)
        {
            Vector2 circle = UnityEngine.Random.insideUnitCircle.normalized * UnityEngine.Random.Range(minR, maxR);
            Vector3 raw = anchor + new Vector3(circle.x, 0f, circle.y);
            if (NavMesh.SamplePosition(raw, out NavMeshHit hit, 2f * (i + 1), NavMesh.AllAreas))
                return hit.position;
        }
        return anchor;
    }

    private void SetState(EnemyState next)
    {
        if (_state == next)
            return;
        _state = next;
    }

    /// <summary>水平（XZ）距离：到达判定专用——lastKnown/注入点可能记录在高处（传送未落地等），y 差不应阻塞到达</summary>
    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var d = a - b;
        d.y = 0f;
        return d.magnitude;
    }

    /// <summary>用实际移动速度驱动动画 Blend Tree（Speed 参数）</summary>
    private void LateUpdate()
    {
        if (_animator != null && _navAgent != null)
        {
            _animator.SetFloat("Speed", _isDead ? 0f : _navAgent.velocity.magnitude);
            // NavMeshAgent 始终贴地，直接置为 true 让 Jump 状态正常退出
            _animator.SetBool("Grounded", true);
        }
    }

    /// <summary>循环遍历巡逻路点；无路点或没有 NavMeshAgent 时原地待命</summary>
    private void Patrol()
    {
        if (_navAgent == null)
        {
            return;
        }

        // 从攻击状态恢复移动
        _navAgent.isStopped = false;
        _navAgent.updateRotation = true;    // 把转向权还给 NavMeshAgent

        if (patrolPoints == null || patrolPoints.Length == 0)
        {
            // 无路点：停下等待
            if (_navAgent.hasPath)
            {
                _navAgent.ResetPath();
            }
            return;
        }

        _navAgent.speed = patrolSpeed;

        // 路径计算中时跳过，避免重复设点抖动
        if (_navAgent.pathPending)
        {
            return;
        }

        // 无路径（出生或刚到达）时切到下一个路点，实现循环巡逻
        if (!_navAgent.hasPath || _navAgent.remainingDistance <= _navAgent.stoppingDistance)
        {
            // 环形跳过 null 路点元素（防御 prefab 断链置空的数据形态），全空视为无路点
            Transform next = null;
            for (int i = 0; i < patrolPoints.Length; i++)
            {
                var cand = patrolPoints[(_currentPatrolIndex + i) % patrolPoints.Length];
                if (cand != null)
                {
                    next = cand;
                    _currentPatrolIndex = (_currentPatrolIndex + i + 1) % patrolPoints.Length;
                    break;
                }
            }
            if (next == null)
            {
                if (_navAgent.hasPath)
                {
                    _navAgent.ResetPath();
                }
                return;
            }
            _navAgent.SetDestination(next.position);
        }
    }

    /// <summary>追击玩家</summary>
    private void ChasePlayer()
    {
        ChaseToPosition(_playerTransform.position);
    }

    /// <summary>向指定点追击机动（追击/进发共用，chaseSpeed）</summary>
    private void ChaseToPosition(Vector3 target)
    {
        MoveToPosition(target, chaseSpeed);
    }

    /// <summary>向指定点机动：恢复移动 + 把转向权还给 NavMeshAgent + 按用途设定速度（追击/搜索分速）。
    /// 目的地变化超阈值或路径丢失才重设——每帧 SetDestination 会反复重排队路径计算，
    /// pathPending 长期为真使到达判定永不触发（Play 实测卡点：rem=0/vel=0 但 pend=true 原地站立）</summary>
    private void MoveToPosition(Vector3 target, float speed)
    {
        if (_navAgent == null)
        {
            return;
        }

        // 从攻击状态恢复移动（攻击时 isStopped=true，若不移除会一直卡在原地）
        _navAgent.isStopped = false;
        _navAgent.updateRotation = true;    // 把转向权还给 NavMeshAgent
        _navAgent.speed = speed;
        if (!_hasMoveTarget ||
            HorizontalDistance(target, _lastMoveTarget) > 0.5f ||
            (!_navAgent.hasPath && !_navAgent.pathPending))
        {
            _lastMoveTarget = target;
            _hasMoveTarget = true;
            _navAgent.SetDestination(target);
        }
    }

    /// <summary>攻击行为（S4 交战距离纪律）：过近后撤、偏好带内侧移（不再站桩贴脸），转向与开火与移动解耦</summary>
    private void AttackUpdate(float distance)
    {
        if (_navAgent != null)
        {
            if (_navAgent.updateRotation)
                _navAgent.updateRotation = false;   // 朝向由 FaceAndFire 手动控制

            if (distance < _preferredEngage - 0.5f)
            {
                // 过近：后撤拉开距离（用户反馈核心——敌人不再赖在脸上）
                Vector3 away = transform.position - _playerTransform.position;
                away.y = 0f;
                away = away.sqrMagnitude > 0.001f ? away.normalized : Vector3.back;
                _navAgent.isStopped = false;
                _navAgent.speed = backOffSpeed;
                _navAgent.SetDestination(transform.position + away * 3f);
            }
            else
            {
                // 偏好带内：左右横移（S4 侧移射击），换向带随机防整齐划一
                _strafeTimer -= Time.deltaTime;
                if (_strafeTimer <= 0f)
                {
                    _strafeDir = -_strafeDir;
                    _strafeTimer = strafeSwitchInterval + Random.Range(0f, 0.4f);
                }
                Vector3 toPlayer = _playerTransform.position - transform.position;
                toPlayer.y = 0f;
                Vector3 side = toPlayer.sqrMagnitude > 0.001f
                    ? Vector3.Cross(Vector3.up, toPlayer.normalized) * _strafeDir
                    : Vector3.right * _strafeDir;
                _navAgent.isStopped = false;
                _navAgent.speed = strafeSpeed;
                _navAgent.SetDestination(transform.position + side * 2f);
            }
        }

        FaceAndFire();
    }

    /// <summary>转向玩家 + 冷却冷却弹道开火（原 AttackPlayer 非移动部分）；射线跳过自身碰撞体</summary>
    private void FaceAndFire()
    {
        // 每帧水平转向玩家（在冷却判断之前，保证转动连续）
        if (_playerTransform != null)
        {
            Vector3 toPlayer = _playerTransform.position - transform.position;
            toPlayer.y = 0f;
            if (toPlayer.sqrMagnitude > 0.001f)
            {
                Quaternion targetRot = Quaternion.LookRotation(toPlayer);
                transform.rotation = Quaternion.RotateTowards(transform.rotation, targetRot, attackTurnSpeed * Time.deltaTime);
            }
        }

        if (Time.time - _lastAttackTime < attackCooldown)
        {
            return;
        }

        // 玩家已死亡时停止攻击（血量归零后敌人不再输出）
        if (_playerHealth == null || _playerHealth.CurrentHealth <= 0f)
        {
            return;
        }

        _lastAttackTime = Time.time;

        // 播放射击动画
        if (_animator != null)
        {
            _animator.SetTrigger("Fire");
        }

        // 广播敌人开枪事件（音效/受击方向订阅）
        GameEvents.RaiseEnemyShot(transform.position);

        // Raycast 即时弹道（决策 D1）：胸口 → 玩家低胸位，accuracy 越低散布越大；
        // NonAlloc + 跳过自身碰撞体——动画中头球可能包住射线起点，普通 Raycast 会自挡（诊断实录）
        Vector3 origin = transform.position + Vector3.up * 1.5f;
        Vector3 target = _playerTransform.position + Vector3.up * 0.5f;
        Vector3 dir = target - origin;
        float maxDist = attackRange + 3f;
        if (dir.magnitude < 0.05f)
            return;
        dir.Normalize();
        float spreadDeg = (1f - Mathf.Clamp01(accuracy)) * 15f;
        dir = Quaternion.Euler(
            Random.Range(-spreadDeg, spreadDeg),
            Random.Range(-spreadDeg, spreadDeg),
            0f) * dir;

        int count = Physics.RaycastNonAlloc(origin, dir, _fireHitBuffer, maxDist);
        RaycastHit hit = default(RaycastHit);
        bool hasHit = false;
        for (int i = 0; i < count; i++)
        {
            if (_fireHitBuffer[i].collider.transform.IsChildOf(transform))
                continue;   // 自身碰撞体不算命中
            hit = _fireHitBuffer[i];
            hasHit = true;
            break;
        }

        if (hasHit)
        {
            // 命中：曳光到命中点，命中玩家才扣血（打墙/掩体无效）；传自身位置供受击方向指示器（S5）
            GameEvents.RaiseBulletTrail(origin, hit.point);
            // 联机 M3：客户端副本同步开火动作 + 枪声 + 曳光（表现层事件只在服务器跑，必须随 Rpc 带过去）
            _net?.BroadcastFire(origin, hit.point);
            var hitPlayer = hit.collider.GetComponentInParent<PlayerHealth>();
            if (hitPlayer != null)
                hitPlayer.TakeDamage(attackDamage, transform.position);
        }
        else
        {
            // 未命中任何物体：曳光打到射程尽头
            Vector3 end = origin + dir * maxDist;
            GameEvents.RaiseBulletTrail(origin, end);
            _net?.BroadcastFire(origin, end);
        }
    }

    /// <summary>受击扣血，血量归零触发死亡；返回是否被击杀（供爆头判定）</summary>
    public bool TakeDamage(float amount)
    {
        return TakeDamage(amount, -1);
    }

    /// <summary>
    /// 带攻击者身份的受击扣血（联机 M0：击杀/伤害归属，记分板用；attackerId 未知传 -1）。
    /// 旧签名 TakeDamage(amount) 转发为 attackerId=-1，既有调用零破坏（只增不改）。
    /// </summary>
    public bool TakeDamage(float amount, int attackerId)
    {
        if (_isDead)
        {
            return false;
        }

        _currentHealth -= amount;
        _lastAttackerId = attackerId;   // 记录最后攻击者：死亡时广播击杀归属

        // 广播敌人受击事件（音效订阅）
        GameEvents.RaiseEnemyDamaged(transform.position);
        // M0：玩法层双广播（带攻击者 PlayerId）
        GameplayEvents.RaiseEnemyDamaged(attackerId, transform.position);

        // 头顶血条（S5）：受击显示 3s
        if (_healthBar != null)
            _healthBar.ShowDamage(_currentHealth / maxHealth);

        // 受击时播放 hit reaction 动画（UpperBody 层 HitReaction 状态）
        _animator?.SetTrigger("Hit");
        _net?.BroadcastHit();   // 联机 M3：客户端副本同步受击动作
        _net?.PushHealth();     // 联机 M3：血条数据
#if UNITY_EDITOR
        Debug.Log($"<color=red>💥 {gameObject.name} 受到 {amount} 伤害！剩余血量 {_currentHealth}</color>");
#endif

        if (_currentHealth <= 0f)
        {
            Die();
            return true;
        }
        return false;
    }

    /// <summary>死亡：播放死亡动画，禁用导航/碰撞，尸体保留 corpseDuration 后销毁</summary>
    private void Die()
    {
        if (_isDead)
        {
            return;
        }

        _isDead = true;
        SetState(EnemyState.Dead);

        // 尸体不留血条（S5）
        if (_healthBar != null)
            _healthBar.HidePermanent();

        // 广播敌人死亡事件（波次生成/击杀统计订阅）
        GameEvents.RaiseEnemyKilled(transform.position);
        // M0：玩法层双广播（带击杀归属 PlayerId）
        GameplayEvents.RaiseEnemyKilled(_lastAttackerId, transform.position);

        // 死亡动画（EnemyAnimator Base 层 Die 状态，Died 触发器）
        if (_animator != null)
        {
            _animator.SetFloat("Speed", 0f);
            _animator.SetTrigger("Died");
        }
        _net?.BroadcastDeath();   // 联机 M3：客户端副本同步死亡动作 + 隐藏血条

        // 禁用导航与全部碰撞体，尸体静置不参与玩法
        if (_navAgent != null)
        {
            _navAgent.isStopped = true;
            _navAgent.enabled = false;
        }
        foreach (var col in GetComponentsInChildren<Collider>())
            col.enabled = false;

        // 联机：尸体保留期结束后由网络层 Despawn（客户端副本随之销毁）；单机直接 Destroy
        if (_net != null && _net.IsSpawned)
            _net.ScheduleDespawn(corpseDuration);
        else
            Destroy(gameObject, corpseDuration);
    }
}
