using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace CharaLib;

internal sealed class BaseLibCharacterSettings(string modId, string title, Type submenuType, PropertyInfo lastConfig)
{
    internal string ModId { get; } = modId;
    internal string Title { get; } = title;

    internal static Dictionary<string, BaseLibCharacterSettings> Find(IEnumerable<RuntimeCards.AlbumCard> cards)
    {
        Dictionary<string, BaseLibCharacterSettings> matches = [];
        var library = ModManager.GetLoadedMods().FirstOrDefault(mod => mod.manifest?.id == "BaseLib")?.assemblies
            .FirstOrDefault(assembly => assembly.GetName().Name == "BaseLib");
        if (library == null) return matches;
        var registry = library.GetType("BaseLib.Config.ModConfigRegistry");
        var submenu = library.GetType("BaseLib.Config.UI.NModConfigSubmenu");
        var last = library.GetType("BaseLib.Config.BaseLibConfig")?.GetProperty("LastModConfigModId");
        var findConfig = registry == null ? null : AccessTools.DeclaredMethod(registry, "Get", [typeof(string)]);
        var isVisible = library.GetType("BaseLib.Config.ModConfig")?.GetMethod("VisibleInModList", Type.EmptyTypes);
        if (findConfig is not { IsStatic: true } || isVisible?.ReturnType != typeof(bool) ||
            submenu == null || !typeof(NSubmenu).IsAssignableFrom(submenu) ||
            last?.PropertyType != typeof(string) || last.SetMethod is not { IsStatic: true })
            return matches;

        Dictionary<string, BaseLibCharacterSettings?> mods = new(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            if (card.Settings != null || card.Digest != null || card.Registration != null || card.Character == null)
                continue;
            var owner = MegaCrit.Sts2.Core.Modding.AssemblyInfo.ModForType(card.Character.GetType(), out _);
            if (owner?.manifest?.id is not { } id) continue;
            if (!mods.TryGetValue(id, out var entry))
            {
                try
                {
                    if (findConfig.Invoke(null, [id]) is { } config && isVisible.Invoke(config, null) is true)
                        entry = new BaseLibCharacterSettings(id, owner.manifest.name ?? card.Title, submenu, last);
                }
                catch (Exception error)
                {
                    Log.Warn($"[CharaLib] BaseLib settings lookup for {id}: {error.GetBaseException().Message}");
                }
                mods[id] = entry;
            }
            if (entry != null) matches[card.Id] = entry;
        }
        return matches;
    }

    internal void Open(NMainMenuSubmenuStack stack)
    {
        var screen = stack.GetSubmenuType(submenuType);
        var previous = lastConfig.GetValue(null);
        try
        {
            lastConfig.SetValue(null, ModId);
            stack.Push(screen);
        }
        catch
        {
            try
            {
                if (ReferenceEquals(stack.Peek(), screen)) stack.Pop();
                lastConfig.SetValue(null, previous);
            }
            catch (Exception error)
            {
                Log.Warn($"[CharaLib] Failed to restore the submenu after opening {ModId}: {error.GetBaseException().Message}");
            }
            throw;
        }
    }
}
