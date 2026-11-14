using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// 手雷投掷物（4E → 联机 M3）：Rigidbody 抛物线 + 落地弹跳 + 引信计时 → 范围伤害。
/// 【联机权威】投掷物由服务器生成（PlayerCombatNetwork.ServerThrowGrenade）并模拟物理；
/// 客户端副本把 Rigidbody 置为 kinematic，只跟随 NetworkTransform 插值——不自己算物理，
/// 否则客户端与服务端的落点不同，会出现"我这边炸到你、你那边没事"（R5 手雷物理不确定性）。
/// 爆炸伤害与击杀归属只在服务器结算；爆炸表现（特效/震屏/音效）走 Rpc 广播到全端。
/// 【单机回退】未网络生成（IsSpawned=false）时保持原池化行为（ObjectPool 取用/回池）。
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class Grenade : NetworkBehaviour
{
    [Header("引信")]
    public float fuseTime = 5f;                     // 投出后到爆炸的时间（秒）

    [Header("范围伤害")]
    public float explosionRadius = 5f;              // 爆炸半径
    public float maxDamage = 100f;                  // 爆心最大伤害
    [Range(0f, 1f)] public float edgeDamageFactor = 0.3f;  // 半径边缘伤害系数（线性衰减到边缘）

    [Header("滚动钳停")]
    public float groundStopSpeed = 1.5f;            // 接地且速度低于该值 → 立即刹停（球体滚动不受摩擦衰减，必须钳停）

    private float _fuseTimer;
    private bool _exploded;
    private Rigidbody _rb;
    private bool _grounded;                         // 本物理帧内是否有类地面接触（法线朝上）
    private bool _networkReplica;                   // 联机客户端副本：只表现、不模拟

    /// <summary>投掷者 PlayerId（联机 M0：击杀归属；服务器生成时写入，未知 -1）</summary>
    [HideInInspector] public int OwnerId = -1;

    private void Awake()
    {
        _rb = GetComponent<Rigidbody>();
    }

    public override void OnNetworkSpawn()
    {
        if (!IsServer)
        {
            // 客户端副本：不模拟物理，位置完全由 NetworkTransform 驱动
            _networkReplica = true;
            if (_rb != null)
            {
                _rb.velocity = Vector3.zero;
                _rb.angularVelocity = Vector3.zero;
                _rb.isKinematic = true;
            }
        }
        else
        {
            _fuseTimer = fuseTime;
        }
    }

    private void OnEnable()
    {
        // 从池中取出时重置引信与拖尾（池化对象状态必须干净）
        _fuseTimer = fuseTime;
        _exploded = false;
        var trail = GetComponent<TrailRenderer>();
        if (trail != null) trail.Clear();
    }

    private void Update()
    {
        if (_networkReplica || _exploded) return;
        _fuseTimer -= Time.deltaTime;
        if (_fuseTimer <= 0f)
            Explode();
    }

    private void FixedUpdate()
    {
        if (_networkReplica || _rb == null) return;
        // 滚动钳停：接地 + 低速 → 速度/角速直接归零（摩擦力对球体滚动几乎无衰减作用）
        if (_grounded && _rb.velocity.magnitude < groundStopSpeed)
        {
            _rb.velocity = Vector3.zero;
            _rb.angularVelocity = Vector3.zero;
        }
        _grounded = false;  // 每个物理帧重置，由本帧碰撞事件重新置位
    }

    /// <summary>
    /// 碰撞手感：碰到敌人快速卸力，让手雷落在敌人脚边而非弹飞；
    /// 一般碰撞的低弹性由 GrenadeBounce 物理材质（bounciness 0.3 / Average）控制
    /// </summary>
    private void OnCollisionEnter(Collision collision)
    {
        if (_networkReplica || _rb == null) return;
        var enemy = collision.collider.GetComponentInParent<EnemyBase>();
        if (enemy != null)
        {
            _rb.velocity *= 0.15f;
            _rb.angularVelocity *= 0.3f;
        }
        UpdateGrounded(collision);
    }

    private void OnCollisionStay(Collision collision)
    {
        if (_networkReplica) return;
        UpdateGrounded(collision);
    }

    /// <summary>接触面法线朝上视为地面（区别于墙面/敌人侧身），供钳停判断</summary>
    private void UpdateGrounded(Collision collision)
    {
        foreach (var contact in collision.contacts)
        {
            if (contact.normal.y > 0.5f)
            {
                _grounded = true;
                return;
            }
        }
    }

    /// <summary>爆炸：服务器范围伤害（敌/我，去重）→ 广播表现 → 销毁/回池</summary>
    public void Explode()
    {
        if (_exploded) return;
        _exploded = true;
        Vector3 pos = transform.position;

        if (!_networkReplica)
        {
            // OverlapSphere 收集半径内碰撞体，同一目标（敌人可能有头/身多个碰撞体）只结算一次
            var damaged = new HashSet<Object>();
            var hits = Physics.OverlapSphere(pos, explosionRadius);
            foreach (var hit in hits)
            {
                var enemy = hit.GetComponentInParent<EnemyBase>();
                var player = enemy == null ? hit.GetComponentInParent<PlayerHealth>() : null;
                Object target = enemy != null ? (Object)enemy : (Object)player;
                if (target == null || !damaged.Add(target)) continue;

                // 伤害按爆心到目标最近表面点的距离线性衰减
                float dist = Vector3.Distance(pos, hit.ClosestPoint(pos));
                float falloff = Mathf.Clamp01(1f - dist / explosionRadius);
                float damage = Mathf.Lerp(maxDamage * edgeDamageFactor, maxDamage, falloff);

                // M0：爆炸伤害带投掷者归属；玩家受击传爆炸位置（受击方向指示器来向）
                if (enemy != null) enemy.TakeDamage(damage, OwnerId);
                else player.TakeDamage(damage, pos);
            }

            // M3：位置化噪音——敌人按爆炸点距离判定听觉（比"膨胀玩家噪音半径"更接近真实）
            GameplayEvents.RaiseExplosionNoise(pos, explosionRadius * 3f);
        }

        if (IsSpawned)
        {
            // 表现层广播（ClientsAndHost：主机自身也要播），随后销毁网络对象
            ExplosionFxRpc(pos);
            if (IsServer) NetworkObject.Despawn(true);
        }
        else
        {
            // 单机回退：本地表现 + 回池
            GameEvents.RaiseExplosion(pos);
            ObjectPool.Release(gameObject);
        }
    }

    /// <summary>爆炸表现（特效/震屏/音效）：表现层订阅 GameEvents.OnExplosion，逻辑层不直接依赖</summary>
    [Rpc(SendTo.ClientsAndHost)]
    private void ExplosionFxRpc(Vector3 pos)
    {
        GameEvents.RaiseExplosion(pos);
    }
}
