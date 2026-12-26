using Silverpine.ModdingTools;
using System;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Silverpine.LocalLLM;

internal sealed class SearchPrompt : MonoBehaviour
{
    private static SynchronizationContext unity;
    private static readonly Color Ink = new(0.95f, 0.97f, 1f);
    private TaskCompletionSource<bool> completion;
    private TMP_FontAsset font;
    private RectTransform panel;
    private TMP_Text timer;
    private float until;
    private int remaining;
    private bool mouseVisible, cursorChanged;
    private CursorLockMode mouseLock;
    private GameObject previousFocus;

    internal static void Initialize() => unity = SynchronizationContext.Current;

    internal static async Task<bool> Ask(string title, string text, CancellationToken cancel)
    {
        if (unity == null || cancel.IsCancellationRequested) return false;
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var registration = timeout.Token.Register(() => decision.TrySetResult(false));
        unity.Post(_ =>
        {
            if (decision.Task.IsCompleted || !EventSystem.current || !EventSystem.current.isActiveAndEnabled)
            {
                decision.TrySetResult(false);
                return;
            }
            GameObject root = null;
            try
            {
                root = ModUi.CreateOverlayCanvas("Local LLM web approval", 32000);
                var dialog = root.AddComponent<SearchPrompt>();
                dialog.completion = decision;
                dialog.Build(title, text);
            }
            catch
            {
                decision.TrySetResult(false);
                if (root) Destroy(root);
            }
        }, null);
        return await decision.Task;
    }

    private void Build(string title, string text)
    {
        previousFocus = EventSystem.current.currentSelectedGameObject;
        EventSystem.current.SetSelectedGameObject(null);
        mouseVisible = Cursor.visible;
        mouseLock = Cursor.lockState;
        cursorChanged = true;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        until = Time.realtimeSinceStartup + 90;
        GetComponent<CanvasScaler>().screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
        gameObject.AddComponent<Image>().color = new Color(0.02f, 0.03f, 0.05f, 0.8f);
        panel = Rect("Review", transform, 0, 0, 1080, 610);
        panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 0.5f);
        panel.anchoredPosition = Vector2.zero;
        panel.gameObject.AddComponent<Image>().color = new Color(0.115f, 0.137f, 0.165f);
        font = SettingsUI.Instance ? SettingsUI.Instance.GetComponentInChildren<TMP_Text>(true)?.font : null;
        if (!font) font = TMP_Settings.defaultFontAsset;
        Label("Source", "Unsloth Studio   /   NPC dialogue", panel, 48, 35, 980, 36, 22).color = new Color(0.57f, 0.88f, 0.76f);
        Label("Question", title, panel, 48, 76, 984, 66, 36);
        Label("Notice", "Allow once sends only the request below. Any further search will ask again.",
            panel, 48, 148, 984, 43, 22);
        var box = Rect("Review area", panel, 48, 212, 984, 244);
        box.gameObject.AddComponent<Image>().color = new Color(0.06f, 0.08f, 0.10f);
        var scroll = box.gameObject.AddComponent<ScrollRect>();
        var viewport = Rect("Viewport", box, 20, 15, 924, 214);
        viewport.gameObject.AddComponent<RectMask2D>();
        var value = Label("Request", text, viewport, 0, 0, 924, 214, 26);
        value.alignment = TextAlignmentOptions.TopLeft;
        value.enableWordWrapping = true;
        value.overflowMode = TextOverflowModes.Overflow;
        value.rectTransform.sizeDelta = new Vector2(924, Mathf.Max(214, value.preferredHeight + 6));
        scroll.viewport = viewport;
        scroll.content = value.rectTransform;
        scroll.horizontal = false;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        scroll.scrollSensitivity = 35;
        if (value.rectTransform.rect.height > 214)
        {
            var bar = DefaultControls.CreateScrollbar(default).GetComponent<Scrollbar>();
            var rect = (RectTransform)bar.transform;
            rect.SetParent(box, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.up;
            rect.sizeDelta = new Vector2(16, 214);
            rect.anchoredPosition = new Vector2(955, -15);
            bar.SetDirection(Scrollbar.Direction.BottomToTop, false);
            scroll.verticalScrollbar = bar;
        }
        timer = Label("Timeout", "", panel, 48, 504, 490, 60, 21);
        timer.color = new Color(0.77f, 0.82f, 0.87f);
        Choice("Deny", 556, false);
        Choice("Allow once", 798, true);
    }

    private static RectTransform Rect(string name, Transform parent, int x, int y, int w, int h)
    {
        var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.up;
        rect.anchoredPosition = new Vector2(x, -y);
        rect.sizeDelta = new Vector2(w, h);
        return rect;
    }

    private TMP_Text Label(string name, string value, Transform parent, int x, int y, int w, int h, int size)
    {
        var label = Rect(name, parent, x, y, w, h).gameObject.AddComponent<TextMeshProUGUI>();
        label.font = font;
        label.fontSize = size;
        label.richText = false;
        label.parseCtrlCharacters = false;
        label.color = Ink;
        label.alignment = TextAlignmentOptions.MidlineLeft;
        label.raycastTarget = false;
        label.text = value;
        return label;
    }

    private void Choice(string name, int x, bool allow)
    {
        var rect = Rect(name, panel, x, 500, 234, 64);
        var image = rect.gameObject.AddComponent<Image>();
        image.color = allow ? new Color(0.12f, 0.40f, 0.34f) : new Color(0.22f, 0.26f, 0.3f);
        var button = rect.gameObject.AddComponent<Button>();
        button.targetGraphic = image;
        button.navigation = new Navigation { mode = Navigation.Mode.None };
        Label("Label", name, rect, 0, 0, 234, 64, 25).alignment = TextAlignmentOptions.Center;
        button.onClick.AddListener(() => Finish(allow));
    }

    private void Update()
    {
        int seconds = Mathf.CeilToInt(until - Time.realtimeSinceStartup);
        if (seconds <= 0 || completion.Task.IsCompleted || Input.GetKeyDown(KeyCode.Escape))
        {
            Finish(false);
            return;
        }
        if (remaining == seconds) return;
        remaining = seconds;
        timer.text = $"Esc to deny   /   Auto-deny in {seconds}s";
    }

    private void Finish(bool allow)
    {
        completion.TrySetResult(allow && Time.realtimeSinceStartup < until);
        gameObject.SetActive(false);
        Destroy(gameObject);
    }

    private void OnDisable()
    {
        completion?.TrySetResult(false);
        if (!cursorChanged) return;
        cursorChanged = false;
        Cursor.lockState = mouseLock;
        Cursor.visible = mouseVisible;
        if (previousFocus && previousFocus.activeInHierarchy && EventSystem.current)
            EventSystem.current.SetSelectedGameObject(previousFocus);
    }
}
