using System;
using UnityEngine;

/// <summary>
/// 玩法事件总线（联机 M0，MULTIPLAYER_PLAN §3）：带玩家身份的玩法逻辑事件。
/// 与 GameEvents 的分层关系：
///   GameEvents     = 客户端本地表现层（音效/UI/粒子/震屏），保持不动；
///   GameplayEvents = 玩法逻辑层（伤害归属/击杀归属/联机同步），M0 与 GameEvents 双广播并行，
///                    M2 起由服务器权威广播，客户端只收听。
/// 纪律同 GameEvents：事件只增不改签名；订阅方必须在 OnDisable/OnDestroy 退订。
/// PlayerId 单机默认 0；来源未知（如场景遗留手雷）传 -1。
/// </summary>
public static class GameplayEvents
{
    // ===== 玩家 =====
    /// <summary>玩家开枪（PlayerId, 枪口位置, 武器名）——联机噪音/同步用</summary>
    public static event Action<int, Vector3, string> OnPlayerShot;
    /// <summary>玩家受击带来源位置（PlayerId, 来源位置；未知为 zero）</summary>
    public static event Action<int, Vector3> OnPlayerDamagedFrom;
    /// <summary>玩家死亡（PlayerId）</summary>
    public static event Action<int> OnPlayerDeath;

    // ===== 敌人 =====
    /// <summary>敌人死亡（击杀者 PlayerId，未知 -1；位置）——联机计分/记分板归属用</summary>
    public static event Action<int, Vector3> OnEnemyKilled;
    /// <summary>敌人受击（攻击者 PlayerId，未知 -1；位置）</summary>
    public static event Action<int, Vector3> OnEnemyDamaged;

    // ===== 世界噪音（联机 M3）=====
    /// <summary>
    /// 位置化噪音（爆炸位置, 半径）：听觉不再以"某个玩家的噪音半径"近似，
    /// 而是让敌人按噪声源的实际位置判定——手雷在谁附近炸、敌人就调查哪里（M3）。
    /// </summary>
    public static event Action<Vector3, float> OnExplosionNoise;

    // ===== Raise 方法（内部 null 检查，命名 Raise{事件名去掉On}） =====

    public static void RaisePlayerShot(int playerId, Vector3 pos, string weaponName) => OnPlayerShot?.Invoke(playerId, pos, weaponName);

    public static void RaisePlayerDamagedFrom(int playerId, Vector3 sourcePos) => OnPlayerDamagedFrom?.Invoke(playerId, sourcePos);

    public static void RaisePlayerDeath(int playerId) => OnPlayerDeath?.Invoke(playerId);

    public static void RaiseEnemyKilled(int killerId, Vector3 pos) => OnEnemyKilled?.Invoke(killerId, pos);

    public static void RaiseEnemyDamaged(int attackerId, Vector3 pos) => OnEnemyDamaged?.Invoke(attackerId, pos);

    public static void RaiseExplosionNoise(Vector3 pos, float radius) => OnExplosionNoise?.Invoke(pos, radius);
}
