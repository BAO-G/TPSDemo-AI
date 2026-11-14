using Unity.Netcode.Components;

/// <summary>
/// 客户端权威 NetworkTransform（联机 M1，NGO 1.x 标准做法，参照 Unity Boss Room 示例）。
/// NGO 1.x 的 NetworkTransform 默认服务器权威；玩家移动由本地客户端驱动，
/// 覆写 OnIsServerAuthoritative 返回 false 后，拥有者（owner）自己提交位置，其余端插值跟随。
/// 联机学习点：这就是"客户端权威 + 服务器转发"的最简形态；
/// 作弊防护（速度/穿墙校验）属于后续增强项（M5）。
/// </summary>
public class ClientNetworkTransform : NetworkTransform
{
    protected override bool OnIsServerAuthoritative() => false;
}
