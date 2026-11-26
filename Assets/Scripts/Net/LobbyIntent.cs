using System;

/// <summary>
/// 大厅意图（联机 M4）：主菜单选定的"开房/加入"参数，跨场景传给游戏场景的 NetworkSessionManager。
/// 【为什么用 static】主菜单与游戏场景是两个场景，没有共同存活的对象可挂引用；
/// 这里只存**一次性意图**（不是会话数据），进入游戏后立即被读取并清空，不参与运行时状态（坑 84/85 教训）。
/// </summary>
public static class LobbyIntent
{
    public enum Mode { None, Host, Join }

    public static Mode Pending = Mode.None;
    public static string Address = "127.0.0.1";
    public static ushort Port = 7777;
    public static bool LanMode;

    /// <summary>写入意图（主菜单调用）</summary>
    public static void Set(Mode mode, string address, ushort port, bool lan)
    {
        Pending = mode;
        Address = string.IsNullOrWhiteSpace(address) ? "127.0.0.1" : address.Trim();
        Port = port == 0 ? (ushort)7777 : port;
        LanMode = lan;
    }

    /// <summary>取走意图（游戏场景调用，取后清空，避免"再打一局"时沿用上次的连接方式）</summary>
    public static Mode Consume(out string address, out ushort port, out bool lan)
    {
        address = Address;
        port = Port;
        lan = LanMode;
        var mode = Pending;
        Pending = Mode.None;
        LanMode = false;
        return mode;
    }

    public static void Clear() => Pending = Mode.None;
}
