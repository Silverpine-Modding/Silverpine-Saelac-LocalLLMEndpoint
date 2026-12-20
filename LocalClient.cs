using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Silverpine.LocalLLM;

internal enum Service { KoboldCpp, Ollama, LMStudio }

internal static partial class LocalClient
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromMinutes(5) };

    [DataContract]
    internal sealed class Message
    {
        [DataMember] public string role;
        [DataMember] public string content;
        public Message(string role, string content) { this.role = role; this.content = content; }
    }

    [DataContract]
    private sealed class Request
    {
        [DataMember] public string model;
        [DataMember] public List<Message> messages;
        [DataMember] public int max_tokens;
        [DataMember] public float temperature;
        [DataMember] public float top_p;
        [DataMember(EmitDefaultValue = false)] public string[] stop;
        [DataMember] public bool stream = false;
        [DataMember(EmitDefaultValue = false)] public int max_context_length;
        [DataMember(EmitDefaultValue = false)] public string grammar;
    }

    [DataContract] private sealed class OllamaRequest
    {
        [DataMember] public string model;
        [DataMember] public List<Message> messages;
        [DataMember] public OllamaOptions options;
        [DataMember] public bool stream = false;
        [DataMember(EmitDefaultValue = false)] public bool? think;
    }
    [DataContract] private sealed class OllamaOptions
    {
        [DataMember] public int num_ctx;
        [DataMember] public int num_predict;
        [DataMember] public float temperature;
        [DataMember] public float top_p;
        [DataMember(EmitDefaultValue = false)] public string[] stop;
    }
    [DataContract] private sealed class LoadModel
    {
        [DataMember] public string model;
        [DataMember] public int context_length;
        [DataMember] public bool echo_load_config = true;
    }
    [DataContract] private sealed class ShowModel { [DataMember] public string model; }

    // These response fields are populated by DataContractJsonSerializer.
    #pragma warning disable CS0649
    [DataContract] private sealed class Model
    {
        [DataMember] public string id;
        [DataMember] public string key;
        [DataMember] public string name;
        [DataMember] public string model;
        [DataMember] public string type;
        [DataMember] public string[] capabilities;
        [DataMember] public int? max_context_length;
        [DataMember] public Instance[] loaded_instances;
    }
    [DataContract] private sealed class NativeModels { [DataMember] public Model[] models; }
    [DataContract] private sealed class Instance { [DataMember] public string id; [DataMember] public LoadConfig config; }
    [DataContract] private sealed class LoadConfig { [DataMember] public int context_length; }
    [DataContract] private sealed class Loaded { [DataMember] public string instance_id; [DataMember] public LoadConfig load_config; }
    [DataContract] private sealed class OllamaReply { [DataMember] public Message message; }
    [DataContract] private sealed class Models { [DataMember] public Model[] data; }
    [DataContract] private sealed class Choice { [DataMember] public Message message; }
    [DataContract] private sealed class Reply { [DataMember] public Choice[] choices; }
    [DataContract] private sealed class ErrorBody { [DataMember] public ErrorDetail error; }
    [DataContract] private sealed class OllamaError { [DataMember] public string error; }
    [DataContract] private sealed class ErrorDetail { [DataMember] public string message; }
    #pragma warning restore CS0649

    internal static Task<List<string>> ListModels(Service service, int port, CancellationToken cancel) =>
        Task.Run(() => Discover(service, port, cancel), cancel);

    private static async Task<List<string>> Discover(Service service, int port, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            IEnumerable<string> ids;
            if (service == Service.Ollama)
            {
                var models = Read<NativeModels>(await Send(port, "api/tags", null, deadline.Token));
                ids = models.models?.Where(m => m != null && CanGenerate(m)).Select(m => m.name ?? m.model);
            }
            else if (service == Service.KoboldCpp)
            {
                var configs = await KoboldConfigs(port, deadline.Token);
                ids = configs.Any(s => !string.IsNullOrWhiteSpace(s) && s != "unload_model")
                    ? configs.Where(s => s != "unload_model") : await CompatibleIds(port, deadline.Token);
            }
            else
            {
                Model[] catalog = await StudioCatalog(port, deadline.Token);
                ids = catalog != null ? catalog.Where(m => m?.type == "llm").Select(m => m.key)
                    : await CompatibleIds(port, deadline.Token);
            }
            if (ids == null) throw new InvalidDataException("The server did not return a model list.");
            return ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal).ToList();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"No model list received from port {port} within 8 seconds.");
        }
    }

    private static bool CanGenerate(Model model) =>
        model.capabilities == null || model.capabilities.Length == 0 ||
        model.capabilities.Contains("completion", StringComparer.OrdinalIgnoreCase);

    // A stale Ollama manifest can still appear in /api/tags after its local
    // weights have been removed. Check the selected model before releasing VRAM.
    internal static Task ValidateOllama(int port, string model, CancellationToken cancel) => Task.Run(async () =>
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var payload = Write(new ShowModel { model = model });
            var info = Read<Model>(await Send(port, "api/show", payload, deadline.Token));
            if (!CanGenerate(info)) throw new InvalidDataException($"Ollama model '{model}' does not support chat.");
        }
        catch (ServerError ex) when (ex.Status == 404)
        {
            throw new InvalidDataException($"Ollama could not open '{model}'. Check the installed model or choose another.", ex);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"Ollama timed out checking '{model}'.");
        }
    }, cancel);

    private static async Task<IEnumerable<string>> CompatibleIds(int port, CancellationToken token)
    {
        var models = Read<Models>(await Send(port, "v1/models", null, token));
        if (models.data == null) throw new InvalidDataException("Expected a list of models from /v1/models.");
        return models.data.Where(m => m != null && m.type != "embedding" && m.type != "embeddings")
            .Select(m => m.id);
    }

    internal static async Task<string> Complete(Service service, int port, string model, List<Message> messages,
        int context, int maxTokens, float temperature, float topP, string grammar, string[] stops, bool reasoning)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Select and apply a Local LLM model in Settings.");
        if (messages.Count == 0)
            throw new InvalidDataException("Silverpine supplied an empty prompt.");
        await ReleaseExcept(service, port, model);

        // Chat templates differ in whether a trailing assistant message starts a new
        // turn or continues it. Ask for the full answer, then return only its suffix.
        string prefill = "";
        if (messages[messages.Count - 1].role == "assistant")
        {
            prefill = messages[messages.Count - 1].content;
            if (service != Service.KoboldCpp) messages.RemoveAt(messages.Count - 1);
        }
        if (service != Service.KoboldCpp && (!string.IsNullOrEmpty(grammar) || !string.IsNullOrEmpty(prefill)))
        {
            if (messages.Count == 0 || messages[messages.Count - 1].role != "user")
                messages.Add(new Message("user", ""));
            Message user = messages[messages.Count - 1];
            if (!string.IsNullOrEmpty(grammar))
                user.content += "\n\nFollow this output grammar:\n" + grammar;
            if (!string.IsNullOrEmpty(prefill))
                user.content += "\n\nBegin your answer with the following exact text and continue it:\n" + prefill;
        }
        string[] allStops = (stops ?? Array.Empty<string>()).Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal).ToArray();
        // Dialogue lists every other NPC as a stop. Keep the newline in the
        // small server-side set even when dozens of speaker names precede it.
        var selectedStops = new List<string>(4);
        if (allStops.Contains("\n") && !prefill.Contains("\n")) selectedStops.Add("\n");
        foreach (string stop in allStops)
        {
            if (selectedStops.Count == 4) break;
            if (stop != "\n" && !prefill.Contains(stop)) selectedStops.Add(stop);
        }
        string[] serverStops = selectedStops.Count == 0 ? null : selectedStops.ToArray();
        maxTokens = maxTokens > 0 ? maxTokens : 512;
        string answer;
        if (service == Service.Ollama)
        {
            // Some models reject explicit think=true. Request the default reasoning
            // behavior for those tasks and turn thinking off for normal dialogue.
            var request = new OllamaRequest
            {
                model = model,
                messages = messages,
                think = reasoning ? null : false,
                options = new OllamaOptions
                {
                    num_ctx = context, num_predict = maxTokens, temperature = temperature,
                    top_p = topP, stop = serverStops
                }
            };
            active ??= new ActiveModel(service, port, model, model);
            answer = Read<OllamaReply>(await Send(port, "api/chat", Write(request), CancellationToken.None)).message?.content;
        }
        else
        {
            if (service == Service.LMStudio) await PrepareStudio(port, model, context);
            else await PrepareKobold(port, model, context);
            var request = new Request
            {
                model = active.Instance, messages = messages, max_tokens = maxTokens,
                temperature = temperature, top_p = topP, stop = serverStops,
                max_context_length = service == Service.KoboldCpp ? context : 0,
                grammar = service == Service.KoboldCpp && !string.IsNullOrEmpty(grammar) ? grammar : null
            };
            try
            {
                answer = await Chat(port, request);
            }
            catch (ServerError ex) when (service == Service.LMStudio && ex.Status == 404)
            {
                // A host can evict an instance between turns. Retry only a
                // rejected request, never a timeout or a completed generation.
                active.Invalidate();
                await PrepareStudio(port, model, context);
                request.model = active.Instance;
                answer = await Chat(port, request);
            }
            catch (IOException)
            {
                active.Invalidate();
                throw;
            }
        }
        if (string.IsNullOrWhiteSpace(answer))
            throw new InvalidDataException($"Model '{model}' returned no answer text.");
        answer = answer.TrimStart('\r', '\n');
        string prefix = prefill.TrimStart('\r', '\n');
        if (prefix.Length > 0 && answer.StartsWith(prefix, StringComparison.Ordinal))
            answer = answer.Substring(prefix.Length).TrimStart('\r', '\n');
        int end = answer.Length;
        foreach (string stop in allStops)
        {
            int index = answer.IndexOf(stop, StringComparison.Ordinal);
            if (index >= 0) end = Math.Min(end, index);
            if (end == 0) break;
        }
        string output = answer.Substring(0, end);
        if (string.IsNullOrWhiteSpace(output))
            throw new InvalidDataException("The model stopped before producing an answer. Check its chat template.");
        return output;
    }

    private static async Task<string> Chat(int port, Request request)
    {
        byte[] json = await Send(port, "v1/chat/completions", Write(request), CancellationToken.None);
        return Read<Reply>(json).choices?.FirstOrDefault()?.message?.content;
    }

    private static class Json<T>
    {
        internal static readonly DataContractJsonSerializer Serializer = new(typeof(T));
    }

    private static HttpContent Write<T>(T value)
    {
        using var buffer = new MemoryStream();
        var serializer = Json<T>.Serializer;
        lock (serializer) serializer.WriteObject(buffer, value);
        var content = new ByteArrayContent(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private sealed class ServerError : IOException
    {
        internal readonly int Status;
        internal ServerError(int port, int status, string reason)
            : base($"Port {port} returned HTTP {status} ({reason}).") { Status = status; }
    }

    private static async Task<byte[]> Send(int port, string path, HttpContent payload, CancellationToken cancel,
        bool optional = false, string adminPassword = null)
    {
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post,
            $"http://127.0.0.1:{port}/{path}");
        if (!string.IsNullOrWhiteSpace(adminPassword) && path.StartsWith("api/admin/", StringComparison.Ordinal))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminPassword);
        request.Content = payload;
        HttpResponseMessage result;
        try { result = await Client.SendAsync(request, cancel); }
        catch (HttpRequestException ex) { throw new IOException($"Cannot reach port {port}. Check the server and port.", ex); }
        catch (OperationCanceledException ex) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"The local server on port {port} timed out.", ex);
        }
        using (result)
        {
            if (optional && (int)result.StatusCode is 404 or 405 or 501) return null;
            byte[] body = await result.Content.ReadAsByteArrayAsync();
            if (result.IsSuccessStatusCode) return body;
            string reason = result.ReasonPhrase;
            try { reason = Read<ErrorBody>(body)?.error?.message ?? reason; }
            catch (InvalidDataException) { }
            if (reason == result.ReasonPhrase)
            {
                try { reason = Read<OllamaError>(body)?.error ?? reason; }
                catch (InvalidDataException) { }
            }
            throw new ServerError(port, (int)result.StatusCode, reason);
        }
    }

    private static T Read<T>(byte[] json) where T : class
    {
        using var buffer = new MemoryStream(json, writable: false);
        var serializer = Json<T>.Serializer;
        try
        {
            lock (serializer)
                return serializer.ReadObject(buffer) as T ?? throw new InvalidDataException("The local server returned an empty response.");
        }
        catch (SerializationException ex)
        {
            throw new InvalidDataException("Invalid JSON from the local server. Check the selected service and port.", ex);
        }
    }
}
