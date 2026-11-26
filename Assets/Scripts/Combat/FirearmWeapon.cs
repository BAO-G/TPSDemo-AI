using System.Collections;
using UnityEngine;

/// <summary>
/// 挂载在武器 GameObject 上，处理射击、换弹、弹药管理
/// 阶段2新增：备弹池、ADS散布倍率
/// </summary>
public class FirearmWeapon : MonoBehaviour
{
    [Header("武器配置")]
    public WeaponData weaponData;
    public Transform firePoint;

    private int _currentAmmo;                       // 当前弹匣弹药
    private int _reserveAmmo;                       // 备弹池弹药
    private bool _isReloading;
    private float _nextFireTime;
    private PlayerIdentity _identity;               // M0：持有者身份（组件引用与 PlayerId 的唯一来源）
    private PlayerCombatNetwork _combat;            // M2：联机战斗权威（为空=单机本地记账）
    private PlayerController _playerController;
    private PlayerADSController _adsController;
    private Animator _playerAnimator; // 玩家角色动画（阶段3接入，驱动射击/换弹动作）

    /// <summary>是否处于联机会话：联机时弹药读服务器复制值、命中结算交服务器（M2）</summary>
    private bool IsNetworked => _combat != null && _combat.IsNetworked;

    // 切枪弹药恢复（F1 修复）：WeaponManager 在实例化后、Start 前写入；-1 表示无缓存用默认满弹
    [HideInInspector] public int pendingMagazine = -1;
    [HideInInspector] public int pendingReserve = -1;

    private void Start()
    {
        // M0：武器挂在玩家子层级，经 PlayerIdentity 取引用（替代 FindAnyObjectByType 单玩家假设，B1）
        _identity = GetComponentInParent<PlayerIdentity>();
        if (_identity != null)
        {
            _playerController = _identity.Controller;
            _adsController = _identity.AdsController;
            _combat = _identity.Combat;   // M2：联机战斗权威（可为空=单机）
        }

        // 武器挂在玩家子层级，从根节点向下找角色 Animator
        _playerAnimator = transform.root.GetComponentInChildren<Animator>();

        if (weaponData == null)
        {
            Debug.LogError("FirearmWeapon 缺少 WeaponData 配置", this);
            return;
        }

        _currentAmmo = weaponData.magazineSize;
        _reserveAmmo = weaponData.reserveAmmoMax;

        // 消费切枪前的弹药缓存（F1：切枪不再刷满弹）
        if (pendingMagazine >= 0)
            _currentAmmo = Mathf.Min(pendingMagazine, weaponData.magazineSize);
        if (pendingReserve >= 0)
            _reserveAmmo = Mathf.Min(pendingReserve, weaponData.reserveAmmoMax);
        pendingMagazine = -1;
        pendingReserve = -1;

        if (weaponData.weaponPrefab != null && GetComponentInChildren<MeshRenderer>() == null)
        {
            Instantiate(weaponData.weaponPrefab, transform);
        }

        // S6：枪口火焰入池预热（旧实现每次射击 Instantiate+Destroy，600RPM≈10 次/秒分配）
        if (weaponData.muzzleFlashPrefab != null)
            ObjectPool.Prewarm(weaponData.muzzleFlashPrefab, 4);
    }

    /// <summary>尝试射击：有弹药、冷却结束、未在换弹</summary>
    public void Shoot()
    {
        if (!CanShoot()) return;

        Transform origin = firePoint != null ? firePoint : transform;
        // M0：瞄准方向经 PlayerIdentity.AimCamera（Camera.main 收敛点，B2），不再直取 Camera.main
        var aimCam = _identity != null ? _identity.AimCamera : null;
        Vector3 direction = aimCam != null ? aimCam.forward : origin.forward;

        // 应用散布（ADS时散布缩小）
        if (weaponData.bulletSpread > 0f)
        {
            float adsFactor = 1f;
            if (_adsController != null)
                adsFactor = 1f - _adsController.ADSProgress * (1f - weaponData.adsSpreadMultiplier);

            float spreadDeg = weaponData.bulletSpread * adsFactor * Mathf.Rad2Deg;
            direction = Quaternion.Euler(
                Random.Range(-spreadDeg, spreadDeg),
                Random.Range(-spreadDeg, spreadDeg),
                0f
            ) * direction;
        }

        if (IsNetworked)
        {
            // 联机 M2（§4.2 方案 A）：客户端只上报 origin+direction，命中判定/伤害/扣弹全部由服务器做。
            // 本地不结算伤害——否则会出现"客户端自己打死了敌人"的假命中（假命中回执只在服务器回执后显示）
            // 倒地/阵亡者不能再开火（服务端也会拦，这里只是不让本地预演"诈尸开枪"）
            if (_combat.IsDowned || _combat.IsDead) return;

            _combat.RequestShot(origin.position, direction);

            // 联机 M5（§4.2 本地预演）：本地立刻画一条**纯表现**曳光（射线只用来算视觉终点，不结算伤害）。
            // 服务器回执到达后只补"弹着特效"，不再给开枪者重画曳光（避免双线）——见 ShotFxRpc。
            PlayPredictedTracer(origin.position, direction);
        }
        else
        {
            if (Physics.Raycast(origin.position, direction, out RaycastHit hit, weaponData.maxRange))
            {
                ApplyHit(hit);
            }
            _currentAmmo--;
        }

        _nextFireTime = Time.time + (60f / weaponData.fireRate);
        PlayMuzzleFlash();

        // 广播开枪事件（枪口位置 + 武器资产名，音效/噪音/曳光订阅）
        Transform muzzle = firePoint != null ? firePoint : origin;
        GameEvents.RaisePlayerShot(muzzle.position, weaponData.name);
        // M0：玩法层双广播（带 PlayerId）。联机时改由服务器在结算时广播——噪音/敌人听觉只在服务器侧有意义
        if (!IsNetworked)
            GameplayEvents.RaisePlayerShot(_identity != null ? _identity.PlayerId : -1, muzzle.position, weaponData.name);

        if (_playerAnimator != null)
            _playerAnimator.SetTrigger("Fire");

        if (_playerController != null)
            _playerController.ApplyRecoil(weaponData.recoilAmount);
    }

    /// <summary>命中处理（4C）：区分头/身体部位伤害；命中敌人广播 HitMarker，爆头击杀广播 HEADSHOT</summary>
    private readonly RaycastHit[] _tracerHitBuffer = new RaycastHit[8];   // 预演曳光射线缓冲（防每次开火分配）

    /// <summary>
    /// 本地预演曳光（联机 M5，§4.2）：只算视觉终点、不产生任何伤害与命中反馈。
    /// 敌人位置在客户端是插值副本，落点可能与服务器有厘米级偏差——曳光这种瞬时可接受（R3 已评估）。
    /// </summary>
    private void PlayPredictedTracer(Vector3 muzzle, Vector3 direction)
    {
        float maxRange = weaponData != null ? weaponData.maxRange : 200f;
        Vector3 end = muzzle + direction * maxRange;
        // 跳过自身碰撞体：从枪口出发可能先打到自己的手臂/武器
        int count = Physics.RaycastNonAlloc(muzzle, direction, _tracerHitBuffer, maxRange);
        float nearest = float.MaxValue;
        for (int i = 0; i < count; i++)
        {
            if (_tracerHitBuffer[i].collider == null) continue;
            if (_tracerHitBuffer[i].collider.transform.IsChildOf(transform.root)) continue;
            if (_tracerHitBuffer[i].distance < nearest)
            {
                nearest = _tracerHitBuffer[i].distance;
                end = _tracerHitBuffer[i].point;
            }
        }
        GameEvents.RaiseBulletTrail(muzzle, end);
    }

    private void ApplyHit(RaycastHit hit)
    {
        var part = hit.collider.GetComponentInParent<EnemyPart>();
        var enemy = part != null ? part.Owner : hit.collider.GetComponentInParent<EnemyBase>();
        if (enemy != null)
        {
            bool headshot = part != null && part.isHead;
            float damage = headshot ? weaponData.damage * enemy.headshotMultiplier : weaponData.damage;
            // M0：传入攻击者 PlayerId（击杀归属，记分板用；无身份兜底 -1）
            bool killed = enemy.TakeDamage(damage, _identity != null ? _identity.PlayerId : -1);

            GameEvents.RaiseHitConfirmed();
            GameEvents.RaiseSurfaceHit(hit.point, hit.normal, true);   // 血特效
            if (killed && headshot)
                GameEvents.RaiseHeadshotKilled();
            return;
        }

        GameEvents.RaiseSurfaceHit(hit.point, hit.normal, false);      // 命中烟尘+弹痕
        var player = hit.collider.GetComponentInParent<PlayerHealth>();
        if (player != null)
            player.TakeDamage(weaponData.damage);
    }

    /// <summary>换弹：从备弹池补充弹匣（联机时补弹由服务器结算，本地只锁射并等动画广播）</summary>
    public void Reload()
    {
        if (weaponData == null || _isReloading)
            return;
        if (GetCurrentAmmo() >= weaponData.magazineSize)
            return;
        if (GetReserveAmmo() <= 0)
            return;

        if (IsNetworked)
        {
            _combat.RequestReload();
            StartCoroutine(NetworkReloadWindowRoutine());
            return;
        }
        StartCoroutine(ReloadRoutine());
    }

    /// <summary>联机换弹窗口：只负责本地禁止开火，真实补弹在服务器（弹药变化经 NetworkVariable 回来）</summary>
    private IEnumerator NetworkReloadWindowRoutine()
    {
        _isReloading = true;
        yield return new WaitForSeconds(weaponData.reloadTime);
        _isReloading = false;
    }

    private IEnumerator ReloadRoutine()
    {
        _isReloading = true;
        if (_playerAnimator != null)
            _playerAnimator.SetTrigger("Reload");
        GameEvents.RaiseReloadStart();
        yield return new WaitForSeconds(weaponData.reloadTime);

        int needed = weaponData.magazineSize - _currentAmmo;
        int toReload = Mathf.Min(needed, _reserveAmmo);
        _currentAmmo += toReload;
        _reserveAmmo -= toReload;

        _isReloading = false;
        GameEvents.RaiseReloadEnd();
    }

    public bool CanShoot()
    {
        return weaponData != null && GetCurrentAmmo() > 0
            && Time.time >= _nextFireTime && !_isReloading;
    }

    /// <summary>是否可以换弹（备弹>0且弹匣未满）</summary>
    public bool CanReload()
    {
        return weaponData != null && GetCurrentAmmo() < weaponData.magazineSize
            && GetReserveAmmo() > 0 && !_isReloading;
    }

    /// <summary>是否正在换弹（供 IK 控制器判断左手是否让位）</summary>
    public bool IsReloading => _isReloading;

    /// <summary>补充备弹（单机拾取用；联机拾取走 PlayerCombatNetwork 的服务器仲裁，不经过本方法）</summary>
    public void AddReserveAmmo(int amount)
    {
        if (IsNetworked) return;   // 联机：弹药只能由服务器发放（拾取仲裁 → ApplyAmmoPickup）
        int max = weaponData != null ? weaponData.reserveAmmoMax : 999;
        _reserveAmmo = Mathf.Min(_reserveAmmo + amount, max);
    }

    /// <summary>当前弹匣（联机=服务器复制值，单机=本地记账）</summary>
    public int GetCurrentAmmo() => IsNetworked ? _combat.Magazine : _currentAmmo;

    /// <summary>当前备弹（联机=服务器复制值，单机=本地记账）</summary>
    public int GetReserveAmmo() => IsNetworked ? _combat.Reserve : _reserveAmmo;

    public int GetMaxAmmo() => weaponData != null ? weaponData.magazineSize : 0;

    /// <summary>枪口火焰（S6 池化）：从对象池取出播放，播完 Callback 自动回池；旧实现每次射击 Instantiate+Destroy</summary>
    private void PlayMuzzleFlash()
    {
        if (weaponData.muzzleFlashPrefab == null) return;
        Transform origin = firePoint != null ? firePoint : transform;
        var flash = ObjectPool.Get(weaponData.muzzleFlashPrefab, origin.position, origin.rotation);
        if (flash == null) return;

        // 根粒子停止时回调回池（与 CombatEffectsController 同机制，CombatEffects 不管理枪口火焰故在此配置）
        var systems = flash.GetComponentsInChildren<ParticleSystem>(true);
        foreach (var ps in systems)
        {
            var main = ps.main;
            if (main.stopAction == ParticleSystemStopAction.Destroy || main.stopAction == ParticleSystemStopAction.Disable)
                main.stopAction = ParticleSystemStopAction.Disable;
        }
        if (systems.Length > 0)
        {
            var main = systems[0].main;
            main.stopAction = ParticleSystemStopAction.Callback;
            var watcher = systems[0].GetComponent<PoolParticleRelease>();
            if (watcher == null)
                watcher = systems[0].gameObject.AddComponent<PoolParticleRelease>();
            watcher.rootToRelease = flash;
        }
    }
}
