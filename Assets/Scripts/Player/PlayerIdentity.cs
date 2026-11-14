using UnityEngine;

/// <summary>
/// 玩家身份组件（联机 M0）：玩家根物体的唯一身份与组件引用枢纽。
/// PlayerId 单机默认 0；联机后由网络层按 NetworkObject 归属分配（M1+ 接入）。
/// 引用枢纽：收敛"玩家组件互相找"的路径，其他系统经本组件取玩家部件，禁新增 Find 系列。
/// AimCamera 是 Camera.main 在项目内的唯一收敛点（M0 阻碍点 B2）——单机=本地主相机；
/// 联机后仅本地玩家（IsOwner）有相机，远程玩家由网络层另行处理。
/// 【注意】本组件不得加入 GameManager.disableOnPause——暂停/结算禁用会导致注册表误注销。
/// </summary>
public class PlayerIdentity : MonoBehaviour
{
    [Header("玩家身份（单机默认 0；联机由网络层分配）")]
    public int PlayerId;

    /// <summary>玩家血量组件（同物体缓存）</summary>
    public PlayerHealth Health { get; private set; }
    /// <summary>玩家移动控制器（同物体缓存）</summary>
    public PlayerController Controller { get; private set; }
    /// <summary>ADS 瞄准控制器（同物体缓存）</summary>
    public PlayerADSController AdsController { get; private set; }
    /// <summary>噪音发射器（同物体缓存，敌人听觉查询用）</summary>
    public PlayerNoiseEmitter NoiseEmitter { get; private set; }
    /// <summary>联机战斗权威（M2，未联网时为 null；武器/血量/手雷读它取服务器记账）</summary>
    public PlayerCombatNetwork Combat { get; private set; }

    /// <summary>
    /// 是否本地玩家（联机 M1：由 PlayerNetworkSetup 按 IsOwner 设置）。
    /// 默认 true 兼容非联网场景；远程副本在 OnNetworkSpawn 立即置 false。
    /// HUD/暂停菜单只认本地玩家。
    /// </summary>
    public bool IsLocalPlayer { get; private set; } = true;

    /// <summary>网络层确定归属后调用：更新本地标记并通知注册表（触发 HUD/菜单重新绑定）</summary>
    public void SetLocalPlayer(bool isLocal)
    {
        IsLocalPlayer = isLocal;
        if (PlayerRegistry.Instance != null)
            PlayerRegistry.Instance.NotifyPlayerChanged(this);
    }

    /// <summary>是否存活（无血量组件视为存活，防御性）</summary>
    public bool IsAlive => Health == null || Health.CurrentHealth > 0f;

    private Transform _aimCamera;

    /// <summary>
    /// 瞄准相机（Camera.main 唯一收敛点，懒获取 + 引用失效自动重取）。
    /// 单机下即本地主相机；联机后此属性只在本地玩家实例上有意义。
    /// </summary>
    public Transform AimCamera
    {
        get
        {
            if (_aimCamera == null && Camera.main != null)
                _aimCamera = Camera.main.transform;
            return _aimCamera;
        }
    }

    private void Awake()
    {
        Health = GetComponent<PlayerHealth>();
        Controller = GetComponent<PlayerController>();
        AdsController = GetComponent<PlayerADSController>();
        NoiseEmitter = GetComponent<PlayerNoiseEmitter>();
        Combat = GetComponent<PlayerCombatNetwork>();
    }

    private void OnEnable()
    {
        PlayerRegistry.EnsureInstance().Register(this);
    }

    private void OnDisable()
    {
        // 配对注销；注册表可能已先销毁（场景卸载顺序不定），判空保护
        if (PlayerRegistry.Instance != null)
            PlayerRegistry.Instance.Unregister(this);
    }
}
