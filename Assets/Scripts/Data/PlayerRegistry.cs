using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 玩家注册表（联机 M0，MULTIPLAYER_PLAN §3/§5）：场景内所有玩家的统一登记与查询入口，
/// 替代 FindWithTag("Player") 单玩家假设（阻碍点 B1/B4），为 M3 多目标感知铺路。
/// 场景单例（同 GameManager 生命周期纪律）：Awake 赋值 / OnDestroy 清空，懒创建兜底。
/// 【纪律】注册表是场景级数据，不得做成 static 字段存玩家引用跨场景存活（坑 84/85 教训：
/// static 状态生命周期比场景长）；玩家引用全部登记在本场景对象的列表里，随场景销毁。
/// 玩家在 PlayerIdentity.OnEnable/OnDisable 自动登记/注销。
/// </summary>
public class PlayerRegistry : MonoBehaviour
{
    public static PlayerRegistry Instance { get; private set; }

    private readonly List<PlayerIdentity> _players = new List<PlayerIdentity>();

    /// <summary>已登记玩家（只读视图）。遍历期间请勿登记/注销</summary>
    public IReadOnlyList<PlayerIdentity> Players => _players;

    /// <summary>玩家登记或本地归属变化时通知（UIManager 等据此重新绑定，M1）</summary>
    public event Action<PlayerIdentity> PlayerChanged;

    /// <summary>
    /// 本地玩家（联机 M1）：优先返回 IsLocalPlayer=true 的玩家；
    /// 尚未标记时返回 null，调用方应等待下一次通知或重试。
    /// </summary>
    public PlayerIdentity LocalPlayer
    {
        get
        {
            foreach (var p in _players)
                if (p != null && p.IsLocalPlayer)
                    return p;
            return null;
        }
    }

    /// <summary>本地归属变化通知（PlayerIdentity.SetLocalPlayer 调用）</summary>
    public void NotifyPlayerChanged(PlayerIdentity player) => PlayerChanged?.Invoke(player);

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    /// <summary>确保场景中存在注册表（懒创建，幂等）。场景未预置时自动补一个</summary>
    public static PlayerRegistry EnsureInstance()
    {
        if (Instance == null)
        {
            var go = new GameObject("[PlayerRegistry]");
            Instance = go.AddComponent<PlayerRegistry>();
        }
        return Instance;
    }

    /// <summary>登记玩家（幂等，重复登记忽略）</summary>
    public void Register(PlayerIdentity player)
    {
        if (player == null || _players.Contains(player))
            return;
        _players.Add(player);
        PlayerChanged?.Invoke(player);
    }

    /// <summary>注销玩家（OnDisable 配对调用）</summary>
    public void Unregister(PlayerIdentity player)
    {
        if (player == null)
            return;
        _players.Remove(player);
    }

    /// <summary>距指定点最近的存活玩家；无登记或全部阵亡返回 null（敌人目标选择/M0 单玩家查询用）</summary>
    public PlayerIdentity NearestAlivePlayer(Vector3 pos)
    {
        PlayerIdentity nearest = null;
        float nearestSqr = float.MaxValue;
        foreach (var p in _players)
        {
            if (p == null || !p.IsAlive)
                continue;
            float sqr = (p.transform.position - pos).sqrMagnitude;
            if (sqr < nearestSqr)
            {
                nearestSqr = sqr;
                nearest = p;
            }
        }
        return nearest;
    }
}
