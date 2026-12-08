using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using static CharaLib.CharaStyle;

namespace CharaLib;

[ModInitializer(nameof(Initialize))]
public static class Bootstrap
{
    internal const string SupportedGameVersion = "0.114.0";

    public static void Initialize()
    {
        var gameVersion = ReleaseInfoManager.Instance.ReleaseInfo?.Version;
        if (gameVersion?.TrimStart('v') != SupportedGameVersion)
            throw new NotSupportedException($"CharaLib supports STS2 v{SupportedGameVersion}. Detected {gameVersion ?? "an unknown game version"}.");
        new Harmony("chara-lib").PatchAll(typeof(Bootstrap).Assembly);
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllCharacters), MethodType.Getter)]
internal static class ImportedCharacters
{
    [HarmonyPriority(Priority.Last)]
    private static IEnumerable<CharacterModel> Postfix(IEnumerable<CharacterModel> __result)
    {
        var characters = __result.Where(character => !RegisteredCharacters.IsInactive(character.GetType()) &&
            !RuntimeCards.IsArchived(character))
            .Concat(RuntimeCards.ImportedCharacters);
        if (RegisteredCharacters.Active is { } selected) characters = characters.Append(selected);
        return characters.DistinctBy(character => character.Id);
    }
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.AllAbstractModelSubtypes), MethodType.Getter)]
internal static class ImportedModelTypes
{
    [HarmonyPriority(Priority.Last)]
    private static Type[] Postfix(Type[] __result) => __result.Concat(RuntimeCards.AddedTypes)
        .Where(type => !RegisteredCharacters.IsInactive(type)).Distinct().ToArray();
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.All), MethodType.Getter)]
internal static class PublicModels
{
    private static IEnumerable<AbstractModel> Postfix(IEnumerable<AbstractModel> __result) =>
        __result.Where(model => !RegisteredCharacters.IsInactive(model.GetType()));
}

[HarmonyPatch(typeof(ModelDb), nameof(ModelDb.Init))]
internal static class CharacterRegistrationWindow
{
    private static void Prefix() => RegisteredCharacters.Seal();
}

[HarmonyPatch(typeof(ReflectionHelper), nameof(ReflectionHelper.ModTypes), MethodType.Getter)]
internal static class DiscoveredModTypes
{
    private static Type[] Postfix(Type[] __result) => RegisteredCharacters.Ids.Any()
        ? __result.Where(type => !RegisteredCharacters.IsInactive(type)).ToArray()
        : __result;
}

[HarmonyPatch(typeof(ModHelper), nameof(ModHelper.AddModelToPool), typeof(Type), typeof(Type))]
internal static class PrivatePoolRegistration
{
    private static void Prefix(Type poolType, Type modelType) =>
        RegisteredCharacters.CheckPoolRegistration(poolType, modelType);
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class MainMenu
{
    private static readonly string[] CachedScreens =
    [
        "_characterSelectSubmenu", "_cardLibrarySubmenu", "_customRunScreen"
    ];

    private static void Prefix()
    {
        RegisteredCharacters.ClearSelection();
        RuntimeCards.ClearArchiveResume();
        RuntimeCards.Restore();
    }

    private static void Postfix(NMainMenu __instance)
    {
        var menu = __instance;
        var button = Button(Local("导入角色卡", "Import character card"), "ImportCharacterCard");
        menu.AddChild(button);
        button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        button.OffsetLeft = -286;
        button.OffsetRight = -44;
        button.OffsetTop = -116;
        button.OffsetBottom = -58;
        menu.SubmenuStack.StackModified += () => button.Visible = !menu.SubmenuStack.SubmenusOpen;
        var imports = new CardImportFlow(menu);
        menu.AddChild(imports);
        button.Pressed += imports.OpenPicker;

        if (RuntimeCards.HasImports)
        {
            RefreshScreens(menu);
        }
        if (RuntimeCards.HasImports || RuntimeCards.NeedsRestart) menu.RefreshButtons();
        if (RuntimeCards.RestoreErrors.Count > 0)
        {
            Callable.From(() => CharaDialog.Message(menu, "CharacterCardRestore",
                Local("部分角色卡未能恢复", "Some character cards couldn't be restored"),
                string.Join("\n\n", RuntimeCards.RestoreErrors), new Vector2I(810, 460))).CallDeferred();
        }
    }

    internal static CharacterModel Import(NMainMenu menu, CharacterCard card)
    {
        var book = ActiveBook(menu);
        if (menu.SubmenuStack.SubmenusOpen && book == null)
            throw new InvalidOperationException("请在主菜单或打开的角色卡册导入。");
        var character = RuntimeCards.Import(card);
        RefreshAfterImport(menu, book, character);
        return character;
    }

    internal static void RefreshAfterImport(NMainMenu menu, CharacterBook? book, CharacterModel character)
    {
        RefreshScreens(menu, keepSelection: book != null);
        book?.Synchronize(character);
        menu.RefreshButtons();
    }

    internal static void OpenPicker(NMainMenu menu) => menu.GetNode<CardImportFlow>("CardImportFlow").OpenPicker();

    internal static CharacterBook? ActiveBook(NMainMenu menu) =>
        menu.SubmenuStack.Peek() is NCharacterSelectScreen screen && CharacterBook.Find(screen) is { IsOpen: true } book
            ? book : null;

    private static void RefreshScreens(NMainMenu menu, bool keepSelection = false)
    {
        var stack = menu.SubmenuStack;
        foreach (var name in CachedScreens)
        {
            if (keepSelection && name == "_characterSelectSubmenu") continue;
            var field = AccessTools.DeclaredField(typeof(NMainMenuSubmenuStack), name);
            if (field.GetValue(stack) is not Node screen) continue;
            field.SetValue(stack, null);
            screen.GetParent().RemoveChild(screen);
            screen.QueueFree();
        }
    }
}

[HarmonyPatch(typeof(NGame), "OnFilesDropped")]
internal static class NativeFileDrop
{
    private static bool Prefix(NGame __instance, string[] files) =>
        __instance.MainMenu?.GetNodeOrNull<CardImportFlow>("CardImportFlow")?.HandleDrop(files) != true;
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu.RefreshButtons))]
internal static class MultiplayerButton
{
    private static void Prefix()
    {
        if (!SaveManager.Instance.HasRunSave && !RunManager.Instance.IsInProgress &&
            NGame.Instance?.MainMenu?.SubmenuStack?.Peek() is not NCharacterSelectScreen)
        {
            RegisteredCharacters.ClearSelection();
            RuntimeCards.ClearArchiveResume();
        }
    }

    private static void Postfix(NMainMenuTextButton ____multiplayerButton, NMainMenuTextButton ____singleplayerButton,
        NMainMenuTextButton ____continueButton, NMainMenuTextButton ____compendiumButton)
    {
        if (RuntimeCards.HasHotModels || RuntimeCards.NeedsRestart)
            ____multiplayerButton.Disable();
        if (!RuntimeCards.NeedsRestart) return;
        ____singleplayerButton.Disable();
        ____continueButton.Disable();
        ____compendiumButton.Disable();
    }
}

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu.JoinGame))]
internal static class MultiplayerInvite
{
    private static bool Prefix(NMainMenu __instance, ref Task __result)
    {
        if (!RuntimeCards.HasHotModels && !RuntimeCards.NeedsRestart) return true;
        if (!CharaDialog.AnyOpen(__instance))
            CharaDialog.Message(__instance, "CharacterCardMultiplayer", Local("本次游戏仅支持单人", "Single-player session"),
                Local("本次游戏已加载额外角色模型。要加入联机，请关闭 CharaLib 后重启游戏。",
                    "This session loaded additional character models. Disable CharaLib and restart to join multiplayer."));
        __result = Task.CompletedTask;
        return false;
    }
}

[HarmonyPatch(typeof(NMainMenu), "OnContinueButtonPressed")]
internal static class ContinueWithCharacter
{
    private static bool Prefix(NMainMenu __instance, ReadSaveResult<SerializableRun>? ____readRunSaveResult,
        NMainMenuTextButton ____multiplayerButton)
    {
        if (____readRunSaveResult is not { Success: true, SaveData: { } run }) return true;
        var missing = run.Players.Select(player => player.CharacterId).FirstOrDefault(id => !Resolve(id, restoreArchived: true));
        if (RuntimeCards.HasHotModels || RuntimeCards.NeedsRestart) ____multiplayerButton.Disable();
        if (RuntimeCards.NeedsRestart)
        {
            __instance.RefreshButtons();
            if (!CharaDialog.AnyOpen(__instance))
                CharaDialog.Message(__instance, "CharacterCardContinue",
                    Local("角色加载中断", "Character loading interrupted"),
                    Local("请重启游戏后再继续。原存档已保留。", "Restart the game before continuing. The existing save is preserved."));
            return false;
        }
        if (missing == null) return true;
        if (!CharaDialog.AnyOpen(__instance))
            CharaDialog.Message(__instance, "CharacterCardContinue", Local("缺少存档角色", "Character needed for this run"),
                Local($"无法载入 {missing}。启用对应模组或导入角色卡后即可续局。",
                    $"{missing} couldn't be loaded. Enable the character mod or import its card to continue."));
        return false;
    }

    internal static bool Resolve(ModelId? id, bool restoreArchived = false)
    {
        if (id == null) return true;
        try
        {
            if (RegisteredCharacters.DefinitionFor(id) != null && RegisteredCharacters.Active?.Id != id)
                RegisteredCharacters.Activate(id);
            if (restoreArchived && ModelDb.GetByIdOrNull<CharacterModel>(id) == null)
                RuntimeCards.RestoreArchivedCharacter(id);
            if (ModelDb.GetByIdOrNull<CharacterModel>(id) == null) return false;
            RuntimeCards.IncludeArchivedCharacterForResume(id);
            return true;
        }
        catch (Exception error)
        {
            Log.Error($"[CharaLib] Continue for {id}: {error}");
            return false;
        }
    }
}

[HarmonyPatch(typeof(NContinueRunInfo), nameof(NContinueRunInfo.SetResult))]
internal static class MissingContinuePreview
{
    private static void Prefix(ref ReadSaveResult<SerializableRun>? result)
    {
        if (result is { Success: true, SaveData: { } run } &&
            run.Players.FirstOrDefault()?.CharacterId is { } id &&
            !ContinueWithCharacter.Resolve(id))
            result = RuntimeCards.MayHaveArchivedCharacter(id)
                ? null // An archived role may still be available when the player chooses Continue.
                : new ReadSaveResult<SerializableRun>(ReadSaveStatus.ValidationFailed);
    }
}
