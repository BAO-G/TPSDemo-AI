using System;
using UnityEngine;

/// <summary>
/// 游戏设置统一读写：缓存 + PlayerPrefs 双写，并在变更后广播 <see cref="OnChanged"/>
/// 在游戏场景 Awake/Start 时调用 ApplyAll() 应用；会话边界调用 ReloadForNextSession() 重读
///
/// 【历史问题（坑 85）】旧实现只有「一次性填充」缓存：Load() 用 _loaded 守卫只读一次，
/// 且 UI 滑块直接写 PlayerPrefs、不更新缓存、不通知消费者，导致
/// ① 暂停菜单改灵敏度/FOV/SFX 不生效；② 回主菜单改完再进游戏仍是旧值。
/// 现在写入统一走 SetXxx（缓存 + PlayerPrefs + 事件广播），场景边界重置 _loaded。
/// </summary>
public static class GameSettings
{
    // 与 MainMenuController 相同的键
    public const string KeySensitivity = "Settings.Sensitivity";
    public const string KeyMasterVolume = "Settings.MasterVolume";
    public const string KeySFXVolume = "Settings.SFXVolume";
    public const string KeyFOV = "Settings.FOV";
    public const string KeyAutoShoot = "Settings.AutoShoot";

    public static float Sensitivity { get; private set; } = 2f;
    public static float MasterVolume { get; private set; } = 0.8f;
    public static float SFXVolume { get; private set; } = 1f;
    public static float FOV { get; private set; } = 75f;
    public static bool AutoShoot { get; private set; }

    private static bool _loaded;

    /// <summary>
    /// 任意设置写入后广播：消费者订阅它来重新应用运行时值。
    /// 纪律：订阅方必须在 OnDisable/OnDestroy 退订，否则场景重载后留下僵尸委托（同 GameEvents）。
    /// </summary>
    public static event Action OnChanged;

    /// <summary>读取全部设置（每个会话只读一次，之后走缓存）</summary>
    public static void Load()
    {
        if (_loaded) return;
        Sensitivity = PlayerPrefs.GetFloat(KeySensitivity, 2f);
        MasterVolume = PlayerPrefs.GetFloat(KeyMasterVolume, 0.8f);
        SFXVolume = PlayerPrefs.GetFloat(KeySFXVolume, 1f);
        FOV = PlayerPrefs.GetFloat(KeyFOV, 75f);
        AutoShoot = PlayerPrefs.GetInt(KeyAutoShoot, 0) == 1;
        _loaded = true;
    }

    /// <summary>应用全部设置到运行时</summary>
    public static void ApplyAll()
    {
        Load();
        AudioListener.volume = MasterVolume;
    }

    /// <summary>
    /// 会话边界重置：丢弃缓存并立即重读 PlayerPrefs。
    /// 调用点＝场景切换处（主菜单→游戏、游戏→主菜单、重玩），保证新一局拿到最新设置。
    /// </summary>
    public static void ReloadForNextSession()
    {
        _loaded = false;
        Load();
    }

    /// <summary>写入鼠标灵敏度（缓存 + PlayerPrefs 双写）</summary>
    public static void SetSensitivity(float value)
    {
        Sensitivity = value;
        PlayerPrefs.SetFloat(KeySensitivity, value);
        NotifyChanged();
    }

    /// <summary>写入 FOV（缓存 + PlayerPrefs 双写）</summary>
    public static void SetFOV(float value)
    {
        FOV = value;
        PlayerPrefs.SetFloat(KeyFOV, value);
        NotifyChanged();
    }

    /// <summary>写入音效音量（缓存 + PlayerPrefs 双写）</summary>
    public static void SetSFXVolume(float value)
    {
        SFXVolume = value;
        PlayerPrefs.SetFloat(KeySFXVolume, value);
        NotifyChanged();
    }

    /// <summary>写入主音量（缓存 + PlayerPrefs 双写 + 立即应用全局音量）</summary>
    public static void SetMasterVolume(float value)
    {
        MasterVolume = value;
        PlayerPrefs.SetFloat(KeyMasterVolume, value);
        AudioListener.volume = value;   // 主音量由 AudioListener 统一承担，无需消费者订阅
        NotifyChanged();
    }

    /// <summary>写入自动射击开关（暂停菜单/主菜单共用）</summary>
    public static void SetAutoShoot(bool value)
    {
        AutoShoot = value;
        PlayerPrefs.SetInt(KeyAutoShoot, value ? 1 : 0);
        NotifyChanged();
    }

    private static void NotifyChanged() => OnChanged?.Invoke();
}
