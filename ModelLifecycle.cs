using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Silverpine.LocalLLM;

internal static partial class LocalClient
{
    private static ActiveModel active;
    internal static bool HasModel => active != null;
    internal static string ContextWarning => active?.Warning;
    internal static Func<string> KoboldAdminToken;

    // Applying a replacement key keeps the same instance. A switch or exit
    // may need the new credential before another generation has run.
    internal static void UpdateActiveKey(Service service, int port, string model, string key)
    {
        if (active != null && active.Service == service && active.Port == port && active.Model == model)
            active.Key = key;
    }

    private sealed class ActiveModel
    {
        internal readonly Service Service;
        internal readonly int Port;
        internal readonly string Model;
        internal string Instance;
        internal string Key;
        internal string ManagementId;
        internal string PendingJob;
        internal bool Terminal;
        internal bool LoadedByGame;
        internal int RequestedContext;
        internal string Warning;
        private long validUntil;

        internal bool IsCurrent(int context) =>
            context == RequestedContext && Stopwatch.GetTimestamp() < validUntil;

        internal void Remember(int context, string warning)
        {
            RequestedContext = context;
            Warning = warning;
            validUntil = Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency;
        }

        internal void Invalidate() => validUntil = 0;

        internal ActiveModel(Service service, int port, string model, string instance)
        {
            Service = service;
            Port = port;
            Model = model;
            Instance = instance;
        }
    }

    [DataContract] private sealed class UnloadStudio { [DataMember] public string instance_id; }
    [DataContract] private sealed class UnloadOllama
    {
        [DataMember] public string model;
        [DataMember] public int keep_alive = 0;
        [DataMember] public bool stream = false;
    }
    [DataContract] private sealed class SwitchKobold { [DataMember] public string filename; }
    #pragma warning disable CS0649
    [DataContract] private sealed class KoboldAck { [DataMember] public bool success; }
    [DataContract] private sealed class KoboldState
    {
        [DataMember] public bool? llm;
        [DataMember] public string result;
        [DataMember] public int? admin;
    }
    [DataContract] private sealed class KoboldLimit { [DataMember] public int value; }
    #pragma warning restore CS0649

    internal static async Task ReleaseExcept(Service? service = null, int port = 0, string model = null)
    {
        var old = active;
        if (old == null || (old.Service == service && old.Port == port && old.Model == model)) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        try
        {
            if (old.Service == Service.LMStudio) await ReleaseStudio(old, token);
            else if (old.Service == Service.Strata) await ReleaseStrata(old, token);
            else if (old.Service == Service.Unsloth) await ReleaseUnsloth(old, token);
            else if (old.Service == Service.Ollama)
            {
                async Task<bool> Running()
                {
                    var state = Read<NativeModels>(await Send(old.Port, "api/ps", null, token));
                    if (state.models == null) throw new InvalidDataException("Ollama omitted its running model list.");
                    return state.models.Any(m => m?.name == old.Model || m?.model == old.Model);
                }
                if (await Running())
                {
                    await Send(old.Port, "api/generate", Write(new UnloadOllama { model = old.Model }), token);
                    while (await Running()) await Task.Delay(300, token);
                }
            }
            else
            {
                var state = await KoboldStatus(old.Port, token);
                if (state?.llm != false)
                {
                    if (state?.admin == 0)
                        throw new InvalidOperationException("KoboldCpp needs Model Administration for unloading.");
                    await SwitchKoboldConfig(old.Port, "unload_model", state, token);
                    await WaitForKobold(old.Port, false, token);
                }
            }
        }
        catch (IOException ex) when (ex.GetBaseException() is SocketException socket &&
            socket.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // A stopped local server has no model instance left for this client to release.
        }
        catch (Exception ex)
        {
            old.Invalidate();
            throw new InvalidOperationException($"Unload {old.Model} on port {old.Port} before switching. {ex.Message}", ex);
        }
        active = null;
    }

    private static async Task<Model[]> StudioCatalog(int port, CancellationToken token)
    {
        byte[] json = await Send(port, "api/v1/models", null, token, optional: true);
        if (json == null) return null;
        return Read<NativeModels>(json).models ?? throw new InvalidDataException("LM Studio omitted its model catalog.");
    }

    private static async Task PrepareStudio(int port, string key, int context)
    {
        if (active?.IsCurrent(context) == true) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var catalog = await StudioCatalog(port, deadline.Token);
        if (catalog == null)
        {
            active = new ActiveModel(Service.LMStudio, port, key, key);
            active.Remember(context, "This LM Studio server manages context and unloading through its own interface.");
            return;
        }
        var model = catalog.FirstOrDefault(m => m?.key == key)
            ?? throw new InvalidDataException($"LM Studio no longer lists '{key}'. Refresh the model list.");
        int desired = model.max_context_length > 0 ? Math.Min(context, model.max_context_length.Value) : context;
        var instances = model.loaded_instances ?? Array.Empty<Instance>();
        var current = instances.FirstOrDefault(i => i?.id != null && i.id == active?.Instance);
        bool ours = current != null && active.LoadedByGame;
        if (ours && active.RequestedContext != context && current.config?.context_length != desired)
        {
            // Reload only the instance we started. Never replace a preloaded
            // instance just because the user changed Silverpine's token budget.
            using var resize = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await ReleaseStudio(active, resize.Token);
            instances = instances.Where(i => i != current).ToArray();
            current = null;
            active = null;
            ours = false;
        }
        current ??= instances.Where(i => !string.IsNullOrEmpty(i?.id))
            .OrderByDescending(i => i.config?.context_length ?? 0).FirstOrDefault();
        int? allocated;
        if (current != null)
        {
            active = new ActiveModel(Service.LMStudio, port, key, current.id) { LoadedByGame = ours };
            allocated = current.config?.context_length;
        }
        else
        {
            // Keep the key on an interrupted load so the next switch can still
            // find the instance if the host finished before its response was lost.
            active = new ActiveModel(Service.LMStudio, port, key, null) { LoadedByGame = true };
            var request = new LoadModel { model = key, context_length = desired };
            var result = Read<Loaded>(await Send(port, "api/v1/models/load", Write(request), CancellationToken.None));
            if (string.IsNullOrEmpty(result.instance_id))
                throw new InvalidDataException("LM Studio returned no loaded instance ID.");
            active.Instance = result.instance_id;
            allocated = result.load_config?.context_length ?? desired;
        }
        string warning = allocated > 0 && allocated < context
            ? $"LM Studio allocated {allocated} tokens for '{key}'. Silverpine's context is {context}." : null;
        active.Remember(context, warning);
    }

    private static async Task ReleaseStudio(ActiveModel old, CancellationToken token)
    {
        async Task<bool> Running()
        {
            var catalog = await StudioCatalog(old.Port, token);
            if (catalog == null)
            {
                if (!(await CompatibleIds(old.Port, token)).Contains(old.Model)) return false;
                throw new InvalidDataException("Unload the model or stop this legacy LM Studio server.");
            }
            var model = catalog.FirstOrDefault(m => m?.key == old.Model);
            if (model == null) return false;
            var instances = model.loaded_instances ?? throw new InvalidDataException("LM Studio omitted its instance list.");
            if (old.Instance == null)
            {
                if (instances.Length == 0) return false;
                if (instances.Length != 1 || string.IsNullOrEmpty(instances[0]?.id))
                    throw new InvalidDataException("Multiple instances found after an interrupted load. Check LM Studio.");
                old.Instance = instances[0].id;
            }
            return instances.Any(i => i?.id == old.Instance);
        }
        if (!await Running()) return;
        await Send(old.Port, "api/v1/models/unload", Write(new UnloadStudio { instance_id = old.Instance }), token);
        while (await Running()) await Task.Delay(300, token);
    }

    private static async Task PrepareKobold(int port, string model, int context)
    {
        if (active?.IsCurrent(context) == true) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var state = await KoboldStatus(port, token);
        if (active == null || state?.llm == false)
        {
            string[] configs = state?.admin == 0 ? Array.Empty<string>() : await KoboldConfigs(port, token, state);
            if (configs.Contains(model))
            {
                // With only initial_model available the running model is already
                // the requested one. Reloading it can cost several seconds.
                bool alreadyLoaded = state?.llm == true && model == "initial_model" &&
                    configs.All(name => name == "initial_model" || name == "unload_model");
                if (!alreadyLoaded)
                {
                    await SwitchKoboldConfig(port, model, state, token);
                    active = new ActiveModel(Service.KoboldCpp, port, model, model);
                    await WaitForKobold(port, true, token);
                }
            }
            else if (state?.llm == false || !(await CompatibleIds(port, token)).Contains(model))
                throw new InvalidOperationException("The selected KoboldCpp model is unavailable. Refresh the model list.");
            active ??= new ActiveModel(Service.KoboldCpp, port, model, model);
        }
        await CheckKoboldContext(active, context);
    }

    private static string AdminPassword(KoboldState state) =>
        string.Equals(state?.result, "KoboldCpp", StringComparison.OrdinalIgnoreCase) && state.admin != 0
            ? KoboldAdminToken?.Invoke() : null;

    private static async Task<string[]> KoboldConfigs(int port, CancellationToken token, KoboldState state = null)
    {
        try
        {
            // The port can be a draft typed into the UI. Query the public version
            // endpoint before sending an admin password to a new listener.
            if (state == null && !string.IsNullOrWhiteSpace(KoboldAdminToken?.Invoke()))
                state = await KoboldStatus(port, token);
            byte[] json = await Send(port, "api/admin/list_options", null, token, optional: true,
                adminPassword: AdminPassword(state));
            return json == null ? Array.Empty<string>() : Read<string[]>(json);
        }
        catch (ServerError ex) when (ex.Status == 401 || ex.Status == 403) { return Array.Empty<string>(); }
    }

    private static async Task<KoboldState> KoboldStatus(int port, CancellationToken token)
    {
        byte[] json = await Send(port, "api/extra/version", null, token, optional: true);
        return json == null ? null : Read<KoboldState>(json);
    }

    private static async Task SwitchKoboldConfig(int port, string config, KoboldState state, CancellationToken token)
    {
        byte[] json = await Send(port, "api/admin/reload_config", Write(new SwitchKobold { filename = config }),
            token, optional: true, adminPassword: AdminPassword(state));
        if (json == null || !Read<KoboldAck>(json).success)
            throw new InvalidOperationException("Enable KoboldCpp Model Administration and set its admin directory and optional admin password, or unload the model in KoboldCpp.");
    }

    private static async Task WaitForKobold(int port, bool loaded, CancellationToken token)
    {
        int confirmations = 0;
        while (confirmations < 3)
        {
            await Task.Delay(500, token);
            try { confirmations = (await KoboldStatus(port, token))?.llm == loaded ? confirmations + 1 : 0; }
            catch (IOException) { confirmations = 0; } // The worker can briefly be unavailable during a reload.
        }
    }

    private static async Task CheckKoboldContext(ActiveModel model, int requested)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string warning = null;
        try
        {
            byte[] json = await Send(model.Port, "api/extra/true_max_context_length", null, timeout.Token, optional: true);
            int limit = json == null ? 0 : Read<KoboldLimit>(json).value;
            if (limit > 0 && limit < requested)
                warning = $"KoboldCpp allocated {limit} tokens. Restart the host with --contextsize {requested} to match Silverpine.";
        }
        catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is OperationCanceledException)
        {
            // Older compatible hosts can generate without advertising their allocation.
        }
        model.Remember(requested, warning);
    }
}
