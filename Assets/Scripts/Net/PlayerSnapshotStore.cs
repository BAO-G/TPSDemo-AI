using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 玩家快照仓库（联机 M2，MULTIPLAYER_PLAN §4.3）：服务器侧"掉线玩家状态"的暂存处。
/// 【生命周期纪律】按 M0 审查教训（坑 84/85），会话数据一律不做 static 字段，
/// 组件挂在 NetworkManager 常驻物体上、随会话销毁；Instance 只是同场景查找入口。
/// 【调用方】PlayerCombatNetwork 在玩家 Despawn（含掉线）时写入；M4 的重连流程读回。
/// </summary>
public class PlayerSnapshotStore : MonoBehaviour
{
    public static PlayerSnapshotStore Instance { get; private set; }

    private readonly Dictionary<ulong, PlayerSnapshot> _snapshots = new Dictionary<ulong, PlayerSnapshot>();

    /// <summary>已缓存快照数量</summary>
    public int Count => _snapshots.Count;

    /// <summary>写入快照时通知（调试面板/自动化核对用）</summary>
    public event Action<PlayerSnapshot> SnapshotCaptured;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;
    }

    private void OnDestroy()
    {
        _snapshots.Clear();   // 会话结束即丢弃（不做跨会话持久化：主机掉线=会话终结）
        if (Instance == this)
            Instance = null;
    }

    /// <summary>确保宿主物体上存在仓库（懒创建，幂等）</summary>
    public static PlayerSnapshotStore EnsureInstance(GameObject host)
    {
        if (Instance != null) return Instance;
        if (host == null) return null;
        var store = host.GetComponent<PlayerSnapshotStore>();
        if (store == null) store = host.AddComponent<PlayerSnapshotStore>();
        return store;
    }

    /// <summary>写入/覆盖某玩家快照（同 ClientId 后写覆盖先写）</summary>
    public void Capture(PlayerSnapshot snapshot)
    {
        _snapshots[snapshot.ClientId] = snapshot;
        SnapshotCaptured?.Invoke(snapshot);
        Debug.Log("[Snapshot] captured " + snapshot);
    }

    public bool TryGet(ulong clientId, out PlayerSnapshot snapshot) => _snapshots.TryGetValue(clientId, out snapshot);

    /// <summary>清除某玩家快照（玩家重新连上并接管会话时）</summary>
    public void Remove(ulong clientId) => _snapshots.Remove(clientId);

    /// <summary>清空全部快照（会话结束）</summary>
    public void Clear() => _snapshots.Clear();
}
