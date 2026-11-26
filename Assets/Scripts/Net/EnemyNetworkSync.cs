using System.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// 敌人网络同步（联机 M3，MULTIPLAYER_PLAN §3/§4.1）：
///   **服务器独占模拟**——敌人 AI（NavMesh 寻路/感知/状态机/伤害）只在服务器跑；
///   客户端副本禁掉 EnemyBase/EnemyPerception/NavMeshAgent，位置由 NetworkTransform 跟随，
///   动画由 状态+速度 NetworkVariable 与 触发型 Rpc（开火/受击/死亡）驱动。
/// 复制内容：
///   · 位置/朝向 → NetworkTransform（服务器权威）
///   · 状态/血量/移动速度/死亡 → NetworkVariable（低频，只在变化时产生流量）
///   · 开火/受击/死亡动作 → Rpc（一次性事件，必须可靠到达）
/// 联机学习点：AI 这类"决定胜负的模拟"必须单点执行——两端各跑一套会出现
/// 敌人走位不同、伤害翻倍、血量不一致；客户端只做表现层的"跟随 + 动画重放"。
/// </summary>
public class EnemyNetworkSync : NetworkBehaviour
{
    private readonly NetworkVariable<byte> _state =
        new NetworkVariable<byte>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<float> _healthRatio =
        new NetworkVariable<float>(1f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<float> _speed =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    // M5：按朝向/横移分解速度，驱动敌人 Animator 已有的 ForwardSpeed / StrafeSpeed 混合树——
    // 这样"围着玩家走位"（Attack 状态）与"直线追击"（Chase）在客户端表现出不同的步态，而不是只有速度大小
    private readonly NetworkVariable<float> _forwardSpeed =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<float> _strafeSpeed =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<bool> _dead =
        new NetworkVariable<bool>(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    private EnemyBase _enemy;
    private EnemyPerception _perception;
    private Animator _animator;
    private EnemyHealthBar _healthBar;
    private NavMeshAgent _agent;

    /// <summary>当前复制状态（调试/自动化探针用）</summary>
    public int ReplicatedState => _state.Value;
    /// <summary>当前复制血量比例</summary>
    public float ReplicatedHealth => _healthRatio.Value;
    /// <summary>客户端收到的触发型动画次数（调试/自动化验收观测）</summary>
    public int TriggerCount { get; private set; }

    private void Awake()
    {
        _enemy = GetComponent<EnemyBase>();
        _perception = GetComponent<EnemyPerception>();
        _animator = GetComponentInChildren<Animator>();
        _healthBar = GetComponent<EnemyHealthBar>();
        _agent = GetComponent<NavMeshAgent>();
    }

    public override void OnNetworkSpawn()
    {
        _state.OnValueChanged += HandleStateChanged;
        _healthRatio.OnValueChanged += HandleHealthChanged;
        _dead.OnValueChanged += HandleDeadChanged;

        if (IsServer)
        {
            if (_enemy != null)
            {
                _state.Value = (byte)_enemy.State;
                _healthRatio.Value = _enemy.HealthRatio;
            }
        }
        else
        {
            DisableLocalSimulation();
        }
    }

    public override void OnNetworkDespawn()
    {
        _state.OnValueChanged -= HandleStateChanged;
        _healthRatio.OnValueChanged -= HandleHealthChanged;
        _dead.OnValueChanged -= HandleDeadChanged;
    }

    /// <summary>客户端副本：禁掉一切"会自己动、自己打人"的组件，只留 Animator / 碰撞体 / 表现</summary>
    private void DisableLocalSimulation()
    {
        if (_enemy != null) _enemy.enabled = false;
        if (_perception != null) _perception.enabled = false;
        // NavMeshAgent 关闭：位置完全由 NetworkTransform 驱动，本地再寻路会与同步打架
        if (_agent != null)
        {
            _agent.isStopped = true;
            _agent.enabled = false;
        }
    }

    private void LateUpdate()
    {
        if (!IsSpawned) return;

        if (IsServer)
        {
            if (_enemy != null)
            {
                _state.Value = (byte)_enemy.State;
                _dead.Value = _enemy.IsDead;
            }
            if (_agent != null)
            {
                Vector3 velocity = _agent.enabled ? _agent.velocity : Vector3.zero;
                _speed.Value = velocity.magnitude;
                // 量化到 0.1：站立/微动时不产生多余的 NetworkVariable 脏标记（带宽审计 M5）
                Vector3 local = transform.InverseTransformDirection(velocity);
                float forward = Mathf.Round(local.z * 10f) / 10f;
                float strafe = Mathf.Round(local.x * 10f) / 10f;
                if (!Mathf.Approximately(_forwardSpeed.Value, forward)) _forwardSpeed.Value = forward;
                if (!Mathf.Approximately(_strafeSpeed.Value, strafe)) _strafeSpeed.Value = strafe;
            }
        }
        else if (_animator != null)
        {
            // 远程副本：用复制速度驱动 Blend Tree（EnemyBase.LateUpdate 在客户端被禁用）
            _animator.SetFloat("Speed", _speed.Value);
            _animator.SetFloat("ForwardSpeed", _forwardSpeed.Value);
            _animator.SetFloat("StrafeSpeed", _strafeSpeed.Value);
            _animator.SetBool("Grounded", true);
        }
    }

    // ============================================================
    //  服务器 → 客户端 推送入口（EnemyBase 在关键节点调用）
    // ============================================================

    /// <summary>服务器：把当前血量比例推给客户端（血条用）</summary>
    public void PushHealth()
    {
        // IsSpawned 守卫：Instantiate 到 Spawn 之间、以及 Despawn 之后写 NetworkVariable 会报
        // "doesn't know its NetworkBehaviour yet"（M5 实测出现，6 个敌人各一条）
        if (!IsServer || !IsSpawned || _enemy == null) return;
        _healthRatio.Value = _enemy.HealthRatio;
    }

    public void BroadcastFire(Vector3 muzzle, Vector3 hitPoint)
    {
        if (!IsServer || !IsSpawned) return;
        FireRpc(muzzle, hitPoint);
    }

    public void BroadcastHit()
    {
        if (!IsServer || !IsSpawned) return;
        HitRpc();
    }

    public void BroadcastDeath()
    {
        if (!IsServer || !IsSpawned) return;
        DeathRpc();
    }

    /// <summary>服务器：尸体保留结束后 Despawn（客户端副本一并销毁）</summary>
    public void ScheduleDespawn(float delay)
    {
        if (!IsServer || !IsSpawned) return;
        StartCoroutine(DespawnAfter(delay));
    }

    private IEnumerator DespawnAfter(float delay)
    {
        // 用真实时间：M4 之前若有人按 Esc 暂停（timeScale=0），WaitForSeconds 会让尸体永不回收（审查 S12）
        yield return new WaitForSecondsRealtime(delay);
        if (IsSpawned)
            NetworkObject.Despawn(true);
    }

    // ============================================================
    //  Rpc（只发给客户端：主机自身在服务器侧已经本地播过）
    // ============================================================

    /// <summary>
    /// 开火表现：不只有动作，还要把枪声位置与弹道终点搬到客户端——
    /// GameEvents.OnEnemyShot / OnBulletTrail 只在服务器侧广播，客户端不接管就完全听不到、看不到弹道（审查 B3）
    /// </summary>
    [Rpc(SendTo.NotServer)]
    private void FireRpc(Vector3 muzzle, Vector3 hitPoint)
    {
        TriggerCount++;
        if (_animator != null) _animator.SetTrigger("Fire");
        GameEvents.RaiseEnemyShot(muzzle);
        GameEvents.RaiseBulletTrail(muzzle, hitPoint);
    }

    [Rpc(SendTo.NotServer)]
    private void HitRpc()
    {
        TriggerCount++;
        if (_animator != null) _animator.SetTrigger("Hit");
    }

    [Rpc(SendTo.NotServer)]
    private void DeathRpc()
    {
        TriggerCount++;
        if (_animator != null)
        {
            _animator.SetFloat("Speed", 0f);
            _animator.SetTrigger("Died");
        }
        if (_healthBar != null) _healthBar.HidePermanent();
        // 客户端也要收到"敌人死亡"（击杀音效 / HUD 击杀数）；服务器侧已在 EnemyBase.Die 广播过
        GameEvents.RaiseEnemyKilled(transform.position);
    }

    // ============================================================
    //  NetworkVariable 变化（客户端表现）
    // ============================================================

    private void HandleStateChanged(byte previous, byte current) { /* 状态目前只用于观测；表现由速度/触发器驱动 */ }

    private void HandleHealthChanged(float previous, float current)
    {
        if (IsServer) return;
        if (_healthBar != null) _healthBar.ShowDamage(current);
    }

    private void HandleDeadChanged(bool previous, bool current)
    {
        if (!current) return;
        if (_healthBar != null) _healthBar.HidePermanent();
        // 尸体不参与碰撞：客户端副本同步禁用碰撞体（服务器侧 EnemyBase.Die 已做同样处理）
        foreach (var col in GetComponentsInChildren<Collider>())
            col.enabled = false;
    }
}
