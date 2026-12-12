using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CardLibrary;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.Timeline.Epochs;
using MegaCrit.Sts2.Core.Unlocks;

namespace CharaLib;

internal static class AlbumChecks
{
    private static CharacterModel? _missingPortrait;
    private static ModelId Amber => FixtureId("PrivateAmber");
    private static ModelId Jade => FixtureId("PrivateJade");
    private static ModelId AmberCard => FixtureId("AmberSkill");
    private static ModelId JadeCard => FixtureId("JadeSkill");

    private static ModelId FixtureId(string type) => ModelDb.GetId(ModManager.GetLoadedMods()
        .Single(mod => mod.manifest?.id == "SdkFixture").assemblies.Single()
        .GetType("CharaLibFixture." + type, throwOnError: true)!);

    internal static async Task Run(NMainMenu menu, string mode)
    {
        var tree = menu.GetTree();
        if (mode.StartsWith("update-", StringComparison.Ordinal))
        {
            await UpdateChecks.Run(menu, mode);
            return;
        }
        if (mode.StartsWith("multiplayer-", StringComparison.Ordinal))
        {
            await MultiplayerChecks.Run(menu, mode);
            return;
        }
        if (mode == "preview-isolation")
        {
            await CheckPreviewIsolation(menu);
            return;
        }
        if (mode == "unsupported")
        {
            Probe.Check(!Harmony.GetAllPatchedMethods().Any(method =>
                    Harmony.GetPatchInfo(method)?.Owners.Contains("chara-lib") == true),
                "an unsupported game version installs none of the CharaLib patches");
            Probe.Check(menu.GetNodeOrNull<Control>("ImportCharacterCard") == null,
                "the native menu is available without CharaLib controls");
            Log.Info("CHARALIB_ALBUM PASS unsupported");
            return;
        }
        if (mode == "resume")
        {
            var save = SaveManager.Instance.LoadRunSave().SaveData;
            Probe.Check(save?.Players.Single().CharacterId == Jade && CharaLibApi.SelectedCharacter == null &&
                !RuntimeCards.HasHotModels && ModelDb.GetByIdOrNull<CharacterModel>(Jade) == null,
                "the continue preview keeps the saved SDK character cold");
            Probe.Check(ModelDb.GetByIdOrNull<CharacterModel>(Amber) == null, "other SDK role stays cold after restart");
            var button = AccessTools.FieldRefAccess<NMainMenu, NMainMenuTextButton>("_continueButton")(menu);
            button.EmitSignal(NClickableControl.SignalName.Released, button);
            await Probe.Until(menu.GetTree(), () => RunManager.Instance.DebugOnlyGetState()?.Players.Count > 0,
                "Continue activates the saved SDK role");
            var player = RunManager.Instance.DebugOnlyGetState()!.Players.Single();
            Probe.Check(player.Character.Id == Jade && player.Deck.Cards.All(card => card.Id == JadeCard),
                "native Continue restores the SDK character and its private deck");
            Log.Info("CHARALIB_ALBUM PASS resume");
            return;
        }
        if (mode == "archive")
        {
            var card = RuntimeCards.Album.Single(entry => entry.Id == "AeonglassMod");
            var multiplayer = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/MultiplayerButton");
            Probe.Check(card.Character == null && RuntimeCards.IsHidden(card) && !RuntimeCards.HasHotModels &&
                        ModManager.GetLoadedMods().All(mod => mod.manifest?.id != card.Id),
                "an unused archived PNG is still in the album without loading its assembly");
            Probe.Check(multiplayer.IsEnabled, "an unused archive does not disable the native multiplayer button");
            var selector = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
            selector.InitializeSingleplayer();
            menu.SubmenuStack.Push(selector);
            var book = CharacterBook.Find(selector)!;
            book.EntryButton.EmitSignal(BaseButton.SignalName.Pressed);
            await Probe.Until(tree, () => book.IsOpen, "archive album opens");
            ((CheckButton)book.FindChild("ShowArchivedCards", true, false)!).ButtonPressed = true;
            Press(book, "AlbumCard_" + card.Id);
            var tile = book.FindChild("AlbumCard_" + card.Id, true, false)!;
            Probe.Check(tile.GetChildren().SelectMany(child => child.GetChildren()).OfType<TextureRect>()
                    .Any(cover => cover.Texture != null) &&
                !RuntimeCards.HasHotModels, "browsing the archived cover needs no character code");
            Press(book, "ArchiveCharacterCard");
            var restored = RuntimeCards.Album.Single(entry => entry.Id == card.Id);
            Probe.Check(!RuntimeCards.IsHidden(restored) && restored.Character == null && multiplayer.IsEnabled,
                "restoring the archived card to the catalogue leaves its models unloaded");
            Press(book, "SelectAlbumCharacter");
            restored = RuntimeCards.Album.Single(entry => entry.Id == card.Id);
            Probe.Check(restored.Character != null && Buttons(selector).Any(button => button.Character == restored.Character && button.IsSelected),
                "the restored card is selectable through the native character screen");
            Log.Info("CHARALIB_ALBUM PASS archive");
            return;
        }
        if (mode == "archive-dependency")
        {
            var dependency = RuntimeCards.Album.Single(entry => entry.Id == "AeonglassMod");
            Probe.Check(dependency.Character != null && RuntimeCards.IsHidden(dependency) &&
                !ModelDb.AllCharacters.Contains(dependency.Character),
                "the archived dependency warms on demand and remains hidden from character selection");
            if (System.Environment.GetEnvironmentVariable("CHARALIB_TEST_DEPENDENCY_UPDATE_FALLBACK") == "1")
            {
                var updated = RuntimeCards.Album.Single(entry => entry.Id == "ConceptGeneration");
                var restored = RuntimeCards.Album.Single(entry => entry.Id == "Mathematician");
                Probe.Check(updated.Character != null && updated.Version == "9.0.0" &&
                            RuntimeCards.QueuedVersion(updated) == null &&
                            restored.Character != null && restored.Version == "0.1.2" &&
                            RuntimeCards.QueuedVersion(restored) == null && !RuntimeCards.NeedsRestart &&
                            RuntimeCards.RestoreErrors.Any(message => message.Contains("CharaLibFixtureMissing", StringComparison.Ordinal)),
                    "a usable parent update can load with the last working version of a dependency whose queued update is unavailable");
            }
            else
            {
                Probe.Check(RuntimeCards.Album.Any(entry => entry.Id != dependency.Id && entry.CanArchive && entry.Character != null) &&
                    RuntimeCards.RestoreErrors.Count == 0, "an active character restores after its archived dependency");
            }
            Log.Info("CHARALIB_ALBUM PASS archive-dependency");
            return;
        }
        if (mode == "archive-dependency-rejected")
        {
            var dependency = RuntimeCards.Album.Single(entry => entry.Id == "AeonglassMod");
            var multiplayer = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/MultiplayerButton");
            var expectedError = System.Environment.GetEnvironmentVariable("CHARALIB_EXPECT_DEPENDENCY_ERROR") ??
                "CharaLibFixtureMissing";
            Probe.Check(RuntimeCards.RestoreErrors.Any(message => message.Contains(expectedError, StringComparison.Ordinal)) &&
                        !RuntimeCards.HasHotModels && dependency.Character == null && RuntimeCards.IsHidden(dependency) &&
                        multiplayer.IsEnabled, "a dependency error leaves already-installed archived dependencies unloaded");
            Log.Info("CHARALIB_ALBUM PASS archive-dependency-rejected");
            return;
        }

        var stack = menu.SubmenuStack;
        if (mode == "settings")
        {
            var import = menu.GetNode<Button>(MainMenu.ImportEntryName);
            var picker = menu.GetNode<FileDialog>("CharacterCardFile");
            import.GrabFocus();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            SendControllerAction(MegaInput.select);
            await Probe.Until(tree, () => picker.Visible, "controller confirm opens the main menu card picker");
            SendControllerAction(MegaInput.cancel);
            await Probe.Until(tree, () => !picker.Visible, "controller cancel closes the main menu card picker");
        }
        if (mode == "preview")
        {
            foreach (var id in new[] { EpochModel.GetId<Silent1Epoch>(), EpochModel.GetId<Regent1Epoch>(),
                EpochModel.GetId<Necrobinder1Epoch>(), EpochModel.GetId<Defect1Epoch>() })
                SaveManager.Instance.ObtainEpochOverride(id, EpochState.Revealed);
#if !CHARALIB_STABLE_PROBE
            SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Fool1Epoch>(), EpochState.Revealed);
#endif
        }
        var screen = stack.GetSubmenuType<NCharacterSelectScreen>();
        screen.InitializeSingleplayer();
        stack.Push(screen);
        var album = CharacterBook.Find(screen)!;
        var size = (Control)album.FindChild("AlbumAnimatedColumns", true, false)!;
        async Task Open()
        {
            if (mode == "settings")
            {
                var previous = album.EntryButton.GetNode<Control>(album.EntryButton.FocusNeighborLeft);
                previous.GrabFocus();
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                SendControllerAction(MegaInput.right);
                await Probe.Until(tree, album.EntryButton.HasFocus, "the directional action reaches the album from the native row");
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                SendControllerAction(MegaInput.select);
            }
            else
            {
                album.EntryButton.EmitSignal(BaseButton.SignalName.Pressed);
            }
            await Probe.Until(tree, () => size.Scale.X >= .999f && size.Modulate.A >= .999f, "album fully opens");
            var settings = (Control)album.FindChild("CharacterCardSettings", true, false)!;
            var close = (Control)album.FindChild("CloseCharacterCardAlbum", true, false)!;
            Probe.Check(settings.Size.Y is >= 52 and <= 57 && close.Size.Y is >= 52 and <= 57 &&
                        settings.Size.X >= 104 && close.Size.X <= 58 && Mathf.IsEqualApprox(settings.Position.Y, close.Position.Y),
                "settings and close remain compact and aligned independently of the title row");
        }
        async Task Pick(RuntimeCards.AlbumCard card)
        {
            Press(album, "AlbumCard_" + card.Id);
            Press(album, "SelectAlbumCharacter");
            await Probe.Until(tree, () => !album.Visible, "selection folds the album");
            Probe.Check(Buttons(screen).Single(button => button.Character?.Id == card.ModelId).IsSelected,
                $"native singleplayer selector uses {card.ModelId}");
        }

        await Open();
        if (mode == "catalogue")
        {
            await CheckLongCatalogue(menu, album);
            Log.Info("CHARALIB_ALBUM PASS catalogue");
            return;
        }
        if (mode is "external" or "settings")
        {
            var external = RuntimeCards.Album.Single(card => card.Id.StartsWith("mod_", StringComparison.Ordinal));
            Probe.Check(external.Registration == null && external.Digest == null && external.Character != null &&
                        external.Character.GetType().Assembly.GetName().Name == "Mathematician" && !RuntimeCards.HasHotModels,
                "the normal game-installed mod appears in CharaLib without a PNG or SDK registration");
            var tile = album.FindChild("AlbumCard_" + external.Id, true, false)!;
            var portrait = tile.FindChild("DefaultPortrait", true, false) as TextureRect;
            Probe.Check(portrait?.Texture != null && tile.FindChild("DefaultCardPaper", true, false) != null &&
                        tile.FindChild("DefaultCoverTitle", true, false) != null,
                "the normal mod uses a rendered portrait, title, and paper panel");
            Probe.Check(!Buttons(screen).Single(button => button.Character == external.Character).Visible &&
                        Buttons(screen).Any(button => button.Character is Ironclad && button.Visible),
                "CharaLib moves the mod role into the album and keeps the native character buttons visible");
            if (mode == "settings")
            {
                await CheckMissingCover(screen, album, external);
                await CheckNativeSettings(menu, screen, album, external);
                Log.Info("CHARALIB_ALBUM PASS settings");
                return;
            }
            await Pick(external);
            Log.Info("CHARALIB_ALBUM PASS external");
            return;
        }
        if (mode == "preview")
        {
            await Capture(tree, "initial");
            var cards = RuntimeCards.Album.ToArray();
            var aeonglass = cards.Single(card => card.ModelId.Entry == "PLAYABLE_AEONGLASS");
            var chimera = cards.Single(card => card.ModelId.Entry.EndsWith("CHIMERA_CHARACTER", StringComparison.Ordinal));
            Probe.Check(cards.Length == 2 && cards.All(card => card.Digest == null && card.Registration == null),
                "the two installed mod characters alone have automatic cards");
            foreach (var card in cards)
            {
                Probe.Check(!Buttons(screen).Single(button => button.Character?.Id == card.ModelId).Visible,
                    $"{card.Title} no longer occupies a native bottom slot");
                var tile = album.FindChild("AlbumCard_" + card.Id, true, false)!;
                var portrait = tile.FindChild("DefaultPortrait", true, false) as TextureRect;
                var paper = tile.FindChild("DefaultCardPaper", true, false) as ColorRect;
                var title = tile.FindChild("DefaultCoverTitle", true, false) as Label;
                var vertical = card.Title.Any(c => c is >= '\u3400' and <= '\u9fff');
                Probe.Check(portrait?.Texture != null && paper?.Position == new Vector2(0, 878) &&
                            portrait.Size == new Vector2(750, 870) && paper.Size == new Vector2(750, 172) &&
                            title?.Text.Replace("\n", "") == card.Title &&
                            title.Text.Contains('\n') == vertical &&
                            title.Position == new Vector2(40, 100),
                    $"{card.Title} follows the A cover's measured title, artwork and paper positions " +
                    $"(portrait {portrait?.Size}, paper {paper?.Size}, title offset {title?.Position})");
            }
            Probe.Check(Buttons(screen).Any(button => button.Character is Ironclad && button.Visible),
                "vanilla roles are still available from their native buttons");
            var defect = ModelDb.Character<Defect>();
            Probe.Check(defect.CardPool.AllCards.Any(card => card.GetType().Assembly.GetName().Name!
                    .Equals("defUltimate", StringComparison.OrdinalIgnoreCase)),
                "defUltimate remains applied to the native Defect card pool");
            await Pick(aeonglass);
            await Capture(tree, "folded");
            var handle = screen.GetNode<Button>("CharacterCardAlbumHandle");
            var handleTitle = (Label)handle.FindChild("FoldedRoleTitle", true, false)!;
            var handleCaption = (Label)handle.FindChild("FoldedAlbumLabel", true, false)!;
            var handleArrow = (Control)handle.FindChild("FoldedAlbumArrow", true, false)!;
            CheckHandleLayout();
            var normalTitle = handleTitle.Text;
            var normalArrow = handleArrow.GetGlobalRect();
            handleTitle.Text = string.Join("\n", Enumerable.Repeat("霧", handleTitle.MaxLinesVisible));
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            CheckHandleLayout();
            Probe.Check(handleArrow.GetGlobalRect().IsEqualApprox(normalArrow),
                "the arrow stays in the same position when all available title lines are used");
            handleTitle.Text = normalTitle;

            void CheckHandleLayout()
            {
                var titleBounds = handleTitle.GetGlobalRect();
                var captionBounds = handleCaption.GetGlobalRect();
                var arrowBounds = handleArrow.GetGlobalRect();
                Probe.Check(handle.Visible && titleBounds.End.Y + 10 <= captionBounds.Position.Y &&
                            captionBounds.End.Y + 10 <= arrowBounds.Position.Y && handle.GetGlobalRect().Encloses(arrowBounds) &&
                            handleTitle.GetLineCount() * handleTitle.GetLineHeight() <= titleBounds.Size.Y,
                    $"the folded handle fits the title and separates the album label and arrow ({titleBounds}, {captionBounds}, {arrowBounds})");
            }
            await CaptureCharacterArtwork(tree, screen);
            await Open();
            await Capture(tree, "aeonglass");
            Press(album, "ViewAllRoleCards");
            await Capture(tree, "pool");
            Probe.Cancel();
            await Probe.Until(tree, () => !CharaDialog.AnyOpen(album), "keyboard cancel closes an open catalogue dialog");
            Press(album, "AlbumCard_" + chimera.Id);
            await Capture(tree, "chimera");
            await Pick(chimera);
            foreach (var card in defect.CardPool.AllCards)
                SaveManager.Instance.Progress.MarkCardAsSeen(card.Id);
            var library = stack.GetSubmenuType<NCardLibrary>();
            stack.Push(library);
            var filter = library.GetNode<NCardPoolFilter>("%DefectPool");
            filter.IsSelected = true;
            AccessTools.DeclaredMethod(typeof(NCardLibrary), "UpdateCardPoolFilter").Invoke(library, [filter]);
            await Capture(tree, "defultimate");
            Log.Info("CHARALIB_ALBUM PASS preview");
            return;
        }

        Probe.Check(CharaLibApi.RegisteredIds.ToHashSet().SetEquals([Amber, Jade]), "the SDK registers both roles");
        Probe.Check(ModelDb.GetByIdOrNull<CharacterModel>(Amber) == null &&
                    ModelDb.GetByIdOrNull<CharacterModel>(Jade) == null &&
                    !ModelDb.AllAbstractModelSubtypes.Any(type => type.Assembly.GetName().Name == "SdkFixture"),
            "the installed SDK assembly contributes no character or card model at startup");
        var entries = RuntimeCards.Album.ToDictionary(card => card.ModelId);
        Probe.Check(entries[Amber].Character == null && entries[Jade].Character == null,
            "opening the catalogue does not instantiate either character");
        Press(album, "CharacterCardSettings");
        var settings = album.GetNode<CharaDialog>("AlbumSettingsDialog");
        Probe.Check(settings.FindChild("FixtureSetting", true, false) is CheckButton && entries[Amber].Character == null,
            "settings provider works while its role is cold");
        settings.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

        await Pick(entries[Amber]);
        CheckPools(Amber, AmberCard, JadeCard);
        await Open();
        if (mode == "sdk-pool")
        {
            var amberSkill = ModelDb.GetById<CardModel>(AmberCard);
            var sharedPool = ModelDb.CardPool<ColorlessCardPool>();
            var sharedCard = sharedPool.AllCards.First();
            Probe.Check(ReferenceEquals(amberSkill.Pool, entries[Amber].Character!.CardPool) &&
                        amberSkill.VisualCardPool is ColorlessCardPool &&
                        entries[Amber].Character!.CardPool.AllCards.Contains(sharedCard) &&
                        ReferenceEquals(sharedCard.Pool, sharedPool),
                "a private card may borrow colorless visuals and a private pool may include an ordinary shared card");
            var jadeSkillType = entries[Jade].Registration!.Models.Single(type => type.Name == "JadeSkill");
            jadeSkillType.GetProperty("UseSharedPool")!.SetValue(null, true);
            Press(album, "AlbumCard_" + entries[Jade].Id);
            Press(album, "SelectAlbumCharacter");
            var dialog = album.GetNodeOrNull<CharaDialog>("AlbumSelectionError");
            Probe.Check(album.IsOpen && dialog is { Visible: true } &&
                        dialog.Content.GetChildren().OfType<Label>().Any(label =>
                            label.Text.Contains(JadeCard.ToString(), StringComparison.Ordinal) &&
                            label.Text.Contains("Colorless", StringComparison.OrdinalIgnoreCase) &&
                            label.Text.Contains("VisualCardPool", StringComparison.Ordinal)),
                "a private card claiming a shared Pool is rejected with an actionable error");
            Probe.Check(ModelDb.GetByIdOrNull<CardModel>(JadeCard) == null &&
                        ModelDb.GetByIdOrNull<CharacterModel>(Jade) == null,
                "the rejected role and its card are removed from the game model database");
            CheckPools(Amber, AmberCard, JadeCard);
            Log.Info("CHARALIB_ALBUM PASS sdk-pool");
            return;
        }
        var jadeType = entries[Jade].Registration!.CharacterType;
        var omitRelic = jadeType.GetProperty("OmitStartingRelic")!;
        var amberButton = Buttons(screen).Single(button => button.Character?.Id == Amber);
        var nativeSelection = AccessTools.FieldRefAccess<NCharacterSelectScreen, NCharacterSelectButton>("_selectedButton");
        void CheckSelectionRecovery(NCharacterSelectButton previous)
        {
            omitRelic.SetValue(null, true);
            try
            {
                Press(album, "AlbumCard_" + entries[Jade].Id);
                Press(album, "SelectAlbumCharacter");
                Probe.Check(album.IsOpen && album.GetNodeOrNull<CharaDialog>("AlbumSelectionError") is { Visible: true },
                    "the native selector rejects a role without a starting relic and keeps the album open");
                Probe.Check(nativeSelection(screen) == previous && previous.IsSelected &&
                            screen.Lobby.LocalPlayer.character == previous.Character &&
                            !Buttons(screen).Single(button => button.Character?.Id == Jade).IsSelected &&
                            !RuntimeCards.NeedsRestart,
                    $"native selection failure restores {previous.Character.Id} without requiring a restart");
            }
            finally
            {
                omitRelic.SetValue(null, false);
            }
            album.GetNode<CharaDialog>("AlbumSelectionError").Dismiss();
        }
        CheckSelectionRecovery(amberButton);
        CheckPools(Amber, AmberCard, JadeCard);
        await Pick(entries[Jade]);
        CheckPools(Jade, JadeCard, AmberCard);
        var ironcladButton = Buttons(screen).Single(button => button.Character is Ironclad);
        ironcladButton.Select();
        Probe.Check(CharaLibApi.SelectedCharacter == null &&
                    !ModelDb.AllCards.Any(card => card.Id == AmberCard || card.Id == JadeCard),
            "selecting a native character removes both warmed private pools");
        await Open();
        CheckSelectionRecovery(ironcladButton);
        Probe.Check(CharaLibApi.SelectedCharacter == null &&
                    !ModelDb.AllCards.Any(card => card.Id == AmberCard || card.Id == JadeCard),
            "a failed selection from the native roster leaves both private pools inactive");
        await Pick(entries[Jade]);
        Probe.Check((int)jadeType.GetProperty("ActivationCount")!.GetValue(null)! == 1,
            "retrying native selection does not rerun the warmed role's OnLoaded callback");
        var character = CharaLibApi.SelectedCharacter!;
        var run = await Probe.StartNativeRun(character, "CHARALIBSDK");
        var startingPlayer = run.Players.Single();
        await SaveManager.Instance.SaveRun(null);
        var reward = CardFactory.CreateForReward(startingPlayer, 1,
            CardCreationOptions.ForRoom(startingPlayer, MegaCrit.Sts2.Core.Rooms.RoomType.Monster)).Single();
        Probe.Check(reward.Card.Id == JadeCard && SaveManager.Instance.LoadRunSave().SaveData?.Players.Single().CharacterId == Jade,
            "native run and reward generation use the selected private pool and save the character ID");
        Log.Info("CHARALIB_ALBUM PASS sdk");
    }

    private static async Task CheckPreviewIsolation(NMainMenu menu)
    {
        var paths = System.Environment.GetEnvironmentVariable("CHARALIB_PREVIEW_PROBES")!.Split('|');
        var packages = paths.Select(path => CharacterCard.Read(path)).ToArray();
        var originalPools = ModelDb.AllCharacterCardPools.Select(pool => pool.Id).ToHashSet();
        var originalCards = ModelDb.AllCards.Select(card => card.Id).ToHashSet();
        var entries = packages.Select(package => MainMenu.Collect(menu, package)).ToArray();
        var selector = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
        selector.InitializeSingleplayer();
        menu.SubmenuStack.Push(selector);
        var book = CharacterBook.Find(selector)!;
        book.Open();
        var tree = menu.GetTree();
        await Probe.Until(tree, () => book.IsVisibleInTree(), "the album opens before any models load");
        foreach (var package in packages)
        {
            var entry = entries.Single(card => card.CoverDigest == package.Digest);
            Press(book, "AlbumCard_" + entry.Id);
            if (GameCompatibility.Workshop)
            {
                var select = (Button)book.FindChild("SelectAlbumCharacter", true, false)!;
                Probe.Check(package.Dll.Length == 0 && package.Pck == null &&
                    RuntimeCards.Cover(entry) != null && select.Disabled == (entry.Digest != null),
                    "Workshop saves only a cover and preview and requires an installed role to play");
                if (entry.Digest == null)
                {
                    Probe.Check(entry.Character?.GetType().FullName == package.Metadata.CharacterType,
                        "the matching installed character keeps its native identity");
                    await Capture(tree, "installed-cover");
                    continue;
                }
            }
            var preview = package.Preview ?? throw new InvalidOperationException("The probe needs packaged details.");
            if (preview.AdditionalRelics.Length > 0)
            {
                var next = (Button)book.FindChild("NextStartingRelic", true, false)!;
                Press(book, "NextStartingRelic");
                Probe.Check(next.IsVisibleInTree() && next.Text.StartsWith("2 / ") &&
                    book.FindChildren("*", "Label", true, false).OfType<Label>()
                        .Any(label => label.Text == preview.AdditionalRelics[0].Title),
                    "the second starting relic is available without loading any models");
                await Capture(tree, "second-relic");
            }
            var poolButton = (Button)book.FindChild("ViewAllRoleCards", true, false)!;
            Probe.Check(poolButton.IsVisibleInTree() && !poolButton.Disabled &&
                poolButton.Text.Contains(preview.Cards.Length.ToString(), StringComparison.Ordinal),
                $"the detail pane opens the full stored pool for {package.Id} by default");
            Press(book, "ViewAllRoleCards");
            var dialog = book.GetNode<CharaDialog>("AlbumCardList");
            var results = (ItemList)dialog.FindChild("RoleCardResults", true, false)!;
            var cardText = (RichTextLabel)dialog.FindChild("StoredCardRules", true, false)!;
            Probe.Check(results.ItemCount == preview.Cards.Length && cardText.Text == preview.Cards[0].Description &&
                preview.Cards.Any(card => card.Description.Length > 0),
                "the cold card list displays the exported rules without constructing a CardModel");
            var title = (Label)dialog.FindChild("StoredCardTitle", true, false)!;
            await Probe.Until(tree, () => title.GetVisibleLineCount() > 0, "the stored card title fits the detail area");
            await Capture(tree, "cold-pool-" + package.Id);
            dialog.Dismiss();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        Probe.Check(!RuntimeCards.HasHotModels && originalPools.SetEquals(ModelDb.AllCharacterCardPools.Select(pool => pool.Id)) &&
            originalCards.SetEquals(ModelDb.AllCards.Select(card => card.Id)),
            "browsing every detail and card list leaves the game's card and pool registries untouched");
        if (GameCompatibility.Workshop)
        {
            Log.Info("CHARALIB_ALBUM PASS preview-isolation");
            return;
        }
        var chosen = packages[0];
        Press(book, "AlbumCard_" + chosen.Id);
        Press(book, "SelectAlbumCharacter");
        var character = RuntimeCards.Album.Single(card => card.Id == chosen.Id).Character
            ?? throw new InvalidOperationException("The selected package did not load.");
        var run = await Probe.StartNativeRun(character, "CHARALIBPREVIEW");
        Probe.Check(run.Players.Single().Character.Id == character.Id &&
            packages.Skip(1).All(pack => RuntimeCards.Album.Single(card => card.Id == pack.Id).Character == null &&
                ModelDb.GetByIdOrNull<CharacterModel>(pack.DeclaredCharacterId) == null) &&
            ModelDb.AllCharacterCardPools.All(pool => originalPools.Contains(pool.Id) || pool == character.CardPool),
            "only the chosen role and its pool are available in the run");
        Log.Info("CHARALIB_ALBUM PASS preview-isolation");
    }

    private static async Task CheckLongCatalogue(NMainMenu menu, CharacterBook album)
    {
        var tree = menu.GetTree();
        var cards = RuntimeCards.Album.ToArray();
        Probe.Check(cards.Length == 15 && cards.All(card => card.Character == null) && !RuntimeCards.HasHotModels,
            "the 15 registered role previews remain cold");
        var area = (Control)album.FindChild("AlbumCards", true, false)!;
        var grid = (GridContainer)album.FindChild("AlbumCardGrid", true, false)!;
        var search = (LineEdit)album.FindChild("SearchAlbumRoles", true, false)!;
        var next = (Button)album.FindChild("NextAlbumPage", true, false)!;
        var previous = (Button)album.FindChild("PreviousAlbumPage", true, false)!;
        var expand = (Button)album.FindChild("ExpandAlbumCatalogue", true, false)!;
        var details = (Control)album.FindChild("AlbumDetails", true, false)!;
        var import = (Button)(album.FindChild("ImportFromAlbumToolbar", true, false) ??
            album.FindChild("ImportFromAlbum", true, false))!;
        var status = (Label?)album.FindChild("AlbumResultCount", true, false);
        var picker = menu.GetNode<FileDialog>("CharacterCardFile");
        var lastRole = cards[^1];
        await Capture(tree, "catalogue");
        Probe.Check(import.IsVisibleInTree() && !area.IsAncestorOf(import) && area is not ScrollContainer,
            "the import toolbar remains above the unscrollable card page");
        var columns = (HBoxContainer)album.FindChild("AlbumAnimatedColumns", true, false)!;
        Probe.Check(Mathf.Abs(columns.GetChild<Control>(0).Size.X - columns.GetChild<Control>(1).Size.X) <= 70,
            "the import and search row leaves balanced space for card details");

        void CheckPage(int firstIndex, int count)
        {
            var tiles = grid.GetChildren().OfType<Button>().Where(tile => tile.IsVisibleInTree()).ToArray();
            var expected = cards.Skip(firstIndex).Take(count).Select(card => "AlbumCard_" + card.Id);
            var pages = next.GetParent<Control>().GetGlobalRect();
            Probe.Check(tiles.Select(tile => tile.Name.ToString()).SequenceEqual(expected) &&
                        area.GetGlobalRect().Grow(1).Encloses(pages) &&
                        tiles.All(tile => area.GetGlobalRect().Grow(1).Encloses(tile.GetGlobalRect().Grow(10)) &&
                            !pages.Intersects(tile.GetGlobalRect().Grow(10)) &&
                            Math.Abs(tile.Size.X / tile.Size.Y - 5f / 7f) < .02f),
                $"all {count} cards fit the page at the authored aspect ratio, with room for focus and pagination");
        }

        CheckPage(0, 6);
        var firstTile = (Button)grid.FindChild("AlbumCard_" + cards[0].Id, false, false)!;
        var secondTile = (Button)grid.FindChild("AlbumCard_" + cards[1].Id, false, false)!;
        firstTile.GrabFocus();
        SendControllerAction(MegaInput.right);
        await Probe.Until(tree, secondTile.HasFocus, "directional navigation stays in the card row beside the search field");
        var splitWidth = area.Size.X;
        var splitHeight = area.Size.Y;
        expand.EmitSignal(BaseButton.SignalName.Pressed);
        await Probe.Until(tree, () => area.Size.X > splitWidth * 1.7f && area.Size.Y > splitHeight + 28 &&
            !details.IsVisibleInTree(), "full-screen browsing widens and extends the catalogue lower");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        CheckPage(0, 12);
        Probe.Check(grid.Columns == 6 && grid.GetChild<Control>(6).Position.Y > grid.GetChild<Control>(0).Position.Y,
            "the full-screen catalogue lays out 12 cards in two rows of six");
        await Capture(tree, "catalogue-fullscreen");
        Press(album, "AlbumCard_" + cards[8].Id);
        await Probe.Until(tree, () => details.IsVisibleInTree() && area.Size.X < splitWidth * 1.1f,
            "choosing a full-screen card returns to its details");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        CheckPage(6, 6);
        Probe.Check(((Label)album.FindChild("AlbumCharacterTitle", true, false)!).Text == cards[8].Title,
            "returning from the second full-screen row opens the split page with the chosen role");
        previous.EmitSignal(BaseButton.SignalName.Pressed);
        expand.EmitSignal(BaseButton.SignalName.Pressed);
        await Probe.Until(tree, () => !details.IsVisibleInTree(), "reopen full-screen browsing");
        SendControllerAction(MegaInput.cancel);
        await Probe.Until(tree, () => details.IsVisibleInTree() && album.IsOpen,
            "controller cancel first returns to the split view");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        next.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => !previous.Disabled && !next.Disabled, "the controller reaches the middle page");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        CheckPage(6, 6);
        var nextPagePosition = next.GlobalPosition;
        next.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => next.Disabled, "the controller reaches the last page");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        CheckPage(12, 3);
        Probe.Check(next.GlobalPosition.IsEqualApprox(nextPagePosition),
            "pagination stays in place when the last page has fewer rows");
        Probe.Check(album.GetViewport().GuiGetFocusOwner()?.Name == "AlbumCard_" + cards[12].Id,
            "the focus moves from the disabled Next button to the first result on the last page");

        void SetQuery(string value)
        {
            search.Text = value;
            search.EmitSignal(LineEdit.SignalName.TextChanged, value);
        }
        search.GrabFocus();
        SetQuery(lastRole.Title);
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        var match = (Button)album.FindChild("AlbumCard_" + lastRole.Id, true, false)!;
        Probe.Check(status?.Text == "1 / 15" && !next.IsVisibleInTree(),
            "search resets pagination and reports matching and total entries");
        using (var enter = new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = true })
            Input.ParseInputEvent(enter);
        await Probe.Until(tree, match.HasFocus, "submitting search with Enter focuses the result");
        search.GrabFocus();
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, match.HasFocus, "submitting the album search with controller confirm focuses the result");

        search.GrabFocus();
        SetQuery("no such character");
        Probe.Check(status?.Text == "0 / 15" && import.IsVisibleInTree() && search.HasFocus(),
            "no results keeps both the search field and import action available");
        import.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => picker.Visible, "the controller can import directly from empty search results");
        SendControllerAction(MegaInput.cancel);
        await Probe.Until(tree, () => !picker.Visible, "controller cancel returns to the filtered album");
        search.GrabFocus();
        SetQuery("");
        Probe.Check(search.HasFocus() && next.IsVisibleInTree() && !next.Disabled &&
                    album.FindChild("AlbumCard_" + cards[0].Id, true, false) != null,
            "clearing search returns to the first page without losing keyboard focus");

        var title = (Label)album.FindChild("AlbumCharacterTitle", true, false)!;
        var settings = (Button)album.FindChild("CharacterCardSettings", true, false)!;
        var close = (Button)album.FindChild("CloseCharacterCardAlbum", true, false)!;
        var shortRole = cards.Single(card => card.ModelId == FixtureId("CatalogueRole01"));
        var longRole = cards.Single(card => card.ModelId == FixtureId("CatalogueRole02"));
        var longestRole = cards.Single(card => card.ModelId == FixtureId("CatalogueRole03"));
        async Task SelectHeader(RuntimeCards.AlbumCard card, int minLines, int maxLines)
        {
            SetQuery(card.Title);
            Press(album, "AlbumCard_" + card.Id);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await Capture(tree, $"title-{card.ModelId.Entry.ToLowerInvariant()}");
            var lines = title.GetLineCount();
            Probe.Check(title.Text == card.Title && lines >= minLines && lines <= maxLines &&
                        title.GetVisibleLineCount() == lines, $"{card.Title} is fully visible ({title.GetVisibleLineCount()}/{lines} lines)");
        }

        await SelectHeader(shortRole, 1, 1);
        var shortSettings = settings.GetGlobalRect();
        var shortClose = close.GetGlobalRect();
        foreach (var card in new[] { longRole, longestRole })
        {
            await SelectHeader(card, 2, 3);
            Probe.Check(settings.GetGlobalRect().IsEqualApprox(shortSettings) && close.GetGlobalRect().IsEqualApprox(shortClose),
                $"the settings and close controls stay in place for {card.Title} (settings {shortSettings} to {settings.GetGlobalRect()})");
        }

        SetQuery("");
        var topTile = (Button)album.FindChild("AlbumCard_" + cards[0].Id, true, false)!;
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        topTile.GrabFocus();
        var lowerTile = (Button)album.FindChild("AlbumCard_" + cards[3].Id, true, false)!;
        SendControllerAction(MegaInput.down);
        await Probe.Until(tree, () => lowerTile.HasFocus() &&
            area.GetGlobalRect().Grow(1).Encloses(lowerTile.GetGlobalRect()),
            "controller navigation reaches the lower row without moving the page");
        album.Close();
        await Probe.Until(tree, () => !album.Visible, "closing the catalogue finishes");
        album.EntryButton.EmitSignal(BaseButton.SignalName.Pressed);
        await Probe.Until(tree, () => columns.Scale.X >= .999f, "the catalogue finishes reopening");
        CheckPage(0, 6);

        Probe.Check(!RuntimeCards.HasHotModels && cards.All(card => card.Character == null),
            "long-list navigation and import cancellation leave the SDK roles unloaded");
    }

    private static bool OmitSelectPortrait(CharacterModel __instance, ref CompressedTexture2D? __result)
    {
        if (__instance != _missingPortrait) return true;
        __result = null;
        return false;
    }

    private static async Task CheckMissingCover(NCharacterSelectScreen screen, CharacterBook album, RuntimeCards.AlbumCard entry)
    {
        var tree = screen.GetTree();
        var icon = Buttons(screen).Single(button => button.Character == entry.Character).GetNode<TextureRect>("%Icon");
        var texture = icon.Texture;
        var manifest = ModManager.GetLoadedMods().Single(mod => mod.manifest?.id == "Mathematician").manifest!;
        var originalName = manifest.name;
        var originalVersion = manifest.version;
        var patcher = new Harmony("chara-lib.probe.missing-cover");
        var getter = AccessTools.PropertyGetter(typeof(CharacterModel), nameof(CharacterModel.CharacterSelectIcon));
        var columns = (Control)album.FindChild("AlbumAnimatedColumns", true, false)!;
        album.Close();
        await Probe.Until(tree, () => !album.Visible, "the album closes before simulating missing art");
        _missingPortrait = entry.Character;
        try
        {
            patcher.Patch(getter, prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(AlbumChecks), nameof(OmitSelectPortrait))));
            icon.Texture = null;
            manifest.name = " ";
            manifest.version = " v0.1.2 ";
            album.Open();
            await Probe.Until(tree, () => columns.Scale.X >= .999f, "the album opens with the installed role missing its portrait");
            var tile = album.FindChild("AlbumCard_" + entry.Id, true, false)!;
            var portrait = (TextureRect)tile.FindChild("DefaultPortrait", true, false)!;
            var mark = (Control?)tile.FindChild("DefaultCoverMark", true, false);
            var labels = tile.FindChildren("*", "Label", true, false).OfType<Label>().Select(label => label.Text).ToArray();
            Probe.Check(portrait.Texture == null && mark?.IsVisibleInTree() == true &&
                        tile.FindChild("DefaultCardPaper", true, false) != null &&
                        RuntimeCards.Album.Single(card => card.Id == entry.Id).Source == manifest.id &&
                        labels.Count(text => text == manifest.id) == 1 && labels.Contains("v0.1.2"),
                "a normal mod without art or a manifest name keeps its styled card, mod ID and version");
            var import = (Button)album.FindChild("ImportFromAlbum", true, false)!;
            var textWidth = import.Size.X - import.GetThemeStylebox("normal").GetMinimumSize().X;
            var importFont = import.GetThemeFont("font");
            var importFontSize = import.GetThemeFontSize("font_size");
            Probe.Check(import.Text.Split('\n').All(line => importFont.GetStringSize(line, fontSize: importFontSize).X <= textWidth),
                "the import card displays all of its instructions at the current window size");
            await Capture(tree, "missing-portrait");
            icon.Texture = texture;
            await Probe.Until(tree, () => portrait.Texture != null && !mark!.Visible, "art arriving after the album opens replaces the cover mark");
            icon.Texture = null;
            await Probe.Until(tree, () => portrait.Texture == null && mark!.Visible, "the cover mark returns if the portrait is cleared");
        }
        finally
        {
            manifest.name = originalName;
            manifest.version = originalVersion;
            icon.Texture = texture;
            patcher.Unpatch(getter, HarmonyPatchType.Prefix, patcher.Id);
            _missingPortrait = null;
        }
        album.Close();
        await Probe.Until(tree, () => !album.Visible, "the album closes after the missing-art check");
        album.Open();
        await Probe.Until(tree, () => columns.Scale.X >= .999f, "the album reopens with the mod's original portrait");
    }

    private static async Task CheckNativeSettings(NMainMenu menu, NCharacterSelectScreen screen,
        CharacterBook album, RuntimeCards.AlbumCard entry)
    {
        var tree = menu.GetTree();
        var tile = (Button)album.FindChild("AlbumCard_" + entry.Id, true, false)!;
        tile.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Capture(tree, "native-settings-character");
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        var title = (Label)album.FindChild("AlbumCharacterTitle", true, false)!;
        var cover = (Label)album.FindChild("DefaultCoverTitle", true, false)!;
        var titleLines = title.GetLineCount();
        var coverLines = cover.GetLineCount();
        Probe.Check(titleLines is >= 1 and <= 2 && title.GetVisibleLineCount() == titleLines &&
                    coverLines is >= 1 and <= 7 && cover.GetVisibleLineCount() == coverLines,
            $"the character name fits in the detail header ({title.GetVisibleLineCount()}/{titleLines}) " +
            $"and default cover ({cover.GetVisibleLineCount()}/{coverLines})");
        var settings = (Button)album.FindChild("CharacterCardSettings", true, false)!;
        settings.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => CharaDialog.AnyOpen(album), "the controller confirm action opens character settings");
        var dialog = album.GetNode<CharaDialog>("AlbumSettingsDialog");
        Probe.Check(dialog.FindChild("OpenNativeCharacterSettings", true, false) is Button,
            "the card album discovers a visible BaseLib config for the ordinary installed mod");
        var pageSelector = (OptionButton)dialog.Content.GetChild(0);
        pageSelector.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => pageSelector.GetPopup().Visible, "controller confirm opens the settings role dropdown");
        SendControllerAction(MegaInput.down);
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => !pageSelector.GetPopup().Visible, "controller confirm picks a settings role");
        await Capture(tree, "native-settings-entry");
        var openNative = (Button)dialog.FindChild("OpenNativeCharacterSettings", true, false)!;
        openNative.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => menu.SubmenuStack.Peek() != screen, "controller confirm opens the native settings submenu");
        var native = menu.SubmenuStack.Peek()!;
        Probe.Check(native.GetType().FullName == "BaseLib.Config.UI.NModConfigSubmenu" && !album.Visible &&
                    !CharaDialog.AnyOpen(menu), "opening native settings leaves the exclusive album popup and selects BaseLib's submenu");
        var toggle = (CheckButton)native.FindChild("NativeSettingsTestToggle", true, false)!;
        Probe.Check(toggle != null && !toggle.ButtonPressed, "BaseLib opens the selected mod's own config panel");
        toggle!.ButtonPressed = true;
        menu.SubmenuStack.Pop();
        await Probe.Until(tree, () => ReferenceEquals(menu.SubmenuStack.Peek(), screen) && album.IsOpen,
            "closing native settings returns to the role card album");
        var path = ProjectSettings.GlobalizePath("user://mod_configs/CharaLibSettingsSmoke.cfg");
        using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
        Probe.Check(bool.Parse(saved.RootElement.GetProperty("FixtureEnabled").GetString()!),
            "the native BaseLib save writes the setting on return");

        CharaLibApi.RegisterSettings(entry.Character!.GetType(),
            host => host.AddChild(new CheckButton { Name = "OrdinaryProviderSetting", Text = "In-album setting" }));
        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        settings.GrabFocus();
        Probe.Check(settings.HasFocus(), "the album can focus settings again after returning from the native submenu");
        using var enter = new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter, Pressed = true };
        Input.ParseInputEvent(enter);
        using var enterRelease = new InputEventKey { Keycode = Key.Enter, PhysicalKeycode = Key.Enter };
        Input.ParseInputEvent(enterRelease);
        await Probe.Until(tree, () => CharaDialog.AnyOpen(album), "keyboard Enter still opens settings");
        dialog = album.GetNode<CharaDialog>("AlbumSettingsDialog");
        var selector = (OptionButton)dialog.Content.GetChild(0);
        Probe.Check(dialog.FindChild("OrdinaryProviderSetting", true, false) is CheckButton &&
                    dialog.FindChild("OpenNativeCharacterSettings", true, false) == null && selector.ItemCount == 1,
            "the explicit settings provider appears inside the album and takes priority over the BaseLib shortcut");
        Probe.Check(ModelDb.AllCharacters.Contains(entry.Character) && !RuntimeCards.HasHotModels &&
                    !CharaLibApi.RegisteredIds.Contains(entry.ModelId),
            "opening settings preserves the regular model registration without activating SDK or PNG models");
        SendControllerAction(MegaInput.cancel);
        await Probe.Until(tree, () => !CharaDialog.AnyOpen(album) && settings.HasFocus(), "controller cancel restores focus to settings");
        var pick = (Button)album.FindChild("SelectAlbumCharacter", true, false)!;
        pick.GrabFocus();
        SendControllerAction(MegaInput.select);
        await Probe.Until(tree, () => !album.Visible, "controller confirm chooses the character and folds the album");
        Probe.Check(album.EntryButton.HasFocus() &&
                    Buttons(screen).Single(button => button.Character == entry.Character).IsSelected,
            "controller selection restores focus to the native row and selects the same character");
    }

    internal static void SendControllerAction(StringName action)
    {
        using var press = new InputEventAction { Action = action, Pressed = true };
        using var release = new InputEventAction { Action = action, Pressed = false };
        Input.ParseInputEvent(press);
        Input.ParseInputEvent(release);
    }

    private static void CheckPools(ModelId role, ModelId expected, ModelId other)
    {
        Probe.Check(CharaLibApi.SelectedCharacter?.Id == role && ModelDb.AllCards.Any(card => card.Id == expected) &&
                    !ModelDb.AllCards.Any(card => card.Id == other) &&
                    !ModelDb.All.Any(model => model.Id == other) &&
                    !ModelDb.AllSharedCardPools.Any(pool => pool.AllCardIds.Contains(expected) || pool.AllCardIds.Contains(other)),
            $"public card and model registries expose only the selected SDK role {role}; shared pools stay clean");
    }

    private static IEnumerable<NCharacterSelectButton> Buttons(NCharacterSelectScreen screen) =>
        screen.FindChildren("*", "", true, false).OfType<NCharacterSelectButton>();

    private static void Press(Node parent, string name) =>
        ((Button)(parent.FindChild(name, true, false) ??
            throw new InvalidOperationException($"Button {name} not found"))).EmitSignal(BaseButton.SignalName.Pressed);

    private static async Task Capture(SceneTree tree, string name)
    {
        var path = System.Environment.GetEnvironmentVariable("CHARALIB_CAPTURE_DIR");
        if (path == null) return;
        await tree.ToSignal(tree.CreateTimer(.7), SceneTreeTimer.SignalName.Timeout);
        await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        using var image = tree.Root.GetTexture().GetImage();
        if (image.SavePng(Path.Combine(path, name + ".png")) != Error.Ok)
            throw new IOException($"Could not capture {name}.");
    }

    private static async Task CaptureCharacterArtwork(SceneTree tree, NCharacterSelectScreen screen)
    {
        var backdrop = screen.GetNode<Control>("AnimatedBg");
        var overlays = screen.GetChildren().OfType<CanvasItem>().Where(node => node.Visible && node != backdrop).ToArray();
        foreach (var node in overlays) node.Hide();
        try
        {
            await Capture(tree, "aeonglass-artwork");
        }
        finally
        {
            foreach (var node in overlays) node.Show();
        }
    }
}
