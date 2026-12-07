using System.Collections.Concurrent;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Logging;

namespace CharaLib;

[HarmonyPatch(typeof(AssetCache), nameof(AssetCache.CreateSession))]
internal static class CharacterAssets
{
    private static readonly Action<AssetCache, Resource> CancelDispose =
        AccessTools.MethodDelegate<Action<AssetCache, Resource>>(AccessTools.DeclaredMethod(typeof(AssetCache), "CancelPendingDispose"));

    private static void Prefix(AssetCache __instance, string name, ref IEnumerable<string> paths,
        ConcurrentDictionary<string, Resource> ____cache)
    {
        if (!RuntimeCards.NeedsSynchronousPreload(name)) return;
        // A scene mounted after startup can share ext_resources with the in-flight
        // main-menu preload. Warm this opt-in character's run bundle in sequence.
        var remaining = new List<string>();
        var warmed = 0;
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            if (____cache.ContainsKey(path)) continue;
            if (ResourceLoader.Load<Resource>(path) is { } resource)
            {
                CancelDispose(__instance, resource);
                ____cache[path] = resource;
                warmed++;
            }
            else
            {
                remaining.Add(path);
            }
        }
        paths = remaining;
        Log.Info($"[CharaLib] Preloaded {warmed} assets on the main thread for {name}.");
    }
}
