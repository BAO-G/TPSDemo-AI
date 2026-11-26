using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// 战斗 HUD 叠加层（联机 M4）：倒地提示 + 救援提示 + 记分板。
/// 【为什么代码建 UI】场景 HUD 是手工摆的，新增面板要改 Prefab/场景层级；这里自建独立 Canvas（sortingOrder 900），
/// 不依赖场景 UI 结构，也不与 UIManager 的序列化引用冲突。
/// 【数据来源】全部读复制状态（PlayerCombatNetwork 的血量/倒地/击杀），因此主机与客户端显示一致。
/// </summary>
public class CombatOverlayUI : MonoBehaviour
{
    private static CombatOverlayUI _instance;

    private CanvasGroup _downedGroup;
    private Text _downedTitle;
    private Text _downedTimer;
    private Text _reviveHint;
    private CanvasGroup _scoreGroup;
    private RectTransform _scoreContent;
    private readonly List<Text> _scoreRows = new List<Text>();
    private readonly StringBuilder _sb = new StringBuilder();

    public static void EnsureExists()
    {
        if (_instance != null) return;
        var go = new GameObject("[CombatOverlayUI]");
        // 不 DontDestroyOnLoad：回主菜单时随游戏场景一起销毁，避免大厅里残留战斗 HUD
        _instance = go.AddComponent<CombatOverlayUI>();
        _instance.Build();
    }

    private void OnDestroy()
    {
        if (_instance == this) _instance = null;
    }

    private void Build()
    {
        var canvasGo = new GameObject("Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        canvasGo.transform.SetParent(transform, false);
        var canvas = canvasGo.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 900;
        var scaler = canvasGo.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        // ===== 倒地提示 =====
        var downed = NewPanel(canvasGo.transform, "Downed", new Color(0.35f, 0.02f, 0.02f, 0.45f));
        Stretch(downed.rectTransform);
        _downedGroup = downed.gameObject.AddComponent<CanvasGroup>();

        _downedTitle = NewText(downed.transform, "Title", "你已倒地", 56, TextAnchor.MiddleCenter);
        Anchor(_downedTitle.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, 60f), new Vector2(800f, 80f));
        _downedTitle.color = new Color(1f, 0.85f, 0.85f);

        _downedTimer = NewText(downed.transform, "Timer", "", 30, TextAnchor.MiddleCenter);
        Anchor(_downedTimer.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, -10f), new Vector2(800f, 48f));

        var hint = NewText(downed.transform, "Hint", "等待队友救援（靠近你按住 F）", 22, TextAnchor.MiddleCenter);
        Anchor(hint.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0f, -70f), new Vector2(900f, 40f));
        hint.color = new Color(0.85f, 0.85f, 0.85f);

        SetGroup(_downedGroup, false);

        // ===== 救援提示 =====
        _reviveHint = NewText(canvasGo.transform, "ReviveHint", "按住 F 救援队友", 26, TextAnchor.MiddleCenter);
        Anchor(_reviveHint.rectTransform, new Vector2(0.5f, 0f), new Vector2(0f, 180f), new Vector2(600f, 44f));
        _reviveHint.color = new Color(0.5f, 1f, 0.7f);
        _reviveHint.gameObject.SetActive(false);

        // ===== 记分板 =====
        var score = NewPanel(canvasGo.transform, "Scoreboard", new Color(0.043f, 0.055f, 0.071f, 0.93f));
        score.rectTransform.anchorMin = new Vector2(0.5f, 0.5f);
        score.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
        score.rectTransform.pivot = new Vector2(0.5f, 0.5f);
        score.rectTransform.sizeDelta = new Vector2(760f, 460f);
        _scoreGroup = score.gameObject.AddComponent<CanvasGroup>();

        var title = NewText(score.transform, "Title", "记分板（按住 M 查看）", 26, TextAnchor.MiddleCenter);
        Anchor(title.rectTransform, new Vector2(0.5f, 1f), new Vector2(0f, -40f), new Vector2(700f, 40f));

        var header = NewText(score.transform, "Header", "玩家            血量    状态      击杀", 20, TextAnchor.MiddleLeft);
        Anchor(header.rectTransform, new Vector2(0f, 1f), new Vector2(48f, -84f), new Vector2(660f, 28f));
        header.color = new Color(0.35f, 0.75f, 1f);   // 与大堂/主 HUD 同一强调色

        var content = new GameObject("Content", typeof(RectTransform));
        content.transform.SetParent(score.transform, false);
        _scoreContent = content.GetComponent<RectTransform>();
        _scoreContent.anchorMin = new Vector2(0f, 1f);
        _scoreContent.anchorMax = new Vector2(1f, 1f);
        _scoreContent.pivot = new Vector2(0.5f, 1f);
        _scoreContent.anchoredPosition = new Vector2(0f, -110f);
        _scoreContent.sizeDelta = new Vector2(-96f, 320f);

        SetGroup(_scoreGroup, false);
    }

    private void Update()
    {
        var registry = PlayerRegistry.Instance;
        var local = registry != null ? registry.LocalPlayer : null;
        var combat = local != null ? local.Combat : null;

        bool downed = combat != null && combat.IsDowned && !combat.IsDead;
        bool dead = combat != null && combat.IsDead;
        SetGroup(_downedGroup, downed || dead);
        if (downed)
            _downedTimer.text = "阵亡倒计时 " + Mathf.CeilToInt(combat.BleedOutRemaining) + " 秒";
        else if (dead)
            _downedTimer.text = "你已阵亡 —— 观战队友，等待本局结束";

        bool canRevive = combat != null && !combat.IsDead && !combat.IsDowned && combat.ReviveTarget != null;
        if (_reviveHint.gameObject.activeSelf != canRevive)
            _reviveHint.gameObject.SetActive(canRevive);

#if ENABLE_INPUT_SYSTEM
        bool showScore = Keyboard.current != null && Keyboard.current.mKey.isPressed;
#else
        bool showScore = Input.GetKey(KeyCode.M);
#endif
        SetGroup(_scoreGroup, showScore);
        if (showScore) RefreshScoreboard(registry);
    }

    private void RefreshScoreboard(PlayerRegistry registry)
    {
        if (registry == null) { SetRows(0); return; }

        int used = 0;
        foreach (var player in registry.Players)
        {
            if (player == null) continue;
            var combat = player.Combat;
            if (player != null && used >= _scoreRows.Count) CreateRow(used);

            _sb.Clear();
            _sb.Append(player.name.Replace("(Clone)", ""));
            if (player.IsLocalPlayer) _sb.Append("（我）");
            _sb.Append("        ");
            _sb.Append(combat != null ? combat.Health.ToString("F0") : "-");
            _sb.Append("        ");
            _sb.Append(combat == null ? "-" : combat.IsDead ? "阵亡" : combat.IsDowned ? "倒地" : "存活");
            _sb.Append("        ");
            _sb.Append(combat != null ? combat.Kills.ToString() : "-");

            _scoreRows[used].text = _sb.ToString();
            _scoreRows[used].gameObject.SetActive(true);
            used++;
        }
        SetRows(used);
    }

    private void SetRows(int used)
    {
        for (int i = used; i < _scoreRows.Count; i++)
            _scoreRows[i].gameObject.SetActive(false);
    }

    private void CreateRow(int index)
    {
        var row = NewText(_scoreContent, "Row" + index, "", 20, TextAnchor.MiddleLeft);
        row.rectTransform.anchorMin = new Vector2(0f, 1f);
        row.rectTransform.anchorMax = new Vector2(1f, 1f);
        row.rectTransform.pivot = new Vector2(0.5f, 1f);
        row.rectTransform.anchoredPosition = new Vector2(0f, -index * 40f);
        row.rectTransform.sizeDelta = new Vector2(0f, 36f);
        _scoreRows.Add(row);
    }

    private static void SetGroup(CanvasGroup group, bool visible)
    {
        if (group == null) return;
        group.alpha = visible ? 1f : 0f;
        group.interactable = false;
        group.blocksRaycasts = false;
        if (group.gameObject.activeSelf != visible)
            group.gameObject.SetActive(visible);
    }

    // ===== uGUI 构造 =====

    private static Image NewPanel(Transform parent, string name, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.color = color;
        img.raycastTarget = false;
        return img;
    }

    private static Text NewText(Transform parent, string name, string content, int size, TextAnchor anchor)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Text));
        go.transform.SetParent(parent, false);
        var t = go.GetComponent<Text>();
        t.text = content;
        t.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        t.fontSize = size;
        t.alignment = anchor;
        t.color = Color.white;
        t.raycastTarget = false;
        t.horizontalOverflow = HorizontalWrapMode.Overflow;
        return t;
    }

    private static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }

    private static void Anchor(RectTransform rt, Vector2 anchor, Vector2 pos, Vector2 size)
    {
        rt.anchorMin = anchor;
        rt.anchorMax = anchor;
        rt.pivot = anchor;
        rt.anchoredPosition = pos;
        rt.sizeDelta = size;
    }
}
