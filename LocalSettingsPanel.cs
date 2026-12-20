using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Silverpine.LocalLLM;

internal sealed class LocalSettingsPanel : MonoBehaviour
{
    private static readonly Color Surface = new(0.16f, 0.18f, 0.21f);
    private static readonly Color Ink = new(0.96f, 0.96f, 0.96f);
    private TMP_DefaultControls.Resources skin;
    private TMP_FontAsset font;
    private TMP_Dropdown service, model;
    private TMP_InputField port;
    private Button apply;
    private TMP_Text status;
    private Action onApplied;
    private string initialMessage;
    private List<string> initialModels;
    private List<string> ids = new();
    private CancellationTokenSource discovery;
    private bool portChanged;
    private Service DraftService => (Service)service.value;
    private bool ValidPort(out int value) => int.TryParse(port.text, NumberStyles.None,
        CultureInfo.InvariantCulture, out value) && value >= 1 && value <= 65535;

    internal static LocalSettingsPanel CreateInline(MineButton selector)
    {
        var panel = MakePanel(selector, selector.transform.parent);
        panel.transform.SetSiblingIndex(selector.transform.GetSiblingIndex() + 1);
        return panel;
    }

    internal static void OpenDialog(MineButton selector, string message, Action accept, string cancelLabel, Action cancel,
        List<string> available)
    {
        var overlay = new GameObject("Local LLM setup", typeof(RectTransform), typeof(Canvas),
            typeof(CanvasScaler), typeof(GraphicRaycaster), typeof(Image));
        var canvas = overlay.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 30000;
        var scaler = overlay.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(800, 600);
        scaler.matchWidthOrHeight = 0.5f;
        overlay.GetComponent<Image>().color = new Color(0, 0, 0, 0.85f);
        var panel = MakePanel(selector, overlay.transform, cancelLabel, () =>
        {
            Destroy(overlay);
            cancel();
        });
        panel.initialMessage = message;
        panel.initialModels = available;
        panel.onApplied = () => { Destroy(overlay); accept(); };
        panel.gameObject.SetActive(true);
    }

    private static LocalSettingsPanel MakePanel(MineButton selector, Transform parent,
        string cancelLabel = null, Action cancel = null)
    {
        var root = new GameObject("Local LLM settings", typeof(RectTransform), typeof(LayoutElement), typeof(CanvasGroup));
        root.SetActive(false);
        root.transform.SetParent(parent, false);
        var panel = root.AddComponent<LocalSettingsPanel>();
        panel.font = selector.GetComponentInChildren<TextMeshProUGUI>(true).font;
        var buttonImage = selector.GetComponent<Image>();
        if (buttonImage)
        {
            panel.skin.standard = buttonImage.sprite;
            panel.skin.inputField = buttonImage.sprite;
            panel.skin.background = buttonImage.sprite;
        }
        int height = cancel == null ? 148 : 178;
        ((RectTransform)root.transform).sizeDelta = new Vector2(400, height);
        var layout = root.GetComponent<LayoutElement>();
        layout.minHeight = layout.preferredHeight = height;
        layout.preferredWidth = 400;
        panel.Build(cancelLabel, cancel);
        return panel;
    }

    private void Build(string cancelLabel, Action cancel)
    {
        int y = 0;
        if (cancel != null)
        {
            Label("Local LLM setup", 0, y, 400, 28);
            y += 30;
        }
        service = Dropdown("Service", 0, y, 215);
        service.AddOptions(new List<string>(Plugin.Names));
        Label("Port", 222, y, 60, 32);
        var input = Place(TMP_DefaultControls.CreateInputField(skin), "Port", 280, y, 120, 32);
        port = input.GetComponent<TMP_InputField>();
        port.contentType = TMP_InputField.ContentType.IntegerNumber;
        port.characterLimit = 5;
        port.customCaretColor = true;
        port.caretColor = Ink;
        model = Dropdown("Model", 0, y + 38, 300);
        MakeButton("Refresh", 306, y + 38, 94, RefreshModels);
        status = Label("", 0, y + 72, 400, 40);
        status.fontSize = 15;
        status.enableAutoSizing = true;
        status.fontSizeMin = 11;
        status.fontSizeMax = 15;
        status.enableWordWrapping = true;
        apply = MakeButton(cancel == null ? "Apply" : "Use model", 0, y + 114, 166, Save);
        if (cancel != null) MakeButton(cancelLabel, 174, y + 114, 226, cancel);
        service.onValueChanged.AddListener(_ => LoadService());
        port.onValueChanged.AddListener(text =>
        {
            CancelDiscovery();
            if (!portChanged) ClearModels();
            portChanged = true;
            status.text = ValidPort(out _) ? "Finish editing the port to list models." : "Enter a port from 1 to 65535.";
        });
        port.onEndEdit.AddListener(_ => { if (portChanged && isActiveAndEnabled) RefreshModels(); });
        model.onValueChanged.AddListener(index =>
        {
            apply.interactable = index > 0 && index <= ids.Count;
            status.text = apply.interactable ? ids[index - 1] : "Select a model.";
        });
    }

    private GameObject Place(GameObject go, string name, int x, int y, int w, int h)
    {
        go.name = name;
        go.transform.SetParent(transform, false);
        var rect = (RectTransform)go.transform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        rect.anchoredPosition = new Vector2(x, -y);
        rect.sizeDelta = new Vector2(w, h);
        foreach (TMP_Text text in go.GetComponentsInChildren<TMP_Text>(true))
        {
            text.font = font;
            text.fontSize = 17;
            text.color = Ink;
            text.richText = false;
            text.enableWordWrapping = false;
            text.overflowMode = TextOverflowModes.Ellipsis;
        }
        var image = go.GetComponent<Image>();
        if (image) image.color = Surface;
        return go;
    }

    private TMP_Dropdown Dropdown(string name, int x, int y, int width)
    {
        var go = Place(TMP_DefaultControls.CreateDropdown(skin), name, x, y, width, 32);
        var dropdown = go.GetComponent<TMP_Dropdown>();
        dropdown.ClearOptions();
        dropdown.template.GetComponent<Image>().color = Surface;
        var toggle = dropdown.template.GetComponentInChildren<Toggle>(true);
        ((Image)toggle.targetGraphic).color = Surface;
        ((Image)toggle.graphic).color = new Color(0.45f, 0.78f, 0.61f);
        var arrow = go.transform.Find("Arrow");
        if (arrow)
        {
            arrow.GetComponent<Image>().enabled = false;
            var marker = Label("<", 0, 0, 20, 25);
            marker.rectTransform.SetParent(arrow, false);
            marker.rectTransform.anchorMin = marker.rectTransform.anchorMax = marker.rectTransform.pivot = new Vector2(0.5f, 0.5f);
            marker.rectTransform.anchoredPosition = Vector2.zero;
            marker.rectTransform.localRotation = Quaternion.Euler(0, 0, 90);
            marker.alignment = TextAlignmentOptions.Center;
        }
        return dropdown;
    }

    private TMP_Text Label(string value, int x, int y, int w, int h)
    {
        var go = Place(TMP_DefaultControls.CreateText(skin), "Label", x, y, w, h);
        var text = go.GetComponent<TMP_Text>();
        text.text = value;
        text.raycastTarget = false;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        return text;
    }

    private Button MakeButton(string value, int x, int y, int w, Action click)
    {
        var go = Place(TMP_DefaultControls.CreateButton(skin), value, x, y, w, 32);
        go.GetComponentInChildren<TMP_Text>().text = value;
        var button = go.GetComponent<Button>();
        button.onClick.AddListener(() => click());
        return button;
    }

    private void OnEnable()
    {
        service.SetValueWithoutNotify((int)Plugin.Provider.Value);
        LoadService();
    }

    private void LoadService()
    {
        CancelDiscovery();
        portChanged = false;
        ClearModels();
        port.SetTextWithoutNotify(Plugin.Ports[(int)DraftService].Value.ToString(CultureInfo.InvariantCulture));
        if (initialModels != null)
        {
            ShowModels(initialModels, Plugin.Models[(int)DraftService].Value);
            initialModels = null;
            if (!string.IsNullOrEmpty(initialMessage))
            {
                status.text = initialMessage;
                initialMessage = null;
            }
        }
        else if (!string.IsNullOrEmpty(initialMessage))
        {
            status.text = initialMessage + " Press Refresh to retry.";
            initialMessage = null;
        }
        else RefreshModels();
    }

    private void ClearModels()
    {
        if (model.IsExpanded) model.Hide();
        ids.Clear();
        model.ClearOptions();
        model.AddOptions(new List<string> { "Select a model" });
        model.interactable = false;
        apply.interactable = false;
    }

    private async void RefreshModels()
    {
        if (!isActiveAndEnabled || discovery != null) return;
        string draft = model.value > 0 && model.value <= ids.Count ? ids[model.value - 1] : null;
        if (ids.Count > 0) ClearModels();
        portChanged = false;
        if (!ValidPort(out int number)) { status.text = "Enter a port from 1 to 65535."; return; }
        var request = new CancellationTokenSource();
        discovery = request;
        Service provider = DraftService;
        status.text = $"Looking for models on port {number}…";
        try
        {
            var found = await LocalClient.ListModels(provider, number, request.Token);
            if (!this || discovery != request) return;
            int i = (int)provider;
            string saved = Plugin.Ports[i].Value == number ? Plugin.Models[i].Value : "";
            ShowModels(found, draft ?? saved);
        }
        catch (Exception ex)
        {
            if (this && discovery == request) status.text = ex.Message;
        }
        finally
        {
            if (discovery == request) discovery = null;
            request.Dispose();
        }
    }

    private void ShowModels(List<string> found, string preferred)
    {
        ids = found;
        model.AddOptions(ids);
        int index = ids.IndexOf(preferred) + 1;
        if (index == 0 && string.IsNullOrEmpty(preferred) && ids.Count == 1) index = 1;
        model.SetValueWithoutNotify(index);
        model.interactable = ids.Count > 0;
        apply.interactable = index > 0;
        if (ids.Count == 0) status.text = "No models available. Load a chat model in the service, then refresh.";
        else if (index == 0 && !string.IsNullOrEmpty(preferred)) status.text = "The previous model is unavailable. Select another model.";
        else if (index > 0) status.text = ids[index - 1];
        else status.text = $"{ids.Count} models available.";
    }

    private async void Save()
    {
        int index = model.value - 1;
        if (!ValidPort(out int number) || index < 0 || index >= ids.Count) return;
        var provider = DraftService;
        var name = ids[index];
        var controls = GetComponent<CanvasGroup>();
        if (!controls.interactable) return;
        controls.interactable = false;
        apply.interactable = false;
        status.text = "Applying model settings…";
        try
        {
            await Plugin.Apply(provider, number, name);
            if (!this || !isActiveAndEnabled) return;
            status.text = $"Applied {Plugin.Names[(int)provider]} on port {number}.";
            onApplied?.Invoke();
        }
        catch (Exception ex) { if (this) status.text = ex.Message; }
        finally
        {
            if (controls) controls.interactable = true;
            if (this) apply.interactable = model.value > 0 && ValidPort(out _);
        }
    }

    private void OnDisable() => CancelDiscovery();

    private void CancelDiscovery()
    {
        var previous = discovery;
        discovery = null;
        previous?.Cancel();
    }
}
