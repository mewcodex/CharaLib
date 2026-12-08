using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace CharaLib;

internal enum CharacterUpdateWait
{
    Restart,
    SavedRun,
    SaveCheckUnavailable,
    LibraryBusyAtStartup
}

internal static class CharacterCardUpdateSession
{
    private static FileStream? _lease;
    private static bool _exclusive;
    private static bool _libraryBusyAtStartup;
    internal static bool CanApplyUpdates => _exclusive;

    // Called with the collection transaction lock held. Each session retains its shared lease
    // until exit, so an upgrade cannot replace a package while another session may still save with it.
    internal static void Start(string libraryRoot, bool hasUpdates)
    {
        if (_lease != null) return;
        var path = Path.Combine(libraryRoot, "sessions.lock");
        if (hasUpdates)
        {
            try
            {
                _lease = Open(path, FileShare.None);
            }
            catch (IOException)
            {
                // Another session can still start or save a run using the existing packages.
                _libraryBusyAtStartup = true;
            }
            if (_lease != null && SaveWait() == null)
            {
                _exclusive = true;
                return;
            }
            _lease?.Dispose();
            _lease = null;
        }
        _lease = Open(path, FileShare.ReadWrite);
    }

    internal static void FinishStartup(string libraryRoot)
    {
        if (!_exclusive) return;
        _exclusive = false;
        _lease?.Dispose();
        _lease = null;
        _lease = Open(Path.Combine(libraryRoot, "sessions.lock"), FileShare.ReadWrite);
    }

    // The index lock keeps this upgrade attempt serialized against other sessions.
    internal static void BeginSelectedUpdate(string libraryRoot, bool hasUpdates)
    {
        if (!hasUpdates || _exclusive) return;
        _lease?.Dispose();
        _lease = null;
        Start(libraryRoot, hasUpdates: true);
    }

    private static FileStream Open(string path, FileShare share) =>
        new(path, FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, share);

    internal static CharacterUpdateWait GetWait() =>
        SaveWait() ?? (_libraryBusyAtStartup ? CharacterUpdateWait.LibraryBusyAtStartup : CharacterUpdateWait.Restart);

    private static CharacterUpdateWait? SaveWait()
    {
        try
        {
            // The collection is shared by the platform accounts in this game data directory.
            // Run saves do not list their originating mods, and mods can affect other roles.
            foreach (var platform in new[] { "steam", "default", "editor" })
            foreach (var account in Accounts(ProjectSettings.GlobalizePath("user://" + platform)))
            foreach (var profile in new[] { 1, 2, 3 })
            foreach (var file in new[] { RunSaveManager.runSaveFileName, RunSaveManager.multiplayerRunSaveFileName })
            {
                var path = Path.Combine(account, RunSaveManager.GetRunSavePath(profile, file, forceModState: true));
                if (Exists(path) || Exists(path + ".backup")) return CharacterUpdateWait.SavedRun;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[CharaLib] Deferred card updates because run saves could not be checked: {error.Message}");
            return CharacterUpdateWait.SaveCheckUnavailable;
        }
    }

    private static IEnumerable<string> Accounts(string path)
    {
        try
        {
            return Directory.GetDirectories(path).Where(account => ulong.TryParse(Path.GetFileName(account), out _));
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static bool Exists(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) == 0;
        }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            return false;
        }
    }
}
