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
            for (int provider = 0; provider < 3; provider++)
            {
                if (ports[provider] == "") continue;
                service.value = provider;
                port.text = ports[provider];
                port.onEndEdit.Invoke(port.text);
                var until = DateTime.UtcNow.AddSeconds(15);
                while (models.options.Count < 2 && DateTime.UtcNow < until) await Task.Delay(30);
                string expected = string.IsNullOrEmpty(liveModel) ? "test-model" : liveModel;
                int index = models.options.FindIndex(o => o.text == expected);
                Require(index > 0 && (liveModel != null || models.options.Count == 2),
                    $"provider {provider} discovery: " + string.Join(" / ", panel.GetComponentsInChildren<TMP_Text>().Select(t => t.text)));
                models.Show();
                models.value = index;
                models.Hide();
                var status = Traverse.Create(panel.GetComponent("LocalSettingsPanel")).Field("status").GetValue<TMP_Text>();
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
                            if (provider == 2)
                            {
                                Require(await Ask(handler, "Cache hit") == "cached", "cached LM Studio instance");
                                Require(await Ask(handler, "After eviction") == "recovered", "recover evicted instance");
                            }
                        }
                    }
                    else
                    {
                        int number = await handler.GenerateSimple_IntQuestion("What is three plus four?", "integer", -1);
                        Require(number == 7, $"in-game command response was {number}");
                        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                        string path = new[] { "api/extra/true_max_context_length", "api/ps", "api/v1/models" }[provider];
                        File.WriteAllText(result + ".host.json", await http.GetStringAsync($"http://127.0.0.1:{ports[provider]}/{path}"));
                    }
                }
            }
            selector.SetValue("OpenRouter");
            Require(!panel.gameObject.activeSelf && __instance.useAPIModel, "switch back to OpenRouter");
            var client = AccessTools.TypeByName("Silverpine.LocalLLM.LocalClient");
            await WaitFor(() => !(bool)AccessTools.Property(client, "HasModel").GetValue(null), "automatic release on switching out", 55);
            File.WriteAllText(result, liveModel == null ? "PASS - startup, settings, provider handoff, context edits, dialogue, cache recovery and unload"
                : $"PASS - real {liveModel}, 16384-token budget and Silverpine parsed the generated command result as 7");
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
