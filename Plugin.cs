using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using KoboldSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;

namespace Silverpine.LocalLLM;

[BepInPlugin(Id, "Local LLM Endpoint", BuildInfo.Version)]
[BepInDependency(Silverpine.ModdingTools.Plugin.PluginGuid, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency(NovelAI, BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("renegadex.silverpine.adaptivellmcontext", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BaseUnityPlugin
{
    internal const string Id = "saelac.silverpine.localllmendpoint";
    internal const string NovelAI = "com.silverpine.novelai-endpoint";
    internal const string Option = "Local LLM";
    internal static readonly string[] Names = { "KoboldCpp", "Ollama", "LM Studio", "Strata", "Unsloth Studio" };
    internal static ConfigEntry<bool> Selected;
    internal static ConfigEntry<Service> Provider;
    internal static readonly ConfigEntry<int>[] Ports = new ConfigEntry<int>[Names.Length];
    internal static readonly ConfigEntry<string>[] Models = new ConfigEntry<string>[Names.Length];
    internal static readonly ConfigEntry<string>[] Keys = new ConfigEntry<string>[Names.Length];
    private static ConfigFile file;
    private static ManualLogSource log;
    // Serialize the configuration commit with generation and unload. A turn queued
    // behind Apply must read the new endpoint only after the old model is gone.
    private static readonly SemaphoreSlim ModelGate = new(1, 1);
    private static InferenceServerSetupHandler localSession;
    private static InferenceServerSetupHandler bundledSession;
    private static CancellationTokenSource startup;
    private static CancellationTokenSource approval;
    private static int sessionNumber;
    private static string lastNotice;
    private static Task modelWork = Task.CompletedTask;

    private static readonly Func<string, List<APIModelHandler.Message>> ParsePrompt =
        AccessTools.MethodDelegate<Func<string, List<APIModelHandler.Message>>>(
            AccessTools.Method(typeof(APIModelHandler), "ConvertRawPromptToApiDialogElements"));

    private void Awake()
    {
        file = Config;
        log = Logger;
        Selected = file.Bind("Endpoint", "Selected", false, "Use the Local LLM option in Silverpine.");
        Provider = file.Bind("Endpoint", "Service", Service.KoboldCpp, "Last applied local service.");
        if (!Enum.IsDefined(typeof(Service), Provider.Value)) Provider.Value = Service.KoboldCpp;
        var adminToken = file.Bind("KoboldCpp", "Admin password", "", "Optional password for the local KoboldCpp admin API.");
        LocalClient.KoboldAdminToken = () => adminToken.Value;
        int[] defaults = { 5001, 11434, 1234, 47831, 8888 };
        for (int i = 0; i < Names.Length; ++i)
        {
            Ports[i] = file.Bind(Names[i], "Port", defaults[i], new ConfigDescription(
                "Port on 127.0.0.1.", new AcceptableValueRange<int>(1, 65535)));
            Models[i] = file.Bind(Names[i], "Model", "", "Model identifier advertised by this service.");
            if (LocalClient.SupportsKey((Service)i))
                Keys[i] = file.Bind(Names[i], "API key", "", "Optional local API key for the saved port. Stored in plain text.");
        }
        var harmony = Harmony.CreateAndPatchAll(typeof(Plugin), Id);
        var budget = Type.GetType("SilverpineMods.AdaptiveLLMContext.ContextBudget, AdaptiveLLMContext", false);
        var description = budget == null ? null : AccessTools.Method(budget, "GetRuntimeModeDescription");
        if (description != null)
            harmony.Patch(description, postfix: new HarmonyMethod(typeof(Plugin), nameof(ContextDescription)));
        if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Silverpine.ModdingTools.Plugin.PluginGuid, out var tools))
        {
            if (tools.Metadata.Version >= new Version(1, 9, 3))
            {
                try { ExtrasMenu.Register(Logger); }
                catch (Exception ex) { Logger.LogWarning("Could not register Local LLM Extras. " + ex.GetType().Name); }
            }
            else Logger.LogWarning("Local LLM Extras requires Modding Tools 1.9.3 or newer.");
        }
        Application.quitting += ReleaseAtExit;
        Logger.LogInfo("Local LLM Endpoint loaded.");
    }

    internal static async Task Apply(Service service, int port, string model, string key)
    {
        await ModelGate.WaitAsync();
        try
        {
            if (service == Service.Ollama) await LocalClient.ValidateOllama(port, model, CancellationToken.None);
            if (LocalClient.SupportsKey(service) &&
                !(await LocalClient.ListModels(service, port, CancellationToken.None, key)).Contains(model))
                throw new InvalidOperationException("The model is no longer available. Refresh the model list.");
            if (LocalClient.HasModel)
            {
                modelWork = Task.Run(() => LocalClient.ReleaseExcept(service, port, model));
                await modelWork;
            }
            SaveSelection(service, port, model, key);
            LocalClient.UpdateActiveKey(service, port, model, key);
            lastNotice = null;
            UpdateLabel();
        }
        finally { ModelGate.Release(); }
    }

    private static void SaveSelection(Service service, int port, string model, string key)
    {
        int index = (int)service;
        Service previous = Provider.Value;
        int oldPort = Ports[index].Value;
        string oldModel = Models[index].Value;
        var entry = Keys[index];
        string oldKey = entry?.Value;
        if (oldPort == port && oldModel == model && previous == service && oldKey == key) return;
        bool autoSave = file.SaveOnConfigSet;
        file.SaveOnConfigSet = false;
        try
        {
            Ports[index].Value = port;
            Models[index].Value = model;
            if (entry != null) entry.Value = key;
            Provider.Value = service;
            file.Save();
        }
        catch
        {
            Ports[index].Value = oldPort;
            Models[index].Value = oldModel;
            if (entry != null) entry.Value = oldKey;
            Provider.Value = previous;
            throw;
        }
        finally { file.SaveOnConfigSet = autoSave; }
    }

    private static void UpdateLabel()
    {
        if (InferenceServerSetupHandler.Instance && InferenceServerSetupHandler.Instance.apiMode && SettingsUI.Instance)
            SettingsUI.Instance.UpdateCurrentActiveModelLabel();
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SettingsUI), "Awake"), HarmonyAfter(NovelAI)]
    private static void AddOption(SettingsUI __instance, MineButton ___aiProcessingMineButton)
    {
        var panel = LocalSettingsPanel.CreateInline(___aiProcessingMineButton);
        IList options = Traverse.Create(___aiProcessingMineButton).Field("options").GetValue<IList>();
        var type = options.GetType().GetGenericArguments()[0];
        object option = Activator.CreateInstance(type);
        AccessTools.Field(type, "label").SetValue(option, Option);
        AccessTools.Field(type, "toEnable").SetValue(option, new List<GameObject> { panel.gameObject });
        options.Add(option);
        ___aiProcessingMineButton.OnValueChanged += value =>
        {
            bool leaving = Selected.Value && value != Option;
            Selected.Value = value == Option;
            if (Selected.Value)
            {
                __instance.useAIServer = false;
                __instance.useAPIModel = true;
                Traverse.Create(__instance).Method("SaveConfig").GetValue();
                if (InferenceServerSetupHandler.Instance && InferenceServerSetupHandler.Instance.apiMode)
                    localSession = InferenceServerSetupHandler.Instance;
            }
            else
            {
                if (value == "OpenRouter" || value == "NovelAI") localSession = null;
                if (leaving)
                {
                    sessionNumber++;
                    approval?.Cancel();
                    startup?.Cancel();
                    _ = ReleaseLocalModel();
                }
            }
            UpdateLabel();
        };
    }

    private static async Task ReleaseLocalModel()
    {
        await ModelGate.WaitAsync();
        try
        {
            if (!LocalClient.HasModel) return;
            modelWork = Task.Run(() => LocalClient.ReleaseExcept());
            await modelWork;
        }
        catch (Exception ex) { Notice(ex.Message); }
        finally { ModelGate.Release(); }
    }

    private static void ReleaseAtExit()
    {
        approval?.Cancel();
        startup?.Cancel();
        Task previous = modelWork;
        if (previous.IsCompleted && !LocalClient.HasModel) return;
        // Unity stops dispatching continuations on exit. Wait only for the
        // worker's HTTP operation, never for its Unity-side continuation.
        var cleanup = Task.Run(async () =>
        {
            try { await previous; }
            catch (Exception) { /* A failed request may still have loaded a model. */ }
            await LocalClient.ReleaseExcept();
        });
        try
        {
            if (!cleanup.Wait(TimeSpan.FromSeconds(4)))
                log.LogWarning("The local host did not confirm model release before Silverpine exited.");
        }
        catch (AggregateException ex) { log.LogWarning(ex.GetBaseException().Message); }
    }

    private static void Notice(string message)
    {
        if (message == lastNotice) return;
        lastNotice = message;
        if (string.IsNullOrEmpty(message)) return;
        log.LogWarning(message);
        if (UpperNotificationUI.Instance) UpperNotificationUI.Instance.OneOff(message);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SettingsUI), "Start"), HarmonyAfter(NovelAI)]
    private static void Restore(SettingsUI __instance, MineButton ___aiProcessingMineButton)
    {
        if (!Selected.Value) return;
        // Reconcile conflicting saved provider flags through the other plugin's
        // normal change listener so it cannot also start a hosted request.
        if (___aiProcessingMineButton.GetValue() == "NovelAI")
        {
            ___aiProcessingMineButton.SetValue(Option);
            return;
        }
        __instance.useAIServer = false;
        __instance.useAPIModel = true;
        ___aiProcessingMineButton.SetValueWithoutNotify(Option);
    }

    private static bool LocalRequests => Selected.Value ||
        (localSession && localSession == InferenceServerSetupHandler.Instance);

    [HarmonyPostfix, HarmonyPatch(typeof(SettingsUI), nameof(SettingsUI.UpdateCurrentActiveModelLabel))]
    private static void ShowModel(TextMeshProUGUI ___currentActiveModelLabel)
    {
        if (___currentActiveModelLabel && InferenceServerSetupHandler.Instance.apiMode && LocalRequests)
        {
            int i = (int)Provider.Value;
            string model = Models[i].Value.Replace("<", "‹").Replace(">", "›");
            ___currentActiveModelLabel.text = $"Current AI Model: {Names[i]} · {(model.Length == 0 ? "(select a model)" : model)}";
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(APIModelHandler), nameof(APIModelHandler.GetChatCompletion)), HarmonyAfter(NovelAI)]
    private static bool Route(GenParams genParams, ref Task<APIModelHandler.ChatCompletionsReponse> __result)
    {
        if (!LocalRequests) return true;
        __result = Generate(genParams);
        return false;
    }

    private static async Task<APIModelHandler.ChatCompletionsReponse> Generate(GenParams generation)
    {
        var parsed = ParsePrompt(generation.prompt);
        var session = InferenceServerSetupHandler.Instance;
        int requestSession = sessionNumber;
        await ModelGate.WaitAsync();
        try
        {
            if (!Selected.Value || requestSession != sessionNumber || !session || session != InferenceServerSetupHandler.Instance)
                throw new InvalidOperationException("The local AI session has ended. Restart Silverpine to apply the selected mode.");
            Service service = Provider.Value;
            int i = (int)service;
            int port = Ports[i].Value;
            string model = Models[i].Value;
            string key = Keys[i]?.Value;
            // The game parser reads Unity's active role tags. Only plain data and
            // HTTP work cross to the worker, including JSON for long NPC histories.
            var messages = parsed.ConvertAll(m => new LocalClient.Message(m.role.ToString(), m.content));
            // Choose extras only after any pending host switch. Never edit the
            // game's prompt or history, or decorate a structured reply.
            SearchMode search = SearchMode.Off;
            bool dialogue = generation.isDialog && string.IsNullOrEmpty(generation.grammar);
            if (dialogue && messages.Count > 0)
            {
                var profile = DialogueProfile.Find(service, model);
                profile.AddInstructions(messages);
                if (service == Service.Unsloth) search = profile.Search;
            }
            using var cancel = search == SearchMode.Ask ? new CancellationTokenSource(TimeSpan.FromMinutes(5)) : null;
            approval = cancel;
            CancellationToken token = cancel?.Token ?? CancellationToken.None;
            Task<string> completion = Task.Run(() => LocalClient.Complete(service, port, model, messages,
                generation.max_context_length, generation.max_length, generation.top_k == 1 ? 0 : generation.temperature,
                generation.top_p, generation.grammar, generation.stop_sequence, generation.useReasoning, key, dialogue, search, token));
            modelWork = completion;
            string text = await completion;
            Notice(LocalClient.ContextWarning);
            var result = new APIModelHandler.ChatCompletionsReponse { provider = Names[i] };
            result.choices.Add(new APIModelHandler.Choice
            {
                message = new APIModelHandler.Message(APIModelHandler.APIDialogElementType.assistant, text)
            });
            return result;
        }
        finally { approval = null; ModelGate.Release(); }
    }

    private static void ContextDescription(ref string __result)
    {
        var handler = InferenceServerSetupHandler.Instance;
        if (!handler || !handler.apiMode || !LocalRequests) return;
        __result = Provider.Value switch
        {
            Service.Ollama => "Ollama applies the selected context to each new chat request.",
            Service.LMStudio => "LM Studio applies the context when loading a model. Silverpine reloads its own instance after an edit. Resize preloaded instances in LM Studio.",
            Service.Strata => "Strata controls the model window. Silverpine uses the edited budget for history. Set a large enough context in Strata.",
            Service.Unsloth => "Unsloth Studio uses the edited context when Silverpine loads a model. Resize preloaded models in Unsloth Studio.",
            _ => "KoboldCpp uses the selected context up to its allocated size. Increase the host's context size to use a larger window."
        };
    }

    [HarmonyPrefix, HarmonyPatch(typeof(InferenceServerSetupHandler), "DisplayStartQuery")]
    private static bool StartSaved(InferenceServerSetupHandler __instance)
    {
        if (!Selected.Value) return true;
        startup?.Cancel();
        startup = new CancellationTokenSource();
        CheckSaved(__instance, startup);
        return false;
    }

    private static async void CheckSaved(InferenceServerSetupHandler handler, CancellationTokenSource attempt)
    {
        try
        {
            var service = Provider.Value;
            int i = (int)service;
            string saved = Models[i].Value;
            string message = "";
            List<string> ids = null;
            if (!string.IsNullOrEmpty(saved))
            {
                DialogBox.Instance.DisplayLoadingNoDialog();
                try
                {
                    ids = await LocalClient.ListModels(service, Ports[i].Value, attempt.Token, Keys[i]?.Value);
                    if (service == Service.Ollama && ids.Contains(saved))
                        await LocalClient.ValidateOllama(Ports[i].Value, saved, attempt.Token);
                }
                catch (Exception ex) { message = ex.Message; }
                if (attempt.IsCancellationRequested || !handler || handler != InferenceServerSetupHandler.Instance) return;
                if (message.Length == 0 && ids != null && ids.Contains(saved)) { StartModel(handler); return; }
            }
            OpenSetup(handler, message, "Play without AI", () =>
            {
                DialogBox.Instance.CloseBox();
                Traverse.Create(handler).Method("StartNoAIModelMode").GetValue();
            }, ids);
        }
        finally
        {
            if (startup == attempt) startup = null;
            attempt.Dispose();
        }
    }

    private static void StartModel(InferenceServerSetupHandler handler)
    {
        localSession = handler;
        DialogBox.Instance.CloseBox();
        Traverse.Create(handler).Method("StartAPIMode").GetValue();
    }

    private const string ChoicePrompt = "Please choose which option the game should use for AI processing.";

    [HarmonyPrefix, HarmonyPatch(typeof(DialogBox), nameof(DialogBox.DisplayTextNoDialog),
        typeof(string), typeof(DialogOption[])), HarmonyAfter(NovelAI)]
    private static void AddStartupOption(string text, ref DialogOption[] dialogOptions)
    {
        if (text != ChoicePrompt || dialogOptions.Any(o => o.label == "Use Local LLM")) return;
        var original = dialogOptions;
        var local = new DialogOption("Use Local LLM", () =>
            OpenSetup(InferenceServerSetupHandler.Instance, "", "Back",
                () => DialogBox.Instance.DisplayTextNoDialog(ChoicePrompt, original)));
        dialogOptions = original.Append(local).ToArray();
    }

    private static void OpenSetup(InferenceServerSetupHandler handler, string message, string cancelLabel, Action cancel,
        List<string> available = null)
    {
        DialogBox.Instance.DisplayLoadingNoDialog();
        var selector = Traverse.Create(SettingsUI.Instance).Field("aiProcessingMineButton").GetValue<MineButton>();
        LocalSettingsPanel.OpenDialog(selector, message, () =>
        {
            selector.SetValue(Option); // Runs the same provider and key listeners as a settings change.
            StartModel(handler);
        }, cancelLabel, cancel, available);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(InferenceServerSetupHandler), "StartLocalMode")]
    private static void TrackBundledServer(InferenceServerSetupHandler __instance) => bundledSession = __instance;

    [HarmonyPrefix, HarmonyPatch(typeof(InferenceServerSetupHandler), "OnApplicationQuit")]
    private static bool KeepExternalServer(InferenceServerSetupHandler __instance) =>
        bundledSession == __instance;
}
