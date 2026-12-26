using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Silverpine.LocalLLM;

internal static partial class LocalClient
{
    // Unsloth's capabilities are an object, unlike Ollama's string array.
    // Read only the public model fields needed for local text generation.
    #pragma warning disable CS0649
    [DataContract] private sealed class PublicCatalog { [DataMember] public PublicModel[] data; }
    [DataContract] private sealed class PublicModel
    {
        [DataMember] public string id;
        [DataMember] public string owned_by;
        [DataMember] public string alias_for;
        [DataMember] public string task;
        [DataMember] public string quant;
        [DataMember] public bool? loaded;
        [DataMember] public int? context_length;
        [DataMember] public int? max_context_length;
    }
    [DataContract] private sealed class UnslothResponse
    {
        [DataMember] public int? context_length;
    }
    #pragma warning restore CS0649

    [DataContract] private sealed class UnslothLoad
    {
        [DataMember] public string model_path;
        [DataMember(EmitDefaultValue = false)] public string gguf_variant;
        [DataMember] public int max_seq_length;
        [DataMember] public bool use_saved_settings = true;
        [DataMember] public bool require_idle = true;
    }
    [DataContract] private sealed class UnslothUnload { [DataMember] public string model_path; }

    private static string WindowWarning(string host, int? allocated, int requested) =>
        allocated > 0 && allocated < requested
            ? $"{host} allocated {allocated} tokens. Silverpine's context is {requested}. Adjust the model window in {host}."
            : null;

    private static async Task<PublicModel[]> PublicModels(int port, string key, CancellationToken token) =>
        Read<PublicCatalog>(await Send(port, "v1/models", null, token, bearer: key)).data
            ?? throw new InvalidDataException("Expected a model list from /v1/models.");

    private static async Task<PublicModel[]> UnslothModels(int port, string key, CancellationToken token)
    {
        var rows = await PublicModels(port, key, token);
        // Only local models carry a loaded flag. The same catalog can include
        // connected cloud providers, aliases, image generators and speech models.
        return rows.Where(m => m != null && !string.IsNullOrWhiteSpace(m.id) && m.loaded.HasValue &&
            string.IsNullOrEmpty(m.alias_for) && (string.IsNullOrEmpty(m.owned_by) ||
            m.owned_by == "unsloth-studio" || m.owned_by == "unsloth") &&
            (string.IsNullOrEmpty(m.task) || m.task == "chat" || m.task == "text-generation" ||
             m.task == "image-text-to-text")).ToArray();
    }

    private static async Task PrepareUnsloth(int port, string model, int context, string key)
    {
        if (active?.IsCurrent(context) == true && active.Key == key) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var rows = await UnslothModels(port, key, token);
        var selected = rows.FirstOrDefault(m => m.id == model)
            ?? throw new InvalidOperationException("Unsloth Studio no longer lists this local chat model. Refresh the list.");
        bool ours = active?.LoadedByGame == true && active.ManagementId == selected.quant;
        int desired = selected.max_context_length > 0 ? Math.Min(context, selected.max_context_length.Value) : context;
        bool loaded = selected.loaded.Value;
        if (loaded && ours && active.RequestedContext != context && selected.context_length != desired)
        {
            await ReleaseUnsloth(active, token);
            loaded = false;
            active = null;
        }
        int? allocated = selected.context_length;
        if (!loaded)
        {
            // A direct /load replaces the primary slot. Leave unrelated jobs alone.
            if (rows.Any(m => m.loaded == true && m.id != model &&
                !(ours && m.quant == selected.quant && IsQuantPair(m.id, model, m.quant))))
                throw new InvalidOperationException("Another model is running in Unsloth Studio. Unload it before starting this one.");
            // Resolve a catalog pin (repo:QUANT) into the two native load fields.
            string path = model;
            if (!string.IsNullOrEmpty(selected.quant) && model.EndsWith(":" + selected.quant, StringComparison.OrdinalIgnoreCase))
                path = model.Substring(0, model.Length - selected.quant.Length - 1);
            var load = new UnslothLoad { model_path = path, gguf_variant = selected.quant, max_seq_length = desired };
            active = new ActiveModel(Service.Unsloth, port, model, model)
                { Key = key, ManagementId = selected.quant, LoadedByGame = true };
            var response = Read<UnslothResponse>(await Send(port, "api/inference/load", Write(load), token, bearer: key));
            var current = (await UnslothModels(port, key, token)).FirstOrDefault(m => m.id == model && m.loaded == true);
            if (current == null || !SameQuant(active, current))
                throw new InvalidOperationException("Unsloth Studio did not confirm the selected model and quantization.");
            active.ManagementId = current.quant;
            allocated = current.context_length ?? response.context_length;
        }
        else
        {
            active = new ActiveModel(Service.Unsloth, port, model, model)
                { Key = key, ManagementId = selected.quant, LoadedByGame = ours };
        }
        active.Remember(context, WindowWarning("Unsloth Studio", allocated, context));
    }

    private static bool IsQuantPair(string a, string b, string quant) => !string.IsNullOrEmpty(quant)
        && (a + ":" + quant == b || b + ":" + quant == a);

    private static bool SameQuant(ActiveModel old, PublicModel model) =>
        string.IsNullOrEmpty(old.ManagementId) || string.Equals(old.ManagementId, model.quant, StringComparison.OrdinalIgnoreCase);

    private static async Task ReleaseUnsloth(ActiveModel old, CancellationToken token)
    {
        async Task<bool> Running() => (await UnslothModels(old.Port, old.Key, token))
            .Any(m => m.id == old.Model && m.loaded == true && SameQuant(old, m));
        if (!await Running()) return;
        await Send(old.Port, "api/inference/unload", Write(new UnslothUnload { model_path = old.Model }),
            token, bearer: old.Key);
        while (await Running()) await Task.Delay(350, token);
    }
}
