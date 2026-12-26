using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using BepInEx;
using HarmonyLib;
using KoboldSharp;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

[BepInPlugin("silverpine.test.local-endpoint", "Local endpoint runtime probe", "1.0.0")]
[BepInDependency("saelac.silverpine.localllmendpoint")]
public sealed class RuntimeProbe : BaseUnityPlugin
{
    private static string result;

    private void Awake()
    {
        result = Environment.GetEnvironmentVariable("SILVERPINE_PROBE_RESULT");
        if (!Application.isBatchMode || string.IsNullOrEmpty(result) ||
            Path.GetFullPath(Paths.BepInExRootPath) != Path.Combine(Path.GetDirectoryName(result), "BepInEx")) return;
        Harmony.CreateAndPatchAll(typeof(RuntimeProbe), "silverpine.test.local-endpoint");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SettingsUI), "Start")]
    private static void IsolateSettings(ref string ___configPath) => ___configPath = result + ".settings.json";

    [HarmonyPrefix, HarmonyPatch(typeof(InferenceServerSetupHandler), "DoLLMBasedCacheProcessing")]
    private static bool SkipSaveCache() => false;

    [HarmonyPrefix, HarmonyPatch(typeof(InferenceServerSetupHandler), "OnApplicationQuit")]
    private static bool SkipProcessCleanup() => false;

    [HarmonyPostfix, HarmonyPatch(typeof(SettingsUI), "Start")]
    private static async void Run(SettingsUI __instance, MineButton ___aiProcessingMineButton)
    {
        try
        {
            for (int i = 0; i < 10; i++) await Task.Yield();
            const string id = "saelac.silverpine.localllmendpoint";
            var plugins = BepInEx.Bootstrap.Chainloader.PluginInfos;
            Require(plugins.TryGetValue(id, out var endpoint) && !plugins.ContainsKey(id + ".tools"),
                "one Endpoint registration");
            var assembly = endpoint.Instance.GetType().Assembly;
            Require(assembly.GetType("Silverpine.LocalLLM.ExtrasWindow") != null &&
                assembly.GetTypes().Count(t => t.IsDefined(typeof(BepInPlugin), false)) == 1,
                "Extras bundled in the only Endpoint plugin");
            Require(assembly.GetName().Version.ToString(3) == endpoint.Metadata.Version.ToString(3),
                "Endpoint assembly and BepInEx version agree");
            var selector = ___aiProcessingMineButton;
            var panel = selector.transform.parent.Find("Local LLM settings");
            if (Environment.GetEnvironmentVariable("SILVERPINE_PROBE_SAVED") == "1")
            {
                await VerifySaved(selector);
                File.WriteAllText(result, "PASS - saved provider, missing model recovery, preloaded instance and shutdown");
                return;
            }
            Require(panel && !panel.gameObject.activeSelf, "panel initially hidden");
            if (Environment.GetEnvironmentVariable("SILVERPINE_PROBE_MODEL") == null)
            {
                const string prompt = "Please choose which option the game should use for AI processing.";
                DialogBox.Instance.DisplayTextNoDialog(prompt, new DialogOption("Back", () => { }));
                var options = Traverse.Create(DialogBox.Instance).Field("optionsRoot").GetValue<GameObject>();
                Button local = null;
                var until = DateTime.UtcNow.AddSeconds(5);
                while (!local && DateTime.UtcNow < until)
                {
                    await Task.Yield();
                    local = options.GetComponentsInChildren<Button>().FirstOrDefault(b =>
                        b.GetComponentInChildren<TMP_Text>()?.text == "Use Local LLM");
                }
                Require(local, "initial setup offers Local LLM");
                local.onClick.Invoke();
                var overlay = GameObject.Find("Local LLM setup");
                Require(overlay && overlay.GetComponentsInChildren<TMP_Dropdown>().Length == 2, "setup service and model dropdowns");
                if (Environment.GetEnvironmentVariable("SILVERPINE_PROBE_PREVIEW") == "1")
                    await PreviewSelectors(overlay);
                overlay.GetComponentsInChildren<Button>().Single(b => b.name == "Back").onClick.Invoke();
                await Task.Yield();
                DialogBox.Instance.CloseBox();
            }
            // Enable ancestors in order so the same TMP controls and layout run in batch mode.
            foreach (var ancestor in Enumerable.Reverse(selector.GetComponentsInParent<Transform>(true)))
                ancestor.gameObject.SetActive(true);
            selector.SetValue("NovelAI");
            Require(!panel.gameObject.activeSelf, "NovelAI keeps local controls hidden");
            selector.SetValue("Local LLM");
            Require(panel.gameObject.activeInHierarchy, "settings opens local controls");
            var service = panel.Find("Service").GetComponent<TMP_Dropdown>();
            var port = panel.Find("Port").GetComponent<TMP_InputField>();
            var models = panel.Find("Model").GetComponent<TMP_Dropdown>();
            var apply = panel.Find("Apply").GetComponent<Button>();
            var refresh = panel.Find("Refresh").GetComponent<Button>();
            port.text = "0";
            Require(!apply.interactable, "invalid port disables Apply");

            var budget = AccessTools.TypeByName("SilverpineMods.AdaptiveLLMContext.ContextBudget");
            var handler = InferenceServerSetupHandler.Instance;
            handler.client = new KoboldClient("http://127.0.0.1:1");
            string[] ports = Environment.GetEnvironmentVariable("SILVERPINE_PROBE_PORTS").Split(',');
            string liveModel = Environment.GetEnvironmentVariable("SILVERPINE_PROBE_MODEL");
            Require(service.options.Select(o => o.text).SequenceEqual(new[] { "KoboldCpp", "Ollama", "LM Studio", "Strata", "Unsloth Studio" }), "provider options");
            var apiKey = panel.Find("API key").GetComponent<TMP_InputField>();
            for (int host = 0; host < ports.Length; host++)
            {
                if (ports[host] == "") continue;
                int provider = host == 5 ? 3 : host;
                service.value = provider;
                Require(apiKey.gameObject.activeSelf == (provider >= 3), "optional key visibility");
                if (host == 5 && liveModel == null)
                    Require(apiKey.text == "fixture-3" && port.text == ports[3], "restore saved Strata endpoint");
                port.text = ports[host];
                if (provider >= 3 && liveModel == null)
                {
                    Require(apiKey.contentType == TMP_InputField.ContentType.Password, "key masked");
                    Require(apiKey.text == "", "no credential copied to a different port");
                    apiKey.text = "fixture-" + host;
                    apiKey.onEndEdit.Invoke(apiKey.text);
                }
                port.onEndEdit.Invoke(port.text);
                var status = Traverse.Create(panel.GetComponent("LocalSettingsPanel")).Field("status").GetValue<TMP_Text>();
                if (Environment.GetEnvironmentVariable("SILVERPINE_PROBE_AUTH") == "1")
                {
                    await WaitFor(() => status.text.Contains("401"), "API authentication error");
                    Require(!apply.interactable && status.text.Contains("API key"), "key required before apply");
                    File.WriteAllText(result, "PASS - API key challenge displayed in Silverpine");
                    return;
                }
                var until = DateTime.UtcNow.AddSeconds(25);
                while (models.options.Count < 2 && DateTime.UtcNow < until) await Task.Delay(30);
                string expected = string.IsNullOrEmpty(liveModel) ? (host == 4 ? "test-model:IQ4_XS" : "test-model") : liveModel;
                int index = models.options.FindIndex(o => o.text == expected);
                Require(index > 0 && (liveModel != null || models.options.Count == 2),
                    $"provider {provider} discovery: " + string.Join(" / ", panel.GetComponentsInChildren<TMP_Text>().Select(t => t.text)));
                bool render = Environment.GetEnvironmentVariable("SILVERPINE_PROBE_PREVIEW") == "1";
                if (render)
                {
                    await Task.Yield();
                    service.captionText.ForceMeshUpdate();
                    port.textComponent.ForceMeshUpdate();
                    Require(service.captionText.textInfo.characterCount >= service.options[provider].text.Length &&
                        port.textComponent.textInfo.characterCount >= port.text.Length, "inline service and port text");
                    if (host == 0)
                    {
                        service.Show();
                        await Task.Yield();
                        CheckDropdown(service);
                        service.Hide();
                        await Task.Yield();
                    }
                }
                models.Show();
                if (render)
                {
                    await Task.Yield();
                    CheckDropdown(models);
                }
                models.value = index;
                models.Hide();
                if (Environment.GetEnvironmentVariable("SILVERPINE_PROBE_DISCOVERY") == "1")
                {
                    File.WriteAllText(result, "PASS - live model discovery: " + expected);
                    return;
                }
                if (liveModel == null)
                {
                    refresh.onClick.Invoke();
                    refresh.onClick.Invoke();
                    await WaitFor(() => models.interactable, "refreshed dropdown");
                    Require(models.value > 0 && models.options[models.value].text == expected, "preserve draft on refresh");
                }
                if (provider == 1 && liveModel == null)
                {
                    apply.onClick.Invoke();
                    await WaitFor(() => !status.text.StartsWith("Applying"), "missing Ollama model");
                    Require(status.text.StartsWith("Ollama could not open"), "reject stale Ollama tag before unloading");
                    // The first unload is refused by the fixture. The old provider
                    // must still own subsequent requests until a successful Apply.
                    apply.onClick.Invoke();
                    await WaitFor(() => !status.text.StartsWith("Applying"), "unload refusal");
                    Require(status.text.StartsWith("Unload "), "show unload error");
                    Require((await Ask(handler, "Still active")).Trim() == "old", "keep previous model after unload failure");
                }
                apply.onClick.Invoke();
                Task<string> duringSwitch = provider == 1 && liveModel == null ? Ask(handler, "During switch") : null;
                var applyTimeout = DateTime.UtcNow.AddSeconds(55);
                while (status.text.StartsWith("Applying") && DateTime.UtcNow < applyTimeout) await Task.Delay(50);
                Require(status.text.StartsWith("Applied"), status.text);
                if (duringSwitch != null) Require(await duringSwitch == "new", "queue during Apply uses the new service");
                if (!handler.modelLoaded)
                {
                    Traverse.Create(handler).Method("DisplayStartQuery", false).GetValue();
                    var timeout = DateTime.UtcNow.AddSeconds(15);
                    while (!handler.apiMode && DateTime.UtcNow < timeout) await Task.Delay(30);
                    Require(handler.apiMode && handler.modelLoaded && handler.remoteMode, "start saved local provider");
                }
                foreach (int limit in (liveModel == null ? new[] { 8192, 16384 } : new[] { 16384 }))
                {
                    object[] edit = { limit, null };
                    Require((bool)AccessTools.Method(budget, "TrySetMaximumContext").Invoke(null, edit), "edit context");
                    var gen = new GenParams(NeuralNPC.USER_TAG + "Say yes" + NeuralNPC.ASSISTANT_TAG);
                    gen.max_length = 16;
                    Require(gen.max_context_length == limit && handler.activeModelDefinition.maxContextLength == limit,
                        "game and request context");
                    var reserve = (int)AccessTools.Method(budget, "GetResponseReserveTokens").Invoke(null, null);
                    Require(limit - reserve == (limit == 8192 ? 7680 : 15360), "pruning trigger");
                    var retained = (float)AccessTools.Method(budget, "ResolveRetainedHistoryTarget").Invoke(null, new object[] {3400f, 3000f});
                    Require(retained == (limit == 8192 ? 5632 : 11264), "retained history target");
                    string mode = (string)AccessTools.Method(budget, "GetRuntimeModeDescription").Invoke(null, null);
                    Require(mode.Contains(service.options[provider].text), "context editor provider description: " + mode);
                    if (liveModel == null)
                    {
                        var response = await handler.client.Generate(gen);
                        Require(response.results.Single().text == "yes", "generation and reply decoding");
                        if (limit == 16384)
                        {
                            var dialogue = new GenParams(NeuralNPC.SYSTEM_TAG + "Story" + NeuralNPC.USER_TAG +
                                "Speak" + NeuralNPC.ASSISTANT_TAG + "Kay: *")
                            {
                                stop_sequence = new[] { "<user>", "<assistant>", "Bob:", "Eve:", "Alex:", "\n" },
                                isDialog = true
                            };
                            string suffix = (await handler.client.Generate(dialogue)).results.Single().text;
                            Require(suffix == "waves*", "prefill, leading newline and extra speaker stop");
                            await VerifyParagraphs(handler);
                            await VerifyExtras(handler, provider, expected);
                            if (provider == 2)
                            {
                                Require(await Ask(handler, "Cache hit") == "cached", "cached LM Studio instance");
                                Require(await Ask(handler, "After eviction") == "recovered", "recover evicted instance");
                            }
                            if (provider == 4)
                            {
                                apiKey.text = "rotated-4";
                                apiKey.onEndEdit.Invoke(apiKey.text);
                                await WaitFor(() => apply.interactable, "replacement API key");
                                apply.onClick.Invoke();
                                await WaitFor(() => status.text.StartsWith("Applied"), "apply replacement key");
                            }
                        }
                    }
                    else
                    {
                        int number = await handler.GenerateSimple_IntQuestion("What is three plus four?", "integer", -1);
                        Require(number == 7, $"in-game command response was {number}");
                        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                        string path = new[] { "api/extra/true_max_context_length", "api/ps", "api/v1/models", "v1/models", "v1/models", "v1/status" }[host];
                        File.WriteAllText(result + ".host.json", await http.GetStringAsync($"http://127.0.0.1:{ports[host]}/{path}"));
                    }
                }
            }
            selector.SetValue("OpenRouter");
            Require(!panel.gameObject.activeSelf && __instance.useAPIModel, "switch back to OpenRouter");
            var client = AccessTools.TypeByName("Silverpine.LocalLLM.LocalClient");
            await WaitFor(() => !(bool)AccessTools.Property(client, "HasModel").GetValue(null), "automatic release on switching out", 55);
            File.WriteAllText(result, liveModel == null ? "PASS - both Modding Tools menus, profile persistence, prompt placement, web search isolation, commands, context, provider handoff and unload"
                : $"PASS - server handled {liveModel}, 16384-token budget and Silverpine parsed the command result as 7");
        }
        catch (Exception ex) { File.WriteAllText(result, "FAIL - " + ex); }
        finally
        {
            Application.Quit();
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static async Task WaitFor(Func<bool> ready, string message, int seconds = 15)
    {
        var timeout = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready() && DateTime.UtcNow < timeout) await Task.Delay(30);
        Require(ready(), message);
    }

    private static async Task<string> Ask(InferenceServerSetupHandler handler, string question)
    {
        var gen = new GenParams(NeuralNPC.USER_TAG + question + NeuralNPC.ASSISTANT_TAG);
        return (await handler.client.Generate(gen)).results.Single().text;
    }

    private static Transform OpenExtras(bool inventory, out object session)
    {
        string id = "saelac.silverpine.localllmendpoint.tools." + (inventory ? "game" : "main");
        var menu = AccessTools.TypeByName("Silverpine.ModdingTools." + (inventory ? "InventoryModTools" : "ModdingToolsMenu"));
        var entries = (System.Collections.IDictionary)AccessTools.Field(menu, "Entries").GetValue(null);
        Require(entries.Contains(id), "Local LLM Extras registered in " + menu.Name);
        var entry = Traverse.Create(entries[id]);
        Require(entry.Field("Label").GetValue<string>() == "Local LLM Extras", "menu label");
        var type = AccessTools.TypeByName("Silverpine.ModdingTools.ModToolSession");
        session = AccessTools.Constructor(type, new[] { typeof(string), typeof(Action) })
            .Invoke(new object[] { id, (Action)(() => { }) });
        entry.Field("Open").GetValue<Delegate>().DynamicInvoke(null, session);
        return GameObject.Find("Local LLM Extras").transform.Find("Dialogue options");
    }

    private static async Task VerifyParagraphs(InferenceServerSetupHandler handler)
    {
        async Task Check(string question, string expected, bool dialogue = true, string prefill = "")
        {
            var gen = new GenParams(NeuralNPC.USER_TAG + question + NeuralNPC.ASSISTANT_TAG + prefill)
            {
                isDialog = dialogue,
                stop_sequence = new[] { "<user>", "<assistant>", "Player:", "SYSTEM:", "Alex:", "\n", "\r\n" }
            };
            string output = (await handler.client.Generate(gen)).results.Single().text;
            Require(output == expected && output.Trim().Split('\n')[0] == expected, question + " got " + output);
            Require(gen.stop_sequence.Contains("\n"), "keep caller's stops for retries");
        }
        await Check("Split opening", "*The keeper sets the ledger down and looks up from her desk.* \"What brings you here?\"");
        await Check("Prefilled action", "nods* “Come in.”", prefill: "Kay: *");
        await Check("Plain speech", "Kay: *turns* Good morning.");
        await Check("Next speaker", "*waits*");
        await Check("Already spoken", "*waves* Hello.");
        await Check("Single action", "*nods*");
        await Check("Command lines", "7", false);
    }

    private static async Task VerifyExtras(InferenceServerSetupHandler handler, int provider, string expected)
    {
        const string custom = "Be concise.\nKeep \"quotes\" & <tags>.";
        var panel = OpenExtras(false, out object session);
        Button Control(string name) => panel.Find(name).GetComponent<Button>();
        void Click(string name)
        {
            var button = Control(name);
            Require(button.interactable, name + " should be available");
            button.onClick.Invoke();
        }
        TMP_InputField Editor() => panel.Find("Custom prompt").GetComponent<TMP_InputField>();
        async Task Check(string question, bool story = true, string grammar = "")
        {
            var gen = new GenParams((story ? NeuralNPC.SYSTEM_TAG + "Story" : "") +
                NeuralNPC.USER_TAG + question + NeuralNPC.ASSISTANT_TAG, grammar) { isDialog = true };
            gen.stop_sequence = new[] { "\n", "Eve:" };
            string want = provider == 4 && question == "Prepend test" ? "*looks up* \"Good morning.\"" :
                grammar == "" ? "verified" : "7";
            Require((await handler.client.Generate(gen)).results.Single().text == want, question);
        }
        await Task.Yield();
        Require(panel.Find("Model").GetComponent<TMP_Text>().text == expected, "active model in extras");
        Require(Editor().text == "" && !Control("Apply").interactable, "extras disabled by default");
        Require(Control("Ask every time").interactable == (provider == 4), "only Unsloth can opt in");
        if (provider == 0)
        {
            Click("Unsloth Studio");
            Require(!Editor().interactable && !Control("Ask every time").interactable, "no saved model");
            Click("KoboldCpp");
        }
        else
        {
            Click("KoboldCpp");
            Require(Editor().interactable && !Control("Ask every time").interactable, "browse another service");
            Click(new[] { "KoboldCpp", "Ollama", "LM Studio", "Strata", "Unsloth Studio" }[provider]);
        }
        Editor().text = custom;
        Require(!Control("KoboldCpp").interactable, "protect unsaved edits on switch");
        Click("Prepend");
        if (provider == 4) Click("Ask every time");
        Click("Apply");
        Require(panel.Find("Status").GetComponent<TMP_Text>().text.StartsWith("Saved"), "save extras");
        var turn = Check("Prepend test");
        if (provider == 4)
        {
            await ReviewSearch(turn, "Silverpine weather <today> & tomorrow", "Allow once", "query");
            await ReviewSearch(turn, "https://example.invalid/weather?a=1&b=2", "Deny", "url");
            await ReviewSearch(turn, "Next question", null, null);
        }
        await turn;
        await Check("No system", false);
        await Check("Structured", true, "root ::= \"7\"");
        Require(await Ask(handler, "Plain command") == "verified", "non-dialogue bypasses extras");
        Click("Close");
        Require(Traverse.Create(session).Property("IsClosed").GetValue<bool>(), "menu session closed");
        await Task.Yield();
        var profile = AccessTools.TypeByName("Silverpine.LocalLLM.DialogueProfile");
        AccessTools.Method(profile, "Load").Invoke(null, null);
        var host = Enum.ToObject(AccessTools.TypeByName("Silverpine.LocalLLM.Service"), provider);
        if (provider == 4)
        {
            var old = AccessTools.Method(profile, "Find").Invoke(null, new object[] {host, "legacy-enabled"});
            Require(Traverse.Create(old).Property("Search").GetValue().ToString() == "Ask", "old enabled profile asks each time");
        }
        var other = AccessTools.Method(profile, "Find").Invoke(null, new object[] {host, "another-model"});
        Require(Traverse.Create(other).Property("Prompt").GetValue<string>() == "" &&
            !Traverse.Create(other).Property("WebSearch").GetValue<bool>(), "separate model settings");
        panel = OpenExtras(true, out session);
        await Task.Yield();
        Require(Editor().text == custom, "inventory sees saved multiline prompt");
        if (provider == 4 && Environment.GetEnvironmentVariable("SILVERPINE_PROBE_PREVIEW") == "1")
        {
            await Preview(panel.GetComponentInParent<Canvas>());
        }
        Click("Reset to defaults");
        Click("Revert");
        Require(Editor().text == custom, "revert keeps saved prompt");
        Click("Disabled");
        if (provider == 4) Click("Always allow");
        Click("Apply");
        await Check("Search only");
        Click("Append");
        if (provider == 4) Click("Off");
        Click("Apply");
        await Check("Append test");
        Click("Reset to defaults");
        Click("Apply");
        await Check("Reset test");
        ((IDisposable)session).Dispose();
        await Task.Yield();
        Require(!GameObject.Find("Local LLM Extras"), "framework cleanup removes overlay");
    }

    private static async Task ReviewSearch(Task turn, string expected, string choice, string previewName)
    {
        GameObject dialog = null;
        await WaitFor(() => turn.IsCompleted || (dialog = GameObject.Find("Local LLM web approval")), "waiting for " + expected);
        if (turn.IsCompleted) { await turn; throw new Exception("No approval window"); }
        await Task.Yield();
        var value = dialog.GetComponentsInChildren<TMP_Text>().Single(t => t.name == "Request");
        Require(value.text == expected && !value.richText && !value.isTextOverflowing, "exact approval details");
        if (previewName != null && Environment.GetEnvironmentVariable("SILVERPINE_PROBE_PREVIEW") == "1")
            await Preview(dialog.GetComponent<Canvas>(), previewName);
        if (choice != null)
            dialog.GetComponentsInChildren<Button>().Single(b => b.name == choice).onClick.Invoke();
        else Destroy(dialog);
        await Task.Yield();
    }

    private static async Task PreviewSelectors(GameObject overlay)
    {
        var panel = overlay.transform.Find("Local LLM settings");
        var service = panel.Find("Service").GetComponent<TMP_Dropdown>();
        var model = panel.Find("Model").GetComponent<TMP_Dropdown>();
        var canvas = overlay.GetComponent<Canvas>();
        await WaitFor(() => model.interactable, "setup models");
        await Preview(canvas, "closed");
        service.alphaFadeSpeed = 0;
        service.Show();
        await Preview(canvas, "service");
        CheckDropdown(service);
        Require(model.captionText.textInfo.characterCount > 0, "visible model caption");
        service.Hide();
        await Task.Yield();
        model.alphaFadeSpeed = 0;
        model.Show();
        await Preview(canvas, "model");
        CheckDropdown(model);
        model.Hide();
        await Task.Yield();
        await CheckInput(panel.Find("Port").GetComponent<TMP_InputField>());
        service.value = 4;
        var key = panel.Find("API key").GetComponent<TMP_InputField>();
        key.SetTextWithoutNotify(new string('k', 128));
        await CheckInput(key);
        Require(!key.textComponent.text.Contains("kk"), "hide key during selection");
        await Preview(canvas, "key");
    }

    private static void CheckDropdown(TMP_Dropdown dropdown)
    {
        Require(dropdown.captionText.textInfo.characterCount > 0, dropdown.name + " caption clipped");
        var rows = dropdown.GetComponentsInChildren<Toggle>();
        Require(rows.Length == dropdown.options.Count, dropdown.name + " rows");
        foreach (var row in rows)
        {
            var label = row.GetComponentInChildren<TMP_Text>();
            Require(label.textInfo.characterCount > 0 && !label.isTextOverflowing, dropdown.name + " label clipped");
        }
    }

    private static async Task CheckInput(TMP_InputField input)
    {
        string original = input.text;
        input.Select();
        input.ActivateInputField();
        await WaitFor(() => input.isFocused, "focus " + input.name);
        input.selectionStringAnchorPosition = original.Length;
        input.selectionStringFocusPosition = 0;
        input.ForceLabelUpdate();
        await Task.Yield();
        Canvas.ForceUpdateCanvases();
        Require(input.textComponent.textInfo.characterCount >= original.Length, "input selection geometry " + input.name);
        input.text = "7";
        await Task.Yield();
        input.text = original;
        input.DeactivateInputField();
        await Task.Yield();
    }

    // Batch mode has no screen back buffer. Render just the temporary menu.
    private static async Task Preview(Canvas canvas, string name = "preview")
    {
        var camera = new GameObject("Test camera").AddComponent<Camera>();
        camera.enabled = false;
        camera.orthographic = true;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.gray;
        var target = RenderTexture.GetTemporary(1440, 810, 24);
        var pixels = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
        try
        {
            camera.targetTexture = target;
            camera.transform.position = new Vector3(9000, 9000, -50);
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = camera;
            canvas.planeDistance = 5;
            for (int i = 0; i < 3; i++) await Task.Yield();
            Canvas.ForceUpdateCanvases();
            var previous = RenderTexture.active;
            try
            {
                camera.Render();
                RenderTexture.active = target;
                pixels.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                File.WriteAllBytes(result + "." + name + ".png", pixels.EncodeToPNG());
            }
            finally { RenderTexture.active = previous; }
        }
        finally
        {
            canvas.worldCamera = null;
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            camera.targetTexture = null;
            Destroy(camera.gameObject);
            Destroy(pixels);
            RenderTexture.ReleaseTemporary(target);
        }
    }

    private static async Task VerifySaved(MineButton selector)
    {
        Require(selector.GetValue() == "Local LLM", "restore saved selection");
        var handler = InferenceServerSetupHandler.Instance;
        handler.client = new KoboldClient("http://127.0.0.1:1");
        Traverse.Create(handler).Method("DisplayStartQuery", false).GetValue();
        await WaitFor(() => GameObject.Find("Local LLM setup"), "startup model recovery dialog");
        var panel = GameObject.Find("Local LLM setup").transform.Find("Local LLM settings");
        var dropdown = panel.Find("Model").GetComponent<TMP_Dropdown>();
        Require(dropdown.value == 0 && dropdown.options.Count == 2, "offer replacement without silently selecting it");
        dropdown.value = 1;
        panel.Find("Use model").GetComponent<Button>().onClick.Invoke();
        await WaitFor(() => handler.apiMode, "resume startup");
        Require(await Ask(handler, "Recovered selection") == "ready", "saved local route after recovery");
        // Leave the instance active to exercise the actual Unity quit callback.
    }
}
