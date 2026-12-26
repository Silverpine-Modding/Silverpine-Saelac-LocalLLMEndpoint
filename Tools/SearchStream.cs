using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Silverpine.LocalLLM;

// Unsloth pauses the HTTP stream at tool_start. The decision goes over a
// second connection, scoped to this one conversation turn and one call ID.
internal static class SearchStream
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromMinutes(5) };

    private static HttpRequestMessage Post(int port, string path, string key, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/{path}") { Content = content };
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    internal static async Task<string> Run(int port, string key, string session, HttpContent body, CancellationToken cancel)
    {
        using var request = Post(port, "v1/chat/completions", key, body);
        request.Headers.Add("X-Unsloth-Events", "1");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new IOException($"Unsloth did not open the approval stream (HTTP {(int)response.StatusCode}). Check the API key and Studio version.");

        using var abort = cancel.Register(response.Dispose);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
        var answer = new StringBuilder();
        var data = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            string line = await reader.ReadLineAsync();
            if (line == null) throw new IOException("Unsloth closed the approval stream before the reply finished.");
            if (line.Length != 0)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                if (data.Length > 0) data.Append('\n');
                data.Append(line.Substring(5).TrimStart(' '));
                if (data.Length > 4 * 1024 * 1024) throw new IOException("Unsloth sent an oversized stream event.");
                continue;
            }
            if (data.Length == 0) continue;
            string payload = data.ToString();
            data.Clear();
            if (payload == "[DONE]") return answer.ToString();
            var frame = Parse(payload);
            string kind = (string)frame["type"];
            if (kind == "error" || frame["error"] != null)
                throw new IOException("Unsloth reported a tool or chat error. No automatic retry was made.");
            if (kind == "tool_start")
            {
                string id = (string)frame["approval_id"];
                if ((bool?)frame["awaiting_confirmation"] != true || string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    throw new IOException("Unsloth did not supply a new pending tool approval.");
                answer.Clear();
                bool allow = (string)frame["tool_name"] == "web_search" &&
                    Reviewable(frame["arguments"] as JObject, out string title, out string text) &&
                    await SearchPrompt.Ask(title, text, cancel);
                await Resolve(port, key, session, id, allow, cancel);
                continue;
            }
            if (frame["choices"] is JArray choices && choices.Count > 0 &&
                choices[0]?["delta"]?["content"] is JValue piece && piece.Type == JTokenType.String)
                answer.Append((string)piece);
        }
    }

    private static JObject Parse(string payload)
    {
        // A query that looks like an ISO timestamp must remain the exact string.
        try
        {
            using var json = new JsonTextReader(new StringReader(payload)) { DateParseHandling = DateParseHandling.None };
            return JObject.Load(json, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        }
        catch (JsonException) { throw new IOException("Unsloth returned an unreadable approval event."); }
    }

    private static bool Reviewable(JObject args, out string title, out string text)
    {
        title = text = null;
        if (args == null) return false;
        // Studio normalizes web_search to one query or URL. Never approve
        // additional hidden arguments, image batches or unparsed fragments.
        bool url = args["url"] != null;
        if (args[url ? "url" : "query"]?.Type != JTokenType.String) return false;
        text = (string)args[url ? "url" : "query"];
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2048) return false;
        foreach (char c in text)
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        title = url ? "Allow this URL to be opened?" : "Allow this web search?";
        if (url)
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var link) ||
                (link.Scheme != "https" && link.Scheme != "http")) return false;
            if (args.Count == 2 && args["start"]?.Type == JTokenType.Integer)
            {
                title = $"Allow this URL from offset {args["start"]}?";
                return true;
            }
        }
        return args.Count == 1;
    }

    private static async Task Resolve(int port, string key, string session, string id, bool allow, CancellationToken cancel)
    {
        var body = new JObject { ["approval_id"] = id, ["session_id"] = session, ["decision"] = allow ? "allow" : "deny" };
        using var request = Post(port, "api/inference/tool-confirm", key,
            new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await Client.SendAsync(request, deadline.Token);
        if (!response.IsSuccessStatusCode || (bool?)Parse(await response.Content.ReadAsStringAsync())["resolved"] != true)
            throw new IOException("Unsloth could not confirm the decision. The request will not be retried.");
    }
}
