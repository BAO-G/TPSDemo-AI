using System.Text;

/// <summary>
/// 玩家快照（联机 M2，MULTIPLAYER_PLAN §4.3）：断线重连的恢复依据。
/// 服务器内存中为每个玩家保留一份，玩家掉线时写入 <see cref="PlayerSnapshotStore"/>；
/// M4 重连流程按快照还原血量/弹药/手雷/医疗包/击杀数后重新生成玩家对象。
/// 【为什么 M2 就要埋】快照字段直接决定 PlayerCombatNetwork 要把哪些状态记在服务器上；
/// 事后补会把已经写好的状态分散到各处，返工代价高（方案 §4.3 明确要求）。
/// 【不做的事】快照不落磁盘、不跨进程——主机掉线即会话终结（Listen Server 固有限制），
/// 只有"客户端掉线、主机还在"的场景才用得上。
/// </summary>
public struct PlayerSnapshot
{
    /// <summary>NGO 客户端 id（当前会话内唯一；重连会拿到新 id，M4 需另加稳定身份键）</summary>
    public ulong ClientId;
    /// <summary>玩法层 PlayerId（当前实现=ClientId，见 PlayerNetworkSetup）</summary>
    public int PlayerId;
    /// <summary>稳定身份键（M4）：客户端 PlayerPrefs 里的 GUID，重连后不变，快照按它索引</summary>
    public string Key;

    public float Health;
    public bool Dead;

    public int WeaponIndex;
    /// <summary>每武器槽当前弹匣（长度=PlayerCombatNetwork.SlotCount）</summary>
    public int[] SlotMagazine;
    /// <summary>每武器槽备弹</summary>
    public int[] SlotReserve;

    public int Medkits;
    public int Grenades;
    public int Kills;

    /// <summary>采集时刻（Time.time，仅供调试对照）</summary>
    public float CapturedAt;

    /// <summary>单行摘要（服务器日志/自动化探针用）</summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append("key=").Append(string.IsNullOrEmpty(Key) ? "-" : Key)
          .Append(" clientId=").Append(ClientId)
          .Append(" playerId=").Append(PlayerId)
          .Append(" hp=").Append(Health.ToString("F1"))
          .Append(" dead=").Append(Dead)
          .Append(" widx=").Append(WeaponIndex)
          .Append(" mag=[").Append(Join(SlotMagazine)).Append(']')
          .Append(" res=[").Append(Join(SlotReserve)).Append(']')
          .Append(" med=").Append(Medkits)
          .Append(" gren=").Append(Grenades)
          .Append(" kills=").Append(Kills);
        return sb.ToString();
    }

    private static string Join(int[] values)
    {
        if (values == null) return "-";
        var sb = new StringBuilder();
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(values[i]);
        }
        return sb.ToString();
    }
}
