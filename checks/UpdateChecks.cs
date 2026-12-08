using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace CharaLib;

internal static class UpdateChecks
{
    internal static async Task Run(NMainMenu menu, string mode)
    {
        var fixture = System.Environment.GetEnvironmentVariable("CHARALIB_UPDATE_FIXTURE")!;
        var current = CharacterCard.Read(Path.Combine(fixture, "original.png"));
        var update = CharacterCard.Read(Path.Combine(fixture, "update.png"));
        var tree = menu.GetTree();
        var active = RuntimeCards.Album.FirstOrDefault(card => card.Id == current.Id);
        if (mode is "update-deferred" or "update-applied" or "update-preflight" or "update-failed" or
            "update-recovered" or "update-interrupted")
        {
            Probe.Check(active != null && active.Character == null, "the queued package stays cold after restart");
            try { RuntimeCards.LoadStored(active!); }
            catch (Exception) when (mode == "update-failed" && RuntimeCards.NeedsRestart) { }
            active = RuntimeCards.Album.Single(card => card.Id == current.Id);
        }
        switch (mode)
        {
            case "update-queue":
                MainMenu.Import(menu, current);
                active = RuntimeCards.Album.Single(card => card.Id == current.Id);
                await QueueFromAlbum();
                Probe.Check(RuntimeCards.QueuedVersion(active) == update.Manifest.version && ActiveVersion() == current.Manifest.version,
                    "the native trust dialog queues the new PNG while the loaded version remains playable");
                var book = MainMenu.ActiveBook(menu)!;
                var cancel = (Button)book.FindChild("CancelCharacterUpdate", true, false)!;
                Probe.Check(cancel.IsVisibleInTree(), "the selected character exposes the queued update control");
                if (System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST_SCREENSHOT") is { } screenshot)
                {
                    await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                    using var scene = tree.Root.GetTexture().GetImage();
                    scene.SavePng(screenshot);
                }
                cancel.EmitSignal(BaseButton.SignalName.Pressed);
                Probe.Check(RuntimeCards.QueuedVersion(active) == null && ActiveVersion() == current.Manifest.version,
                    "players can cancel an update from the album without changing the active role");
                await QueueFromAlbum();
                break;
            case "update-deferred":
                Probe.Check(active?.Digest == current.Digest && ActiveVersion() == current.Manifest.version &&
                            RuntimeCards.QueuedVersion(active) == update.Manifest.version,
                    "an occupied save or another game session defers the update and restores the current package");
                break;
            case "update-applied":
                Probe.Check(active?.Digest == update.Digest && active.Character?.Id.Entry == "PLAYABLE_AEONGLASS" &&
                            ActiveVersion() == update.Manifest.version && RuntimeCards.QueuedVersion(active) == null,
                    "the first selection after a clear restart activates the new version and retains the saved character ID");
                RuntimeCards.QueueUpdate(CharacterCard.Read(Path.Combine(fixture, "broken.png")));
                break;
            case "update-preflight":
                Probe.Check(active?.Digest == current.Digest && ActiveVersion() == current.Manifest.version &&
                            RuntimeCards.QueuedVersion(active) == null && !RuntimeCards.NeedsRestart &&
                            RuntimeCards.RestoreErrors.Any(message => message.Contains("--after-models", StringComparison.Ordinal)),
                    "a legacy queued update with an invalid callback keeps the last valid character playable in the same session");
                break;
            case "update-failed":
                var library = Path.Combine(RuntimeCards.Root, "library.json");
                using (var index = JsonDocument.Parse(File.ReadAllBytes(library)))
                {
                    var entry = index.RootElement.EnumerateArray().Single(item => item.GetProperty("Id").GetString() == current.Id);
                    Probe.Check(RuntimeCards.NeedsRestart && !RuntimeCards.HasImports &&
                                entry.GetProperty("Digest").GetString() == update.Digest &&
                                entry.GetProperty("Update").ValueKind == JsonValueKind.Null,
                        "a failure after assembly load preserves the last working package and removes the queued update");
                }
                break;
            case "update-recovered":
                Probe.Check(active?.Digest == update.Digest && ActiveVersion() == update.Manifest.version &&
                            RuntimeCards.QueuedVersion(active) == null && !RuntimeCards.NeedsRestart,
                    "selection after restart restores the last working package after a partial activation failure");
                break;
            case "update-interrupted":
                Probe.Check(active?.Digest == current.Digest && ActiveVersion() == current.Manifest.version &&
                            RuntimeCards.QueuedVersion(active) == null && !RuntimeCards.NeedsRestart &&
                            RuntimeCards.RestoreErrors.Count == 1,
                    "an interrupted update falls back to the old package before any new code runs");
                break;
            case "update-manage":
                await ManageWithSavedRun();
                break;
            default:
                throw new ArgumentException($"Unknown update check: {mode}");
        }
        Log.Info($"CHARALIB_ALBUM PASS {mode}");

        string? ActiveVersion() => ModManager.GetLoadedMods().SingleOrDefault(mod => mod.manifest?.id == current.Id)?.manifest?.version;

        async Task ManageWithSavedRun()
        {
            if (System.Environment.GetEnvironmentVariable("CHARALIB_SNAPSHOT_4_3") == "1")
            {
                var pixels = DisplayServer.WindowGetSize();
                Probe.Check(pixels.X * 3 == pixels.Y * 4, "the test game actually uses a 4:3 window");
            }
            var continueButton = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/ContinueButton");
            var updates = menu.GetNode<Button>(MainMenu.UpdateEntryName);
            var import = menu.GetNode<Button>("ImportCharacterCard");
            Probe.Check(SaveManager.Instance.HasRunSave && continueButton.IsEnabled && updates.IsVisibleInTree(),
                "an active run leaves both Continue and the update manager available");
            Probe.Check(updates.GetGlobalRect().End.X < import.GetGlobalRect().Position.X &&
                        Mathf.IsEqualApprox(updates.Size.Y, import.Size.Y),
                "the main menu actions have aligned heights and independent hit areas");
            var save = Directory.GetFiles(ProjectSettings.GlobalizePath("user://"), "current_run.save",
                SearchOption.AllDirectories).Single();
            var originalSave = File.ReadAllBytes(save);
            updates.EmitSignal(BaseButton.SignalName.Pressed);
            var dialog = menu.GetNode<CharaDialog>("CharacterCardUpdates");
            var reason = (Label)dialog.FindChild("CharacterUpdateStatus", true, false)!;
            Probe.Check(dialog.Visible && reason.Text.Contains(CharaStyle.Local("未结束的模组存档", "unfinished modded runs"),
                StringComparison.Ordinal), "the update manager explains that a modded save is deferring installation");
            if (System.Environment.GetEnvironmentVariable("CHARACTER_CARD_TEST_SCREENSHOT") is { } screenshot)
            {
                await tree.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
                using var scene = tree.Root.GetTexture().GetImage();
                scene.SavePng(screenshot);
            }
            var cancel = (Button)dialog.FindChild("CancelQueuedUpdate", true, false)!;
            cancel.EmitSignal(BaseButton.SignalName.Pressed);
            Probe.Check(RuntimeCards.QueuedUpdateCount == 0 && !updates.Visible && reason.Text.Contains(
                            CharaStyle.Local("没有待安装", "no queued"), StringComparison.Ordinal),
                "cancel clears the last queued update and hides its main menu shortcut");
            dialog.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
            Probe.Check(continueButton.IsEnabled && ActiveVersion() == current.Manifest.version &&
                        File.ReadAllBytes(save).AsSpan().SequenceEqual(originalSave),
                "cancel leaves the loaded version, Continue, and saved run unchanged");
        }

        async Task QueueFromAlbum()
        {
            var book = MainMenu.ActiveBook(menu);
            if (book == null)
            {
                var stack = menu.SubmenuStack;
                var selector = stack.GetSubmenuType<NCharacterSelectScreen>();
                selector.InitializeSingleplayer();
                stack.Push(selector);
                book = CharacterBook.Find(selector)!;
                book.EntryButton.EmitSignal(BaseButton.SignalName.Pressed);
            }
            ((Button)book.FindChild("AlbumCard_" + current.Id, true, false)!).EmitSignal(BaseButton.SignalName.Pressed);
            var flow = menu.GetNode<CardImportFlow>("CardImportFlow");
            Probe.Check(flow.HandleDrop([Path.Combine(fixture, "update.png")]), "the album accepts the newer PNG");
            await Probe.Until(tree, () => menu.GetNodeOrNull<CharaDialog>("CharacterCardTrust")?.Visible == true,
                "the update opens the trust dialog");
            var trust = menu.GetNode<CharaDialog>("CharacterCardTrust");
            Probe.Check(trust.PrimaryButton.Text == CharaStyle.Local("信任并安排更新", "Trust and queue update"),
                "the trust action explains that the update is queued");
            trust.PrimaryButton.EmitSignal(BaseButton.SignalName.Pressed);
            await Probe.Until(tree, () => menu.GetNodeOrNull<CharaDialog>("CharacterCardResult")?.Visible == true,
                "the update confirmation opens");
            menu.GetNode<CharaDialog>("CharacterCardResult").Dismiss();
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
    }
}
