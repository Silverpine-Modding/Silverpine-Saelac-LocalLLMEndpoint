using BepInEx;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace Silverpine.LocalLLM;

internal enum Placement { Disabled, Prepend, Append }
internal enum SearchMode { Off, Ask, Always }

// The menu publishes immutable profiles. With the optional menu absent the
// endpoint keeps its original behavior, including no web access.
[DataContract]
internal sealed class DialogueProfile
{
    private static readonly DialogueProfile Empty = new();
    private static DialogueProfile[] profiles = Array.Empty<DialogueProfile>();
    private static readonly string FileName = Path.Combine(Paths.ConfigPath, Plugin.Id + ".dialogue.json");
    private static readonly DataContractJsonSerializer Serializer = new(typeof(DialogueProfile[]));
    internal const int MaxLength = 8192;
    internal static bool ReadFailed { get; private set; }

    [DataMember] private string service;
    [DataMember] private string model;
    [DataMember] private string placement;
    [DataMember] internal string Prompt { get; private set; } = "";
    [DataMember] internal bool WebSearch { get; private set; }
    // Profiles from 1.2.0 with search enabled now prompt for each call.
    [DataMember(EmitDefaultValue = false)] private bool alwaysAllow;
    internal SearchMode Search => !WebSearch ? SearchMode.Off : alwaysAllow ? SearchMode.Always : SearchMode.Ask;
    internal Placement Position => placement == "Prepend" ? Placement.Prepend :
        placement == "Append" ? Placement.Append : Placement.Disabled;

    internal static void Load()
    {
        profiles = Array.Empty<DialogueProfile>();
        ReadFailed = false;
        if (!File.Exists(FileName)) return;
        try
        {
            using var stream = File.OpenRead(FileName);
            var saved = (DialogueProfile[])Serializer.ReadObject(stream);
            if (saved == null || Array.Exists(saved, p => p == null || string.IsNullOrWhiteSpace(p.service)
                || string.IsNullOrWhiteSpace(p.model) || p.Prompt == null || p.Prompt.Length > MaxLength
                || p.Position.ToString() != p.placement))
                throw new InvalidDataException("Invalid Local LLM dialogue settings.");
            profiles = saved;
        }
        catch
        {
            ReadFailed = true;
            throw;
        }
    }

    internal static DialogueProfile Find(Service host, string id)
    {
        string name = host.ToString();
        foreach (var p in profiles)
            if (p.service == name && p.model == id) return p;
        return Empty;
    }

    internal static void Save(Service host, string id, Placement position, string prompt, SearchMode search)
    {
        if (ReadFailed) throw new InvalidOperationException("Repair the dialogue settings file and restart Silverpine.");
        if (string.IsNullOrWhiteSpace(id) || prompt == null || prompt.Length > MaxLength)
            throw new ArgumentException("Choose a saved model and check the prompt length.");
        var next = new DialogueProfile
        {
            service = host.ToString(), model = id, placement = position.ToString(), Prompt = prompt,
            WebSearch = host == Service.Unsloth && search != SearchMode.Off,
            alwaysAllow = host == Service.Unsloth && search == SearchMode.Always
        };
        var entries = new List<DialogueProfile>(profiles);
        entries.RemoveAll(p => p.service == next.service && p.model == id);
        if (position != Placement.Disabled || prompt.Length != 0 || next.WebSearch) entries.Add(next);
        var updated = entries.ToArray();
        // Keep the last usable file and in-memory settings if saving fails.
        string temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp)) Serializer.WriteObject(stream, updated);
            if (File.Exists(FileName)) File.Replace(temp, FileName, null);
            else File.Move(temp, FileName);
            profiles = updated;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal void AddInstructions(List<LocalClient.Message> messages)
    {
        if (Position == Placement.Disabled || string.IsNullOrWhiteSpace(Prompt)) return;
        string addition = Prompt.Trim();
        if (messages[0].role != "system")
        {
            messages.Insert(0, new LocalClient.Message("system", addition));
            return;
        }
        // Keep later in-conversation system events in their original positions.
        var first = messages[0];
        first.content = string.IsNullOrEmpty(first.content) ? addition :
            Position == Placement.Prepend ? addition + "\n\n" + first.content : first.content + "\n\n" + addition;
    }
}
