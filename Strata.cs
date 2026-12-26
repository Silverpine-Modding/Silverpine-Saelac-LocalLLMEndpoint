using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Silverpine.LocalLLM;

internal static partial class LocalClient
{
    // Desktop has three distinct identifiers: the installed model, the
    // public chat model and the instance UUID used to release the worker.
    #pragma warning disable CS0649
    [DataContract] private sealed class StrataDesktop
    {
        [DataMember] public StrataInstalled installed;
        [DataMember] public StrataInstance[] instances;
        [DataMember] public StrataJob[] jobs;
    }
    [DataContract] private sealed class StrataInstalled { [DataMember] public StrataEntry[] models; }
    [DataContract] private sealed class StrataEntry
    {
        [DataMember] public string model;
        [DataMember] public bool ready;
    }
    [DataContract] private sealed class StrataInstance
    {
        [DataMember] public string model;
        [DataMember] public string apiModelId;
        [DataMember] public string id;
        [DataMember] public string status;
        [DataMember] public int context;
    }
    [DataContract] private sealed class StrataJob
    {
        [DataMember] public string id;
        [DataMember] public string state;
        [DataMember] public string error;
        [DataMember] public StrataResult result;
    }
    [DataContract] private sealed class StrataResult { [DataMember] public string instanceId; }
    [DataContract] private sealed class StrataServer
    {
        [DataMember] public string service;
        [DataMember] public string status;
        [DataMember] public string model;
        [DataMember] public bool? loaded;
        [DataMember] public StrataContext context;
    }
    [DataContract] private sealed class StrataContext { [DataMember] public int native; }
    #pragma warning restore CS0649
    [DataContract] private sealed class StrataOperation
    {
        [DataMember] public string kind = "load";
        [DataMember] public StrataArguments args;
    }
    [DataContract] private sealed class StrataArguments
    {
        [DataMember] public string model;
        // The default single-model operation stops every other Desktop instance.
        [DataMember] public bool multiple = true;
    }
    [DataContract] private sealed class EmptyBody { }

    private static async Task<StrataDesktop> Desktop(int port, CancellationToken token)
    {
        byte[] json;
        // A standalone server can require auth even for an unknown route.
        // Use its authenticated status endpoint to identify it in that case.
        try { json = await Send(port, "api/native", null, token, optional: true); }
        catch (ServerError ex) when (ex.Status is 401 or 403) { return null; }
        if (json == null) return null;
        var state = Read<StrataDesktop>(json);
        if (state.instances == null) throw new InvalidDataException("Expected a Strata Desktop instance list.");
        return state;
    }

    private static async Task<StrataServer> Terminal(int port, string key, CancellationToken token)
    {
        var state = Read<StrataServer>(await Send(port, "v1/status", null, token, bearer: key));
        if (state.service != "strata" || string.IsNullOrWhiteSpace(state.model) || state.loaded == null)
            throw new InvalidDataException("Check the Strata Desktop or Strata server port.");
        return state;
    }

    private static IEnumerable<string> InstalledModels(StrataDesktop state) =>
        (state.installed?.models ?? Array.Empty<StrataEntry>()).Where(m => m?.ready == true).Select(m => m.model)
        .Concat(state.instances.Where(i => i?.status == "ready").Select(i => i.model));

    private static async Task<IEnumerable<string>> StrataModels(int port, string key, CancellationToken token)
    {
        var state = await Desktop(port, token);
        if (state == null) return new[] { (await Terminal(port, key, token)).model };
        // Desktop's native catalog is separate from its authenticated public API.
        await PublicModels(port, key, token);
        return InstalledModels(state);
    }

    private static async Task PrepareStrata(int port, string model, int context, string key)
    {
        if (active?.IsCurrent(context) == true && active.Key == key) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var state = await Desktop(port, token);
        if (state == null)
        {
            var server = await Terminal(port, key, token);
            if (server.model != model) throw new InvalidOperationException("Strata is serving a different model. Refresh the list.");
            active = new ActiveModel(Service.Strata, port, model, model) { Terminal = true, Key = key };
            if (!server.loaded.Value)
            {
                await Send(port, "v1/load", Write(new ShowModel { model = model }), token, bearer: key);
                server = await Terminal(port, key, token);
                if (server.loaded != true || server.model != model) throw new InvalidOperationException("Strata did not load the selected model.");
            }
            active.Remember(context, WindowWarning("Strata", server.context?.native, context));
            return;
        }

        if (active?.PendingJob != null) state = await AwaitStrataJob(active, token);
        var running = FindStrataInstance(state, model, active?.ManagementId);
        if (running == null)
        {
            if (!InstalledModels(state).Contains(model))
                throw new InvalidOperationException("Strata no longer lists this model. Refresh the model list.");
            if (state.instances.Any(i => i?.model == model))
                throw new InvalidOperationException("The Strata model is busy or unavailable. Check its status in Strata.");
            var load = new StrataOperation { args = new StrataArguments { model = model } };
            var job = Read<StrataJob>(await Send(port, "api/native/operations", Write(load), token));
            if (string.IsNullOrEmpty(job.id)) throw new InvalidDataException("Strata returned no load job ID.");
            active = new ActiveModel(Service.Strata, port, model, null) { Key = key, PendingJob = job.id };
            state = await AwaitStrataJob(active, token);
            running = FindStrataInstance(state, model, active.ManagementId);
        }
        if (running == null || string.IsNullOrEmpty(running.apiModelId) || string.IsNullOrEmpty(running.id))
            throw new InvalidOperationException("Strata did not return a ready model instance.");
        active = new ActiveModel(Service.Strata, port, model, running.apiModelId) { Key = key, ManagementId = running.id };
        active.Remember(context, WindowWarning("Strata", running.context, context));
    }

    private static StrataInstance FindStrataInstance(StrataDesktop state, string model, string id)
    {
        var ready = state.instances.Where(i => i?.model == model && i.status == "ready").ToArray();
        return ready.FirstOrDefault(i => i.id == id) ?? ready.FirstOrDefault(i => i.apiModelId == model)
            ?? (ready.Length == 1 ? ready[0] : null);
    }

    private static async Task<StrataDesktop> AwaitStrataJob(ActiveModel owner, CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(700, token);
            var state = await Desktop(owner.Port, token);
            var job = state?.jobs?.FirstOrDefault(j => j?.id == owner.PendingJob);
            if (job?.state == "running") continue;
            owner.PendingJob = null;
            if (job?.state != "done")
            {
                if (job != null && active == owner) active = null;
                throw new InvalidOperationException(job?.error ?? "Strata could not confirm the model load.");
            }
            owner.ManagementId = job.result?.instanceId;
            return state;
        }
    }

    private static async Task ReleaseStrata(ActiveModel old, CancellationToken token)
    {
        if (old.Terminal)
        {
            var status = await Terminal(old.Port, old.Key, token);
            if (status.model != old.Model || !status.loaded.Value) return;
            var reply = Read<StrataServer>(await Send(old.Port, "v1/unload", Write(new ShowModel { model = old.Model }), token, bearer: old.Key));
            if (reply.status == "unsupported") throw new InvalidOperationException("This Strata server requires a manual unload.");
            if (reply.loaded == false && reply.model == old.Model) return;
            do
            {
                status = await Terminal(old.Port, old.Key, token);
                if (status.model != old.Model || !status.loaded.Value) return;
                await Task.Delay(300, token);
            } while (true);
        }
        var state = old.PendingJob == null ? await Desktop(old.Port, token) : await AwaitStrataJob(old, token);
        if (state == null) throw new InvalidOperationException("Check the Strata Desktop port before switching.");
        var matches = state.instances.Where(i => i?.model == old.Model &&
            (old.ManagementId == null || i.id == old.ManagementId)).ToArray();
        if (matches.Length == 0) return;
        string id = matches[0].id;
        if (matches.Length != 1 || string.IsNullOrEmpty(id) || id.Any(c => !char.IsLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("Cannot identify the Strata instance to unload.");
        var json = await Send(old.Port, $"api/native/instances/{id}/unload", Write(new EmptyBody()), token);
        var after = Read<StrataDesktop>(json);
        while (after?.instances == null || after.instances.Any(i => i?.id == id))
        {
            await Task.Delay(350, token);
            after = await Desktop(old.Port, token);
        }
    }
}
