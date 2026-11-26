using System.Collections;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// 联机大厅面板（联机 M4）：主菜单里的 Host / Join 入口，替换 M1 的游戏内 F8 调试面板。
/// 【为什么用代码建 UI】主菜单的 uGUI 层级是手工摆的，改成"大厅"要重排整棵 UI 树；
/// 用代码在现有 Canvas 下挂一个面板可以零场景改动、且 Host/Join/端口/LAN 的参数一目了然。
/// 【安全】监听地址仍由 NetworkSessionManager 决定：默认 127.0.0.1，只有勾 LAN 才绑 0.0.0.0。
/// </summary>
public class LobbyPanel : MonoBehaviour
{
    private CanvasGroup _group;
    private InputField _ipField;
    private InputField _portField;
    private Toggle _lanToggle;
    private Text _status;
    private bool _loading;

    /// <summary>在现有 Canvas 下创建大厅面板（幂等）</summary>
    public static LobbyPanel Create(Transform canvasRoot)
    {
        var existing = FindObjectOfType<LobbyPanel>(true);   // 含未激活（面板 Hide 后是 inactive）
        if (existing != null) return existing;
        if (canvasRoot == null) return null;

        var go = new GameObject("LobbyPanel", typeof(RectTransform), typeof(CanvasGroup));
        go.transform.SetParent(canvasRoot, false);
        var panel = go.AddComponent<LobbyPanel>();
        panel.Build();
        panel.Hide();
        return panel;
    }

    private void Build()
    {
        var rt = (RectTransform)transform;
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;

        _group = GetComponent<CanvasGroup>();

        // 半透明背景（挡住主菜单点击）
        var bg = NewImage(transform, "Bg", new Color(0.043f, 0.055f, 0.071f, 0.94f));
        Stretch(bg.rectTransform);

        var panel = NewImage(transform, "Card", new Color(0.094f, 0.118f, 0.145f, 1f));
        panel.rectTransform.anchorMin = new Vector2(0.5f, 0.5f);
        panel.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
        panel.rectTransform.pivot = new Vector2(0.5f, 0.5f);
        panel.rectTransform.sizeDelta = new Vector2(560f, 420f);

        var accent = NewImage(panel.transform, "Accent", new Color(0.35f, 0.75f, 1f, 1f));
        accent.rectTransform.anchorMin = new Vector2(0f, 1f);
        accent.rectTransform.anchorMax = new Vector2(1f, 1f);
        accent.rectTransform.pivot = new Vector2(0.5f, 1f);
        accent.rectTransform.offsetMin = new Vector2(0f, -4f);
        accent.rectTransform.offsetMax = new Vector2(0f, 0f);
        accent.rectTransform.anchoredPosition = Vector2.zero;
        accent.rectTransform.sizeDelta = new Vector2(0f, 4f);

        var title = NewText(panel.transform, "Title", "多人联机", 30, TextAnchor.MiddleCenter);
        Anchor(title.rectTransform, new Vector2(0.5f, 1f), new Vector2(0f, -50f), new Vector2(460f, 44f));

        var tip = NewText(panel.transform, "Tip", "创建房间 = 本机作为主机（Listen Server）；加入 = 填主机 IP", 16, TextAnchor.MiddleCenter);
        tip.color = new Color(0.7f, 0.75f, 0.8f);
        Anchor(tip.rectTransform, new Vector2(0.5f, 1f), new Vector2(0f, -92f), new Vector2(500f, 24f));

        // IP
        var ipLabel = NewText(panel.transform, "IpLabel", "主机 IP", 18, TextAnchor.MiddleLeft);
        Anchor(ipLabel.rectTransform, new Vector2(0f, 1f), new Vector2(60f, -140f), new Vector2(96f, 32f));
        _ipField = NewInput(panel.transform, "IpField", "127.0.0.1");
        Anchor(_ipField.GetComponent<RectTransform>(), new Vector2(0f, 1f), new Vector2(168f, -140f), new Vector2(320f, 36f));

        // Port
        var portLabel = NewText(panel.transform, "PortLabel", "端口", 18, TextAnchor.MiddleLeft);
        Anchor(portLabel.rectTransform, new Vector2(0f, 1f), new Vector2(60f, -192f), new Vector2(96f, 32f));
        _portField = NewInput(panel.transform, "PortField", "7777");
        _portField.contentType = InputField.ContentType.IntegerNumber;
        Anchor(_portField.GetComponent<RectTransform>(), new Vector2(0f, 1f), new Vector2(168f, -192f), new Vector2(140f, 36f));

        // LAN
        _lanToggle = NewToggle(panel.transform, "LanToggle", "局域网模式（监听 0.0.0.0，仅自家局域网）");
        Anchor(_lanToggle.GetComponent<RectTransform>(), new Vector2(0f, 1f), new Vector2(60f, -244f), new Vector2(440f, 32f));

        // 按钮
        var hostBtn = NewButton(panel.transform, "HostBtn", "创建房间");
        Anchor(hostBtn.GetComponent<RectTransform>(), new Vector2(0f, 0f), new Vector2(60f, 96f), new Vector2(210f, 52f));
        hostBtn.onClick.AddListener(() => StartSession(LobbyIntent.Mode.Host));

        var joinBtn = NewButton(panel.transform, "JoinBtn", "加入房间");
        Anchor(joinBtn.GetComponent<RectTransform>(), new Vector2(0f, 0f), new Vector2(290f, 96f), new Vector2(210f, 52f));
        joinBtn.onClick.AddListener(() => StartSession(LobbyIntent.Mode.Join));

        var backBtn = NewButton(panel.transform, "BackBtn", "返回");
        Anchor(backBtn.GetComponent<RectTransform>(), new Vector2(0f, 0f), new Vector2(60f, 30f), new Vector2(120f, 40f));
        backBtn.onClick.AddListener(Hide);

        var footer = NewText(panel.transform, "Footer",
            "安全基线：默认只监听 127.0.0.1（同机测试）；勾选局域网后监听 0.0.0.0，仅同一局域网可达。", 14, TextAnchor.MiddleCenter);
        footer.color = new Color(0.55f, 0.62f, 0.68f);
        Anchor(footer.rectTransform, new Vector2(0.5f, 0f), new Vector2(0f, 6f), new Vector2(520f, 20f));

        _status = NewText(panel.transform, "Status", "", 16, TextAnchor.MiddleCenter);
        _status.color = new Color(1f, 0.85f, 0.4f);
        Anchor(_status.rectTransform, new Vector2(0.5f, 0f), new Vector2(0f, 150f), new Vector2(480f, 24f));
    }

    public void Show()
    {
        _loading = false;
        if (_status != null) _status.text = "";
        gameObject.SetActive(true);
        if (_group != null) { _group.alpha = 1f; _group.interactable = true; _group.blocksRaycasts = true; }
        // 主菜单里没有锁定鼠标的玩家，直接放开
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    public void Hide()
    {
        if (_group != null) { _group.alpha = 0f; _group.interactable = false; _group.blocksRaycasts = false; }
        gameObject.SetActive(false);
    }

    private void StartSession(LobbyIntent.Mode mode)
    {
        if (_loading) return;

        string ip = _ipField != null ? _ipField.text : "127.0.0.1";
        ushort port = 7777;
        if (_portField != null && !ushort.TryParse(_portField.text, out port)) port = 7777;
        bool lan = _lanToggle != null && _lanToggle.isOn;

        if (mode == LobbyIntent.Mode.Join && !IsPlausibleAddress(ip))
        {
            if (_status != null) _status.text = "请输入有效的主机 IP（如 192.168.1.10）";
            return;
        }

        LobbyIntent.Set(mode, ip, port, lan);
        _loading = true;
        if (_status != null) _status.text = mode == LobbyIntent.Mode.Host ? "正在创建房间…" : "正在连接 " + ip + "…";
        StartCoroutine(LoadGameScene());
    }

    private static bool IsPlausibleAddress(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        if (ip == "localhost") return true;
        return System.Net.IPAddress.TryParse(ip.Trim(), out _);
    }

    private IEnumerator LoadGameScene()
    {
        GameSettings.ReloadForNextSession();   // 会话边界（坑 85）
        var op = SceneManager.LoadSceneAsync("SampleScene");
        while (op != null && !op.isDone)
            yield return null;
    }

    // ===== uGUI 构造辅助 =====

    private static Image NewImage(Transform parent, string name, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.color = color;
        return img;
    }

    private static Text NewText(Transform parent, string name, string content, int size, TextAnchor anchor)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Text));
        go.transform.SetParent(parent, false);
        var t = go.GetComponent<Text>();
        t.text = content;
        t.font = BuiltinFont();
        t.fontSize = size;
        t.alignment = anchor;
        t.color = Color.white;
        t.horizontalOverflow = HorizontalWrapMode.Overflow;
        t.verticalOverflow = VerticalWrapMode.Overflow;
        return t;
    }

    private static InputField NewInput(Transform parent, string name, string placeholderText)
    {
        var bg = NewImage(parent, name, new Color(0.16f, 0.2f, 0.24f, 1f));
        var field = bg.gameObject.AddComponent<InputField>();

        var text = NewText(bg.transform, "Text", "", 18, TextAnchor.MiddleLeft);
        Stretch(text.rectTransform, 10f, 6f);
        text.supportRichText = false;

        var placeholder = NewText(bg.transform, "Placeholder", placeholderText, 18, TextAnchor.MiddleLeft);
        Stretch(placeholder.rectTransform, 10f, 6f);
        placeholder.color = new Color(0.6f, 0.65f, 0.7f);

        field.textComponent = text;
        field.placeholder = placeholder;
        field.targetGraphic = bg;
        field.text = placeholderText == "7777" ? "7777" : "127.0.0.1";
        return field;
    }

    private static Toggle NewToggle(Transform parent, string name, string label)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Toggle));
        go.transform.SetParent(parent, false);

        var box = NewImage(go.transform, "Box", new Color(0.16f, 0.2f, 0.24f, 1f));
        Anchor(box.rectTransform, new Vector2(0f, 0.5f), new Vector2(8f, 0f), new Vector2(22f, 22f));

        var check = NewImage(box.transform, "Check", new Color(0.35f, 0.75f, 1f, 1f));
        Stretch(check.rectTransform, 4f, 4f);

        var text = NewText(go.transform, "Label", label, 16, TextAnchor.MiddleLeft);
        Anchor(text.rectTransform, new Vector2(0f, 0.5f), new Vector2(40f, 0f), new Vector2(400f, 24f));

        var toggle = go.GetComponent<Toggle>();
        toggle.targetGraphic = box;
        toggle.graphic = check;
        toggle.isOn = false;
        return toggle;
    }

    private static Button NewButton(Transform parent, string name, string label)
    {
        var img = NewImage(parent, name, new Color(0.2f, 0.45f, 0.7f, 1f));
        var btn = img.gameObject.AddComponent<Button>();
        btn.targetGraphic = img;

        var text = NewText(img.transform, "Text", label, 20, TextAnchor.MiddleCenter);
        Stretch(text.rectTransform);
        return btn;
    }

    private static Font BuiltinFont()
    {
        // Unity 2022.3 默认运行时字体（旧版 Arial.ttf 已移除）
        return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
    }

    private static void Stretch(RectTransform rt, float padX = 0f, float padY = 0f)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(padX, padY);
        rt.offsetMax = new Vector2(-padX, -padY);
    }

    /// <summary>以某个锚点为基准放置（anchor 与 pivot 同点）</summary>
    private static void Anchor(RectTransform rt, Vector2 anchor, Vector2 anchoredPos, Vector2 size)
    {
        rt.anchorMin = anchor;
        rt.anchorMax = anchor;
        rt.pivot = anchor;
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = size;
    }
}
