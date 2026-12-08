using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;

namespace CharaLib;

[ModInitializer(nameof(Initialize))]
[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
public static class Probe
{
    private static bool _started;
    private static bool _changedSetting;
    public static void Initialize() => new Harmony("chara-lib.probe").PatchAll(typeof(Probe).Assembly);

    private static async void Postfix(NMainMenu __instance)
    {
        var file = System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST");
        var albumMode = System.Environment.GetEnvironmentVariable("CHARALIB_ALBUM_CHECK");
        if (_started || (string.IsNullOrWhiteSpace(file) && string.IsNullOrWhiteSpace(albumMode))) return;
        _started = true;
        var tree = __instance.GetTree();
        try
        {
            await tree.ToSignal(tree.CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
            if (!string.IsNullOrWhiteSpace(albumMode))
            {
                await AlbumChecks.Run(__instance, albumMode);
                tree.Quit();
                return;
            }
            if (System.Environment.GetEnvironmentVariable("CHARALIB_WRONG_VERSION_CARD") is { } wrongCard)
            {
                Check(__instance.GetNode<CardImportFlow>("CardImportFlow").HandleDrop([wrongCard]),
                    "the main menu reads the other branch's PNG for validation");
                await Until(tree, () => __instance.GetNodeOrNull<CharaDialog>("CharacterCardResult")?.Visible == true,
                    "the wrong branch card shows a validation result");
                Check(__instance.GetNodeOrNull<CharaDialog>("CharacterCardTrust") == null && !RuntimeCards.HasImports &&
                    !RuntimeCards.HasHotModels, "the wrong branch PNG is rejected before the trust and model-loading steps");
                __instance.GetNode<CharaDialog>("CharacterCardResult").Dismiss();
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            await RejectBeforeTrust("CHARALIB_INVALID_CALLBACK_CARD", "--after-models");
            await RejectBeforeTrust("CHARALIB_INVALID_COVER_CARD",
                CharaStyle.Local("无法解码角色卡封面", "The character card cover cannot be decoded"));

            async Task RejectBeforeTrust(string variable, string message)
            {
                if (System.Environment.GetEnvironmentVariable(variable) is not { } invalidCard) return;
                Check(__instance.GetNode<CardImportFlow>("CardImportFlow").HandleDrop([invalidCard]),
                    $"the main menu reads the {variable} fixture");
                await Until(tree, () => __instance.GetNodeOrNull<CharaDialog>("CharacterCardResult")?.Visible == true ||
                    __instance.GetNodeOrNull<CharaDialog>("CharacterCardTrust")?.Visible == true,
                    $"the {variable} validation finishes");
                var error = __instance.GetNodeOrNull<CharaDialog>("CharacterCardResult");
                Check(error is { Visible: true } && __instance.GetNodeOrNull<CharaDialog>("CharacterCardTrust") == null &&
                    error.Content.GetChildren().OfType<Label>().Any(label => label.Text.Contains(message)) &&
                    !RuntimeCards.HasImports && !RuntimeCards.HasHotModels && !RuntimeCards.NeedsRestart,
                    $"the {variable} fixture is rejected before trust without changing the running game");
                error!.Dismiss();
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            var card = CharacterCard.Read(file!);
            var archivedRun = System.Environment.GetEnvironmentVariable("CHARALIB_ARCHIVED_RUN") == "1";
            var repairRun = System.Environment.GetEnvironmentVariable("CHARALIB_REPAIR_RUN") == "1";
            if (System.Environment.GetEnvironmentVariable("CHARALIB_WITHOUT_BASELIB") == "1")
                Check(ModManager.GetLoadedMods().All(mod => mod.manifest?.id != "BaseLib"),
                    "CharaLib and this PNG run without BaseLib");
            if (System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST_RESTORE") == "1")
            {
                if (repairRun) RepairMissingCard(__instance, card, file!);
                var entry = RuntimeCards.Album.Single(entry => entry.Id == card.Id);
                var save = SaveManager.Instance.LoadRunSave().SaveData ?? throw new Exception("Run save missing");
                if (archivedRun)
                {
                    Check(RuntimeCards.IsHidden(entry) && entry.Character == null && !RuntimeCards.HasHotModels,
                        "an archived character stays cold even when its save is visible");
                    var continued = AccessTools.DeclaredMethod(typeof(NMainMenu), "OnContinueButtonPressed");
                    continued.Invoke(__instance, [null]);
                    if (System.Environment.GetEnvironmentVariable("CHARALIB_LEGACY_ARCHIVE_CHOICE") == "1")
                        await ChooseLegacyArchive(__instance, card, continued);
                    await Until(tree, () => NGame.Instance?.CurrentRunNode != null &&
                        RunManager.Instance.DebugOnlyGetState()?.Players.FirstOrDefault()?.Character.Id == save.Players[0].CharacterId,
                        "the native Continue action warms the archived character and opens the saved run");
                    entry = RuntimeCards.Album.Single(entry => entry.Id == card.Id);
                }
                else
                {
                    var continueButton = __instance.GetNode<NMainMenuTextButton>("MainMenuTextButtons/ContinueButton");
                    continueButton.EmitSignal(NClickableControl.SignalName.Released, continueButton);
                    await Until(tree, () => RunManager.Instance.IsInProgress, "Continue activates the saved character");
                    entry = RuntimeCards.Album.Single(entry => entry.Id == card.Id);
                }
                var restored = entry.Character!;
                Check(save.Players[0].CharacterId == restored.Id, "save resolved the imported character from the trusted PNG");
                var state = RunManager.Instance.DebugOnlyGetState()!;
                Check(ReferenceEquals(state.Players[0].Character, restored) && state.Players[0].Deck.Cards.Count > 0,
                    "native Continue restored the character and deck");
                if (archivedRun)
                    Check(RuntimeCards.IsHidden(entry) && ModelDb.AllCharacterCardPools.Contains(restored.CardPool),
                        "native Continue exposes the archived character's pool without unarchiving the card");
                if (card.Id == "AeonglassMod")
                {
                    var rings = state.Players[0].Deck.Cards.Single(item => item.GetType().Name == "AeonGrowthRings");
                    Check((int)rings.GetType().GetProperty("DeckEntryPosition")!.GetValue(rings)! == 41,
                        "Aeonglass SavedProperty survives native Continue");
                }
                Log.Info($"CHARACTER_CARD_RESTORE PASS {card.Id}");
                tree.Quit();
                return;
            }

            Check(!ModManager.GetLoadedMods().Any(mod => mod.manifest?.id == card.Id), "original mod absent before import");
            Check(!ModelDb.AllCharacters.Any(model => model.GetType().FullName == card.Metadata.CharacterType),
                "character absent before import");
            var stack = __instance.SubmenuStack;
            var selection = stack.GetSubmenuType<NCharacterSelectScreen>();
            selection.InitializeSingleplayer();
            stack.Push(selection);
            var albumEntry = selection.FindChild("OpenCharacterCardAlbum", true, false) as Button;
            Check(albumEntry != null, "singleplayer selector exposes the album as a bottom-row entry");
            albumEntry!.EmitSignal(BaseButton.SignalName.Pressed);
            var album = CharacterBook.Find(selection)!;
            Check(album.Visible, "album opens before importing any cards");
            var moving = (HBoxContainer)album.FindChild("AlbumAnimatedColumns", true, false)!;
            Check(moving.Scale.X < .1f && moving.GlobalPosition.X <= 2, "the album starts folded against the left edge");
            await Until(tree, () => moving.Scale.X is > .12f and < .94f && moving.Modulate.A is > .05f and < .99f,
                "opening visits a partially expanded and faded frame");
            await Until(tree, () => moving.Scale.X >= .999f && moving.Modulate.A >= .999f, "opening finishes");
            Check(moving.GlobalPosition.X > 100, "opening settles at the prototype's inset");
            var filePicker = __instance.GetNode<FileDialog>("CharacterCardFile");
            filePicker.CurrentDir = Path.GetDirectoryName(file)!;
            var importButton = (Button)album.FindChild("ImportFromAlbum", true, false)!;
            var screenshot = System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST_SCREENSHOT");
            var flow = __instance.GetNode<CardImportFlow>("CardImportFlow");
            var plainPng = ProjectSettings.GlobalizePath("user://probe-plain-image.png");
            using (var image = Image.CreateEmpty(8, 8, false, Image.Format.Rgba8))
                Check(image.SavePng(plainPng) == Error.Ok, "created an ordinary PNG fixture");
            flow.HandleDrop([plainPng]);
            await Until(tree, () => __instance.GetNodeOrNull<CharaDialog>("CharacterCardResult")?.Visible == true,
                "ordinary PNG opens the readable error dialog");
            var invalid = __instance.GetNode<CharaDialog>("CharacterCardResult");
            Check(!RuntimeCards.HasImports && __instance.GetNodeOrNull<CharaDialog>("CharacterCardTrust") == null,
                "ordinary PNG cannot enter the trust or model-loading flow");
            await CaptureDialog(tree, invalid, screenshot, "invalid");
            invalid.Dismiss();
            File.Delete(plainPng);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

            importButton.EmitSignal(BaseButton.SignalName.Pressed);
            await Until(tree, () => filePicker.Visible, "album import opens the PNG picker");
            Check(filePicker.GetLineEdit().GetThemeFontSize("font_size") >= CharaStyle.SmallSize,
                "file picker uses the large shared control font");
            await CaptureDialog(tree, filePicker, screenshot, "picker");
            filePicker.EmitSignal(FileDialog.SignalName.FileSelected, file!);
            await Until(tree, () => __instance.GetNodeOrNull<CharaDialog>("CharacterCardTrust")?.Visible == true,
                "validated card opens the trust dialog");
            var trust = __instance.GetNode<CharaDialog>("CharacterCardTrust");
            Check(!RuntimeCards.HasImports, "dropping a PNG has not executed its code");
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            Check(trust.GuiGetFocusOwner()?.Name == "CancelDialog", "the trust prompt defaults to cancel");
            await CaptureDialog(tree, trust, screenshot, "trust");
            var duplicate = Path.Combine(Path.GetDirectoryName(file)!, "Mathematician.png");
            if (duplicate != file)
            {
                flow.HandleDrop([duplicate]);
                Check(ReferenceEquals(__instance.GetNodeOrNull<CharaDialog>("CharacterCardTrust"), trust),
                    "a second drop cannot replace the pending trust prompt");
            }
            trust.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
            await Until(tree, () => __instance.GetNodeOrNull<CharaDialog>("CharacterCardResult")?.Visible == true,
                "collecting the role reports a result");
            var message = __instance.GetNode<CharaDialog>("CharacterCardResult");
            Check(RuntimeCards.Album.Single(entry => entry.Id == card.Id).Character == null && !RuntimeCards.HasHotModels,
                "accepting the trust dialog saves the card and leaves its models unloaded");
            await CaptureDialog(tree, message, screenshot, "imported");
            message.Dismiss();
            ((Button)album.FindChild("SelectAlbumCharacter", true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            var character = RuntimeCards.ImportedCharacters.Single();
            await Until(tree, () => !album.Visible, "choosing the PNG activates it and closes the album");
            album.Open();
            await Until(tree, () => moving.Scale.X >= .999f, "the album reopens on the selected role");
            Check(ReferenceEquals(character, RuntimeCards.Import(card)), "repeat import is idempotent");
            var characterCount = ModelDb.AllCharacters.Count(model => model.Id == character.Id);
            Check(characterCount == 1, $"exactly one registered character (found {characterCount})");
            var cards = character.CardPool.AllCards.ToArray();
            Check(cards.Length >= 12 && cards.Any(item => item.GetType().Assembly == character.GetType().Assembly),
                $"native pool resolves {cards.Length} cards");

            var button = selection.FindChildren("*", "", true, false).OfType<NCharacterSelectButton>()
                .Single(option => ReferenceEquals(option.Character, character));
            Check(!button.IsLocked && !button.Visible, "imported model is selectable through the album, with its native button hidden");
            Check(ReferenceEquals(stack.Peek(), selection) && album.Visible, "import keeps the current selection screen");
            ulong CoverTextureId()
            {
                var tile = album.FindChild("AlbumCard_" + card.Id, true, false);
                return tile?.FindChildren("*", "", true, false).OfType<TextureRect>()
                    .FirstOrDefault(node => node.Texture != null)?.Texture?.GetInstanceId() ?? 0;
            }
            var firstCover = CoverTextureId();
            Check(firstCover != 0, "album decodes its PNG cover and builds the card tile");
            var albumSearch = (LineEdit)album.FindChild("SearchAlbumRoles", true, false)!;
            albumSearch.Text = "no-matching-character-qs83";
            albumSearch.EmitSignal(LineEdit.SignalName.TextChanged, albumSearch.Text);
            Check(CoverTextureId() == 0, "filtering a role out removes its cover tile");
            albumSearch.Text = "";
            albumSearch.EmitSignal(LineEdit.SignalName.TextChanged, albumSearch.Text);
            Check(CoverTextureId() == firstCover, "clearing a filter reuses the decoded PNG cover");
            var preview = album.FindChild("NativeCardPreviews", true, false)!;
            Check(preview.GetChildCount() == 5, "album builds five native card previews");
            var viewAll = (Button)album.FindChild("ViewAllRoleCards", true, false)!;
            viewAll.GrabFocus();
            viewAll.EmitSignal(BaseButton.SignalName.Pressed);
            var listDialog = album.GetNode<CharaDialog>("AlbumCardList");
            var list = (ItemList)listDialog.FindChild("RoleCardResults", true, false)!;
            var search = (LineEdit)listDialog.FindChild("SearchRoleCards", true, false)!;
            var resultCount = (Label)listDialog.FindChild("RoleCardResultCount", true, false)!;
            Check(list.ItemCount == cards.Length && resultCount.Text == $"{cards.Length} / {cards.Length}",
                "view all lists the complete card pool");
            var last = cards.Length - 1;
            list.Select(last);
            list.EmitSignal(ItemList.SignalName.ItemSelected, last);
            ModelId? PreviewedCard() => listDialog.FindChildren("*", "", true, false).OfType<NCard>()
                .SingleOrDefault()?.Model?.Id;
            Check(PreviewedCard() == cards[last].Id, "choosing a deep result previews that card");
            search.Text = "no-matching-card-qs83";
            search.EmitSignal(LineEdit.SignalName.TextChanged, search.Text);
            Check(list.ItemCount == 0 && PreviewedCard() == null && resultCount.Text == $"0 / {cards.Length}",
                "card pool search reports no matches and clears the preview");
            search.Text = "";
            search.EmitSignal(LineEdit.SignalName.TextChanged, search.Text);
            Check(list.ItemCount == cards.Length && list.IsSelected(last) && PreviewedCard() == cards[last].Id,
                "clearing search restores the card the player was browsing");
            search.GrabFocus();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            AlbumChecks.SendControllerAction(MegaInput.select);
            await Until(tree, list.HasFocus, "controller confirm returns from search to the selected card");
            await Until(tree, () => list.GetVScrollBar().Value > 0, "the restored result is scrolled into view");
            AlbumChecks.SendControllerAction(MegaInput.up);
            await Until(tree, () => PreviewedCard() == cards[last - 1].Id, "controller browsing updates the preview");
            search.GrabFocus();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            using (var enter = new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = true })
                Input.ParseInputEvent(enter);
            using (var release = new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter })
                Input.ParseInputEvent(release);
            await Until(tree, () => list.HasFocus() && PreviewedCard() == cards[last - 1].Id,
                "keyboard Enter returns to the result without changing the preview");
            await CaptureDialog(tree, listDialog, screenshot, "pool");
            Cancel();
            await Until(tree, () => !CharaDialog.AnyOpen(album), "cancel closes the card pool");
            await Until(tree, () => ReferenceEquals(album.GetViewport().GuiGetFocusOwner(), viewAll),
                "focus returns to the card-pool trigger");
            Check(album.Visible && ReferenceEquals(album.GetViewport().GuiGetFocusOwner(), viewAll),
                "closing the card pool restores focus to its trigger");
            SendCancel(pressed: true);
            await Until(tree, () => !album.Visible, "a second cancel closes the album");
            Check(CoverTextureId() == 0, "closing the album releases its rendered cover tiles");
            SendCancel(pressed: false);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            Check(ReferenceEquals(stack.Peek(), selection), "releasing cancel after the fold leaves native character select open");
            albumEntry.EmitSignal(BaseButton.SignalName.Pressed);
            await Until(tree, () => moving.Scale.X >= .999f, "album reopens after cancel");
            Check(CoverTextureId() is > 0 and var reopened && reopened != firstCover,
                "reopening decodes a new texture after the cover cache was cleared");
            var settingsButton = (Button)album.FindChild("CharacterCardSettings", true, false)!;
            settingsButton.EmitSignal(BaseButton.SignalName.Pressed);
            var settingsDialog = album.GetNode<CharaDialog>("AlbumSettingsDialog");
            Check(settingsDialog.FindChildren("*", "", true, false).OfType<Label>()
                .Any(label => label.Text.Contains("暂未提供设置") || label.Text.Contains("don't provide settings")),
                "settings opens the no-provider state");
            settingsDialog.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST_ALBUM") == "1")
            {
                foreach (var sibling in new[] { "Mathematician", "ConceptGeneration", "Aeonglass" })
                {
                    var siblingPath = Path.Combine(Path.GetDirectoryName(file)!, sibling + ".png");
                    if (siblingPath == file) continue;
                    album.Synchronize(MainMenu.Import(__instance, CharacterCard.Read(siblingPath)));
                }
                album.Synchronize(character);
                Check(RuntimeCards.Album.Count() == 3, "the three samples coexist in one album");
                var entries = AccessTools.StaticFieldRefAccess<Dictionary<string, RuntimeCards.AlbumCard>>(typeof(RuntimeCards), "Loaded");
                var original = entries[card.Id];
                var resolve = AccessTools.DeclaredMethod(typeof(RuntimeCards), "ResolveSettings");
                var provider = (System.Reflection.MethodInfo?)resolve.Invoke(null,
                    [typeof(Probe).Assembly, typeof(Probe).FullName + "." + nameof(BuildProbeSettings)]);
                entries[card.Id] = original with { Settings = host => provider!.Invoke(null, [host]) };
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                settingsButton.EmitSignal(BaseButton.SignalName.Pressed);
                var settings = album.GetNode<CharaDialog>("AlbumSettingsDialog");
                var toggle = (CheckButton)settings.FindChild("SampleProviderSetting", true, false)!;
                toggle.ButtonPressed = true;
                Check(_changedSetting, "album invokes and edits a character-supplied settings callback");
                await CaptureDialog(tree, settings, screenshot, "settings");
                settings.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
                entries[card.Id] = original;
                album.Synchronize(character);
            }
            var archive = (Button)album.FindChild("ArchiveCharacterCard", true, false)!;
            archive.EmitSignal(BaseButton.SignalName.Pressed);
            Check(!ModelDb.AllCharacters.Contains(character) && RuntimeCards.CardFor(character) != null,
                "remove is recoverable and hides the role");
            var archived = (CheckButton)album.FindChild("ShowArchivedCards", true, false)!;
            archived.ButtonPressed = true;
            ((Button)album.FindChild("AlbumCard_" + card.Id, true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            archive.EmitSignal(BaseButton.SignalName.Pressed);
            Check(ModelDb.AllCharacters.Contains(character), "restoring a removed card makes its character selectable again");
            var alternateCoverName = string.Equals(card.Filename, "Aeonglass-Tag.png", StringComparison.OrdinalIgnoreCase)
                ? "Aeonglass.png" : "Aeonglass-Tag.png";
            var alternateCoverPath = Path.Combine(Path.GetDirectoryName(file)!, alternateCoverName);
            if (card.Id == "AeonglassMod" && File.Exists(alternateCoverPath))
            {
                var oldCover = CoverTextureId();
                var alternative = CharacterCard.Read(alternateCoverPath);
                Check(ReferenceEquals(RuntimeCards.Import(alternative), character) &&
                    RuntimeCards.CardFor(character)?.Digest == alternative.Digest, "alternate PNG layout updates the cover without registering the model again");
                album.Synchronize(character);
                Check(CoverTextureId() is > 0 and var replaced && replaced != oldCover,
                    "replacing the PNG cover displays a new texture despite its unchanged role ID");
                RuntimeCards.Import(card);
                album.Synchronize(character);
            }
            ((Button)album.FindChild("SelectAlbumCharacter", true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            var handle = selection.GetNode<Button>("CharacterCardAlbumHandle");
            Check(album.Visible && !album.IsOpen && handle.Position.X < -30, "choosing starts the animated fold from the open state");
            await Until(tree, () => moving.Scale.X is > .1f and < .92f && handle.Position.X is < -1 and > -85,
                "the album folds while the left handle slides in");
            await Until(tree, () => !album.Visible, "closing finishes");
            Check(handle.Visible && Mathf.IsZeroApprox(handle.Position.X) && handle.TooltipText.Contains(character.Title.GetFormattedText()),
                "the selected character appears in the left handle");
            Check(button.IsSelected, "native character selection selects the imported character");
            if (screenshot != null)
            {
                await tree.ToSignal(tree.CreateTimer(.65), SceneTreeTimer.SignalName.Timeout);
                await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                tree.Root.GetTexture().GetImage().SavePng(Path.ChangeExtension(screenshot, ".folded.png"));
                handle.EmitSignal(BaseButton.SignalName.Pressed);
                await Until(tree, () => moving.Scale.X >= .999f && !handle.Visible, "the left handle reopens the album");
                await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                tree.Root.GetTexture().GetImage().SavePng(screenshot);
                await CaptureMotion(tree, screenshot, album, moving, handle);
                album.Close();
                await Until(tree, () => !album.Visible, "final close");
            }

            var run = await StartNativeRun(character, "ROLECARD");
            var player = run.Players.Single();
            if (card.Id == "AeonglassMod")
            {
                var rings = run.CreateCard(cards.Single(item => item.GetType().Name == "AeonGrowthRings"), player);
                await CardPileCmd.Add(rings, PileType.Deck, skipVisuals: true);
                rings.GetType().GetProperty("DeckEntryPosition")!.SetValue(rings, 41);
            }
            await SaveManager.Instance.SaveRun(null);
            Check(SaveManager.Instance.LoadRunSave().SaveData?.Players[0].CharacterId == character.Id,
                "native run save stores the imported character");
            var encounter = ModelDb.Encounter<OvergrowthCrawlers>().ToMutable();
#if !CHARALIB_STABLE_PROBE
            encounter.DebugSetRng(421);
#endif
            var customReward = false;
            for (var offer = 0; offer < 12 && !customReward; offer++)
            {
                var reward = CardFactory.CreateForReward(player, 3, CardCreationOptions.ForRoom(player, encounter.RoomType)).ToArray();
                if (reward.Length != 3 || reward.Any(item => !cards.Any(model => model.Id == item.Card.Id)))
                    throw new InvalidOperationException("Native reward choices are outside the imported character pool.");
                customReward = reward.Any(item => item.Card.GetType().Assembly == character.GetType().Assembly);
            }
            Check(customReward, "native reward factory produces three choices from the imported pool, including a custom card");
            await RunManager.Instance.EnterRoomDebug(encounter.RoomType, model: encounter, showTransition: false);
            await Until(tree, () => CombatManager.Instance.IsInProgress && player.PlayerCombatState?.Phase == PlayerTurnPhase.Play,
                "first combat turn");
            var combat = CombatManager.Instance.DebugOnlyGetState()!;
            var enemy = combat.HittableEnemies.First();
            await CreatureCmd.SetMaxAndCurrentHp(enemy, 150);

            switch (card.Id)
            {
                case "Mathematician":
                    var sequence = NCombatRoom.Instance!.GetNode<Label>("MathematicianSequencePanel/MathematicianSequences");
                    Check(sequence.Text.Contains("1, 2, 3, 4, 5, 6, 7, 8"), "native Peano relic creates a visible sequence");
                    await CreatureCmd.SetCurrentHp(enemy, 35);
                    await Play(tree, player, combat, cards, "TrialDivision", enemy);
                    Check(enemy.CurrentHp == 22 && !sequence.Text.Contains("1, 2, 3, 4, 5, 6, 7, 8"),
                        "Trial Division removes divisors 1, 5, 7 and deals 13");
                    break;
                case "ConceptGeneration":
                    Check(Harmony.GetAllPatchedMethods().Any(method => method.Name.Contains("MoveNext") &&
                        Harmony.GetPatchInfo(method)?.Owners.Contains("ConceptGeneration") == true),
                        "author Harmony patches installed after reaching the main menu");
                    var draw = player.PlayerCombatState!.DrawPile.Cards.ToArray();
                    var second = new SecondCard(draw);
#if CHARALIB_STABLE_PROBE
                    using (CardSelectCmd.PushSelector(second))
#else
                    using (RunManager.Instance.CardSelectorStack.PushSelector(player, second))
#endif
                        await Play(tree, player, combat, cards, "Appointment");
                    Check(second.Ordered && player.PlayerCombatState.ExhaustPile.Cards.Contains(draw[0]) &&
                        player.PlayerCombatState.DrawPile.Cards[0] == draw[1],
                        "Appointment preserves draw order and exhausts the card above the selection");
                    await Play(tree, player, combat, cards, "Universe");
                    Check(player.Creature.Powers.Any(power => power.GetType().Name == "UniversePower"), "Universe applies its custom power");
                    break;
                case "AeonglassMod":
                    Check(NCombatRoom.Instance!.GetCreatureNode(player.Creature)!.HasSpineAnimation,
                        "native battle uses the imported Spine assets");
                    await Play(tree, player, combat, cards, "AeonFutureThunder", enemy);
                    Check(enemy.CurrentHp == 144, "Transposition applies 6 HP loss");
                    await Play(tree, player, combat, cards, "AeonExpedite", enemy);
                    Check(enemy.CurrentHp == 139, "first advance retains Transposition pending");
                    await Play(tree, player, combat, cards, "AeonDelayBlow", enemy);
                    await Play(tree, player, combat, cards, "AeonExpedite", enemy);
                    Check(enemy.CurrentHp == 123, "rewind makes the pending effect take one more advance");
                    await Play(tree, player, combat, cards, "AeonExpedite", enemy);
                    Check(enemy.CurrentHp == 106, "final advance triggers the 12 HP delayed effect");
                    break;
            }
            if (archivedRun)
            {
                RuntimeCards.SetHidden(RuntimeCards.CardFor(character)!, true);
                Check(RuntimeCards.IsHidden(RuntimeCards.CardFor(character)!), "archive marker written for the saved role");
            }
            if (repairRun)
            {
                var stored = Path.Combine(RuntimeCards.Root, card.Digest, "character.png");
                Check(File.Exists(stored), "the original cover is in the disposable test collection");
                File.Delete(stored);
            }
            Log.Info($"CHARACTER_CARD_IMPORT PASS {card.Id}");
            tree.Quit();
        }
        catch (Exception error)
        {
            Log.Error($"CHARACTER_CARD FAIL {error}");
            tree.Quit(1);
        }
    }

    private static async Task ChooseLegacyArchive(NMainMenu menu, CharacterCard card, System.Reflection.MethodInfo continued)
    {
        var dialog = menu.GetNode<CharaDialog>("ChooseArchivedCharacter");
        var list = (ItemList)dialog.FindChild("ArchivedCharacterChoices", true, false)!;
        Check(list.ItemCount >= 2 && dialog.PrimaryButton.Disabled && !RuntimeCards.HasHotModels,
            "old archived records require an explicit choice before any role code runs");
        dialog.Dismiss();
        Check(!RuntimeCards.HasHotModels && !RunManager.Instance.IsInProgress, "cancelling preserves the cold archives");

        continued.Invoke(menu, [null]);
        dialog = menu.GetChildren().OfType<CharaDialog>().Single(window => window.Visible);
        list = (ItemList)dialog.FindChild("ArchivedCharacterChoices", true, false)!;
        var index = Enumerable.Range(0, list.ItemCount).Single(item => list.GetItemText(item) == card.Filename);
        list.Select(index);
        list.EmitSignal(ItemList.SignalName.ItemSelected, index);
        var cover = (TextureRect)dialog.FindChild("ArchivedCharacterCover", true, false)!;
        Check(cover.Texture != null && !RuntimeCards.HasHotModels && !dialog.PrimaryButton.Disabled,
            "the selected legacy cover previews without loading code");
        await CaptureDialog(menu.GetTree(), dialog,
            System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST_SCREENSHOT"), "archive-choice");
        dialog.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
        Check(RuntimeCards.Album.Where(entry => entry.Id != card.Id).All(entry => entry.Character == null),
            "choosing the saved role leaves the unrelated archived role cold");
    }

    internal static Task<RunState> StartNativeRun(CharacterModel character, string seed)
    {
#if CHARALIB_STABLE_PROBE
        return NGame.Instance!.StartNewSingleplayerRun(character, true, ActModel.GetDefaultList(), [], seed, GameMode.Standard);
#else
        var player = Player.CreateForNewRun(character, UnlockState.all, 1);
        return NGame.Instance!.StartNewSingleplayerRun(player, true, ActModel.GetDefaultList(), [], seed, GameMode.Standard, false);
#endif
    }

    private static void RepairMissingCard(NMainMenu menu, CharacterCard card, string file)
    {
        Check(RuntimeCards.RestoreErrors.Count == 1 && !RuntimeCards.HasImports && menu.ContinueRunInfo.HasResult,
            "the missing card leaves the saved-run preview in its error state");
        Check(RuntimeCards.RestoreErrors[0].Contains(CharaStyle.Local("另一版封面", "another cover"), StringComparison.Ordinal),
            "the missing PNG message describes the alternate cover recovery");
        var save = Directory.GetFiles(ProjectSettings.GlobalizePath("user://"), "current_run.save",
            SearchOption.AllDirectories).Single();
        var originalSave = File.ReadAllBytes(save);
        menu.GetNode<CharaDialog>("CharacterCardRestore").Dismiss();
        AccessTools.DeclaredMethod(typeof(NMainMenu), "OnContinueButtonPressed").Invoke(menu, [null]);
        Check(menu.GetNodeOrNull<CharaDialog>("CharacterCardContinue") != null && !RunManager.Instance.IsInProgress,
            "the native Continue button explains the missing role before attempting to load the run");
        menu.GetNode<CharaDialog>("CharacterCardContinue").Dismiss();

        var alternative = CharacterCard.Read(Path.Combine(Path.GetDirectoryName(file)!, "Aeonglass-Tag.png"));
        var changed = alternative with { Metadata = alternative.Metadata with
            { SynchronousRunPreload = !alternative.Metadata.SynchronousRunPreload } };
        var rejected = false;
        try
        {
            MainMenu.Import(menu, changed);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Check(rejected && !RuntimeCards.HasImports && alternative.Digest != card.Digest,
            "repair cannot replace the saved role with different execution metadata");
        MainMenu.Import(menu, alternative);
        Check(RuntimeCards.RestoreErrors.Count == 0 &&
            RuntimeCards.Album.Single(entry => entry.Id == card.Id).Digest == alternative.Digest &&
            File.ReadAllBytes(save).AsSpan().SequenceEqual(originalSave),
            "the alternate cover repairs the original role and leaves the run save byte-for-byte intact");
    }

    private static void BuildProbeSettings(Control container)
    {
        var toggle = new CheckButton { Name = "SampleProviderSetting", Text = "测试设置" };
        toggle.Toggled += value => _changedSetting = value;
        container.AddChild(toggle);
    }

    internal static void Cancel()
    {
        SendCancel(pressed: true);
        SendCancel(pressed: false);
    }

    private static void SendCancel(bool pressed) =>
        Input.ParseInputEvent(new InputEventAction { Action = "ui_cancel", Pressed = pressed });

    private static async Task CaptureDialog(SceneTree tree, Window window, string? screenshot, string name)
    {
        if (screenshot == null) return;
        await tree.ToSignal(tree.CreateTimer(.15), SceneTreeTimer.SignalName.Timeout);
        await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using var scene = tree.Root.GetTexture().GetImage();
        scene.SavePng(Path.ChangeExtension(screenshot, $".{name}-scene.png"));
        using var dialog = window.GetTexture().GetImage();
        dialog.SavePng(Path.ChangeExtension(screenshot, $".{name}.png"));
    }

    private static async Task CaptureMotion(SceneTree tree, string screenshot, CharacterBook album,
        HBoxContainer columns, Button handle)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var opening = pass == 1;
            var images = new List<Image>();
            if (opening) handle.EmitSignal(BaseButton.SignalName.Pressed);
            else album.Close();
            foreach (var target in new[] { .0f, .07f, .18f, .38f, .62f, .83f, .98f })
            {
                await Until(tree, () => (opening ? columns.Scale.X : 1 - columns.Scale.X) >= Math.Min(target, opening ? 1 : .96f)
                    || (!opening && !album.Visible), "record animation frame");
                await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                images.Add(tree.Root.GetTexture().GetImage());
            }
            for (var index = 0; index < images.Count; index++)
            {
                using var frame = images[index];
                frame.SavePng(Path.ChangeExtension(screenshot, $".motion-{pass}-{index}.png"));
            }
        }
    }

    private sealed class SecondCard(CardModel[] order) : ICardSelector
    {
        internal bool Ordered { get; private set; }
        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            var choices = options.ToArray();
            Ordered = choices.SequenceEqual(order);
            return Task.FromResult<IEnumerable<CardModel>>([choices[1]]);
        }

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives) => throw new NotSupportedException();
    }

    private static async Task Play(SceneTree tree, Player player, ICombatState combat, CardModel[] pool, string name, Creature? target = null)
    {
        await PlayerCmd.SetEnergy(5, player);
        var card = combat.CreateCard(pool.Single(model => model.GetType().Name == name), player);
        await CardPileCmd.Add(card, PileType.Hand);
        var action = new PlayCardAction(card, target);
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
        await Until(tree, () => action.CompletionTask.IsCompleted, $"play {card.Id}");
        if (action.Exception is { } error) throw error;
    }

    internal static async Task Until(SceneTree tree, Func<bool> test, string step)
    {
        var until = DateTime.UtcNow.AddSeconds(25);
        while (!test())
        {
            if (DateTime.UtcNow >= until) throw new TimeoutException(step);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }

    internal static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
        Log.Info($"[CharacterCardProbe] {message}");
    }
}
