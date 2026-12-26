using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Silverpine.LocalLLM;

internal sealed class ExtrasWindow : MonoBehaviour
{
    private static readonly Color Paper = new(0.94f, 0.95f, 0.96f);
    private static readonly Color Muted = new(0.70f, 0.76f, 0.81f);
    private static readonly Color Accent = new(0.57f, 0.88f, 0.76f);
    private static readonly Color Selected = new(0.12f, 0.40f, 0.34f);
    private static readonly Color Surface = new(0.19f, 0.23f, 0.27f);
    private static readonly Color Field = new(0.075f, 0.094f, 0.12f);
    private static readonly string[] Positions = { "Disabled", "Prepend", "Append" };
    private readonly Button[] hosts = new Button[Plugin.Names.Length];
    private readonly Button[] choices = new Button[Positions.Length];
    private RectTransform panel;
    private TMP_FontAsset font;
    private TMP_InputField prompt;
    private TMP_Text modelLabel, description, counter, searchHelp, status;
    private readonly Button[] searches = new Button[3];
    private Button apply, reset, revert;
    private Service service;
    private string model;
    private Placement position;
    private SearchMode search;
    private DialogueProfile saved;
    private bool CanEdit => !string.IsNullOrWhiteSpace(model) && !DialogueProfile.ReadFailed;
    private bool Dirty => saved != null && (prompt.text != saved.Prompt || position != saved.Position
        || search != saved.Search);

    private Action close;

    private void OnDisable()
    {
        var release = close;
        close = null;
        release?.Invoke();
    }

    internal void Build(Action closeSession)
    {
        close = closeSession;
        if (EventSystem.current) EventSystem.current.SetSelectedGameObject(null);
        GetComponent<CanvasScaler>().screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
        gameObject.AddComponent<Image>().color = new Color(0.025f, 0.03f, 0.05f, 0.88f);
        font = SettingsUI.Instance ? SettingsUI.Instance.GetComponentInChildren<TMP_Text>(true)?.font : null;
        if (!font) font = TMP_Settings.defaultFontAsset;
        panel = new GameObject("Dialogue options", typeof(RectTransform), typeof(Image)).GetComponent<RectTransform>();
        panel.SetParent(transform, false);
        panel.sizeDelta = new Vector2(1180, 868);
        panel.GetComponent<Image>().color = new Color(0.115f, 0.137f, 0.165f);

        Label(ExtrasMenu.Title, 44, 30, 600, 52, 36, Paper);
        Label("NPC dialogue only", 710, 32, 426, 46, 22, Accent, TextAlignmentOptions.MidlineRight);
        Label("Edit a saved model without switching hosts or loading it into memory.", 44, 84, 1092, 36, 22, Muted);
        for (int i = 0; i < hosts.Length; i++)
        {
            int index = i;
            hosts[i] = ActionButton(Plugin.Names[i], 44 + i * 220, 138, 212, () => SelectHost((Service)index));
        }
        modelLabel = Label("Model", 44, 200, 1092, 40, 23, Accent);
        Label("Custom system prompt", 44, 258, 438, 52, 27, Paper);
        for (int i = 0; i < choices.Length; i++)
        {
            int index = i;
            choices[i] = ActionButton(Positions[i], 544 + i * 200, 258, 192, () =>
            {
                position = (Placement)index;
                Render();
            });
        }
        description = Label("Placement", 44, 316, 1092, 38, 21, Muted);
        BuildEditor();
        Label("The prompt counts toward the model's context window.", 44, 564, 815, 34, 19, Muted);
        counter = Label("Length", 864, 564, 272, 34, 19, Muted, TextAlignmentOptions.MidlineRight);
        Label("Unsloth web search", 44, 616, 428, 48, 26, Paper);
        string[] modes = { "Off", "Ask every time", "Always allow" };
        for (int i = 0; i < modes.Length; i++)
        {
            var next = (SearchMode)i;
            searches[i] = ActionButton(modes[i], 544 + i * 200, 614, 192, () => { search = next; Render(); });
        }
        searchHelp = Label("Search details", 44, 666, 1092, 54, 20, Muted);
        searchHelp.enableWordWrapping = true;

        status = Label("Status", 44, 726, 1092, 36, 21, Accent);
        reset = ActionButton("Reset to defaults", 44, 780, 244, () =>
        {
            prompt.SetTextWithoutNotify("");
            position = Placement.Disabled;
            search = SearchMode.Off;
            Render();
        });
        revert = ActionButton("Revert", 304, 780, 150, () => SelectHost(service));
        ActionButton("Close", 770, 780, 166, () => close?.Invoke());
        apply = ActionButton("Apply", 952, 780, 184, Save);
        apply.image.color = Selected;
        SelectHost(Plugin.Provider.Value);
    }

    private void BuildEditor()
    {
        var field = Place(TMP_DefaultControls.CreateInputField(default), "Custom prompt", 44, 364, 1092, 196);
        field.GetComponent<Image>().color = Field;
        prompt = field.GetComponent<TMP_InputField>();
        prompt.lineType = TMP_InputField.LineType.MultiLineNewline;
        prompt.characterLimit = DialogueProfile.MaxLength;
        prompt.richText = false;
        prompt.customCaretColor = true;
        prompt.caretColor = Accent;
        prompt.selectionColor = new Color(0.32f, 0.68f, 0.6f, 0.42f);
        prompt.textViewport.offsetMin = new Vector2(16, 12);
        prompt.textViewport.offsetMax = new Vector2(-32, -12);
        foreach (var text in field.GetComponentsInChildren<TMP_Text>(true))
        {
            text.font = font;
            text.fontSize = 22;
            text.richText = false;
            text.enableWordWrapping = true;
            text.alignment = TextAlignmentOptions.TopLeft;
            text.color = text == prompt.textComponent ? Paper : Muted;
        }
        if (prompt.placeholder is TMP_Text hint) hint.text = "Type or paste your dialogue instructions here…";
        var bar = Place(DefaultControls.CreateScrollbar(default), "Prompt scroll", 1112, 373, 14, 178)
            .GetComponent<Scrollbar>();
        bar.SetDirection(Scrollbar.Direction.BottomToTop, false);
        bar.GetComponent<Image>().color = Surface;
        bar.targetGraphic.color = Muted;
        prompt.verticalScrollbar = bar;
        prompt.onValueChanged.AddListener(_ => Render());
    }

    private void SelectHost(Service host)
    {
        service = host;
        model = Plugin.Models[(int)host].Value;
        saved = DialogueProfile.Find(host, model);
        position = saved.Position;
        search = service == Service.Unsloth ? saved.Search : SearchMode.Off;
        prompt.SetTextWithoutNotify(saved.Prompt);
        prompt.caretPosition = 0;
        modelLabel.text = string.IsNullOrWhiteSpace(model) ? "No saved model" : model;
        Render();
    }

    private void Render()
    {
        bool dirty = Dirty;
        for (int i = 0; i < hosts.Length; i++)
        {
            hosts[i].image.color = i == (int)service ? Selected : Surface;
            hosts[i].interactable = !dirty;
        }
        for (int i = 0; i < choices.Length; i++)
        {
            choices[i].image.color = i == (int)position ? Selected : Surface;
            choices[i].interactable = CanEdit;
        }
        description.text = position switch
        {
            Placement.Prepend => "Your instructions go before Silverpine's system prompt.",
            Placement.Append => "Your instructions go after Silverpine's system prompt.",
            _ => "Your text stays saved. Silverpine sends only its own instructions."
        };
        counter.text = $"{prompt.text.Length:N0} / {DialogueProfile.MaxLength:N0} characters";
        prompt.interactable = CanEdit;
        for (int i = 0; i < searches.Length; i++)
        {
            searches[i].interactable = CanEdit && service == Service.Unsloth;
            searches[i].image.color = (int)search == i ? Selected : Surface;
        }
        searchHelp.text = service != Service.Unsloth
            ? "Select Unsloth Studio above to allow web search for its saved model."
            : search == SearchMode.Ask ? "Review each search or URL before it leaves this PC. Allow once or deny. Other tools stay off."
            : search == SearchMode.Always ? "Unsloth can search the web and open URLs without asking. Queries may include dialogue and leave this PC."
            : "No web access. Choose Ask every time to review the exact query or URL before each request.";
        bool blank = position != Placement.Disabled && string.IsNullOrWhiteSpace(prompt.text);
        reset.interactable = CanEdit && (position != Placement.Disabled || prompt.text.Length != 0 || search != SearchMode.Off);
        revert.interactable = dirty;
        apply.interactable = CanEdit && dirty && !blank;
        status.text = DialogueProfile.ReadFailed ? "Could not read dialogue settings. Check the file and restart Silverpine."
            : !CanEdit ? "Choose a model in Settings > AI Processing > Local LLM and click Apply first."
            : blank ? "Enter some instructions or select Disabled."
            : dirty ? "Apply or revert before switching. Closing discards unsaved changes."
            : "Changes apply to the next NPC reply. Game commands stay unchanged.";
    }

    private void Save()
    {
        if (!apply.interactable) return;
        try
        {
            DialogueProfile.Save(service, model, position, prompt.text, search);
            saved = DialogueProfile.Find(service, model);
            Render();
            status.text = "Saved for this model. Changes apply to the next NPC reply.";
        }
        catch (Exception)
        {
            status.text = "Could not save. Check write access to BepInEx/config and try again.";
        }
    }

    private GameObject Place(GameObject go, string name, int x, int y, int width, int height)
    {
        go.name = name;
        var rect = (RectTransform)go.transform;
        rect.SetParent(panel, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        rect.anchoredPosition = new Vector2(x, -y);
        rect.sizeDelta = new Vector2(width, height);
        return go;
    }

    private TMP_Text Label(string value, int x, int y, int width, int height, int size, Color color,
        TextAlignmentOptions alignment = TextAlignmentOptions.MidlineLeft)
    {
        var label = Place(TMP_DefaultControls.CreateText(default), value, x, y, width, height)
            .GetComponent<TMP_Text>();
        label.font = font;
        label.richText = false;
        label.text = value;
        label.color = color;
        label.fontSize = size;
        label.alignment = alignment;
        label.raycastTarget = false;
        label.enableWordWrapping = false;
        label.overflowMode = TextOverflowModes.Ellipsis;
        return label;
    }

    private Button ActionButton(string name, int x, int y, int width, Action action)
    {
        var go = Place(TMP_DefaultControls.CreateButton(default), name, x, y, width, 52);
        var button = go.GetComponent<Button>();
        var label = go.GetComponentInChildren<TMP_Text>();
        label.font = font;
        label.fontSize = 22;
        label.text = name;
        label.color = Paper;
        button.image.color = Surface;
        button.onClick.AddListener(() => action());
        return button;
    }
}
