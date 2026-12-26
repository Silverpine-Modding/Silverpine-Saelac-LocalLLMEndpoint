using BepInEx;
using Silverpine.ModdingTools;
using System;
using UnityEngine;

namespace Silverpine.LocalLLM;

[BepInPlugin(Id, Title, "1.3.1")]
[BepInDependency(Plugin.Id, "1.3.0")]
[BepInDependency(Silverpine.ModdingTools.Plugin.PluginGuid, "1.9.3")]
public sealed class ExtrasPlugin : BaseUnityPlugin
{
    internal const string Id = Plugin.Id + ".tools";
    internal const string Title = "Local LLM Extras";

    private void Awake()
    {
        SearchPrompt.Initialize();
        LocalClient.AskBeforeSearch = SearchStream.Run;
        try { DialogueProfile.Load(); }
        catch (Exception ex)
        {
            Logger.LogError("Could not read Local LLM dialogue settings. Extras are disabled. " + ex.GetType().Name);
        }
        ModdingToolsMenu.RegisterSession(Id + ".main", Title, (_, session) => Open(session), order: 346);
        InventoryModTools.RegisterSession(Id + ".game", Title, (_, session) => Open(session), order: 346);
    }

    private static void Open(ModToolSession session)
    {
        if (session.IsClosed) return;
        GameObject root = null;
        try
        {
            root = ModUi.CreateOverlayCanvas(Title, 5000);
            var window = root.AddComponent<ExtrasWindow>();
            window.AttachSession(session);
            window.Build();
        }
        catch
        {
            if (root) Destroy(root);
            session.Close();
            throw;
        }
    }
}
