using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Timeline;
using MegaCrit.Sts2.Core.Timeline.Epochs;

namespace CharaLib;

internal static class MultiplayerChecks
{
    internal static async Task Run(NMainMenu menu, string mode)
    {
        var sample = CharacterCard.Read(System.Environment.GetEnvironmentVariable("CHARALIB_MULTIPLAYER_CARD")!);
        var tree = menu.GetTree();
        switch (mode)
        {
            case "multiplayer-arm":
                SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<NeowEpoch>(), EpochState.Revealed);
                SaveManager.Instance.ObtainEpochOverride(EpochModel.GetId<Silent1Epoch>(), EpochState.Revealed);
                menu.RefreshButtons();
                var multiplayer = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/MultiplayerButton");
                var baseline = RuntimeCards.MultiplayerModelSchema();
                var choice = MainMenu.Collect(menu, sample);
                Probe.Check(choice.Character == null && RuntimeCards.Cover(choice) != null && !RuntimeCards.HasHotModels &&
                    RuntimeCards.MultiplayerModelSchema() == baseline && multiplayer.IsEnabled,
                    "collecting a PNG saves a cover without running its code or blocking multiplayer");
                var singleplayer = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
                singleplayer.InitializeSingleplayer();
                menu.SubmenuStack.Push(singleplayer);
                Choose(singleplayer, sample.Id);
                var character = RuntimeCards.Album.Single(card => card.Id == sample.Id).Character!;
                Probe.Check(character != null && RuntimeCards.HasHotModels, "single-player selection activates the chosen role");
                await Probe.StartNativeRun(character!, "CHARALIBMP");
                await SaveManager.Instance.SaveRun(null);
                break;

            case "multiplayer-clean":
                var collected = RuntimeCards.Album.Single(card => card.Id == sample.Id);
                var savedRole = SaveManager.Instance.LoadRunSave().SaveData?.Players.Single().CharacterId
                    ?? throw new InvalidOperationException("The original single-player save is missing.");
                Probe.Check(collected.Character == null && !RuntimeCards.IsHidden(collected) && !RuntimeCards.HasHotModels &&
                    RuntimeCards.Cover(collected) != null && ModelDb.GetByIdOrNull<CharacterModel>(savedRole) == null &&
                    !ModelIdSerializationCache.TryGetNetIdForEntry(savedRole.Entry, out _),
                    "restart preserves the cover and save without restoring its DLL, models or network IDs");
                var continueButton = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/ContinueButton");
                continueButton.EmitSignal(NClickableControl.SignalName.Released, continueButton);
                await Probe.Until(tree, () => RunManager.Instance.IsInProgress &&
                    RunManager.Instance.DebugOnlyGetState()?.Players.Single().Character.Id == savedRole, "the saved role resumes");
                Probe.Check(RuntimeCards.HasHotModels, "only an explicit Continue activates the saved PNG");
                break;

            case "multiplayer-host":
            case "multiplayer-client":
                await VerifyParty(menu, sample, mode == "multiplayer-host",
                    System.Environment.GetEnvironmentVariable("CHARALIB_MULTIPLAYER_MISSING") == "1");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
        }
        Log.Info($"CHARALIB_ALBUM PASS {mode}");
    }

    private static void Choose(NCharacterSelectScreen selector, string id)
    {
        var book = CharacterBook.Find(selector)!;
        book.Open();
        ((Button)book.FindChild("AlbumCard_" + id, true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
        ((Button)book.FindChild("SelectAlbumCharacter", true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
    }

    private static async Task VerifyParty(NMainMenu menu, CharacterCard sample, bool hosting, bool expectMissing)
    {
        var tree = menu.GetTree();
        var port = ushort.Parse(System.Environment.GetEnvironmentVariable("CHARALIB_MULTIPLAYER_PORT")!);
        var shared = hosting || !expectMissing ? MainMenu.Collect(menu, sample) : null;
        const string unknownId = "UnusedMissingProbe";
        if (hosting && System.Environment.GetEnvironmentVariable("CHARALIB_MULTIPLAYER_EXTRA") is { } extra)
            MainMenu.Collect(menu, CharacterCard.Read(extra));
        var profile = PeerVersionInfo.LocalDefault();
        Probe.Check(shared?.Character == null && !RuntimeCards.HasHotModels &&
            profile.gameplayAffectingMods?.Contains(sample.Id) != true,
            "this peer enters the room without loading any collectible PNG packages");
        try
        {
            RuntimeCards.PrepareMultiplayerPackages([new RuntimeCards.SharedPackage(unknownId, new string('0', 64))]);
            throw new InvalidOperationException("The preflight accepted a missing package.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains(unknownId, StringComparison.Ordinal))
        {
            Probe.Check(!RuntimeCards.HasHotModels, "a missing used package is rejected before any models load");
        }

        NCharacterSelectScreen selector;
        if (hosting)
        {
            var host = new NetHostGameService(profile);
            Probe.Check(host.StartENetHost(port, 1) == null, "the native LAN host opens");
            selector = menu.SubmenuStack.GetSubmenuType<NCharacterSelectScreen>();
            selector.InitializeMultiplayerAsHost(host, 2);
            menu.SubmenuStack.Push(selector);
            Log.Info("CHARALIB_MULTIPLAYER_READY");
        }
        else
        {
            await menu.JoinGame(new ENetClientConnectionInitializer(2, "127.0.0.1", port));
            await Probe.Until(tree, () => menu.SubmenuStack.Peek() is NCharacterSelectScreen, "join enters native character selection");
            selector = (NCharacterSelectScreen)menu.SubmenuStack.Peek()!;
        }
        await Probe.Until(tree, () => selector.Lobby.Players.Count == 2, "both players enter the native lobby");
        if (hosting)
        {
            Choose(selector, sample.Id);
            Probe.Check(AlbumMultiplayer.LocalChoice(selector.Lobby)?.Id == sample.Id && !RuntimeCards.HasHotModels,
                "selecting a PNG in the room only records the package reference");
        }
        selector.Lobby.SetReady(true);
        if (expectMissing)
        {
            await Probe.Until(tree, () => menu.GetNodeOrNull<CharaDialog>("AlbumMultiplayerError")?.Visible == true,
                "both peers see the missing-package result");
            Probe.Check(!RuntimeCards.HasHotModels && !RunManager.Instance.IsInProgress,
                "a missing selected role cancels the start on both peers without activating a DLL");
            menu.GetNode<CharaDialog>("AlbumMultiplayerError").Dismiss();
            if (!hosting) RuntimeCards.Collect(sample);
            await tree.ToSignal(tree.CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
            Probe.Check(!selector.Lobby.LocalPlayer.isReady, "both peers can ready up again in the original room");
            selector.Lobby.SetReady(true);
        }
        await Probe.Until(tree, () => RunManager.Instance.IsInProgress &&
            RunManager.Instance.DebugOnlyGetState()?.Players.Count == 2, "both peers start a real two-player run");
        var players = RunManager.Instance.DebugOnlyGetState()!.Players;
        var loaded = RuntimeCards.Album.Single(card => card.Id == sample.Id);
        Probe.Check(loaded.Character != null && players.Count(player => player.Character.Id == loaded.ModelId) == 1 &&
            RuntimeCards.Album.Where(card => card.Digest != null && card.Id != sample.Id).All(card => card.Character == null),
            "the selected PNG and the ordinary character enter the same run while unused packages stay cold");
        if (hosting) await tree.ToSignal(tree.CreateTimer(3), SceneTreeTimer.SignalName.Timeout);
    }
}
