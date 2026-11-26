using System.Collections;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// 玩家战斗同步（联机 M2，MULTIPLAYER_PLAN §3/§4.2/§4.3）。
///
/// 【权威划分】服务器是战斗状态的唯一权威：
///   射击命中/伤害/击杀、弹药、换弹、血量、医疗包、手雷数、武器槽位全部由服务器记账，
///   通过 NetworkVariable 复制到各端；客户端只能上报"意图"（我开了枪/我要换弹/我要切枪）。
/// 【客户端预测分层】§4.2：枪口焰、后坐、开火动画、枪声本地立即播（手感）；
///   弹痕/曳光/命中判定/伤害数字/死亡只信服务器广播（防假命中）。
/// 【快照】§4.3：玩家 Despawn（含掉线）时把状态写进 PlayerSnapshotStore，M4 重连据此恢复。
/// 【联机学习点】NetworkVariable 的写权限就是"谁是权威"——本组件所有状态写权限都是 Server，
///   客户端改本地值不会生效也不会被复制，这是最省事的反作弊基线；M5 再补行为侧校验。
/// </summary>
public class PlayerCombatNetwork : NetworkBehaviour
{
    /// <summary>武器槽位数量（与 WeaponManager.weapons 数组长度一致）</summary>
    public const int SlotCount = 3;

    // ===== 复制状态（服务器写 / 全员读）=====
    private readonly NetworkVariable<float> _health =
        new NetworkVariable<float>(100f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<bool> _dead =
        new NetworkVariable<bool>(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    // D15 击倒可救：倒地（不可行动但未死）+ 放血倒计时（秒，客户端 UI 读）
    private readonly NetworkVariable<bool> _downed =
        new NetworkVariable<bool>(false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<float> _bleedOut =
        new NetworkVariable<float>(0f, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<int> _weaponIndex =
        new NetworkVariable<int>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<int> _magazine =
        new NetworkVariable<int>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<int> _reserve =
        new NetworkVariable<int>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<int> _medkits =
        new NetworkVariable<int>(3, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<int> _grenades =
        new NetworkVariable<int>(3, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
    private readonly NetworkVariable<int> _kills =
        new NetworkVariable<int>(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

    // ===== 只读访问（HUD/表现层读这些，不再读本地记账）=====
    public bool IsNetworked => IsSpawned;
    public float Health => _health.Value;
    public bool IsDead => _dead.Value;
    public int WeaponIndex => _weaponIndex.Value;
    public int Magazine => _magazine.Value;
    public int Reserve => _reserve.Value;
    public int GrenadeCount => _grenades.Value;
    public int MedkitCount => _medkits.Value;
    public int Kills => _kills.Value;

    private PlayerIdentity _identity;
    private PlayerHealth _playerHealth;
    private WeaponManager _weaponManager;
    private GrenadeThrower _thrower;
    private NetworkPlayerAnimator _animatorNet;

    // ===== 服务器侧权威弹药（每槽独立记账，切枪不丢弹药）=====
    private readonly int[] _slotMagazine = new int[SlotCount];
    private readonly int[] _slotReserve = new int[SlotCount];
    private bool _serverInitialized;
    private float _lastServerShotTime = -999f;
    private float _lastServerThrowTime = -999f;
    private Coroutine _reloadRoutine;

    // 服务器结算射线缓冲（NonAlloc，避免每次开火分配）
    private readonly RaycastHit[] _hitBuffer = new RaycastHit[16];

    private void Awake()
    {
        _identity = GetComponent<PlayerIdentity>();
        _playerHealth = GetComponent<PlayerHealth>();
        _weaponManager = GetComponent<WeaponManager>();
        _thrower = GetComponent<GrenadeThrower>();
        _animatorNet = GetComponent<NetworkPlayerAnimator>();
    }

    public override void OnNetworkSpawn()
    {
        // 先按当前复制值装配本地表现，再订阅变化——NGO 的 OnValueChanged 不保证对初始值回调，
        // 且 OnNetworkSpawn 早于各组件 Start（血量/弹药初值会被 Start 覆盖，见 PlayerHealth 的 _networkStateApplied）
        ApplyAllStateToLocal();

        _health.OnValueChanged += HandleHealthChanged;
        _dead.OnValueChanged += HandleDeadChanged;
        _weaponIndex.OnValueChanged += HandleWeaponIndexChanged;
        _medkits.OnValueChanged += HandleMedkitsChanged;
        _grenades.OnValueChanged += HandleGrenadesChanged;
        _downed.OnValueChanged += HandleDownedChanged;

        if (IsServer)
        {
            // M4：取稳定身份键（重连时用它找上次的快照）
            PlayerKey = NetworkSessionManager.Instance != null
                ? NetworkSessionManager.Instance.GetPlayerKey(OwnerClientId) : null;

            // 等一帧：让 WeaponManager/PlayerHealth/GrenadeThrower 的 Start 全部跑完再读配置
            StartCoroutine(ServerInitRoutine());
        }
    }

    public override void OnNetworkDespawn()
    {
        _health.OnValueChanged -= HandleHealthChanged;
        _dead.OnValueChanged -= HandleDeadChanged;
        _weaponIndex.OnValueChanged -= HandleWeaponIndexChanged;
        _medkits.OnValueChanged -= HandleMedkitsChanged;
        _grenades.OnValueChanged -= HandleGrenadesChanged;
        _downed.OnValueChanged -= HandleDownedChanged;

        // 掉线：服务器保存快照供 M4 重连恢复。
        // 关停/切场景时 NetworkManager 已不在监听，此时采集会把"尸体状态"当快照写入（审查 S2），必须跳过
        var nm = NetworkManager.Singleton;
        if (IsServer && _serverInitialized && nm != null && nm.IsListening && PlayerSnapshotStore.Instance != null)
            PlayerSnapshotStore.Instance.Capture(BuildSnapshot());
    }

    // ============================================================
    //  服务器初始化
    // ============================================================

    private IEnumerator ServerInitRoutine()
    {
        yield return null;   // 等 Start

        var health = _playerHealth != null ? _playerHealth.maxHealth : 100f;
        int medkits = _playerHealth != null ? _playerHealth.initialMedkits : 3;
        int grenades = _thrower != null ? _thrower.initialGrenades : 3;

        // 每槽弹药从武器预制体的 WeaponData 读（预制体是资产，未实例化也能读）
        for (int i = 0; i < SlotCount; i++)
        {
            var data = GetWeaponData(i);
            _slotMagazine[i] = data != null ? data.magazineSize : 0;
            _slotReserve[i] = data != null ? data.reserveAmmoMax : 0;
        }

        _health.Value = health;
        _dead.Value = false;
        _medkits.Value = medkits;
        _grenades.Value = grenades;
        _kills.Value = 0;
        _weaponIndex.Value = 0;
        _magazine.Value = _slotMagazine[0];
        _reserve.Value = _slotReserve[0];
        _serverInitialized = true;

        // M4 断线重连：同一稳定身份键存在快照 → 按快照恢复（默认值先写好，再覆盖）
        if (!string.IsNullOrEmpty(PlayerKey) && PlayerSnapshotStore.Instance != null &&
            PlayerSnapshotStore.Instance.TryGet(PlayerKey, out var snap))
        {
            ApplySnapshotServer(snap);
            PlayerSnapshotStore.Instance.Remove(PlayerKey);   // 用掉即清，避免"每局都恢复成上次状态"
        }

        // 后加入的客户端不知道哪些拾取物已被领走——下发已消耗索引，避免"踩上去捡不起来"的幽灵拾取物（审查 S2）
        var pickupReg = PickupRegistry.Instance;
        if (pickupReg != null && pickupReg.ConsumedCount > 0)
        {
            PickupStateClientRpc(pickupReg.GetConsumedIndices(), new ClientRpcParams
            {
                Send = new ClientRpcSendParams { TargetClientIds = new ulong[] { OwnerClientId } }
            });
        }

        Debug.Log("[CombatNet] server init " + Describe());
    }

    /// <summary>取某武器槽的 WeaponData（直接读预制体资产，不依赖实例）</summary>
    private WeaponData GetWeaponData(int index)
    {
        if (_weaponManager == null || _weaponManager.weapons == null) return null;
        if (index < 0 || index >= _weaponManager.weapons.Length) return null;
        var prefab = _weaponManager.weapons[index];
        if (prefab == null) return null;
        var firearm = prefab.GetComponent<FirearmWeapon>();
        return firearm != null ? firearm.weaponData : null;
    }

    // ============================================================
    //  客户端上报入口（Owner 调用；服务器直接走本地结算，无 RPC 开销）
    // ============================================================

    /// <summary>上报一次射击（origin=枪口世界坐标，direction=已含散布的方向）</summary>
    public void RequestShot(Vector3 origin, Vector3 direction)
    {
        // 注意：不能用 _serverInitialized 守卫客户端——该标志只在服务器初始化时置位，
        // 客户端永远为 false，会把客户端所有射击请求静默吞掉（M2 实测踩坑，见 DEVLOG 坑 91）
        if (!IsSpawned || _dead.Value || _downed.Value) return;
        if (IsServer)
        {
            if (!_serverInitialized) return;
            ServerResolveShot(origin, direction, OwnerClientId);
            return;
        }
        if (!IsOwner) return;
        ShootServerRpc(origin, direction);
    }

    /// <summary>上报换弹请求（服务器计时并结算弹药）</summary>
    public void RequestReload()
    {
        if (!IsSpawned || _dead.Value || _downed.Value) return;
        if (IsServer) { ServerBeginReload(); return; }
        if (!IsOwner) return;
        ReloadServerRpc();
    }

    /// <summary>上报切枪请求（服务器改 NetworkVariable，全端据此换模型）</summary>
    public void RequestWeaponSwitch(int index)
    {
        if (!IsSpawned || _dead.Value || _downed.Value) return;
        if (index < 0 || index >= SlotCount) return;
        if (IsServer) { ServerSwitchWeapon(index); return; }
        if (!IsOwner) return;
        SwitchWeaponServerRpc(index);
    }

    /// <summary>
    /// 上报拾取（联机 M3 仲裁）：客户端只报"我碰到了第 N 个拾取物"，
    /// 服务器校验距离 + 是否已被领走，先到先得；成功后广播全端销毁。
    /// </summary>
    public void RequestPickup(int pickupIndex)
    {
        if (!IsSpawned || _dead.Value || _downed.Value || pickupIndex < 0) return;
        if (IsServer) { ServerPickup(pickupIndex); return; }
        if (!IsOwner) return;
        PickupServerRpc(pickupIndex);
    }

    /// <summary>上报投掷手雷：方向由客户端相机算，生成与物理在服务器（M3）</summary>
    public void RequestThrowGrenade(Vector3 direction)
    {
        if (!IsSpawned || _dead.Value || _downed.Value) return;
        if (IsServer) { ServerThrowGrenade(direction); return; }
        if (!IsOwner) return;
        ThrowGrenadeServerRpc(direction);
    }

    /// <summary>上报使用医疗包（数量与回血量由服务器结算）</summary>
    public void RequestHeal()
    {
        if (!IsSpawned || _dead.Value || _downed.Value) return;
        if (IsServer) { ServerHeal(); return; }
        if (!IsOwner) return;
        HealServerRpc();
    }

    /// <summary>服务器侧补手雷（波次补给 D7；客户端调用无效）</summary>
    public void ServerRestockGrenades(int count)
    {
        if (!IsServer || !_serverInitialized || count <= 0) return;
        int max = _thrower != null ? _thrower.maxGrenades : 3;
        _grenades.Value = Mathf.Min(_grenades.Value + count, max);
    }

    // ============================================================
    //  RPC 层
    // ============================================================

    [ServerRpc]
    private void ShootServerRpc(Vector3 origin, Vector3 direction, ServerRpcParams rpcParams = default)
    {
        ServerResolveShot(origin, direction, rpcParams.Receive.SenderClientId);
    }

    [ServerRpc]
    private void ReloadServerRpc() => ServerBeginReload();

    [ServerRpc]
    private void SwitchWeaponServerRpc(int index) => ServerSwitchWeapon(index);

    [ServerRpc]
    private void HealServerRpc() => ServerHeal();

    [ServerRpc]
    private void PickupServerRpc(int pickupIndex) => ServerPickup(pickupIndex);

    [ServerRpc]
    private void ThrowGrenadeServerRpc(Vector3 direction) => ServerThrowGrenade(direction);

    // ============================================================
    //  服务器权威逻辑
    // ============================================================

    /// <summary>
    /// 服务器结算一次射击：校验 → 扣弹 → 射线 → 结算伤害 → 广播表现/回执。
    /// 伤害永远按服务器手上的 WeaponData 计算，客户端上报的只有 origin/direction。
    /// </summary>
    private void ServerResolveShot(Vector3 origin, Vector3 direction, ulong shooterClientId)
    {
        if (!IsServer || !_serverInitialized || _dead.Value || _downed.Value) return;

        // 反作弊最小集（M5 继续加固）：起点必须在自己身边、方向必须有效
        if ((origin - transform.position).sqrMagnitude > 36f) return;   // 6m 容差（覆盖复制位置滞后）
        if (direction.sqrMagnitude < 0.25f) return;
        direction = direction.normalized;

        int idx = Mathf.Clamp(_weaponIndex.Value, 0, SlotCount - 1);
        var data = GetWeaponData(idx);
        if (data == null) return;

        // 弹药与射速服务器记账：客户端改本地计时/弹药无效
        if (_slotMagazine[idx] <= 0) return;
        float minInterval = 60f / Mathf.Max(1f, data.fireRate);
        if (Time.time - _lastServerShotTime < minInterval * 0.6f) return;   // 允许一定抖动，M5 收紧
        _lastServerShotTime = Time.time;

        _slotMagazine[idx]--;
        if (idx == _weaponIndex.Value)
            _magazine.Value = _slotMagazine[idx];

        // 噪音/敌人听觉只在服务器侧有意义（M2 过渡；M3 改为感知查询注册表）
        GameplayEvents.RaisePlayerShot((int)shooterClientId, origin, data.name);

        // 射击动画：开枪者本地已立即播放，这里广播给其他人（否则远端看到的是"无声无动作"的射击）
        if (_animatorNet != null)
            _animatorNet.BroadcastTrigger(PlayerAnimId.Fire, shooterClientId);

        // 服务器视角射线：取最近的非自身命中（NonAlloc + 手动取最近，避免分配）
        int count = Physics.RaycastNonAlloc(origin, direction, _hitBuffer, data.maxRange,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        RaycastHit hit = default;
        bool hasHit = false;
        float nearest = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            var h = _hitBuffer[i];
            if (h.collider == null) continue;
            if (h.collider.transform.IsChildOf(transform)) continue;   // 自身碰撞体不算
            if (h.distance < nearest) { nearest = h.distance; hit = h; hasHit = true; }
        }

        var weaponName = new FixedString64Bytes(data.name);
        ClientRpcParams toShooter = new ClientRpcParams
        {
            Send = new ClientRpcSendParams { TargetClientIds = new ulong[] { shooterClientId } }
        };

        if (!hasHit)
        {
            // 未命中：曳光打到射程尽头（全端表现）
            ShotFxRpc(origin, origin + direction * data.maxRange, -direction, false, false, weaponName);
            ShotResultClientRpc(false, false, false, toShooter);
            return;
        }

        // 命中敌人：按部位算伤害，击杀归属传攻击者 PlayerId（M0 起 EnemyBase 支持带身份）
        var part = hit.collider.GetComponentInParent<EnemyPart>();
        var enemy = part != null ? part.Owner : hit.collider.GetComponentInParent<EnemyBase>();
        if (enemy != null)
        {
            bool headshot = part != null && part.isHead;
            float damage = headshot ? data.damage * enemy.headshotMultiplier : data.damage;
            bool killed = enemy.TakeDamage(damage, (int)shooterClientId);
            if (killed) _kills.Value++;

            ShotFxRpc(origin, hit.point, hit.normal, true, true, weaponName);
            ShotResultClientRpc(true, headshot, killed, toShooter);
            return;
        }

        // 命中其他玩家：走 PlayerHealth → 本组件 ServerApplyDamage（服务器权威扣血）
        var otherHealth = hit.collider.GetComponentInParent<PlayerHealth>();
        if (otherHealth != null && otherHealth != _playerHealth)
        {
            bool wasAlive = otherHealth.CurrentHealth > 0f;
            otherHealth.TakeDamage(data.damage, origin);
            // PvP 击杀归属（记分板口径）：击杀数记在开枪者头上
            if (wasAlive && otherHealth.CurrentHealth <= 0f) _kills.Value++;

            ShotFxRpc(origin, hit.point, hit.normal, true, true, weaponName);
            ShotResultClientRpc(true, false, wasAlive && otherHealth.CurrentHealth <= 0f, toShooter);
            return;
        }

        // 命中场景表面：烟尘/弹痕
        ShotFxRpc(origin, hit.point, hit.normal, true, false, weaponName);
        ShotResultClientRpc(false, false, false, toShooter);
    }

    /// <summary>服务器开始换弹：计时结束后一次性结算（客户端只播动画，不自行补弹）</summary>
    private void ServerBeginReload()
    {
        if (!IsServer || !_serverInitialized || _dead.Value || _downed.Value || _reloadRoutine != null) return;

        int idx = Mathf.Clamp(_weaponIndex.Value, 0, SlotCount - 1);
        var data = GetWeaponData(idx);
        if (data == null) return;
        if (_slotMagazine[idx] >= data.magazineSize || _slotReserve[idx] <= 0) return;

        _reloadRoutine = StartCoroutine(ServerReloadRoutine(idx, data));
    }

    private IEnumerator ServerReloadRoutine(int idx, WeaponData data)
    {
        if (_animatorNet != null)
            _animatorNet.BroadcastTrigger(PlayerAnimId.Reload, ulong.MaxValue);   // 全端（含本人）播换弹动画
        GameEvents.RaiseReloadStart();   // 主机侧音效（纯客户端在 RPC 落地处补播）

        yield return new WaitForSeconds(data.reloadTime);

        int needed = data.magazineSize - _slotMagazine[idx];
        int toLoad = Mathf.Min(needed, _slotReserve[idx]);
        _slotMagazine[idx] += toLoad;
        _slotReserve[idx] -= toLoad;

        if (idx == _weaponIndex.Value)
        {
            _magazine.Value = _slotMagazine[idx];
            _reserve.Value = _slotReserve[idx];
        }
        GameEvents.RaiseReloadEnd();
        _reloadRoutine = null;
    }

    /// <summary>服务器切枪：改槽位并同步该槽弹药（切枪动画由各端在值变化时播）</summary>
    private void ServerSwitchWeapon(int index)
    {
        if (!IsServer || !_serverInitialized || _dead.Value || _downed.Value) return;
        if (index < 0 || index >= SlotCount) return;
        var data = GetWeaponData(index);
        if (data == null) return;
        if (index == _weaponIndex.Value) return;

        CancelReload();   // 切枪打断换弹（否则旧槽会在后台被补满，语义与操作不符）
        _weaponIndex.Value = index;
        _magazine.Value = _slotMagazine[index];
        _reserve.Value = _slotReserve[index];
    }

    /// <summary>中断服务器换弹协程（切枪/死亡/Despawn）</summary>
    private void CancelReload()
    {
        if (_reloadRoutine == null) return;
        StopCoroutine(_reloadRoutine);
        _reloadRoutine = null;
    }

    /// <summary>
    /// 服务器拾取仲裁（联机 M3，§2.3「拾取=服务器，先到先得」）：
    /// 客户端只上报"我碰到了第 N 个拾取物"，服务器校验距离 → 检查是否已被领走 → 应用效果 → 广播全端销毁。
    /// 玩家无法靠伪造 RPC 隔空捡东西：距离校验以服务器上的玩家位置为准，且每个拾取物只能被领一次。
    /// </summary>
    private void ServerPickup(int pickupIndex)
    {
        if (!IsServer || !_serverInitialized || _dead.Value || _downed.Value) return;

        var registry = PickupRegistry.Instance;
        if (registry == null) return;
        var pickup = registry.Get(pickupIndex);
        if (pickup == null || registry.IsConsumed(pickupIndex)) return;

        // 距离校验（拾取物 Trigger 半径量级；留一点容差覆盖复制位置滞后）
        if ((pickup.transform.position - transform.position).sqrMagnitude > 16f) return;   // 4m

        registry.MarkConsumed(pickupIndex);

        if (pickup is AmmoPickup) ApplyAmmoPickup();
        else if (pickup is HealthPickup) ApplyMedkitPickup();
        else if (pickup is GrenadePickup) ApplyGrenadePickup();

        // 全端销毁 + 拾取音效（ClientsAndHost：主机自身也要执行）
        PickupConsumedRpc(pickupIndex);
    }

    /// <summary>拾取物在服务器侧生效：补备弹（数量取服务器配置）</summary>
    private void ApplyAmmoPickup()
    {
        int idx = Mathf.Clamp(_weaponIndex.Value, 0, SlotCount - 1);
        var data = GetWeaponData(idx);
        if (data == null) return;
        _slotReserve[idx] = Mathf.Min(_slotReserve[idx] + data.ammoPickupAmount, data.reserveAmmoMax);
        if (idx == _weaponIndex.Value)
            _reserve.Value = _slotReserve[idx];
    }

    /// <summary>拾取物在服务器侧生效：补医疗包（固定 1 枚）</summary>
    private void ApplyMedkitPickup()
    {
        int max = _playerHealth != null ? _playerHealth.maxMedkits : 5;
        _medkits.Value = Mathf.Min(_medkits.Value + 1, max);
    }

    /// <summary>拾取物在服务器侧生效：补手雷（固定 1 枚）</summary>
    private void ApplyGrenadePickup()
    {
        int max = _thrower != null ? _thrower.maxGrenades : 3;
        _grenades.Value = Mathf.Min(_grenades.Value + 1, max);
    }

    /// <summary>拾取成功广播：全端销毁该拾取物并播拾取音效</summary>
    [Rpc(SendTo.ClientsAndHost)]
    private void PickupConsumedRpc(int pickupIndex)
    {
        GameEvents.RaisePickupTaken();

        var registry = PickupRegistry.Instance;
        if (registry == null) return;
        registry.MarkConsumed(pickupIndex);
        var pickup = registry.Get(pickupIndex);
        if (pickup != null)
            Destroy(pickup.gameObject);
    }

    /// <summary>把"已领走"的拾取物索引同步给刚加入的玩家（后加入者本地销毁对应物件）</summary>
    [ClientRpc]
    private void PickupStateClientRpc(int[] consumedIndices, ClientRpcParams rpcParams = default)
    {
        if (consumedIndices == null) return;
        var registry = PickupRegistry.Instance;
        if (registry == null) return;

        foreach (var index in consumedIndices)
        {
            registry.MarkConsumed(index);
            var pickup = registry.Get(index);
            if (pickup != null)
                Destroy(pickup.gameObject);
        }
    }

    /// <summary>服务器结算医疗包：耗一枚、回固定血量（回血量取 PlayerHealth 配置）</summary>
    private void ServerHeal()
    {
        if (!IsServer || !_serverInitialized || _dead.Value || _downed.Value) return;

        float max = _playerHealth != null ? _playerHealth.maxHealth : 100f;
        if (_health.Value >= max) return;
        if (_medkits.Value <= 0) return;

        float healAmount = _playerHealth != null ? _playerHealth.healAmount : 30f;
        _medkits.Value--;
        // 写 NetworkVariable 即可：本端 OnValueChanged 会同步触发 HUD 刷新，远端由复制到达
        _health.Value = Mathf.Min(max, _health.Value + healAmount);
    }

    /// <summary>服务器投掷手雷（M3：服务器生成 NetworkObject 并模拟物理，客户端插值跟随）</summary>
    private void ServerThrowGrenade(Vector3 direction)
    {
        if (!IsServer || !_serverInitialized || _dead.Value || _downed.Value) return;
        if (_grenades.Value <= 0) return;
        if (direction.sqrMagnitude < 0.25f) return;

        // 服务器节流：客户端本地有投掷协程守卫，但伪造 RPC 可以同帧连发把库存一次掏空（审查 S4）
        float minInterval = _thrower != null ? Mathf.Max(0.2f, _thrower.throwDelay * 0.8f) : 0.5f;
        if (Time.time - _lastServerThrowTime < minInterval) return;
        _lastServerThrowTime = Time.time;

        var prefab = _thrower != null ? _thrower.grenadePrefab : null;
        if (prefab == null) return;

        _grenades.Value--;

        Vector3 dir = direction.normalized;
        Vector3 origin = transform.position + Vector3.up * (_thrower != null ? _thrower.throwOriginHeight : 1.5f) + dir * 0.5f;

        var go = Instantiate(prefab, origin, Quaternion.identity);
        var grenade = go.GetComponent<Grenade>();
        if (grenade != null)
            grenade.OwnerId = (int)OwnerClientId;   // 击杀归属（服务器侧结算用）

        var rb = go.GetComponent<Rigidbody>();
        if (rb != null && _thrower != null)
        {
            rb.velocity = dir * _thrower.throwForwardSpeed + Vector3.up * _thrower.throwUpSpeed;
            rb.angularVelocity = UnityEngine.Random.insideUnitSphere * _thrower.spinSpeed;
        }

        var netObj = go.GetComponent<NetworkObject>();
        if (netObj != null)
            netObj.Spawn();
        else
            Debug.LogError("[CombatNet] 手雷预制体缺少 NetworkObject，客户端将看不到投掷物", prefab);

        // 投掷动画：本人已本地播放，广播给其他人
        if (_animatorNet != null)
            _animatorNet.BroadcastTrigger(PlayerAnimId.Throw, OwnerClientId);
    }

    /// <summary>是否为本地玩家（联机表现/HUD 判断用）</summary>
    public bool IsLocalOwner => IsSpawned && IsOwner;

    /// <summary>是否已倒地（D15：可被队友扶起，倒地期间免疫伤害）</summary>
    public bool IsDowned => _downed.Value;
    /// <summary>倒地放血剩余秒数（UI 倒计时用；未倒地时为 0）</summary>
    public float BleedOutRemaining => _bleedOut.Value;
    /// <summary>本地玩家当前可救援的倒地队友（无则 null）</summary>
    public PlayerIdentity ReviveTarget { get; private set; }

    /// <summary>稳定身份键（服务器侧：来自连接审批的载荷；重连后保持不变，快照按它索引）</summary>
    public string PlayerKey { get; private set; }

    [Header("D15 倒地/救援")]
    [SerializeField] private float bleedOutTime = 45f;          // 倒地后到阵亡的秒数
    [SerializeField] private float reviveHoldTime = 1.2f;       // 按住救援键的时长
    [SerializeField] private float reviveRange = 3f;            // 可救援距离（米）
    [SerializeField] [Range(0.1f, 1f)] private float reviveHealthFraction = 0.3f;   // 扶起后血量比例

    private float _reviveHoldTimer;
    private Coroutine _bleedOutRoutine;

    /// <summary>服务器扣血入口（PlayerHealth 在服务器侧调用）：更新 NetworkVariable 并广播表现</summary>
    public void ServerApplyDamage(float amount, Vector3 sourcePos, int attackerId)
    {
        if (!IsServer || !_serverInitialized || _dead.Value || amount <= 0f) return;
        // 倒地期间免疫伤害（否则队友还没赶到就被补刀，"可救"没有意义）
        if (_downed.Value) return;

        float max = _playerHealth != null ? _playerHealth.maxHealth : 100f;
        float next = Mathf.Max(0f, _health.Value - amount);
        _health.Value = next;

        // 受击表现（受击动画全端；指示器/音效/红屏只有本人）
        HitRpc(sourcePos, amount);

        if (next > 0f) return;

        // D15：多人才有"倒地可救"——单人（1 人房）血量归零直接阵亡，保留单机原体验
        CancelReload();
        bool hasTeammate = HasLivingTeammate();
        if (hasTeammate) EnterDownedServer();
        else _dead.Value = true;
    }

    // ============================================================
    //  D15 倒地 / 救援（服务器权威；状态用 NetworkVariable，动作/提示在本地表现层）
    // ============================================================

    /// <summary>服务器：进入倒地——血量置 0、开免疫、启动放血倒计时</summary>
    private void EnterDownedServer()
    {
        if (!IsServer) return;
        _health.Value = 0f;
        _downed.Value = true;
        _bleedOut.Value = bleedOutTime;
        if (_bleedOutRoutine != null) StopCoroutine(_bleedOutRoutine);
        _bleedOutRoutine = StartCoroutine(BleedOutRoutine());
    }

    /// <summary>服务器：放血倒计时（每秒同步剩余秒数给 UI）</summary>
    private IEnumerator BleedOutRoutine()
    {
        float remain = bleedOutTime;
        while (remain > 0f)
        {
            if (!_downed.Value || _dead.Value) { _bleedOutRoutine = null; yield break; }
            remain -= Time.deltaTime;
            // 只在整秒变化时写（每帧写 30Hz 会把倒计时变成带宽热点）
            float rounded = Mathf.Ceil(Mathf.Max(0f, remain));
            if (!Mathf.Approximately(_bleedOut.Value, rounded)) _bleedOut.Value = rounded;
            yield return null;
        }
        _bleedOutRoutine = null;

        // 放血结束 → 真正阵亡
        if (_downed.Value && !_dead.Value)
        {
            _downed.Value = false;
            _dead.Value = true;
        }
    }

    /// <summary>服务器：被队友扶起（距离与存活校验在 ReviveServerRpc 已做）</summary>
    private void ServerReviveBy(ulong reviverClientId)
    {
        if (!IsServer || !_downed.Value || _dead.Value) return;

        PlayerIdentity reviver = null;
        var registry = PlayerRegistry.Instance;
        if (registry != null)
        {
            foreach (var player in registry.Players)
            {
                if (player != null && player.PlayerId == (int)reviverClientId) { reviver = player; break; }
            }
        }
        if (reviver == null) return;
        if ((reviver.transform.position - transform.position).sqrMagnitude > reviveRange * reviveRange) return;

        if (_bleedOutRoutine != null) { StopCoroutine(_bleedOutRoutine); _bleedOutRoutine = null; }
        _downed.Value = false;
        _bleedOut.Value = 0f;
        float max = _playerHealth != null ? _playerHealth.maxHealth : 100f;
        _health.Value = Mathf.Max(1f, max * reviveHealthFraction);
    }

    /// <summary>
    /// Owner 每帧：找最近的倒地队友，按住 F 一段时间发起救援。
    /// （不动 Input Actions 资源：直接用 Keyboard 读键，避免改 .inputactions 与预制体绑定）
    /// </summary>
    private void Update()
    {
        if (!IsSpawned || !IsOwner) return;

        ReviveTarget = null;
        if (_dead.Value || _downed.Value) { _reviveHoldTimer = 0f; return; }
        // 暂停/结算期间不接受救援操作（世界照跑，但本端操控已交出）
        if (GameManager.Instance != null && GameManager.Instance.State != GameManager.GameState.Playing)
        {
            _reviveHoldTimer = 0f;
            return;
        }

        var registry = PlayerRegistry.Instance;
        if (registry != null)
        {
            float best = reviveRange * reviveRange;
            foreach (var player in registry.Players)
            {
                if (player == null || player == _identity) continue;
                var combat = player.Combat;
                if (combat == null || !combat.IsDowned || combat.IsDead) continue;
                float sqr = (player.transform.position - transform.position).sqrMagnitude;
                if (sqr <= best) { best = sqr; ReviveTarget = player; }
            }
        }

        if (ReviveTarget == null) { _reviveHoldTimer = 0f; return; }

#if ENABLE_INPUT_SYSTEM
        bool holding = Keyboard.current != null && Keyboard.current.fKey.isPressed;
#else
        bool holding = Input.GetKey(KeyCode.F);
#endif
        if (!holding) { _reviveHoldTimer = 0f; return; }

        _reviveHoldTimer += Time.deltaTime;
        if (_reviveHoldTimer >= reviveHoldTime)
        {
            _reviveHoldTimer = 0f;
            var targetNetObj = ReviveTarget.GetComponent<NetworkObject>();
            if (targetNetObj != null) ReviveServerRpc(targetNetObj.NetworkObjectId);
        }
    }

    /// <summary>救援请求：由救援者发出，服务器转发到目标玩家结算</summary>
    [ServerRpc]
    private void ReviveServerRpc(ulong targetNetworkObjectId, ServerRpcParams rpcParams = default)
    {
        if (!IsServer || _dead.Value || _downed.Value) return;
        if (NetworkManager.Singleton == null) return;
        if (!NetworkManager.Singleton.SpawnManager.SpawnedObjects.TryGetValue(targetNetworkObjectId, out var netObj)) return;

        var target = netObj.GetComponent<PlayerCombatNetwork>();
        if (target == null || target == this) return;

        // 救援者自身与目标的距离在这里再校验一次（目标侧也会校验，双保险）
        if ((target.transform.position - transform.position).sqrMagnitude > reviveRange * reviveRange) return;
        target.ServerReviveBy(rpcParams.Receive.SenderClientId);
    }

    /// <summary>倒地状态变化（各端）：本人交出操控，被扶起后恢复（阵亡则保持禁用）</summary>
    private void HandleDownedChanged(bool previous, bool current)
    {
        if (!IsOwner) return;
        // 只有"游戏中"才改操控：暂停/结算期间由 GameManager 自己管脚本开关
        if (GameManager.Instance != null && GameManager.Instance.State == GameManager.GameState.Playing)
            GameManager.Instance.SetScriptsEnabled(!current && !_dead.Value);
    }

    /// <summary>是否还有**未阵亡**的队友（阵亡的人救不了人，"倒地可救"才成立）</summary>
    private bool HasLivingTeammate()
    {
        var registry = PlayerRegistry.Instance;
        if (registry == null) return false;
        foreach (var player in registry.Players)
        {
            if (player == null || player == _identity) continue;
            var combat = player.Combat;
            if (combat != null && !combat.IsDead) return true;
        }
        return false;
    }

    /// <summary>B4：末波胜利由服务器定案，广播给客户端呈现（GameOver 走复制状态自收敛，Victory 没有状态可依）</summary>
    public void BroadcastVictory()
    {
        if (!IsServer || !IsSpawned) return;
        VictoryRpc();
    }

    [Rpc(SendTo.NotServer)]
    private void VictoryRpc()
    {
        if (GameManager.Instance != null)
            GameManager.Instance.TriggerVictory();
    }

    // ============================================================
    //  客户端表现 / 回执
    // ============================================================

    /// <summary>
    /// 射击表现广播：曳光 + 命中表面特效 + 他人枪声（命中判定已在服务器完成）。
    /// 注意必须用 ClientsAndHost：默认的 [ClientRpc] 是 SendTo.NotServer，
    /// 在 Host 模式下本地根本不执行——单机（D16 即 Host）会因此丢失全部弹着/受击表现（M2 审查 B1）
    /// </summary>
    [Rpc(SendTo.ClientsAndHost)]
    private void ShotFxRpc(Vector3 origin, Vector3 hitPoint, Vector3 hitNormal,
        bool hitSomething, bool enemySurface, FixedString64Bytes weaponName)
    {
        // 开枪者本人已在本地画过预演曳光（FirearmWeapon.PlayPredictedTracer）——不重画，避免双线；
        // 弹着特效仍然要播（那是服务器权威落点，本地预演可能偏几厘米）
        if (!IsOwner)
            GameEvents.RaiseBulletTrail(origin, hitPoint);

        if (hitSomething)
            GameEvents.RaiseSurfaceHit(hitPoint, hitNormal, enemySurface);
        // 他人的枪声（本人已在开火时本地播过，避免重音）
        if (!IsOwner)
            GameEvents.RaisePlayerShot(origin, weaponName.ToString());
    }

    /// <summary>命中回执（只发给开枪者）：HitMarker / 爆头提示（§4.2：只信服务器回执）</summary>
    [ClientRpc]
    private void ShotResultClientRpc(bool hitEnemy, bool headshot, bool killed, ClientRpcParams rpcParams = default)
    {
        if (!hitEnemy) return;
        GameEvents.RaiseHitConfirmed();
        if (killed && headshot)
            GameEvents.RaiseHeadshotKilled();
    }

    /// <summary>
    /// 受击广播：全端播受击动画；本人额外显示受击方向与音效。
    /// 同样必须是 ClientsAndHost（见 ShotFxRpc 说明）——否则单机/主机玩家中弹毫无反馈。
    /// </summary>
    [Rpc(SendTo.ClientsAndHost)]
    private void HitRpc(Vector3 sourcePos, float damage)
    {
        if (_animatorNet != null)
            _animatorNet.PlayTriggerLocal(PlayerAnimId.Hit);

        if (!IsOwner) return;
        // 实例事件：HUD 红屏闪光（UIManager 订阅 PlayerHealth.OnDamaged）
        if (_playerHealth != null) _playerHealth.NotifyNetworkDamaged(damage);
        GameEvents.RaisePlayerDamagedFrom(sourcePos);
        GameEvents.RaisePlayerDamaged();
        GameplayEvents.RaisePlayerDamagedFrom(_identity != null ? _identity.PlayerId : -1, sourcePos);
    }

    // ============================================================
    //  NetworkVariable 变化处理
    // ============================================================

    private void HandleHealthChanged(float previous, float current)
    {
        if (_playerHealth != null)
            _playerHealth.ApplyNetworkHealth(current);
    }

    private void HandleDeadChanged(bool previous, bool current)
    {
        if (!current) return;
        if (_playerHealth != null) _playerHealth.ApplyNetworkDeath();

        // B2：真死必须交出操控（倒地→放血死亡这条路径不会走 HandleDownedChanged）
        if (IsOwner && GameManager.Instance != null &&
            GameManager.Instance.State == GameManager.GameState.Playing)
            GameManager.Instance.SetScriptsEnabled(false);
    }

    private void HandleWeaponIndexChanged(int previous, int current)
    {
        if (_weaponManager != null)
            _weaponManager.ApplyWeaponIndex(current);
    }

    private void HandleMedkitsChanged(int previous, int current)
    {
        if (_playerHealth != null)
            _playerHealth.ApplyNetworkMedkits(current);
    }

    private void HandleGrenadesChanged(int previous, int current)
    {
        GameEvents.RaiseGrenadeCountChanged(current);   // HUD 手雷数
    }

    /// <summary>OnNetworkSpawn 时把复制值装配到本地表现层（初始值不保证触发 OnValueChanged）</summary>
    private void ApplyAllStateToLocal()
    {
        if (_playerHealth != null)
        {
            _playerHealth.ApplyNetworkHealth(_health.Value);
            _playerHealth.ApplyNetworkMedkits(_medkits.Value);
        }
        if (_weaponManager != null)
            _weaponManager.ApplyWeaponIndex(_weaponIndex.Value);
        GameEvents.RaiseGrenadeCountChanged(_grenades.Value);
    }

    // ============================================================
    //  快照
    // ============================================================

    /// <summary>采集本玩家快照（仅服务器有意义）</summary>
    /// <summary>服务器：按快照恢复玩家状态（重连）。倒地/死亡不恢复——回来后永远是站着的</summary>
    private void ApplySnapshotServer(PlayerSnapshot snap)
    {
        float max = _playerHealth != null ? _playerHealth.maxHealth : 100f;
        _health.Value = Mathf.Clamp(snap.Health, 1f, max);
        _dead.Value = false;
        _downed.Value = false;

        int idx = Mathf.Clamp(snap.WeaponIndex, 0, SlotCount - 1);
        _weaponIndex.Value = idx;
        if (snap.SlotMagazine != null && snap.SlotReserve != null)
        {
            for (int i = 0; i < SlotCount && i < snap.SlotMagazine.Length; i++)
            {
                _slotMagazine[i] = snap.SlotMagazine[i];
                _slotReserve[i] = snap.SlotReserve[i];
            }
        }
        _magazine.Value = _slotMagazine[idx];
        _reserve.Value = _slotReserve[idx];
        _medkits.Value = Mathf.Max(0, snap.Medkits);
        _grenades.Value = Mathf.Max(0, snap.Grenades);
        _kills.Value = Mathf.Max(0, snap.Kills);

        Debug.Log("[CombatNet] 快照恢复 key=" + snap.Key + " hp=" + _health.Value.ToString("F0") +
                  " kills=" + _kills.Value + " widx=" + idx);
    }

    public PlayerSnapshot BuildSnapshot()
    {
        return new PlayerSnapshot
        {
            ClientId = OwnerClientId,
            PlayerId = _identity != null ? _identity.PlayerId : (int)OwnerClientId,
            Key = PlayerKey,
            Health = _health.Value,
            Dead = _dead.Value,
            WeaponIndex = _weaponIndex.Value,
            SlotMagazine = (int[])_slotMagazine.Clone(),
            SlotReserve = (int[])_slotReserve.Clone(),
            Medkits = _medkits.Value,
            Grenades = _grenades.Value,
            Kills = _kills.Value,
            CapturedAt = Time.time
        };
    }

    /// <summary>服务器控制台/探针用的状态摘要</summary>
    public string Describe()
    {
        return "clientId=" + OwnerClientId +
               " hp=" + _health.Value.ToString("F0") +
               " dead=" + _dead.Value +
               " downed=" + _downed.Value +
               " bleed=" + _bleedOut.Value.ToString("F0") +
               " widx=" + _weaponIndex.Value +
               " mag=" + _magazine.Value +
               " res=" + _reserve.Value +
               " gren=" + _grenades.Value +
               " med=" + _medkits.Value +
               " kills=" + _kills.Value;
    }
}
