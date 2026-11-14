using UnityEngine;
using Unity.Cinemachine;

/// <summary>
/// ADS 瞄准控制器：管理右键瞄准时的 FOV 变化、武器贴枪、移动减速
/// 挂载在 Player 上
/// </summary>
public class PlayerADSController : MonoBehaviour
{
    [Header("ADS 参数")]
    public float defaultFOV = 55f;
    public float adsFOV = 40f;
    public float adsTransitionSpeed = 10f;
    public float adsMoveSpeedMultiplier = 0.5f;     // ADS时移速倍率

    [Header("相机引用（场景中拖入 TPSCamera，F4：替代字符串查找）")]
    [SerializeField] private CinemachineCamera tpsCamera;

    [Header("武器挂点引用（场景中拖入 WeaponHolder；实际挂在 hand_R 骨骼下，直接子级查找会落空）")]
    [SerializeField] private Transform weaponHolder;

    [Header("武器贴枪偏移（相对挂点默认位置的偏移量）")]
    public Vector3 adsPositionOffset = new Vector3(-0.12f, 0.45f, 0.15f); // 抬至眼线并对齐屏幕中线
    public Vector3 adsRotationOffset = Vector3.zero;

    private CinemachineCamera _cinemachineCamera;
    private PlayerInputHandler _inputHandler;
    private PlayerController _playerController;
    private Transform _weaponHolder;
    private Vector3 _defaultWeaponPosition;
    private Quaternion _defaultWeaponRotation;

    private float _adsProgress;                      // 0=腰射, 1=完全ADS
    private Animator _animator;                       // 角色 Animator（驱动 IsAiming 参数）

    /// <summary>是否处于 ADS 状态（进度过半）</summary>
    public bool IsADS => _adsProgress > 0.5f;

    /// <summary>ADS 过渡进度 0~1</summary>
    public float ADSProgress => _adsProgress;

    private void Start()
    {
        _inputHandler = GetComponent<PlayerInputHandler>();
        _playerController = GetComponent<PlayerController>();

        // 使用序列化引用（F4）；未赋值时兜底按名称查找一次并警告
        if (tpsCamera == null)
        {
            var found = GameObject.Find("TPSCamera");
            if (found != null)
                tpsCamera = found.GetComponent<CinemachineCamera>();
            if (tpsCamera == null)
                Debug.LogWarning("PlayerADSController 未拖入 TPSCamera 引用，ADS 的 FOV 过渡不生效", this);
        }
        _cinemachineCamera = tpsCamera;

        // 应用主菜单设置的 FOV
        GameSettings.ApplyAll();
        defaultFOV = GameSettings.FOV;
        if (_cinemachineCamera != null)
            _cinemachineCamera.Lens.FieldOfView = defaultFOV;

        _animator = GetComponentInChildren<Animator>();

        // 缓存武器挂点默认位置（序列化引用优先；兜底递归查找——WeaponHolder 在 hand_R 骨骼下，
        // transform.Find 只查直接子级会静默落空，导致 ADS 贴枪整体失效）
        if (weaponHolder != null)
        {
            _weaponHolder = weaponHolder;
        }
        else
        {
            foreach (var t in GetComponentsInChildren<Transform>(true))
            {
                if (t.name == "WeaponHolder") { _weaponHolder = t; break; }
            }
            if (_weaponHolder == null)
                Debug.LogWarning("PlayerADSController 未找到 WeaponHolder（请拖入 weaponHolder 引用），ADS 贴枪不生效", this);
        }
        if (_weaponHolder != null)
        {
            _defaultWeaponPosition = _weaponHolder.localPosition;
            _defaultWeaponRotation = _weaponHolder.localRotation;
        }
    }

    private void OnEnable()
    {
        // 设置变更跟随（暂停菜单里改 FOV 立即生效）；放 OnEnable 是因为暂停会禁用本脚本
        GameSettings.OnChanged -= ApplyFOVSetting;
        GameSettings.OnChanged += ApplyFOVSetting;
    }

    private void OnDisable()
    {
        GameSettings.OnChanged -= ApplyFOVSetting;
    }

    /// <summary>设置变更回调：更新基准 FOV（Update 每帧按 defaultFOV 重算镜头 FOV，无需额外刷新）</summary>
    private void ApplyFOVSetting()
    {
        defaultFOV = GameSettings.FOV;
    }

    private void Update()
    {
        if (_playerController == null || _inputHandler == null) return;
        if (_playerController.CurrentHealth <= 0f) return;

        bool wantADS = _inputHandler.IsAimHeld();
        float target = wantADS ? 1f : 0f;
        _adsProgress = Mathf.MoveTowards(_adsProgress, target, adsTransitionSpeed * Time.deltaTime);

        // 平滑过渡 FOV
        if (_cinemachineCamera != null)
        {
            _cinemachineCamera.Lens.FieldOfView = Mathf.Lerp(defaultFOV, adsFOV, _adsProgress);
        }

        // 武器贴枪：ADS 时武器从默认挂点向屏幕中线/眼线偏移
        if (_weaponHolder != null)
        {
            Vector3 adsTarget = _defaultWeaponPosition + adsPositionOffset;
            Quaternion adsRotTarget = _defaultWeaponRotation * Quaternion.Euler(adsRotationOffset);
            _weaponHolder.localPosition = Vector3.Lerp(_defaultWeaponPosition, adsTarget, _adsProgress);
            _weaponHolder.localRotation = Quaternion.Slerp(_defaultWeaponRotation, adsRotTarget, _adsProgress);
        }

        // 驱动瞄准动画状态（Aiming 层，IsAiming 参数）
        if (_animator != null)
            _animator.SetBool("IsAiming", _adsProgress > 0.5f);
    }
}
