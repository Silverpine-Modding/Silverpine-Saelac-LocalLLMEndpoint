using BepInEx.Logging;
using Silverpine.ModdingTools;
using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Silverpine.LocalLLM;

internal static class ExtrasMenu
{
    private const string Id = Plugin.Id + ".tools";
    internal const string Title = "Local LLM Extras";

    // Keep references to the optional framework out of the standalone startup path.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Register(ManualLogSource log)
    {
        ModdingToolsMenu.RegisterSession(Id + ".main", Title, (_, session) => Open(session), order: 346);
        InventoryModTools.RegisterSession(Id + ".game", Title, (_, session) => Open(session), order: 346);
        SearchPrompt.Initialize();
        LocalClient.AskBeforeSearch = SearchStream.Run;
        try { DialogueProfile.Load(); }
        catch (Exception ex)
        {
            log.LogError("Could not read Local LLM dialogue settings. Extras are disabled. " + ex.GetType().Name);
        }
    }

    private static void Open(ModToolSession session)
    {
        if (session.IsClosed) return;
        try
        {
            var root = ModUi.CreateOverlayCanvas(Title, 5000);
            session.Closed += () => { if (root) UnityEngine.Object.Destroy(root); };
            root.AddComponent<ExtrasWindow>().Build(session.Close);
        }
        catch
        {
            session.Close();
            throw;
        }
    }
}
