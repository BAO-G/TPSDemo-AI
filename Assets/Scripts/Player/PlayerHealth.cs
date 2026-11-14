using System;
using UnityEngine;

/// <summary>
/// 玩家血量管理：扣血/回血/医疗包，通过事件通知其他系统
/// 阶段2新增：医疗包计数、消耗式治疗
/// 联机 M2：血量权威迁移到服务器——本地不再直接结算伤害，改为
///   ① 服务器侧调用 → PlayerCombatNetwork.ServerApplyDamage（NetworkVariable 复制）
///   ② 客户端收到复制值 → ApplyNetworkHealth（刷新数值与 HUD）
///   ③ 受击/死亡表现由 PlayerCombatNetwork 的 RPC 驱动（见 HitClientRpc / ApplyNetworkDeath）
/// </summary>
public class PlayerHealth : MonoBehaviour
{
    [Header("血量参数")]
    public float maxHealth = 100f;

    [Header("医疗参数")]
    public int initialMedkits = 3;                   // 初始医疗包数量
    public float healAmount = 30f;                   // 每次治疗恢复血量
    public int maxMedkits = 5;                       // 医疗包携带上限

    // 事件：受伤(伤害值)、死亡、血量变化(当前/最大)、医疗包数量变化
    public event Action<float> OnDamaged;
    public event Action OnDeath;
    public event Action<float, float> OnHealthChanged;
    public event Action<int> OnMedkitChanged;

    private float _currentHealth;
    private int _medkitCount;
    private Animator _animator; // 受击动画驱动器（从角色模型子物体获取）
    private PlayerIdentity _identity; // M0：玩家身份（GameplayEvents 双广播的 PlayerId 来源）
    private PlayerCombatNetwork _combat; // M2：联机战斗权威（为空=单机本地记账）
    private bool _networkStateApplied;   // 网络血量/医疗包已到达（Start 不得再重置为满血）
    private bool _deathApplied;          // 死亡已处理（重复复制/重复事件守卫）

    /// <summary>是否处于联机会话（NetworkObject 已生成）</summary>
    private bool IsNetworked => _combat != null && _combat.IsNetworked;

    private void Awake()
    {
        // 身份/网络组件在 OnNetworkSpawn 之前就要可用（联机初始化早于 Start）
        _identity = GetComponent<PlayerIdentity>();
        _combat = GetComponent<PlayerCombatNetwork>();
    }

    private void Start()
    {
        // 联机：网络初值可能已在本帧更早（OnNetworkSpawn）写入，不能再用满血覆盖
        if (!_networkStateApplied)
        {
            _currentHealth = maxHealth;
            _medkitCount = initialMedkits;
        }
        _animator = GetComponentInChildren<Animator>();
        // 立即触发事件，确保 UIManager 能获取初始数值
        OnMedkitChanged?.Invoke(_medkitCount);
        OnHealthChanged?.Invoke(_currentHealth, maxHealth);
    }

    public void TakeDamage(float amount)
    {
        TakeDamage(amount, Vector3.zero);
    }

    /// <summary>带来源位置的扣血（阶段6 S5）：敌人攻击传入自身位置，供受击方向指示器计算来向；来源未知传 zero</summary>
    public void TakeDamage(float amount, Vector3 sourcePos)
    {
        if (amount <= 0f) return;

        if (IsNetworked)
        {
            // 联机：只有服务器能扣血。客户端收到敌人/手雷的本地判定一律忽略（以服务器复制值为准）
            if (_combat.IsServer)
                _combat.ServerApplyDamage(amount, sourcePos, -1);
            return;
        }

        ApplyDamageLocal(amount, sourcePos);
    }

    /// <summary>单机路径：本地扣血 + 受击/死亡表现（联机时由服务器 + RPC 走另外两条路）</summary>
    private void ApplyDamageLocal(float amount, Vector3 sourcePos)
    {
        if (_deathApplied) return;

        _currentHealth = Mathf.Max(0f, _currentHealth - amount);
        OnDamaged?.Invoke(amount);
        OnHealthChanged?.Invoke(_currentHealth, maxHealth);
        GameEvents.RaisePlayerDamagedFrom(sourcePos);   // S5 新增：只增不改，来源为零向量时指示器自行忽略
        // M0：玩法层双广播（带 PlayerId，联机同步用；无身份组件兜底 -1）
        GameplayEvents.RaisePlayerDamagedFrom(_identity != null ? _identity.PlayerId : -1, sourcePos);

        // 受击时播放 hit reaction 动画（UpperBody 层 HitReaction 状态）
        _animator?.SetTrigger("Hit");

        if (_currentHealth <= 0f)
            DieLocal();
    }

    /// <summary>单机/服务器本地死亡：播放死亡动画并广播（联机复制端走 ApplyNetworkDeath）</summary>
    private void DieLocal()
    {
        if (_deathApplied) return;
        _deathApplied = true;

        _animator?.SetTrigger("Died");
        OnDeath?.Invoke();
        GameEvents.RaisePlayerDeath(); // 阶段5：广播总线供 GameManager 结算（实例事件 OnDeath 保留不动）
        // M0：玩法层双广播（带 PlayerId）
        GameplayEvents.RaisePlayerDeath(_identity != null ? _identity.PlayerId : -1);
    }

    // ============================================================
    //  联机复制入口（PlayerCombatNetwork 调用）
    // ============================================================

    /// <summary>服务器血量复制到达：更新数值并刷新 HUD（受击音效/指示器由 HitClientRpc 负责，不在此重复）</summary>
    public void ApplyNetworkHealth(float value)
    {
        _networkStateApplied = true;
        _currentHealth = Mathf.Clamp(value, 0f, maxHealth);
        OnHealthChanged?.Invoke(_currentHealth, maxHealth);
    }

    /// <summary>服务器医疗包数量复制到达</summary>
    public void ApplyNetworkMedkits(int count)
    {
        _networkStateApplied = true;
        _medkitCount = Mathf.Max(0, count);
        OnMedkitChanged?.Invoke(_medkitCount);
    }

    /// <summary>联机受击表现（只有 Owner 端调用）：触发实例事件（HUD 红屏闪光），不改血量</summary>
    public void NotifyNetworkDamaged(float amount)
    {
        OnDamaged?.Invoke(amount);
    }

    /// <summary>死亡状态复制到达（全端）：播死亡动画并广播本地事件（GameManager 只认本地玩家）</summary>
    public void ApplyNetworkDeath()
    {
        if (_deathApplied) return;
        _deathApplied = true;

        _animator?.SetTrigger("Died");
        OnDeath?.Invoke();
        GameEvents.RaisePlayerDeath();
        GameplayEvents.RaisePlayerDeath(_identity != null ? _identity.PlayerId : -1);
    }

    /// <summary>尝试使用医疗包治疗，返回是否成功（联机时结果以服务器复制为准）</summary>
    public bool TryHeal()
    {
        if (_medkitCount <= 0) return false;
        if (_currentHealth >= maxHealth) return false;

        if (IsNetworked)
        {
            _combat.RequestHeal();   // 服务器结算，数值经 NetworkVariable 回来
            return true;
        }

        _currentHealth = Mathf.Min(maxHealth, _currentHealth + healAmount);
        _medkitCount--;
        OnHealthChanged?.Invoke(_currentHealth, maxHealth);
        OnMedkitChanged?.Invoke(_medkitCount);
        return true;
    }

    /// <summary>直接回血（不受医疗包限制）。联机下该路径无效——回血必须走服务器医疗包结算，避免客户端伪造血量</summary>
    public void Heal(float amount)
    {
        if (amount <= 0f) return;
        if (IsNetworked) return;   // M2 审查 S3：本地直改血在网络态下会被服务器复制值覆盖，直接禁用
        _currentHealth = Mathf.Min(maxHealth, _currentHealth + amount);
        OnHealthChanged?.Invoke(_currentHealth, maxHealth);
    }

    /// <summary>增加医疗包（拾取物调用；联机时数量由服务器固定发放）</summary>
    public void AddMedkit(int count)
    {
        if (IsNetworked)
        {
            _combat.RequestAddMedkit();
            return;
        }
        _medkitCount = Mathf.Min(_medkitCount + count, maxMedkits);
        OnMedkitChanged?.Invoke(_medkitCount);
    }

    public float CurrentHealth => _currentHealth;

    public int MedkitCount => _medkitCount;

    public float GetHealthPercent() => _currentHealth / maxHealth;
}
