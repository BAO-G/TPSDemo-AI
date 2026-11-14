using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 拾取物索引表（联机 M3）：给场景里的拾取物分配**两端一致**的索引，供服务器做"先到先得"仲裁。
/// 【为什么需要索引】拾取物是场景物体，没有 NetworkObject；客户端只能告诉服务器"我碰到了第几个"，
/// 服务器据此找到自己那份实例做距离校验与生效判定。
/// 【索引稳定性】按 (类型名, x, y, z) 排序——同一份场景在主机与客户端加载后坐标完全一致，
/// 因此两端算出的顺序相同。拾取物一律不动态生成/移动（静态摆放），故索引不会漂移。
/// 【已领走集合】两端都记录（服务器用于仲裁，客户端用于避免重复上报）；销毁后的槽位保留占位，
/// 保证后续索引不位移。
/// </summary>
public class PickupRegistry : MonoBehaviour
{
    public static PickupRegistry Instance { get; private set; }

    private readonly List<MonoBehaviour> _pickups = new List<MonoBehaviour>();
    private readonly HashSet<int> _consumed = new HashSet<int>();
    private bool _sorted;

    public int Count => _pickups.Count;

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
        if (Instance == this) Instance = null;
    }

    /// <summary>确保索引表存在（懒创建，幂等）</summary>
    public static PickupRegistry EnsureInstance()
    {
        if (Instance != null) return Instance;
        var go = new GameObject("[PickupRegistry]");
        Instance = go.AddComponent<PickupRegistry>();
        return Instance;
    }

    /// <summary>拾取物登记（各自 Awake 调用；重复登记忽略）</summary>
    public void Register(MonoBehaviour pickup)
    {
        if (pickup == null || _pickups.Contains(pickup)) return;
        _pickups.Add(pickup);
        _sorted = false;   // 有新成员 → 下次取用时重排（此时尚未开始游戏，索引仍稳定）
    }

    /// <summary>按索引取拾取物（已被销毁的槽位返回 null）</summary>
    public MonoBehaviour Get(int index)
    {
        EnsureSorted();
        if (index < 0 || index >= _pickups.Count) return null;
        return _pickups[index];
    }

    /// <summary>取拾取物索引（不在表内返回 -1）</summary>
    public int IndexOf(MonoBehaviour pickup)
    {
        EnsureSorted();
        return _pickups.IndexOf(pickup);
    }

    public bool IsConsumed(int index) => _consumed.Contains(index);

    public void MarkConsumed(int index) => _consumed.Add(index);

    /// <summary>已领走数量</summary>
    public int ConsumedCount => _consumed.Count;

    /// <summary>已领走索引快照（服务器下发给后加入的客户端，避免它们保留"幽灵拾取物"）</summary>
    public int[] GetConsumedIndices()
    {
        var arr = new int[_consumed.Count];
        _consumed.CopyTo(arr);
        return arr;
    }

    /// <summary>确定性排序：类型名 → 坐标（两端同场景同坐标，结果一致）</summary>
    private void EnsureSorted()
    {
        if (_sorted) return;
        _pickups.Sort(ComparePickup);
        _sorted = true;
    }

    private static int ComparePickup(MonoBehaviour a, MonoBehaviour b)
    {
        // 已销毁的排在最后（槽位占位，索引不位移）
        if (a == null && b == null) return 0;
        if (a == null) return 1;
        if (b == null) return -1;

        int byType = string.CompareOrdinal(a.GetType().Name, b.GetType().Name);
        if (byType != 0) return byType;

        Vector3 pa = a.transform.position;
        Vector3 pb = b.transform.position;
        if (!Mathf.Approximately(pa.x, pb.x)) return pa.x < pb.x ? -1 : 1;
        if (!Mathf.Approximately(pa.y, pb.y)) return pa.y < pb.y ? -1 : 1;
        if (!Mathf.Approximately(pa.z, pb.z)) return pa.z < pb.z ? -1 : 1;
        // 同类同坐标时用同级排序序号兜底：List.Sort 不稳定，同键会随排序算法产生不同顺序（审查 S9）
        return a.transform.GetSiblingIndex().CompareTo(b.transform.GetSiblingIndex());
    }
}
