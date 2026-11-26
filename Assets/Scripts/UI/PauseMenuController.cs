using UnityEngine;
using UnityEngine.UI;
using UnityEngine.InputSystem;
using DG.Tweening;

/// <summary>
/// 暂停菜单（纯 UI）：Tab 键切换暂停/继续
/// 功能：继续游戏、设置（灵敏度/FOV/音量/自动射击）、返回主菜单
/// timeScale/脚本禁用/场景加载职责已迁移 GameManager（阶段5），本类只管面板切换与设置控件
/// </summary>
public class PauseMenuController : MonoBehaviour
{
    [Header("面板")]
    public CanvasGroup pausePanel;
    public CanvasGroup settingsPanel;

    [Header("暂停菜单按钮")]
    public Button resumeButton;
    public Button settingsButton;
    public Button mainMenuButton;

    [Header("设置控件")]
    public Slider sensitivitySlider;
    public Slider masterVolumeSlider;
    public Slider sfxVolumeSlider;
    public Slider fovSlider;
    public Toggle autoShootToggle;   // F2：与主菜单对称的自动射击开关
    public Button backButton;

    private bool _inSettings;
    private PlayerInputHandler _input;    // M0：本地玩家输入缓存（替代每帧 FindAnyObjectByType，B1）

    private void Start()
    {
        BindEvents();
        SetupSliderFills();
    }

    private void Update()
    {
        // 结算状态（GameOver/Victory）下 Tab 不再响应暂停
        if (GameManager.Instance != null
            && (GameManager.Instance.State == GameManager.GameState.GameOver
                || GameManager.Instance.State == GameManager.GameState.Victory))
            return;

        // Tab 键切换（设置面板内按 Tab 返回暂停菜单）
        // M1：只认本地玩家（注册表里还有远程副本，其 PlayerInput 被禁用 → 取错会让暂停键失效）；
        // 本地玩家丢失（断线/重生）时清缓存重新解析；找不到输入器回退键盘直读
        var registry = PlayerRegistry.Instance;
        var local = registry != null ? registry.LocalPlayer : null;
        if (local == null)
        {
            _input = null;
        }
        else if (_input == null)
        {
            _input = local.GetComponent<PlayerInputHandler>();
        }
        bool pausePressed = _input != null ? _input.IsPausePressed()
            : (Keyboard.current != null && Keyboard.current.tabKey.wasPressedThisFrame);

        if (pausePressed)
        {
            if (_inSettings)
                CloseSettings();
            else if (GameManager.Instance != null && GameManager.Instance.State == GameManager.GameState.Paused)
                Resume();
            else
                Pause();
        }
    }

    private void BindEvents()
    {
        if (resumeButton != null)
            resumeButton.onClick.AddListener(Resume);
        if (settingsButton != null)
            settingsButton.onClick.AddListener(OpenSettings);
        if (mainMenuButton != null)
            mainMenuButton.onClick.AddListener(ReturnToMainMenu);
        if (backButton != null)
            backButton.onClick.AddListener(CloseSettings);

        // 写入统一走 GameSettings 双写方法（缓存 + PlayerPrefs + 广播），不再直接写 PlayerPrefs（坑 85）
        if (sensitivitySlider != null)
            sensitivitySlider.onValueChanged.AddListener(GameSettings.SetSensitivity);
        if (masterVolumeSlider != null)
            masterVolumeSlider.onValueChanged.AddListener(GameSettings.SetMasterVolume);
        if (sfxVolumeSlider != null)
            sfxVolumeSlider.onValueChanged.AddListener(GameSettings.SetSFXVolume);
        if (fovSlider != null)
            fovSlider.onValueChanged.AddListener(GameSettings.SetFOV);
        if (autoShootToggle != null)
            autoShootToggle.onValueChanged.AddListener(v => GameSettings.SetAutoShoot(v));
    }

    /// <summary>滑块填充手动控制（代码创建的 Slider 自动 Fill 不生效）</summary>
    private void SetupSliderFills()
    {
        if (sensitivitySlider != null) SetupSliderFill(sensitivitySlider);
        if (masterVolumeSlider != null) SetupSliderFill(masterVolumeSlider);
        if (sfxVolumeSlider != null) SetupSliderFill(sfxVolumeSlider);
        if (fovSlider != null) SetupSliderFill(fovSlider);
    }

    private void SetupSliderFill(Slider slider)
    {
        slider.onValueChanged.AddListener(_ => UpdateSliderFill(slider));
        UpdateSliderFill(slider);
    }

    private void UpdateSliderFill(Slider slider)
    {
        if (slider.fillRect != null)
        {
            slider.fillRect.anchorMin = new Vector2(0, 0);
            slider.fillRect.anchorMax = new Vector2(slider.normalizedValue, 1);
            slider.fillRect.anchoredPosition = Vector2.zero;
            slider.fillRect.sizeDelta = Vector2.zero;
            slider.fillRect.pivot = new Vector2(0, 0.5f);
        }
    }

    private void Pause()
    {
        // 状态守卫：非 Playing（GameOver/Victory/已 Paused）不响应，面板不得叠加在结算面板上
        if (GameManager.Instance == null || GameManager.Instance.State != GameManager.GameState.Playing) return;
        GameManager.Instance.Pause();

        // 暂停菜单显示（alpha 恢复为可见，使用不受 timeScale 影响的动画）
        pausePanel.gameObject.SetActive(true);
        pausePanel.alpha = 0f;
        pausePanel.interactable = true;
        pausePanel.blocksRaycasts = true;
        pausePanel.DOFade(1f, 0.2f).SetUpdate(true);

        // 加载当前设置值
        LoadSettings();
    }

    private void Resume()
    {
        if (GameManager.Instance == null || GameManager.Instance.State != GameManager.GameState.Paused) return;
        GameManager.Instance.Resume();

        pausePanel.gameObject.SetActive(false);
        settingsPanel.gameObject.SetActive(false);
        _inSettings = false;
    }

    private void OpenSettings()
    {
        _inSettings = true;
        pausePanel.gameObject.SetActive(false);
        settingsPanel.gameObject.SetActive(true);
        settingsPanel.alpha = 0f;
        settingsPanel.interactable = true;
        settingsPanel.blocksRaycasts = true;
        settingsPanel.DOFade(1f, 0.2f).SetUpdate(true);
        LoadSettings();
    }

    private void CloseSettings()
    {
        _inSettings = false;
        settingsPanel.gameObject.SetActive(false);
        pausePanel.gameObject.SetActive(true);
        pausePanel.alpha = 0f;
        pausePanel.interactable = true;
        pausePanel.blocksRaycasts = true;
        pausePanel.DOFade(1f, 0.2f).SetUpdate(true);
    }

    /// <summary>读取 PlayerPrefs 到设置控件</summary>
    private void LoadSettings()
    {
        if (sensitivitySlider != null)
            sensitivitySlider.value = PlayerPrefs.GetFloat("Settings.Sensitivity", 2f);
        if (masterVolumeSlider != null)
            masterVolumeSlider.value = PlayerPrefs.GetFloat("Settings.MasterVolume", 0.8f);
        if (sfxVolumeSlider != null)
            sfxVolumeSlider.value = PlayerPrefs.GetFloat("Settings.SFXVolume", 1f);
        if (fovSlider != null)
            fovSlider.value = PlayerPrefs.GetFloat("Settings.FOV", 75f);
        if (autoShootToggle != null)
            autoShootToggle.isOn = PlayerPrefs.GetInt("Settings.AutoShoot", 0) == 1;
    }

    private bool _leaving;

    private void ReturnToMainMenu()
    {
        if (_leaving) return;   // 审查 S13：连点会重复 Leave/加载
        _leaving = true;
        // M5：先优雅断开（发 Disconnect 消息，服务器立即判定掉线并落快照），再切场景。
        // 直接切场景/强杀进程会让服务器只能等 UTP 超时，且可能留下 socket 异常（M4 重连实证失败原因）。
        StartCoroutine(LeaveThenReturn());
    }

    private System.Collections.IEnumerator LeaveThenReturn()
    {
        if (NetworkSessionManager.Instance != null)
            NetworkSessionManager.Instance.LeaveSession();

        // 等两帧让 Disconnect 消息真正发出去（用非缩放时间，暂停中也能走完）
        yield return null;
        yield return null;

        if (GameManager.Instance != null)
            GameManager.Instance.ReturnToMenu();
    }
}
