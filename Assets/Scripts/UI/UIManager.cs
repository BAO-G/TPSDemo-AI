using System.Collections;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// HUD 管理：血条、弹药（弹匣/备弹）、受伤红屏、治疗按键、医疗包数
/// 阶段2新增：红屏受伤反馈、备弹显示、治疗逻辑
/// </summary>
public class UIManager : MonoBehaviour
{
    [Header("HUD 组件绑定")]
    public Slider healthSlider;
    public Text ammoText;
    public Text medkitText;             // 医疗包数量文字
    public Text grenadeText;            // 手雷数量文字（4E）
    public Text killText;               // 击杀数文字（阶段5，右上角）
    public Image redVignetteImage;      // 径向渐变受伤晕影

    [Header("受伤反馈参数")]
    public float redFlashPeakAlpha = 0.4f;
    public float redFlashDuration = 0.35f;

    private PlayerIdentity _localPlayer;        // M0：本地玩家身份（注册表绑定，B1）
    private PlayerHealth _playerHealth;
    private WeaponManager _weaponManager;
    private PlayerInputHandler _inputHandler;

    private bool _bound;                        // M0：绑定幂等标记（防事件重复订阅）
    private Coroutine _redFlashCoroutine;

    private void Awake()
    {
        // M0：本地玩家经注册表绑定（替代 FindWithTag("Player") 单玩家假设，B1）。
        // Awake 阶段玩家可能尚未登记（PlayerIdentity.OnEnable 的先后顺序不保证），Start 再试一次兜底
        TryBindLocalPlayer();

        // 初始隐藏受伤晕影
        if (redVignetteImage != null)
        {
            var c = redVignetteImage.color;
            c.a = 0f;
            redVignetteImage.color = c;
        }
    }

    /// <summary>
    /// M0：绑定本地玩家（单机=注册表首个玩家；M1 联机后改为 IsOwner 判定）。
    /// 幂等：找到玩家即置 _bound，后续调用直接返回，防事件重复订阅
    /// </summary>
    private void TryBindLocalPlayer()
    {
        if (_bound) return;

        var registry = PlayerRegistry.Instance;
        if (registry == null) return;

        // M1：只绑本地玩家（联机后注册表里还有远程玩家的副本，取错会把 HUD 绑到别人身上）
        var player = registry.LocalPlayer;
        if (player == null) return;
        _bound = true;

        _localPlayer = player;
        _playerHealth = player.Health;
        _weaponManager = player.GetComponent<WeaponManager>();
        _inputHandler = player.GetComponent<PlayerInputHandler>();

        if (_playerHealth != null)
        {
            _playerHealth.OnHealthChanged += UpdateHealthBar;
            _playerHealth.OnDamaged += OnPlayerDamaged;
            _playerHealth.OnMedkitChanged += UpdateMedkitDisplay;
        }
        if (_weaponManager != null)
        {
            _weaponManager.OnAmmoChanged += UpdateAmmoDisplay;
            _weaponManager.OnReserveAmmoChanged += UpdateReserveDisplay;
        }

        // M1：绑定可能晚于 Start（玩家运行时生成），这里补一次初值，避免 HUD 停在默认值
        if (_playerHealth != null)
        {
            UpdateHealthBar(_playerHealth.CurrentHealth, _playerHealth.maxHealth);
            UpdateMedkitDisplay(_playerHealth.MedkitCount);
        }
        if (_weaponManager != null)
        {
            UpdateAmmoDisplay(_weaponManager.GetCurrentAmmo(), _weaponManager.GetMaxAmmo());
            UpdateReserveDisplay(_weaponManager.GetReserveAmmo());
        }
        var thrower = _localPlayer.GetComponent<GrenadeThrower>();
        if (thrower != null)
            UpdateGrenadeDisplay(thrower.GrenadeCount);
    }

    /// <summary>M1：本地玩家丢失（断线/重开）时解绑，允许重新绑定新实例</summary>
    private void ResetBinding()
    {
        if (_playerHealth != null)
        {
            _playerHealth.OnHealthChanged -= UpdateHealthBar;
            _playerHealth.OnDamaged -= OnPlayerDamaged;
            _playerHealth.OnMedkitChanged -= UpdateMedkitDisplay;
        }
        if (_weaponManager != null)
        {
            _weaponManager.OnAmmoChanged -= UpdateAmmoDisplay;
            _weaponManager.OnReserveAmmoChanged -= UpdateReserveDisplay;
        }
        _localPlayer = null;
        _playerHealth = null;
        _weaponManager = null;
        _inputHandler = null;
        _bound = false;
    }

    private void Start()
    {
        // M0：Awake 时玩家未登记则在此兜底绑定（Start 时所有 OnEnable 必然已跑完）
        TryBindLocalPlayer();

        // 初始化血量显示
        if (_playerHealth != null)
            UpdateHealthBar(_playerHealth.CurrentHealth, _playerHealth.maxHealth);

        // 初始化弹药显示
        int maxAmmo = _weaponManager != null ? _weaponManager.GetMaxAmmo() : 0;
        UpdateAmmoDisplay(maxAmmo > 0 ? _weaponManager.GetCurrentAmmo() : 30, maxAmmo > 0 ? maxAmmo : 30);

        // 初始化医疗包显示
        if (_playerHealth != null)
            UpdateMedkitDisplay(_playerHealth.MedkitCount);

        // 初始化手雷显示（Start 晚于 GrenadeThrower 的初始广播，这里主动拉一次）
        var thrower = _localPlayer != null ? _localPlayer.GetComponent<GrenadeThrower>() : null;
        if (thrower != null)
            UpdateGrenadeDisplay(thrower.GrenadeCount);

        // 初始化击杀显示（Start 主动拉取，防错过初始广播——4E 手雷计数同模式）
        if (GameManager.Instance != null)
            UpdateKillDisplay(GameManager.Instance.KillCount);

        StartCoroutine(SyncAmmoAfterWeaponReady());
    }

    private void Update()
    {
        // M1：玩家改为运行时网络生成，Awake/Start 时可能还不存在——未绑定时每帧重试（绑定后只看布尔值，开销可忽略）；
        // 已绑定的玩家被销毁（断线/重生）时解绑重绑
        if (_bound && _localPlayer == null)
            ResetBinding();
        if (!_bound)
            TryBindLocalPlayer();

        // 兜底刷新血条
        if (_playerHealth != null && Time.frameCount % 12 == 0)
            UpdateHealthBar(_playerHealth.CurrentHealth, _playerHealth.maxHealth);

        // 检测治疗按键
        if (_inputHandler != null && _inputHandler.IsHealPressed())
        {
            _playerHealth?.TryHeal();
        }
    }

    private void OnEnable()
    {
        // 手雷数量走全局事件总线（GrenadeThrower 广播）
        GameEvents.OnGrenadeCountChanged += UpdateGrenadeDisplay;
        // 击杀数走全局事件总线（阶段5：GameManager 累加后广播）
        GameEvents.OnKillCountChanged += UpdateKillDisplay;
    }

    private void OnDisable()
    {
        GameEvents.OnGrenadeCountChanged -= UpdateGrenadeDisplay;
        GameEvents.OnKillCountChanged -= UpdateKillDisplay;
    }

    private void OnDestroy()
    {
        if (_playerHealth != null)
        {
            _playerHealth.OnHealthChanged -= UpdateHealthBar;
            _playerHealth.OnDamaged -= OnPlayerDamaged;
            _playerHealth.OnMedkitChanged -= UpdateMedkitDisplay;
        }
        if (_weaponManager != null)
        {
            _weaponManager.OnAmmoChanged -= UpdateAmmoDisplay;
            _weaponManager.OnReserveAmmoChanged -= UpdateReserveDisplay;
        }
    }

    private IEnumerator SyncAmmoAfterWeaponReady()
    {
        yield return null;
        if (_weaponManager != null)
            UpdateAmmoDisplay(_weaponManager.GetCurrentAmmo(), _weaponManager.GetMaxAmmo());
    }

    // ===== 血条 =====
    private void UpdateHealthBar(float current, float max)
    {
        if (healthSlider == null) return;
        healthSlider.maxValue = max;
        healthSlider.value = current;
    }

    // ===== 受伤红屏反馈 =====
    private void OnPlayerDamaged(float damage)
    {
        if (redVignetteImage == null) return;

        if (_redFlashCoroutine != null)
            StopCoroutine(_redFlashCoroutine);
        _redFlashCoroutine = StartCoroutine(RedFlashRoutine());
    }

    private IEnumerator RedFlashRoutine()
    {
        // 瞬间红色峰值
        SetVignetteAlpha(redFlashPeakAlpha);

        // 渐变消失
        float elapsed = 0f;
        while (elapsed < redFlashDuration)
        {
            elapsed += Time.deltaTime;
            SetVignetteAlpha(Mathf.Lerp(redFlashPeakAlpha, 0f, elapsed / redFlashDuration));
            yield return null;
        }
        SetVignetteAlpha(0f);
    }

    // 对晕影 Image 应用透明度
    private void SetVignetteAlpha(float alpha)
    {
        if (redVignetteImage == null) return;
        var c = redVignetteImage.color;
        c.a = alpha;
        redVignetteImage.color = c;
    }

    // ===== 弹药显示 =====
    private void UpdateAmmoDisplay(int current, int max)
    {
        if (ammoText == null) return;
        int reserve = _weaponManager != null ? _weaponManager.GetReserveAmmo() : 0;
        ammoText.text = $"弹药: {current} / {reserve}";
    }

    private void UpdateReserveDisplay(int reserve)
    {
        if (ammoText == null) return;
        int current = _weaponManager != null ? _weaponManager.GetCurrentAmmo() : 0;
        ammoText.text = $"弹药: {current} / {reserve}";
    }

    // ===== 医疗包显示 =====
    private void UpdateMedkitDisplay(int count)
    {
        if (medkitText != null)
            medkitText.text = $"医疗包: {count}";
    }

    // ===== 手雷显示（4E） =====
    private void UpdateGrenadeDisplay(int count)
    {
        if (grenadeText != null)
            grenadeText.text = $"手雷: {count}";
    }

    // ===== 击杀显示（阶段5） =====
    private void UpdateKillDisplay(int count)
    {
        if (killText != null)
            killText.text = $"击杀: {count}";
    }
}
