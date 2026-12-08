using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace CharaLib;

internal static class UpdateChecks
{
    internal static async Task Run(NMainMenu menu, string mode)
    {
        var fixture = System.Environment.GetEnvironmentVariable("CHARALIB_UPDATE_FIXTURE")!;
        var current = CharacterCard.Read(Path.Combine(fixture, "original.png"));
        var update = CharacterCard.Read(Path.Combine(fixture, "update.png"));
        var broken = CharacterCard.Read(Path.Combine(fixture, "broken.png"));
        var tree = menu.GetTree();
        var active = RuntimeCards.Album.FirstOrDefault(card => card.Id == current.Id);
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
                    "a clear restart activates the new version and retains the saved character ID");
                RuntimeCards.QueueUpdate(broken);
                break;
            case "update-failed":
                var library = ProjectSettings.GlobalizePath("user://character-cards/library.json");
                using (var index = JsonDocument.Parse(File.ReadAllBytes(library)))
                {
                    var entry = index.RootElement.EnumerateArray().Single(item => item.GetProperty("Id").GetString() == current.Id);
                    Probe.Check(RuntimeCards.NeedsRestart && !RuntimeCards.HasImports &&
                                entry.GetProperty("Digest").GetString() == update.Digest &&
                                entry.GetProperty("Update").ValueKind == JsonValueKind.Null,
                        "a failed initializer preserves the last working package and removes the queued update");
                }
                break;
            case "update-recovered":
                Probe.Check(active?.Digest == update.Digest && ActiveVersion() == update.Manifest.version &&
                            RuntimeCards.QueuedVersion(active) == null && !RuntimeCards.NeedsRestart,
                    "the next restart restores the last working package after a partial activation failure");
                break;
            case "update-interrupted":
                Probe.Check(active?.Digest == current.Digest && ActiveVersion() == current.Manifest.version &&
                            RuntimeCards.QueuedVersion(active) == null && !RuntimeCards.NeedsRestart &&
                            RuntimeCards.RestoreErrors.Count == 1,
                    "an interrupted update falls back to the old package before any new code runs");
                break;
            default:
                throw new ArgumentException($"Unknown update check: {mode}");
        }
        Log.Info($"CHARALIB_ALBUM PASS {mode}");

        string? ActiveVersion() => ModManager.GetLoadedMods().SingleOrDefault(mod => mod.manifest?.id == current.Id)?.manifest?.version;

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
