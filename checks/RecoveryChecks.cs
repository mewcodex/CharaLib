using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace CharaLib;

[HarmonyPatch(typeof(NMainMenu), nameof(NMainMenu._Ready))]
internal static class RecoveryChecks
{
    private static CharacterCard? _card;
    private static Exception? _setupError;
    private static bool _started;

    [HarmonyPriority(Priority.First)]
    private static void Prefix()
    {
        var source = System.Environment.GetEnvironmentVariable("CHARALIB_RECOVERY_CARD");
        if (string.IsNullOrWhiteSpace(source) || _card != null || _setupError != null) return;
        try
        {
            var root = ProjectSettings.GlobalizePath("user://character-cards");
            if (!OS.GetExecutablePath().Contains("sts2modding-smoke", StringComparison.OrdinalIgnoreCase) ||
                !root.Contains("CharaLib-Recovery-", StringComparison.Ordinal))
                throw new InvalidOperationException("Use a fresh, dedicated CharaLib-Recovery smoke profile.");

            var card = CharacterCard.Read(source);
            var index = Path.Combine(root, "library.json");
            var folder = Path.Combine(root, card.Digest);
            if (File.Exists(index) || Directory.Exists(folder))
                throw new InvalidOperationException("The recovery smoke profile already has a card library.");

            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "character.png"), card.Png);
            File.WriteAllBytes(Path.Combine(folder, ".activation-pending"), [1]);
            File.WriteAllBytes(index, JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { card.Id, card.Digest, Hidden = false, card.Filename }
            }));
            _card = card;
        }
        catch (Exception error)
        {
            _setupError = error;
        }
    }

    private static async void Postfix(NMainMenu __instance)
    {
        if (_started || (_card == null && _setupError == null)) return;
        _started = true;
        var tree = __instance.GetTree();
        try
        {
            await tree.ToSignal(tree.CreateTimer(0.25), SceneTreeTimer.SignalName.Timeout);
            if (_setupError != null) throw _setupError;
            var card = _card!;
            var folder = Path.Combine(ProjectSettings.GlobalizePath("user://character-cards"), card.Digest);
            var marker = Path.Combine(folder, ".activation-pending");
            var storedImage = Path.Combine(folder, "character.png");
            Probe.Check(!RuntimeCards.NeedsRestart && !RuntimeCards.HasImports && File.Exists(marker) &&
                RuntimeCards.RestoreErrors.Count == 1 &&
                !ModManager.GetLoadedMods().Any(mod => mod.manifest?.id == card.Id),
                "a previous unfinished activation is skipped before any code is retried");

            var character = RuntimeCards.Import(card);
            Probe.Check(!CharaLibApi.IsLoadingRoleCard && !File.Exists(marker) &&
                RuntimeCards.RestoreErrors.Count == 0 && ModelDb.AllCharacters.Contains(character),
                "explicitly importing the trusted image again clears the marker on success");
            File.Delete(storedImage);
            Probe.Check(ReferenceEquals(character, RuntimeCards.Import(card)) &&
                CharacterCard.Read(storedImage).Digest == card.Digest,
                "reimport repairs a missing package without reactivating code");

            var albumCard = RuntimeCards.CardFor(character)!;
            using (var held = new FileStream(Path.Combine(Path.GetDirectoryName(folder)!, "library.lock"),
                       FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
            {
                var collisionRejected = false;
                try
                {
                    RuntimeCards.SetHidden(albumCard, true);
                }
                catch (InvalidOperationException error) when (error.InnerException is IOException)
                {
                    collisionRejected = true;
                }
                Probe.Check(collisionRejected && !RuntimeCards.IsHidden(albumCard),
                    "a concurrent library writer cannot overwrite the active collection state");
            }
            RuntimeCards.SetHidden(albumCard, true);
            Probe.Check(RuntimeCards.IsHidden(albumCard) && !ModelDb.AllCharacters.Contains(character),
                "archiving keeps the role outside the normal catalogue pools");
            RuntimeCards.IncludeArchivedCharacterForResume(character.Id);
            Probe.Check(RuntimeCards.IsHidden(albumCard) && ModelDb.AllCharacterCardPools.Contains(character.CardPool),
                "resuming temporarily exposes the archived character's native card pool without unarchiving it");
            RuntimeCards.ClearArchiveResume();
            Probe.Check(!ModelDb.AllCharacters.Contains(character),
                "clearing the resumed run removes the archived role from global pools again");
            Log.Info("CHARALIB_RECOVERY PASS");
            tree.Quit();
        }
        catch (Exception error)
        {
            Log.Error($"CHARALIB_RECOVERY FAIL {error}");
            tree.Quit(1);
        }
    }
}
