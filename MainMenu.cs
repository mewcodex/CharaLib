using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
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
    public static void Initialize()
    {
        var gameVersion = GameCompatibility.CurrentVersion;
        if (!GameCompatibility.Supports(gameVersion))
            throw new NotSupportedException(
                $"CharaLib supports STS2 v{GameCompatibility.Stable}, v{GameCompatibility.PreviousBeta} and v{GameCompatibility.Beta}. Detected {gameVersion ?? "an unknown game version"}.");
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
    internal const string ImportEntryName = "ImportCharacterCard";
    internal const string UpdateEntryName = "OpenCharacterCardUpdates";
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
        var button = Button(Local("导入角色卡", "Import character card"), ImportEntryName);
        menu.AddChild(button);
        button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        button.OffsetLeft = -286;
        button.OffsetRight = -44;
        button.OffsetTop = -116;
        button.OffsetBottom = -58;
        var imports = new CardImportFlow(menu);
        menu.AddChild(imports);
        button.Pressed += imports.OpenPicker;
        var updates = Button(Local("角色卡更新", "Character card updates"), UpdateEntryName);
        menu.AddChild(updates);
        updates.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        updates.OffsetLeft = -542;
        updates.OffsetRight = -300;
        updates.OffsetTop = button.OffsetTop;
        updates.OffsetBottom = button.OffsetBottom;
        updates.Pressed += () => CharacterCardUpdatesDialog.Open(menu);
        menu.SubmenuStack.StackModified += () =>
        {
            button.Visible = !menu.SubmenuStack.SubmenusOpen;
            RefreshUpdateEntry(menu);
        };
        RefreshUpdateEntry(menu);

        if (RuntimeCards.HasImports)
        {
            RefreshScreens(menu);
        }
        if (RuntimeCards.HasImports || RuntimeCards.NeedsRestart) menu.RefreshButtons();
        if (RuntimeCards.RestoreErrors.Count > 0)
        {
            Callable.From(() => CharaDialog.Message(menu, "CharacterCardRestore",
                Local("部分角色卡需要处理", "Some character cards need attention"),
                string.Join("\n\n", RuntimeCards.RestoreErrors), new Vector2I(810, 460))).CallDeferred();
        }
    }

    internal static bool OwnsEntry(NMainMenu menu, Control? focus) =>
        focus != null && focus.GetParent() == menu &&
        (focus.Name == ImportEntryName || focus.Name == UpdateEntryName);

    internal static CharacterModel Import(NMainMenu menu, CharacterCard card)
    {
        var book = ActiveBook(menu);
        if (menu.SubmenuStack.SubmenusOpen && book == null)
            throw new InvalidOperationException("请在主菜单或打开的角色卡册导入。");
        var character = RuntimeCards.Import(card);
        RefreshAfterImport(menu, book, character);
        return character;
    }

    internal static RuntimeCards.AlbumCard Collect(NMainMenu menu, CharacterCard card)
    {
        var book = ActiveBook(menu);
        if (menu.SubmenuStack.SubmenusOpen && book == null)
            throw new InvalidOperationException("请在主菜单或打开的角色卡册导入。");
        var collected = RuntimeCards.Collect(card);
        book?.ShowCollected(collected);
        return collected;
    }

    internal static void RefreshAfterImport(NMainMenu menu, CharacterBook? book, CharacterModel character)
    {
        RefreshScreens(menu, keepSelection: book != null);
        book?.Synchronize(character);
        menu.RefreshButtons();
    }

    internal static void OpenPicker(NMainMenu menu) => menu.GetNode<CardImportFlow>("CardImportFlow").OpenPicker();

    internal static void RefreshUpdateEntry(NMainMenu menu)
    {
        if (menu.GetNodeOrNull<Button>(UpdateEntryName) is not { } entry) return;
        var count = RuntimeCards.QueuedUpdateCount;
        entry.Text = Local($"角色卡更新 · {count}", $"Card updates · {count}");
        entry.Visible = count != 0 && !menu.SubmenuStack.SubmenusOpen;
    }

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
            CharaDialog.Message(__instance, "CharacterCardMultiplayer", Local("请重启后加入联机", "Restart before joining"),
                Local("当前进程已载入上一局的卡册角色。重启后收藏仍在，可直接加入联机。",
                    "The process still has album characters loaded from a previous selection. Restart to join with the collection intact."));
        __result = Task.CompletedTask;
        return false;
    }
}

[HarmonyPatch(typeof(NMainMenu), "OnContinueButtonPressed")]
internal static class ContinueWithCharacter
{
    private static readonly AccessTools.FieldRef<NMainMenu, ReadSaveResult<SerializableRun>?> ReadRunResult =
        AccessTools.FieldRefAccess<NMainMenu, ReadSaveResult<SerializableRun>?>("_readRunSaveResult");

    private static bool Prefix(NMainMenu __instance, ReadSaveResult<SerializableRun>? ____readRunSaveResult,
        NMainMenuTextButton ____multiplayerButton, NMainMenuTextButton ____continueButton)
    {
        if (CharaDialog.AnyOpen(__instance)) return false;
        if (____readRunSaveResult is not { Success: true, SaveData: { } run }) return true;
        var missing = run.Players.Select(player => player.CharacterId).FirstOrDefault(id => !Resolve(id, restoreArchived: true));
        if (RuntimeCards.HasHotModels || RuntimeCards.NeedsRestart) ____multiplayerButton.Disable();
        if (RuntimeCards.NeedsRestart)
        {
            __instance.RefreshButtons();
            CharaDialog.Message(__instance, "CharacterCardContinue",
                Local("角色加载中断", "Character loading interrupted"),
                Local("请重启游戏后再继续。原存档已保留。", "Restart the game before continuing. The existing save is preserved."));
            return false;
        }
        if (missing == null) return true;
        var archives = RuntimeCards.ArchivesRequiringChoice(missing);
        if (archives.Length > 0)
            ChooseArchive(__instance, ____continueButton, ____readRunSaveResult, missing, archives);
        else
            CharaDialog.Message(__instance, "CharacterCardContinue", Local("缺少存档角色", "Character needed for this run"),
                GameCompatibility.Workshop
                    ? Local($"请启用 {missing} 对应的角色模组后续局。", $"Enable the character mod for {missing} to continue.")
                    : Local($"无法载入 {missing}。启用对应模组或导入角色卡后即可续局。",
                    $"{missing} couldn't be loaded. Enable the character mod or import its card to continue."));
        return false;
    }

    private static void ChooseArchive(NMainMenu menu, NMainMenuTextButton continueButton,
        ReadSaveResult<SerializableRun> savedRun, ModelId characterId, RuntimeCards.AlbumCard[] archives)
    {
        var rows = new ItemList
        {
            Name = "ArchivedCharacterChoices",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        foreach (var card in archives)
        {
            var row = rows.AddItem(card.Source);
            rows.SetItemTooltip(row, card.Source + "\n" + card.Id);
        }
        var dialog = new CharaDialog("ChooseArchivedCharacter", Local("选择存档使用的角色卡", "Choose the card for this run"),
            Local("载入并继续", "Load and continue"), () =>
            {
                if (rows.GetSelectedItems() is [var selected] && ReferenceEquals(ReadRunResult(menu), savedRun))
                    ResumeWithChoice(menu, continueButton, characterId, archives[selected]);
            });
        dialog.PrimaryButton.Disabled = true;
        dialog.AddMessage(Local($"存档角色 · {characterId.Entry}\n请选择对应的归档角色卡。",
            $"Saved character · {characterId.Entry}\nSelect its archived character card."));
        var gallery = new HBoxContainer { CustomMinimumSize = new Vector2(0, 218) };
        gallery.AddThemeConstantOverride("separation", 18);
        var coverPanel = new PanelContainer { CustomMinimumSize = new Vector2(152, 218) };
        coverPanel.AddThemeStyleboxOverride("panel", Plate(Field, Border, ControlRadius, 7, 7));
        var cover = new TextureRect
        {
            Name = "ArchivedCharacterCover",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        coverPanel.AddChild(cover);
        gallery.AddChild(rows);
        gallery.AddChild(coverPanel);
        dialog.Content.AddChild(gallery);
        rows.ItemSelected += index =>
        {
            cover.Texture = RuntimeCards.Cover(archives[index]);
            dialog.PrimaryButton.Disabled = false;
        };
        dialog.ShowWithin(menu, new Vector2I(782, 520));
    }

    private static void ResumeWithChoice(NMainMenu menu, NMainMenuTextButton continueButton,
        ModelId characterId, RuntimeCards.AlbumCard archive)
    {
        string errorMessage;
        try
        {
            var restored = RuntimeCards.RestoreArchive(archive, characterId);
            if (restored.Id == characterId)
            {
                continueButton.EmitSignal(NClickableControl.SignalName.Released, continueButton);
                return;
            }
            errorMessage = Local($"存档角色是 {characterId.Entry}。这张卡对应 {restored.Id.Entry}。请重新选择或导入对应的角色卡。",
                $"The run uses {characterId.Entry}. This card contains {restored.Id.Entry}. Choose or import the card for the saved character.");
        }
        catch (Exception error)
        {
            errorMessage = error.Message;
            if (RuntimeCards.NeedsRestart)
                errorMessage += Local("\n请重启游戏后再继续。原存档已保留。", "\nRestart the game before continuing. The existing save is preserved.");
        }
        menu.RefreshButtons();
        CharaDialog.Message(menu, "CharacterCardContinue", Local("无法用该角色卡续局", "Couldn't resume with that card"), errorMessage);
    }

    internal static bool Resolve(ModelId? id, bool restoreArchived = false)
    {
        if (id == null) return true;
        try
        {
            if (RegisteredCharacters.DefinitionFor(id) != null && RegisteredCharacters.Active?.Id != id)
            {
                if (!restoreArchived) return false;
                RegisteredCharacters.Activate(id);
            }
            if (restoreArchived && ModelDb.GetByIdOrNull<CharacterModel>(id) == null)
                RuntimeCards.RestoreSavedCharacter(id);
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
            result = RuntimeCards.MayHaveStoredCharacter(id) || RegisteredCharacters.DefinitionFor(id) != null
                ? null // An archived role may still be available when the player chooses Continue.
                : new ReadSaveResult<SerializableRun>(ReadSaveStatus.ValidationFailed);
    }
}
