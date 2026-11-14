using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 玩家武器管理：持有当前武器，将输入转发给武器
/// 阶段2新增：备弹事件暴露
/// </summary>
public class WeaponManager : MonoBehaviour
{
    public Transform weaponHolder;

    [Header("武器槽位（按 1/2/3 切换：0=步枪 1=冲锋枪 2=手枪）")]
    public GameObject[] weapons;

    private FirearmWeapon _currentWeapon;
    private PlayerInputHandler _inputHandler;
    private int _currentWeaponIndex;   // 当前武器槽位索引
    private Animator _animator;        // 驱动 ChangeWeapon 切枪动画

    // 弹药变化事件（弹匣当前/弹匣最大），供 HUD 监听
    public event Action<int, int> OnAmmoChanged;

    // 备弹变化事件，供 HUD 监听
    public event Action<int> OnReserveAmmoChanged;

    private int _lastAmmo;
    private int _lastReserve;

    // M0：准星控制器缓存（替代每帧 FindAnyObjectByType 全局查找；表现层组件，客户端本地一份）
    private CrosshairController _crosshair;

    // M2：联机战斗权威（为空=单机）。联机时切枪走服务器，弹药由服务器记账
    private PlayerCombatNetwork _combat;

    /// <summary>是否处于联机会话</summary>
    private bool IsNetworked => _combat != null && _combat.IsNetworked;

    // F1 修复：各槽位弹药缓存（切枪销毁前保存、切回时恢复，不再刷满弹）
    private readonly Dictionary<int, (int mag, int reserve)> _ammoCache = new();

    private void Start()
    {
        if (weaponHolder == null)
            weaponHolder = transform.Find("WeaponHolder");
        _inputHandler = GetComponent<PlayerInputHandler>();
        _animator = GetComponentInChildren<Animator>();
        _combat = GetComponent<PlayerCombatNetwork>();

        if (weaponHolder != null)
        {
            _currentWeapon = weaponHolder.GetComponentInChildren<FirearmWeapon>();
            if (_currentWeapon != null)
            {
                _lastAmmo = _currentWeapon.GetCurrentAmmo();
                _lastReserve = _currentWeapon.GetReserveAmmo();
            }
        }

        // 联机：晚加入/重连时按服务器槽位对齐已装备武器
        if (IsNetworked && _combat.WeaponIndex != _currentWeaponIndex)
            ApplyWeaponIndex(_combat.WeaponIndex);
    }

    private void Update()
    {
        if (_inputHandler == null) return;

        // 切枪检测（武器不存在时也允许切换）
        int switchIndex = _inputHandler.GetWeaponSwitchIndex();
        if (switchIndex >= 0)
        {
            if (IsNetworked)
            {
                // 联机：切枪意图上报服务器，槽位以 NetworkVariable 为准（全端据此换模型）
                if (switchIndex != _currentWeaponIndex)
                    _combat.RequestWeaponSwitch(switchIndex);
            }
            else
            {
                TrySwitchWeapon(switchIndex);
            }
        }

        if (_currentWeapon == null) return;

        if (_inputHandler.IsShootPressed())
            _currentWeapon.Shoot();

        // 自动射击：设置开启且准星指向敌人时自动开火
        if (GameSettings.AutoShoot && IsCrosshairOnEnemy())
            _currentWeapon.Shoot();

        if (_inputHandler.IsReloadPressed())
            _currentWeapon.Reload();

        // 检测弹匣变化
        int current = _currentWeapon.GetCurrentAmmo();
        if (current != _lastAmmo)
        {
            _lastAmmo = current;
            OnAmmoChanged?.Invoke(current, _currentWeapon.GetMaxAmmo());
        }

        // 检测备弹变化
        int reserve = _currentWeapon.GetReserveAmmo();
        if (reserve != _lastReserve)
        {
            _lastReserve = reserve;
            OnReserveAmmoChanged?.Invoke(reserve);
        }
    }

    /// <summary>准星是否指向敌人（自动射击用，懒查找缓存 CrosshairController，M0 去每帧 Find）</summary>
    private bool IsCrosshairOnEnemy()
    {
        if (_crosshair == null)
            _crosshair = FindAnyObjectByType<CrosshairController>();
        return _crosshair != null && _crosshair.IsOnEnemy;
    }

    /// <summary>按槽位索引切枪：越界/空槽/重复切换均忽略</summary>
    public void TrySwitchWeapon(int index)
    {
        if (weapons == null || index < 0 || index >= weapons.Length || weapons[index] == null)
            return;
        if (index == _currentWeaponIndex && _currentWeapon != null)
            return;

        int oldIndex = _currentWeaponIndex;
        _currentWeaponIndex = index;
        EquipWeapon(weapons[index], oldIndex);
        // 触发切枪动画（ChangeWeapon 层）
        _animator?.SetTrigger("ChangeWeapon");
    }

    /// <summary>
    /// 联机 M2：按服务器槽位换装（槽位 NetworkVariable 变化时全端调用，拥有者也走这条）。
    /// 联机不写本地弹药缓存——各槽弹药由服务器按槽记账，客户端读到的是复制值。
    /// </summary>
    public void ApplyWeaponIndex(int index)
    {
        if (weapons == null || index < 0 || index >= weapons.Length || weapons[index] == null)
            return;

        // 远程副本的 WeaponManager 被 PlayerNetworkSetup 禁用，Start 从未执行——
        // 这里必须先解析"当前已装备武器"，否则 EquipWeapon 会在旧枪之外再叠一把新枪
        EnsureCurrentWeapon();
        if (index == _currentWeaponIndex && _currentWeapon != null)
            return;

        int oldIndex = _currentWeaponIndex;
        _currentWeaponIndex = index;
        EquipWeapon(weapons[index], IsNetworked ? -1 : oldIndex);
        // 触发切枪动画（ChangeWeapon 层）
        _animator?.SetTrigger("ChangeWeapon");
    }

    /// <summary>懒解析武器支架/当前武器/动画器（远程副本未跑 Start 时的兜底）</summary>
    private void EnsureCurrentWeapon()
    {
        if (weaponHolder == null) return;
        if (_currentWeapon == null)
            _currentWeapon = weaponHolder.GetComponentInChildren<FirearmWeapon>();
        if (_animator == null)
            _animator = GetComponentInChildren<Animator>();
    }

    /// <summary>装备武器；oldSlotIndex 为换下武器的槽位（用于保存其弹药缓存）</summary>
    public void EquipWeapon(GameObject weaponPrefab, int oldSlotIndex = -1)
    {
        if (weaponPrefab == null || weaponHolder == null) return;

        // F1：换下武器前把当前弹药存入对应槽位缓存
        if (_currentWeapon != null && oldSlotIndex >= 0)
            _ammoCache[oldSlotIndex] = (_currentWeapon.GetCurrentAmmo(), _currentWeapon.GetReserveAmmo());

        if (_currentWeapon != null)
            Destroy(_currentWeapon.gameObject);

        var weapon = Instantiate(weaponPrefab, weaponHolder);
        // 位置/旋转使用武器预制体内保存的挂枪姿势（不再重置，否则切枪后武器偏离双手）

        _currentWeapon = weapon.GetComponent<FirearmWeapon>();
        if (_currentWeapon == null)
        {
            Debug.LogError("武器预制体缺少 FirearmWeapon 组件", weapon);
        }
        else
        {
            // F1：槽位有缓存则写入挂起值，武器 Start 时恢复（Instantiate 后 Start 延迟执行，直接 Set 会被覆盖）
            if (!IsNetworked && _ammoCache.TryGetValue(_currentWeaponIndex, out var cached))
            {
                _currentWeapon.pendingMagazine = cached.mag;
                _currentWeapon.pendingReserve = cached.reserve;
            }
            _lastAmmo = _currentWeapon.GetCurrentAmmo();
            _lastReserve = _currentWeapon.GetReserveAmmo();
            OnAmmoChanged?.Invoke(_lastAmmo, _currentWeapon.GetMaxAmmo());
            OnReserveAmmoChanged?.Invoke(_lastReserve);
        }
    }

    public int GetCurrentAmmo() => _currentWeapon != null ? _currentWeapon.GetCurrentAmmo() : 0;

    public int GetMaxAmmo() => _currentWeapon != null ? _currentWeapon.GetMaxAmmo() : 0;

    public int GetReserveAmmo() => _currentWeapon != null ? _currentWeapon.GetReserveAmmo() : 0;
}
