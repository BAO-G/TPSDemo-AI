using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 通用对象池（静态类）：键 = 预制体，队列式回收（FIFO）+ 可选预热
/// 供特效/弹痕/曳光/手雷等高频表现层对象复用
/// 约束：池化对象脚本不得在 OnDisable 中破坏状态；Release 后不得再引用
/// </summary>
public static class ObjectPool
{
    /// <summary>记录实例来源预制体的票据组件（Release 时按此回池）</summary>
    public class PoolTicket : MonoBehaviour
    {
        [HideInInspector] public GameObject sourcePrefab;
    }

    private static readonly Dictionary<GameObject, Queue<GameObject>> _pools = new();
    private static Transform _root;

    /// <summary>
    /// 池根节点：首次访问时懒创建，并标记 DontDestroyOnLoad 使其跨场景存活。
    /// 根节点为空只可能是两种情况：① 尚未创建（首次使用）；② 曾被外部销毁（如手动 Destroy）。
    /// 进入创建分支时清空 _pools，用于丢弃根节点销毁后队列中残留的失效引用。
    /// 【重要】创建分支会 Clear 整个字典，因此**必须先建根、再建队列**：
    /// 若先 GetQueue 再访问 Root，首次创建会把刚建立的队列一并清掉，
    /// 该次预热实例就会丢失登记（坑 84）。故 Prewarm/Get 开头统一先调 EnsureRoot()。
    /// </summary>
    private static Transform Root
    {
        get
        {
            EnsureRoot();
            return _root;
        }
    }

    /// <summary>确保池根存在（幂等）。首次创建时清空 _pools；已存在时直接返回，不清字典。</summary>
    private static void EnsureRoot()
    {
        if (_root != null) return;
        _pools.Clear();
        var go = new GameObject("[ObjectPool]");
        _root = go.transform;
        Object.DontDestroyOnLoad(go);
    }

    /// <summary>预热：预先实例化 count 个 inactive 实例入池</summary>
    public static void Prewarm(GameObject prefab, int count)
    {
        if (prefab == null || count <= 0) return;
        EnsureRoot();                    // 必须先建根：首次创建会 Clear 字典（坑 84）
        var queue = GetQueue(prefab);
        for (int i = 0; i < count; i++)
        {
            var inst = CreateInstance(prefab);
            inst.SetActive(false);
            queue.Enqueue(inst);
        }
    }

    /// <summary>取实例：池空则新建；调用方负责用完后 Release</summary>
    public static GameObject Get(GameObject prefab, Vector3 pos, Quaternion rot)
    {
        if (prefab == null) return null;
        EnsureRoot();                    // 同 Prewarm：先建根再取队列，避免队列被 Clear（坑 84）
        var queue = GetQueue(prefab);

        GameObject inst;
        do
        {
            inst = queue.Count > 0 ? queue.Dequeue() : CreateInstance(prefab);
            // 队列中可能残留已销毁对象（池根被销毁重建或实例被外部销毁），跳过
        } while (inst == null && queue.Count > 0);

        if (inst == null) inst = CreateInstance(prefab);

        inst.transform.SetParent(null, false);
        inst.transform.SetPositionAndRotation(pos, rot);
        inst.SetActive(true);
        return inst;
    }

    /// <summary>还实例入池（挂 PoolTicket 记录来源预制体）；非池化对象直接销毁</summary>
    public static void Release(GameObject instance)
    {
        if (instance == null) return;
        var ticket = instance.GetComponent<PoolTicket>();
        if (ticket == null || ticket.sourcePrefab == null)
        {
            Object.Destroy(instance);
            return;
        }

        instance.SetActive(false);
        instance.transform.SetParent(Root, false);
        GetQueue(ticket.sourcePrefab).Enqueue(instance);
    }

    private static Queue<GameObject> GetQueue(GameObject prefab)
    {
        if (!_pools.TryGetValue(prefab, out var queue))
        {
            queue = new Queue<GameObject>();
            _pools[prefab] = queue;
        }
        return queue;
    }

    private static GameObject CreateInstance(GameObject prefab)
    {
        var inst = Object.Instantiate(prefab, Root);
        if (inst.GetComponent<PoolTicket>() == null)
            inst.AddComponent<PoolTicket>().sourcePrefab = prefab;
        return inst;
    }
}
