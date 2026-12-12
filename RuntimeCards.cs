using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using FileAccess = System.IO.FileAccess;

namespace CharaLib;

internal static class RuntimeCards
{
    private const int CoverEdgeLimit = 640;
    private sealed record PendingUpdate(string Digest, string Filename, string Version);
    private sealed record InstalledCard(string Id, string Digest, bool Hidden = false, string? Filename = null,
        string? ContentDigest = null, string? CharacterId = null, string? DisplayName = null,
        string? Version = null, PendingUpdate? Update = null, string? Author = null, string? Description = null,
        string? CharacterType = null);
    internal sealed record QueuedCardUpdate(string Id, string Title, string? CurrentVersion, string Version, bool Archived);
    internal sealed record SharedPackage(string Id, string Digest);
    internal sealed record MultiplayerLoad(CharacterCard[] Packages, string Signature);
    internal sealed record AlbumCard(string Id, string? Digest, CharacterModel? Model,
        string Source, string? Version, string? Author, string? Description, Action<Control>? Settings,
        CharacterRegistration? Registration = null, string? DisplayName = null)
    {
        internal ModelId ModelId => Model?.Id ?? (Registration == null ? ModelId.none : ModelDb.GetId(Registration.CharacterType));
        internal CharacterModel? Character => Model ?? (Registration == null ? null : RegisteredCharacters.LoadedCharacter(ModelId));
        internal string Title
        {
            get
            {
                try
                {
                    var title = Character?.Title.GetFormattedText();
                    if (!string.IsNullOrWhiteSpace(title)) return title;
                }
                catch (Exception error)
                {
                    Log.Warn($"[CharaLib] Title for {Id}: {error.GetBaseException().Message}");
                }
                return Registration?.Title ?? DisplayName ?? (CanArchive ? Id : Source);
            }
        }
        internal string? ArtworkDigest { get; init; }
        internal string? CoverDigest => ArtworkDigest ?? Digest;
        internal bool CanArchive => CoverDigest != null;
    }

    private static readonly Dictionary<string, AlbumCard> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<Type> NewTypes = [];
    private static readonly HashSet<string> SynchronousPreloads = new(StringComparer.Ordinal);
    private static readonly HashSet<ModelId> ArchivedCharactersInUse = [];
    private static readonly List<string> StartupErrors = [];
    private static readonly List<string> UpdateErrors = [];
    private static readonly Dictionary<string, string> CardRestoreErrors = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> UpdatesFromPreviousLaunch = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ModelCaches =
    [
        "_allCards", "_allCardPools", "_allCharacterCardPools", "_allCharacterPotionPools",
        "_allCharacterRelicPools", "_allPotionPools", "_allPotions", "_allRelics", "_allPowers"
    ];
    private static List<InstalledCard>? _library;
    private static bool _libraryUnreadable;
    private static CharacterModel? _initializingCharacter = null;
    [ThreadStatic]
    private static bool _loadingRoleCard;
    internal static IEnumerable<CharacterModel> ImportedCharacters => Loaded.Values
        .Where(card => !IsHidden(card) || ArchivedCharactersInUse.Contains(card.ModelId)).Select(entry => entry.Model!)
        .Concat(_initializingCharacter is { } initializing ? [initializing] : []);
    internal static IEnumerable<AlbumCard> Album => GameCompatibility.Workshop ? Gallery()
        : Loaded.Values.Concat(UnloadedCards.Select(DescribeStored)).Concat(InstalledRoles);

    private static IEnumerable<AlbumCard> Gallery()
    {
        var artwork = (_library ?? []).ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var role in InstalledRoles)
        {
            var type = role.Registration?.CharacterType ?? role.Model!.GetType();
            var id = MegaCrit.Sts2.Core.Modding.AssemblyInfo.ModForType(type, out _)?.manifest?.id;
            if (id != null && artwork.TryGetValue(id, out var item) && !item.Hidden && item.CharacterType == type.FullName)
            {
                // Only the artwork changes. Selection and networking keep the installed model's identity.
                artwork.Remove(id);
                yield return role with { ArtworkDigest = item.Digest, Source = item.Filename ?? role.Source };
            }
            else yield return role;
        }
        foreach (var item in artwork.Values)
            yield return DescribeStored(item) with { Id = "png_" + item.Id };
    }

    private static IEnumerable<AlbumCard> InstalledRoles => RegisteredCharacters.Definitions.Select(Describe)
        .Concat(ModelDb.AllCharacters.Where(character => character.GetType().Assembly != typeof(ModelDb).Assembly &&
            RegisteredCharacters.DefinitionFor(character.Id) == null &&
            !Loaded.Values.Any(card => card.Model == character))
            .Select(Describe).OrderBy(card => card.ModelId.Entry, StringComparer.Ordinal));
    internal static IEnumerable<Type> AddedTypes => NewTypes;
    internal static IReadOnlyList<string> RestoreErrors => StartupErrors.Concat(UpdateErrors).Concat(CardRestoreErrors.Values).ToArray();
    internal static bool HasImports => Loaded.Count != 0;
    internal static bool HasHotModels => NewTypes.Count != 0;
    internal static bool IsLoadingRoleCard => _loadingRoleCard;
    internal static bool NeedsRestart { get; private set; }
    internal static void RequireRestart() => NeedsRestart = true;
    internal static void RequireSynchronousPreload(string role) => SynchronousPreloads.Add(role);
    internal static bool NeedsSynchronousPreload(string name) =>
        name.StartsWith("characters=", StringComparison.Ordinal) &&
        name["characters=".Length..].Split(',').Any(SynchronousPreloads.Contains);
    internal static string Root => ProjectSettings.GlobalizePath(GameCompatibility.LibraryPath);
    private static string Index => Path.Combine(Root, "library.json");
    private static string PackPath(string digest) => Path.Combine(Root, digest, "character.png");
    private static string PackPreviewPath(string digest) => Path.Combine(Root, digest, "preview.json");
    private static string ActivationMarker(string digest) => Path.Combine(Root, digest, ".activation-pending");
    private static string UpdateMarker(string digest) => Path.Combine(Root, digest, ".update-pending");

    internal static AlbumCard? CardFor(CharacterModel? character)
    {
        if (character == null || character.GetType().Assembly == typeof(ModelDb).Assembly) return null;
        return Loaded.Values.FirstOrDefault(card => card.Model == character) ??
            (RegisteredCharacters.DefinitionFor(character.Id) is { } registration
                ? Describe(registration)
                : Describe(character));
    }

    private static AlbumCard Describe(CharacterRegistration registration) =>
        new("sdk_" + ModelDb.GetId(registration.CharacterType).Entry, null, null, "CharaLib",
            registration.Version, registration.Author, registration.Description,
            registration.Settings ?? CharaLibApi.SettingsFor(registration.CharacterType), registration);

    private static AlbumCard Describe(CharacterModel character)
    {
        var type = character.GetType();
        var manifest = MegaCrit.Sts2.Core.Modding.AssemblyInfo.ModForType(type, out _)?.manifest;
        var source = manifest?.name?.Trim();
        if (string.IsNullOrEmpty(source)) source = manifest?.id?.Trim();
        if (string.IsNullOrEmpty(source)) source = type.Assembly.GetName().Name;
        return new("mod_" + character.Id.Entry, null, character,
            source ?? CharaStyle.Local("已安装的模组", "Installed mod"),
            manifest?.version, manifest?.author, null, CharaLibApi.SettingsFor(type));
    }

    private static AlbumCard DescribeStored(InstalledCard item) =>
        new(item.Id, item.Digest, null, item.Filename ?? item.Id + ".png", item.Version, item.Author, item.Description, null,
            DisplayName: item.DisplayName);

    internal static bool IsUpdate(CharacterCard card) => !GameCompatibility.Workshop && FindInstalled(card.Id) is { } existing &&
        existing.Digest != card.Digest && existing.ContentDigest != card.GetContentDigest();

    internal static string? QueuedVersion(AlbumCard card) => FindInstalled(card.Id)?.Update?.Version;

    internal static int QueuedUpdateCount => _library?.Count(item => item.Update != null) ?? 0;

    internal static IEnumerable<QueuedCardUpdate> QueuedUpdates =>
        (_library ?? []).Where(item => item.Update != null)
            .Select(item => new QueuedCardUpdate(item.Id, Loaded.GetValueOrDefault(item.Id)?.Title ??
                item.DisplayName ?? item.Filename ?? item.Id, item.Version, item.Update!.Version, item.Hidden));

    internal static void QueueUpdate(CharacterCard card)
    {
        if (RunManager.Instance.IsInProgress || NeedsRestart)
            throw new InvalidOperationException(CharaStyle.Local("请返回主菜单后安排更新。若角色加载已经中断，请先重启游戏。",
                "Queue updates from the main menu. If loading was interrupted, restart the game first."));
        Restore();
        using var lease = LockLibraryForWrite();
        var installed = FindInstalled(card.Id) ?? throw new InvalidOperationException(CharaStyle.Local(
            "找不到已收藏的角色。请重新导入角色卡。", "The existing character is missing. Import the card again."));
        var current = installed.Version ?? ReadStoredCard(installed).Manifest.version!;
        var incoming = card.Manifest.version!;
        if (SemanticVersion.FromString(incoming).CompareTo(SemanticVersion.FromString(current)) <= 0 ||
            (installed.Update is { } queued && queued.Digest != card.Digest &&
                SemanticVersion.FromString(incoming).CompareTo(SemanticVersion.FromString(queued.Version)) < 0))
            throw new InvalidOperationException(CharaStyle.Local($"需要高于当前版本 {current} 的角色包。若要换成比待更新版本更旧的包，请先取消已安排的更新。",
                $"Use a package newer than installed version {current}. Cancel an existing update to replace it with an older one."));
        StorePackage(card);
        // The player has trusted this file again, so a previously interrupted candidate may be retried.
        TryDelete(ActivationMarker(card.Digest));
        TryDelete(UpdateMarker(card.Digest));
        PersistLibrary(ReplaceEntry(installed, installed with
        {
            Version = current,
            Update = new(card.Digest, card.Filename, incoming)
        }));
    }

    internal static void CancelUpdate(string cardId)
    {
        using var lease = LockLibraryForWrite();
        if (FindInstalled(cardId) is { Update: not null } installed)
            PersistLibrary(ReplaceEntry(installed, installed with { Update = null }));
    }

    private static InstalledCard? FindInstalled(string? id) =>
        _library?.FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    internal static bool IsHidden(AlbumCard card) =>
        card.CanArchive && _library?.Any(item => item.Digest == card.CoverDigest && item.Hidden) == true;

    internal static bool IsArchived(CharacterModel character) =>
        !ArchivedCharactersInUse.Contains(character.Id) &&
        Loaded.Values.Any(card => card.Model == character && IsHidden(card));

    internal static void IncludeArchivedCharacterForResume(ModelId id)
    {
        if (Loaded.Values.Any(card => card.ModelId == id && IsHidden(card)) && ArchivedCharactersInUse.Add(id))
            ClearModelCaches();
    }

    private static IEnumerable<InstalledCard> UnloadedCards =>
        (_library ?? []).Where(item => !Loaded.ContainsKey(item.Id));

    private static IEnumerable<InstalledCard> ColdArchives => GameCompatibility.Workshop ? [] : UnloadedCards.Where(item => item.Hidden);

    internal static bool MayHaveStoredCharacter(ModelId id) =>
        !GameCompatibility.Workshop && UnloadedCards.Any(item => item.CharacterId == id.ToString() || item.Hidden && item.CharacterId == null);

    private static InstalledCard[] MatchingArchives(ModelId id) =>
        ColdArchives.Where(item => item.CharacterId == id.ToString()).ToArray();

    internal static AlbumCard[] ArchivesRequiringChoice(ModelId id)
    {
        var matches = MatchingArchives(id);
        return matches.Length switch
        {
            0 => ColdArchives.Where(item => item.CharacterId == null).Select(DescribeStored).ToArray(),
            1 => [],
            _ => matches.Select(DescribeStored).ToArray()
        };
    }

    internal static void RestoreSavedCharacter(ModelId id)
    {
        if (UnloadedCards.FirstOrDefault(item => !item.Hidden && item.CharacterId == id.ToString()) is { } installed)
        {
            LoadStored(DescribeStored(installed));
            return;
        }
        if (MatchingArchives(id) is [var item]) RestoreArchive(DescribeStored(item), id);
    }

    internal static CharacterModel RestoreArchive(AlbumCard card, ModelId expected)
    {
        using var lease = _libraryUnreadable ? LockLibrary() : LockLibraryForWrite();
        var item = ColdArchives.FirstOrDefault(item => item.Id == card.Id && item.Digest == card.Digest &&
            (item.CharacterId == null || item.CharacterId == expected.ToString()));
        if (item == null)
            throw new InvalidOperationException(CharaStyle.Local("归档记录已变化。请重新打开续局。",
                "The archive changed. Open Continue again to refresh the list."));
        try
        {
            return RestoreStored(item);
        }
        catch (Exception error)
        {
            RecordRestoreError(item, error);
            throw;
        }
    }

    internal static void ClearArchiveResume()
    {
        if (ArchivedCharactersInUse.Count == 0) return;
        ArchivedCharactersInUse.Clear();
        ClearModelCaches();
    }

    internal static CharacterModel? SetHidden(AlbumCard card, bool hidden)
    {
        using var lease = LockLibraryForWrite();
        var item = _library!.FirstOrDefault(item => item.Digest == card.CoverDigest) ??
            throw new InvalidOperationException(CharaStyle.Local("这张角色卡已不在收藏记录中。",
                "This character card is no longer in the collection."));
        PersistLibrary(ReplaceEntry(item, item with { Hidden = hidden }));
        ClearModelCaches();
        return hidden ? null : Loaded.GetValueOrDefault(item.Id)?.Model;
    }

    internal static Texture2D? Cover(AlbumCard card)
    {
        try
        {
            if (card.CoverDigest is { } digest)
            {
                using var image = new Image();
                if (image.LoadPngFromBuffer(CharacterCard.ReadCover(PackPath(digest))) != Error.Ok)
                    return null;
                var width = image.GetWidth();
                var height = image.GetHeight();
                var edge = Math.Max(width, height);
                if (edge > CoverEdgeLimit)
                    image.Resize(Math.Max(1, width * CoverEdgeLimit / edge),
                        Math.Max(1, height * CoverEdgeLimit / edge), Image.Interpolation.Lanczos);
                return ImageTexture.CreateFromImage(image);
            }
            return card.Registration?.Cover?.Invoke() ?? card.Character?.CharacterSelectIcon;
        }
        catch (Exception error)
        {
            Log.Warn($"[CharaLib] Cover for {card.Id}: {error.GetBaseException().Message}");
            return null;
        }
    }

    internal static CharacterPreview? PreviewFor(AlbumCard card)
    {
        if (card.Registration?.Preview is { } registered) return registered;
        if (card.Digest is not { } digest) return null;
        if (GameCompatibility.Workshop) return ReadPreview(PackPreviewPath(digest));
        var contentDigest = FindInstalled(card.Id)?.ContentDigest;
        if (!ValidDigest(contentDigest)) return ReadPreview(PackPreviewPath(digest));
        if (ReadPreview(CachedPreviewPath(contentDigest!)) is { } cached) return cached;
        // Preserve old localized previews, but allow newly packaged multi-relic details to replace them.
        var packaged = ReadPreview(PackPreviewPath(digest));
        return packaged?.AdditionalRelics.Length > 0 ? packaged
            : ReadPreview(CachedPreviewPath(contentDigest!, legacy: true)) ?? packaged;
    }

    private static string CachedPreviewPath(string contentDigest, bool legacy = false)
    {
        var language = new string(LocManager.Instance.Language.Where(char.IsAsciiLetterOrDigit).ToArray());
        return Path.Combine(Root, "previews", contentDigest + "." + language + (legacy ? ".json" : ".v2.json"));
    }

    private static CharacterPreview? ReadPreview(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > CharacterPreviewJson.SizeLimit) return null;
            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return CharacterPreviewJson.Read(data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void SaveActivePreview(CharacterCard card, CharacterModel model)
    {
        try
        {
            var item = FindInstalled(card.Id);
            var path = CachedPreviewPath(item?.Digest == card.Digest && ValidDigest(item.ContentDigest)
                ? item.ContentDigest! : card.GetContentDigest());
            if (ReadPreview(path) != null) return;
            var data = CharaLibApi.ExportPreview(model);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicWrite(path, data);
        }
        catch (Exception error)
        {
            Log.Warn($"[CharaLib] Could not cache the album preview for {card.Id}: {error.GetBaseException().Message}");
        }
    }

    internal static AlbumCard Collect(CharacterCard card)
    {
        if (RunManager.Instance.IsInProgress)
            throw new InvalidOperationException("请在主菜单导入角色卡。");
        Restore();
        if (NeedsRestart)
            throw new InvalidOperationException("本次游戏的角色初始化已中断。请重启后再导入。");
        using var lease = LockLibraryForWrite();
        if (GameCompatibility.Workshop)
        {
            var item = new InstalledCard(card.Id, card.Digest, Filename: card.Filename,
                DisplayName: card.DisplayName, Version: card.Manifest.version,
                Author: card.Manifest.author, Description: card.Preview?.Description ?? card.Metadata.Description,
                CharacterType: card.Metadata.CharacterType);
            StorePackage(card);
            PersistLibrary(ReplaceEntry(FindInstalled(card.Id), item));
            return Album.First(entry => entry.CoverDigest == card.Digest);
        }
        var contentDigest = card.GetContentDigest();
        var existing = Loaded.GetValueOrDefault(card.Id);
        var installed = FindInstalled(card.Id);
        if (installed != null && installed.Digest != card.Digest && installed.ContentDigest != contentDigest)
            throw new InvalidOperationException(CharaStyle.Local(
                "已收藏该角色的另一份代码或资源。请使用原版角色包恢复存档。",
                "The album has different code or assets for this character. Use the original character package to restore its saves."));

        StorePackage(card);
        TryDelete(ActivationMarker(card.Digest));
        var entry = DescribeInstalled(card, existing?.Model, contentDigest, hidden: false) with
        {
            CharacterId = existing?.ModelId.ToString() ?? installed?.CharacterId ?? card.DeclaredCharacterId.ToString(),
            Update = installed?.Update
        };
        if (entry != installed) PersistLibrary(ReplaceEntry(installed, entry));
        if (existing == null) return DescribeStored(entry);
        var updated = existing with { Digest = card.Digest, Source = card.Filename, Description = card.Metadata.Description };
        Loaded[card.Id] = updated;
        ClearModelCaches();
        return updated;
    }

    internal static CharacterModel Import(CharacterCard card) => LoadStored(Collect(card));

    internal static CharacterModel LoadStored(AlbumCard card)
    {
        if (Loaded.TryGetValue(card.Id, out var loaded)) return loaded.Model!;
        using var lease = _libraryUnreadable ? LockLibrary() : LockLibraryForWrite();
        var item = FindInstalled(card.Id);
        if (item == null || item.Hidden || item.Digest != card.Digest)
            throw new InvalidOperationException(CharaStyle.Local("这张角色卡已变更或归档。", "This card has changed or is archived."));
        try
        {
            CharacterCardUpdateSession.BeginSelectedUpdate(Root, !_libraryUnreadable && UpdatesFromPreviousLaunch.Count != 0);
            return RestoreStored(item);
        }
        catch (Exception error)
        {
            RecordRestoreError(item, error);
            throw;
        }
        finally
        {
            CharacterCardUpdateSession.FinishStartup(Root);
        }
    }

    internal static SharedPackage DescribeMultiplayerPackage(AlbumCard card)
    {
        var item = FindInstalled(card.Id);
        if (item == null || item.Hidden || item.Digest != card.Digest)
            throw UnavailableMultiplayerPackage(card.Id);
        return new SharedPackage(item.Id, item.ContentDigest ?? ReadStoredCard(item).GetContentDigest());
    }

    internal static MultiplayerLoad PrepareMultiplayerPackages(IEnumerable<SharedPackage> requested)
    {
        if (GameCompatibility.Workshop) throw new NotSupportedException();
        if (HasHotModels || NeedsRestart)
            throw new InvalidOperationException(CharaStyle.Local("当前进程已载入卡册角色，请重启后加入房间。",
                "Album characters are already loaded in this process. Restart before joining."));
        var packages = new Dictionary<string, (CharacterCard Card, string Digest)>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<CharacterCard>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var lease = LockLibraryForWrite();
        foreach (var role in requested.OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase))
        {
            var result = Visit(role.Id, null, allowArchived: false);
            if (result != role.Digest)
                throw new InvalidOperationException(CharaStyle.Local($"角色包 {role.Id} 在队友之间内容不同。",
                    $"Players have different contents for character package {role.Id}."));
        }
        var signature = Fingerprint(ordered.Select(card => card.Id.ToUpperInvariant() + ":" + packages[card.Id].Digest));
        return new MultiplayerLoad(ordered.ToArray(), signature);

        string Visit(string id, SemanticVersion? minimum, bool allowArchived)
        {
            if (!visiting.Add(id)) throw new InvalidDataException($"Circular PNG character dependency: {id}.");
            try
            {
                var item = FindInstalled(id);
                if (item == null || item.Hidden && !allowArchived) throw UnavailableMultiplayerPackage(id);
                if (!packages.TryGetValue(id, out var entry))
                {
                    var card = ReadStoredCard(item);
                    if (FindLoadedDependency(id) != null) throw UnavailableMultiplayerPackage(id);
                    entry = (card, card.GetContentDigest());
                    foreach (var dependency in card.Manifest.dependencies ?? [])
                    {
                        var required = dependency.minVersion == null ? null : SemanticVersion.FromString(dependency.minVersion);
                        if (FindLoadedDependency(dependency.id) is { } native)
                        {
                            if (!SupportsVersion(native.version, required)) throw MissingDependency(dependency.id, required);
                        }
                        else Visit(dependency.id!, required, allowArchived: true);
                    }
                    ordered.Add(card);
                    packages.Add(id, entry);
                }
                if (!SupportsVersion(SemanticVersion.FromString(entry.Card.Manifest.version!), minimum))
                    throw MissingDependency(id, minimum);
                return entry.Digest;
            }
            finally { visiting.Remove(id); }
        }
    }

    internal static Dictionary<string, CharacterModel> ActivateMultiplayerPackages(MultiplayerLoad plan)
    {
        using var lease = LockLibraryForWrite();
        foreach (var card in plan.Packages)
            if (FindInstalled(card.Id)?.Digest != card.Digest)
                throw UnavailableMultiplayerPackage(card.Id);
        var models = new Dictionary<string, CharacterModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in plan.Packages)
        {
            var item = FindInstalled(card.Id)!;
            CheckPreconditions(card);
            models.Add(card.Id, Activate(card, commit: model =>
                PersistLibrary(ReplaceEntry(item, DescribeInstalled(card, model, card.GetContentDigest(), item.Hidden)
                    with { Update = item.Update }))));
        }
        return models;
    }

    private static InvalidOperationException UnavailableMultiplayerPackage(string id) => new(CharaStyle.Local(
        $"缺少可用的角色包 {id}。请先收藏与队友一致的角色包。",
        $"Character package {id} is unavailable. Collect the same package as your party."));

    internal static string MultiplayerModelSchema() => Fingerprint(
        Enumerable.Range(0, ModelIdSerializationCache.MaxCategoryId + 1)
            .Select(id => "category:" + ModelIdSerializationCache.GetCategoryForNetId(id))
        .Concat(Enumerable.Range(0, ModelIdSerializationCache.MaxEntryId + 1)
            .Select(id => "entry:" + ModelIdSerializationCache.GetEntryForNetId(id)))
        .Concat(Enumerable.Range(0, ModelIdSerializationCache.MaxPropertyId + 1)
            .Select(id => "property:" + ModelIdSerializationCache.GetPropertyNameForNetId(id))));

    private static string Fingerprint(IEnumerable<string> values) => Convert.ToHexString(
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', values))));

    internal static void Restore()
    {
        if (_library != null) return;
        FileStream lease;
        try
        {
            lease = LockLibrary();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            const string cannotAccessLibrary = "暂时无法访问角色卡库。请关闭正在使用同一存档的其他游戏，并重试导入或重启。";
            if (!StartupErrors.Contains(cannotAccessLibrary))
                StartupErrors.Add(cannotAccessLibrary);
            Log.Warn($"[CharaLib] Cannot open card library: {error.GetBaseException().Message}");
            return;
        }
        StartupErrors.Clear();
        using (lease) RestoreWithLibraryLock();
    }

    private static void RestoreWithLibraryLock()
    {
        List<InstalledCard> cards;
        try
        {
            var records = ReadLibrary();
            var valid = records.OfType<InstalledCard>().Where(item => !string.IsNullOrWhiteSpace(item.Id) &&
                ValidDigest(item.Digest)).ToList();
            var duplicated = valid.GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            cards = valid.Where(item => !duplicated.Contains(item.Id)).ToList();
            _libraryUnreadable = cards.Count != records.Count;
            if (_libraryUnreadable)
                StartupErrors.Add("部分角色卡收藏记录有误。已跳过异常记录，并保留原文件供修复。");
            _library = cards;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            _library = [];
            _libraryUnreadable = true;
            StartupErrors.Add("角色卡库无法读取。原收藏记录已保留。");
            Log.Error($"[CharaLib] {error}");
            return;
        }
        try
        {
            CharacterCardUpdateSession.Start(Root, hasUpdates: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _library = null;
            StartupErrors.Add(CharaStyle.Local("无法锁定角色卡库。请检查文件权限后重试。",
                "The character library could not be locked. Check its file permissions and try again."));
            Log.Error($"[CharaLib] Cannot open the character card session: {error}");
            return;
        }
        foreach (var item in cards.Where(item => item.Update != null))
            UpdatesFromPreviousLaunch[item.Id] = item.Update!.Digest;
    }

    private static CharacterModel RestoreStored(InstalledCard item, HashSet<string>? chain = null)
    {
        if (Loaded.TryGetValue(item.Id, out var existing)) return existing.Model!;
        if (chain?.Contains(item.Id) == true)
            throw new InvalidOperationException($"Circular PNG character dependency: {item.Id}.");
        if (MayApplyUpdate(item))
        {
            var upgraded = TryApplyUpdate(item, chain);
            if (upgraded != null) return upgraded;
            item = FindInstalled(item.Id)!;
        }
        var card = ReadStoredCard(item);
        CheckPreconditions(card, chain);
        var contentDigest = _libraryUnreadable ? null : card.GetContentDigest();
        return Activate(card, commit: model =>
        {
            if (contentDigest == null) return;
            var updated = DescribeInstalled(card, model, contentDigest, item.Hidden)
                with { Update = item.Update };
            if (item == updated) return;
            try
            {
                PersistLibrary(ReplaceEntry(item, updated));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"[CharaLib] Could not update metadata for {item.Id}: {error.GetBaseException().Message}");
            }
        });
    }

    private static bool MayApplyUpdate(InstalledCard item) => !item.Hidden && item.Update is { } update &&
        UpdatesFromPreviousLaunch.GetValueOrDefault(item.Id) == update.Digest && CharacterCardUpdateSession.CanApplyUpdates;

    private static CharacterModel? TryApplyUpdate(InstalledCard item, HashSet<string>? chain)
    {
        var pending = item.Update!;
        try
        {
            var card = ReadPendingUpdate(item, pending);
            CheckPreconditions(card, chain, verifyGraph: true);
            // Keep startup recovery possible even if activation succeeds and the index cannot be committed.
            AtomicWrite(UpdateMarker(card.Digest), [1]);
            var model = Activate(card, commit: character =>
            {
                if (item.CharacterId != null && item.CharacterId != character.Id.ToString())
                    throw new InvalidOperationException(CharaStyle.Local("更新更改了角色 ID。原角色包已保留。",
                        "The update changed the character ID. The existing package is preserved."));
            });
            try
            {
                PersistLibrary(ReplaceEntry(item, DescribeInstalled(card, model, card.GetContentDigest(), hidden: false)));
            }
            catch
            {
                RequireRestart();
                throw;
            }
            TryDelete(UpdateMarker(card.Digest));
            return model;
        }
        catch (Exception error)
        {
            Log.Error($"[CharaLib] Update failed for {item.Id}: {error}");
            PersistLibrary(ReplaceEntry(item, item with { Update = null }));
            var message = $"{item.Filename ?? item.Id}: " + CharaStyle.Local(
                $"更新到 {pending.Version} 失败。原角色包已保留。", $"The update to {pending.Version} failed. The existing package is preserved.");
            if (NeedsRestart)
                throw new InvalidOperationException(message + " " + CharaStyle.Local("请重启游戏以恢复旧版。",
                    "Restart the game to restore the previous version."), error);
            UpdateErrors.Add(message + "\n" + error.Message);
            return null;
        }
    }

    private static CharacterCard ReadPendingUpdate(InstalledCard item, PendingUpdate pending)
    {
        if (!ValidDigest(pending.Digest) || pending.Digest == item.Digest ||
            !SemanticVersion.TryFromString(pending.Version, out var version) || version == null ||
            item.Version != null && version.CompareTo(SemanticVersion.FromString(item.Version)) <= 0)
            throw new InvalidDataException(CharaStyle.Local("角色卡更新记录无效。", "The queued update record is invalid."));
        if (File.Exists(UpdateMarker(pending.Digest)))
            throw new InvalidOperationException(CharaStyle.Local("上次安装此更新时游戏未正常退出。",
                "The previous attempt to install this update was interrupted."));
        var candidate = ReadStoredCard(item with { Digest = pending.Digest, Filename = pending.Filename });
        if (candidate.Manifest.version != pending.Version)
            throw new InvalidDataException(CharaStyle.Local("角色卡更新版本与收藏记录不符。",
                "The package version doesn't match the queued update."));
        return candidate;
    }

    private static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    private static CharacterCard ReadStoredCard(InstalledCard item)
    {
        if (File.Exists(ActivationMarker(item.Digest)))
            throw new InvalidOperationException(CharaStyle.Local("上次加载未完成。请重新信任原角色卡后重试。",
                "The previous load did not finish. Import and trust the original card again to retry."));
        CharacterCard card;
        try
        {
            card = CharacterCard.Read(PackPath(item.Digest));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            var message = item.ContentDigest == null
                ? CharaStyle.Local("找不到收藏中的 PNG，请重新导入原始文件。",
                    "The saved PNG is missing. Import the original file again.")
                : CharaStyle.Local("找不到收藏中的 PNG。可以重新导入原文件，也可以使用相同角色内容的另一版封面。",
                    "The saved PNG is missing. Import the original file or another cover with the same character content.");
            throw new InvalidOperationException(message, error);
        }
        if (card.Id != item.Id || card.Digest != item.Digest)
            throw new InvalidDataException("收藏的角色卡已被修改。");
        return card with { Filename = item.Filename ?? item.Id + ".png" };
    }

    private static void RecordRestoreError(InstalledCard item, Exception error)
    {
        CardRestoreErrors[item.Id] = $"{item.Filename ?? item.Id}: {error.Message}";
        Log.Error($"[CharaLib] Restore failed for {item.Id}: {error}");
    }

    private static List<InstalledCard?> ReadLibrary()
    {
        try
        {
            using var stream = File.OpenRead(Index);
            return JsonSerializer.Deserialize<List<InstalledCard?>>(stream)
                ?? throw new JsonException("The card library must be an array.");
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    private static FileStream LockLibrary()
    {
        Directory.CreateDirectory(Root);
        return new FileStream(Path.Combine(Root, "library.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static FileStream LockLibraryForWrite()
    {
        if (_libraryUnreadable)
            throw new InvalidOperationException("角色卡库无法安全更新，原收藏记录已保留。");
        FileStream lease;
        try
        {
            lease = LockLibrary();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("无法写入角色卡库。请检查文件权限，或关闭使用同一存档的其他游戏。", error);
        }
        try
        {
            if (_library == null || !ReadLibrary().SequenceEqual(_library))
                throw new InvalidOperationException("角色卡库已在另一个游戏进程中更新，请重启游戏。");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static InstalledCard DescribeInstalled(CharacterCard card, CharacterModel? model, string contentDigest, bool hidden) =>
        new(card.Id, card.Digest, hidden, card.Filename, contentDigest, model?.Id.ToString(), card.DisplayName,
            card.Manifest.version, Author: card.Manifest.author, Description: card.Metadata.Description);

    private static List<InstalledCard> ReplaceEntry(InstalledCard? existing, InstalledCard replacement) =>
        existing == null ? _library!.Append(replacement).ToList()
            : _library!.Select(item => item == existing ? replacement : item).ToList();

    private static void PersistLibrary(List<InstalledCard> library)
    {
        AtomicWrite(Index, JsonSerializer.SerializeToUtf8Bytes(library));
        _library = library;
    }

    private static void StorePackage(CharacterCard card)
    {
        var path = PackPath(card.Digest);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (card.Preview is { } preview)
            AtomicWrite(PackPreviewPath(card.Digest), CharacterPreviewJson.Write(preview));
        if (!GameCompatibility.Workshop && File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            if (stream.Length == card.Png.Length &&
                Convert.ToHexString(SHA256.HashData(stream)).Equals(card.Digest, StringComparison.OrdinalIgnoreCase))
                return;
        }
        AtomicWrite(path, card.Png);
    }

    private static void CheckPreconditions(CharacterCard card, HashSet<string>? chain = null, bool verifyGraph = false)
    {
        if (GameCompatibility.CurrentVersion != card.Metadata.Game)
            throw new InvalidOperationException($"角色卡需要 STS2 {card.Metadata.Game}。");
        if (NeedsRestart)
            throw new InvalidOperationException("此角色的初始化中途失败。请重启游戏后重试。");
        if (Loaded.ContainsKey(card.Id) || ModManager.GetLoadedMods().Any(mod =>
            string.Equals(mod.manifest?.id, card.Id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"已加载 {card.DisplayName}。导入前请关闭普通模组版并重启游戏。");
        if (card.Pck is { } pck && !pck.AsSpan().StartsWith("GDPC"u8))
            throw new InvalidDataException("角色资源包的文件头无效。");
        if (card.Manifest.dependencies is not { Count: > 0 } dependencies) return;
        verifyGraph |= chain == null;
        chain ??= new(StringComparer.OrdinalIgnoreCase);
        if (verifyGraph) VerifyDependencyGraph(card, chain);
        if (!chain.Add(card.Id))
            throw new InvalidOperationException($"Circular PNG character dependency: {card.Id}.");
        try
        {
            // Resolve every declared requirement before restoring any of its packages.
            var toRestore = new List<(InstalledCard Item, SemanticVersion? Minimum)>();
            foreach (var dependency in dependencies)
            {
                var minimum = dependency.minVersion == null ? null : SemanticVersion.FromString(dependency.minVersion);
                if (ReadUnloadedDependency(dependency.id, minimum) is { } source)
                    toRestore.Add((source.Item, minimum));
            }
            foreach (var (item, minimum) in toRestore)
            {
                RestoreStored(item, chain: chain);
                var loaded = FindLoadedDependency(item.Id);
                if (loaded == null || !SupportsVersion(loaded.version, minimum))
                    throw MissingDependency(item.Id, minimum);
            }
        }
        finally
        {
            chain.Remove(card.Id);
        }
    }

    // Walk the collection read-only before the first dependency can mount a PCK or execute author code.
    private static void VerifyDependencyGraph(CharacterCard card, HashSet<string> chain)
    {
        if (!chain.Add(card.Id))
            throw new InvalidOperationException($"Circular PNG character dependency: {card.Id}.");
        try
        {
            if (card.Manifest.dependencies == null) return;
            foreach (var dependency in card.Manifest.dependencies)
            {
                var minimum = dependency.minVersion == null ? null : SemanticVersion.FromString(dependency.minVersion);
                if (ReadUnloadedDependency(dependency.id, minimum) is not { } source) continue;
                if (source.CanUseUpdate)
                {
                    try
                    {
                        VerifyDependencyGraph(ReadPendingUpdate(source.Item, source.Item.Update!), chain);
                        continue;
                    }
                    catch (Exception error) when (source.CurrentFits &&
                        error is (IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException))
                    {
                        // An unusable update can still fall back to the installed package.
                    }
                }
                VerifyDependencyGraph(source.Current, chain);
            }
        }
        finally
        {
            chain.Remove(card.Id);
        }
    }

    private static (InstalledCard Item, CharacterCard Current, bool CurrentFits, bool CanUseUpdate)?
        ReadUnloadedDependency(string? id, SemanticVersion? minimum)
    {
        if (FindLoadedDependency(id) is { } loaded)
        {
            if (!SupportsVersion(loaded.version, minimum)) throw MissingDependency(id, minimum);
            return null;
        }
        if (FindInstalled(id) is not { } stored) throw MissingDependency(id, minimum);
        var current = ReadStoredCard(stored);
        var currentFits = SupportsVersion(SemanticVersion.FromString(current.Manifest.version!), minimum);
        var canUseUpdate = MayApplyUpdate(stored) &&
            SemanticVersion.TryFromString(stored.Update!.Version, out var candidate) &&
            SupportsVersion(candidate, minimum);
        if (!currentFits && !canUseUpdate) throw MissingDependency(id, minimum);
        return (stored, current, currentFits, canUseUpdate);
    }

    private static Mod? FindLoadedDependency(string? id) => ModManager.GetLoadedMods().FirstOrDefault(mod =>
        string.Equals(mod.manifest?.id, id, StringComparison.OrdinalIgnoreCase));

    private static InvalidOperationException MissingDependency(string? id, SemanticVersion? minimum)
    {
        var required = minimum == null ? id : $"{id} {minimum}+";
        return new InvalidOperationException(CharaStyle.Local($"请启用依赖 {required} 并重启游戏。",
            $"Enable the required mod {required} and restart the game."));
    }

    private static bool SupportsVersion(SemanticVersion? version, SemanticVersion? minimum) =>
        minimum == null || version != null && version.CompareTo(minimum) >= 0;

    private static CharacterModel Activate(CharacterCard card, Action<CharacterModel>? commit = null)
    {
#if CHARALIB_WORKSHOP
        throw new NotSupportedException(CharaStyle.Local("请启用对应的角色模组。", "Enable the matching character mod."));
#else
        var directory = Path.GetDirectoryName(PackPath(card.Digest))!;
        var dll = Path.Combine(directory, card.Id + ".dll");
        Directory.CreateDirectory(directory);
        AtomicWrite(dll, card.Dll);
        var assemblyName = AssemblyName.GetAssemblyName(dll);
        var context = AssemblyLoadContext.GetLoadContext(typeof(ModelDb).Assembly)!;
        if (context.Assemblies.Any(item =>
            string.Equals(item.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"程序集 {assemblyName.Name} 已加载。");

        var mod = new Mod
        {
            path = directory,
            manifest = card.Manifest,
            modSource = ModSource.None,
            state = ModLoadState.Loaded
        };
        if (!SemanticVersion.TryFromString(card.Manifest.version!, out mod.version))
            throw new InvalidDataException("角色模组的版本格式无效。");
        var mods = (List<Mod>)ModManager.Mods;
        var marker = ActivationMarker(card.Digest);
        if (File.Exists(marker))
            throw new InvalidOperationException("上次加载未完成。请重新信任原角色卡后重试。");

        // Persist this before any irreversible author code or resource mounts.
        AtomicWrite(marker, [1]);
        Assembly? assembly = null;
        Type[] ownedModels = [];
        var completed = false;
        try
        {
            assembly = context.LoadFromAssemblyPath(dll);
            mod.assemblies.Add(assembly);
            mods.Add(mod);
            MegaCrit.Sts2.Core.Modding.AssemblyInfo.ModMap?.Add(assembly, mod);

            var allTypes = assembly.GetTypes();
            var modelTypes = allTypes.Where(type => !type.IsAbstract && !type.ContainsGenericParameters
                && type.IsSubclassOf(typeof(AbstractModel))).ToArray();
            var characterType = assembly.GetType(card.Metadata.CharacterType, throwOnError: true)!;
            if (!modelTypes.Contains(characterType) || !characterType.IsSubclassOf(typeof(CharacterModel)))
                throw new InvalidDataException("角色卡未指定有效的角色模型。");
            ValidateModelTypes(modelTypes, allowRegisteredIds: false);
            ownedModels = modelTypes;
            var afterModels = ResolveAfterModels(assembly, card.Metadata.AfterModels);
            var settings = ResolveSettings(assembly, card.Metadata.SettingsEntry);
            if (card.Pck is { } resources)
            {
                var resourcePath = Path.Combine(directory, card.Id + ".pck");
                AtomicWrite(resourcePath, resources);
                if (!ProjectSettings.LoadResourcePack(resourcePath, replaceFiles: false))
                    throw new InvalidDataException("Godot 无法挂载角色资源包。");
            }

            // Run the author's initializer in the game assembly context, like the native loader.
            RunCardInitializers(allTypes);

            InjectModels(modelTypes);
            var character = ModelDb.GetById<CharacterModel>(ModelDb.GetId(characterType));
            if (!character.IsPlayable)
                throw new InvalidDataException("角色卡指定的模型无法作为可玩角色使用。");
            _initializingCharacter = character;
            ClearModelCaches();
            LocManager.Instance.SetLanguage(LocManager.Instance.Language);
            afterModels?.Invoke(null, null);

            _ = character.Title.GetFormattedText();
            _ = character.StartingDeck.ToArray();
            _ = character.CardPool.AllCards.ToArray();
            // Commit trust before the newly activated role becomes selectable.
            commit?.Invoke(character);
            Loaded.Add(card.Id, new AlbumCard(card.Id, card.Digest, character, card.Filename, card.Manifest.version!,
                card.Manifest.author, card.Metadata.Description,
                settings == null ? CharaLibApi.SettingsFor(character.GetType()) : host => settings.Invoke(null, [host])));
            CardRestoreErrors.Remove(card.Id);
            if (card.Metadata.SynchronousRunPreload)
                RequireSynchronousPreload(character.Id.Entry);
            completed = true;
            SaveActivePreview(card, character);
            Log.Info($"[CharaLib] IMPORT {card.Id} {card.Manifest.version} {character.Id}: {modelTypes.Length} models, PNG {card.Digest}");
            return character;
        }
        catch
        {
            // Assemblies and mounted resources cannot be revoked reliably in the living game.
            if (assembly != null) RequireRestart();
            RemoveInjectedModels(ownedModels);
            mods.Remove(mod);
            if (assembly != null)
                MegaCrit.Sts2.Core.Modding.AssemblyInfo.ModMap?.Remove(assembly);
            throw;
        }
        finally
        {
            if (_initializingCharacter != null)
            {
                _initializingCharacter = null;
                ClearModelCaches();
            }
            if (completed || assembly == null)
                TryDelete(marker);
        }
#endif
    }

    internal static void ValidateModelTypes(IEnumerable<Type> types, bool allowRegisteredIds = true)
    {
        var ids = new HashSet<ModelId>();
        foreach (var type in types)
        {
            var id = ModelDb.GetId(type);
            if (!ids.Add(id) || ModelDb.Contains(type) || (!allowRegisteredIds && RegisteredCharacters.OwnsModelId(id)) ||
                type.GetConstructor(Type.EmptyTypes) == null)
                throw new InvalidDataException($"模型 {id} 重复或缺少无参数构造函数。");
        }
    }

    internal static void InjectModels(Type[] types)
    {
        foreach (var type in types.OrderBy(type => ModelDb.GetId(type).Entry, StringComparer.Ordinal))
            ModelDb.Inject(type);
        NewTypes.AddRange(types);
        ClearModelCaches();
        foreach (var type in types.OrderBy(type => ModelDb.GetId(type).Category, StringComparer.Ordinal)
                     .ThenBy(type => ModelDb.GetId(type).Entry, StringComparer.Ordinal))
        {
            var model = ModelDb.GetById<AbstractModel>(ModelDb.GetId(type));
            AppendSerializationName("category", model.Id.Category);
            AppendSerializationName("entry", model.Id.Entry);
            model.InitId(model.Id);
            ModelIdSerializationCache.CacheSavedPropertiesForTypeDebug(type);
        }
        UpdateBitSize(nameof(ModelIdSerializationCache.CategoryIdBitSize), ModelIdSerializationCache.MaxCategoryId + 1);
        UpdateBitSize(nameof(ModelIdSerializationCache.EntryIdBitSize), ModelIdSerializationCache.MaxEntryId + 1);
        UpdateBitSize(nameof(ModelIdSerializationCache.PropertyIdBitSize), ModelIdSerializationCache.MaxPropertyId + 1);
    }

    internal static void RemoveInjectedModels(Type[] types)
    {
        if (types.Length == 0) return;
        var savedProperties = AccessTools.StaticFieldRefAccess<Dictionary<Type, List<PropertyInfo>>>(
            typeof(ModelIdSerializationCache), "_savedPropertyCache");
        foreach (var type in types)
        {
            var id = ModelDb.GetId(type);
            if (ModelDb.GetByIdOrNull<AbstractModel>(id)?.GetType() != type) continue;
            ModelDb.Remove(type);
            savedProperties.Remove(type);
        }
        NewTypes.RemoveAll(types.Contains);
        ClearModelCaches();
    }

    internal static void ClearModelCaches()
    {
        foreach (var field in ModelCaches)
            AccessTools.DeclaredField(typeof(ModelDb), field).SetValue(null, null);
    }

    private static void RunCardInitializers(Type[] types)
    {
        _loadingRoleCard = true;
        try
        {
            foreach (var type in types)
                if (type.GetCustomAttribute<ModInitializerAttribute>() is { } entry)
                    ResolveStaticMethod(type, entry.initializerMethod).Invoke(null, null);
        }
        finally
        {
            _loadingRoleCard = false;
        }
    }

    private static MethodInfo? ResolveSettings(Assembly assembly, string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return null;
        var separator = entry.LastIndexOf('.');
        if (separator > 0)
        {
            var type = assembly.GetType(entry[..separator]);
            var method = type?.GetMethod(entry[(separator + 1)..], BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null, types: [typeof(Control)], modifiers: null);
            if (method?.ReturnType == typeof(void)) return method;
        }
        // Settings are optional; a bad callback must not make an otherwise valid character unplayable.
        Log.Warn($"[CharaLib] Settings entry {entry} must be static void and accept a Godot.Control.");
        return null;
    }

    // The singleplayer action recorder also uses the packet writer. Preserve existing IDs
    // and append these entries before starting the next run, when no session is active.
    private static void AppendSerializationName(string kind, string name)
    {
        var category = char.ToUpperInvariant(kind[0]) + kind[1..];
        var cache = typeof(ModelIdSerializationCache);
        var byName = AccessTools.StaticFieldRefAccess<Dictionary<string, int>>(cache, $"_{kind}NameToNetIdMap");
        if (byName.ContainsKey(name)) return;
        var names = AccessTools.StaticFieldRefAccess<List<string>>(cache, $"_netIdTo{category}NameMap");
        byName.Add(name, names.Count);
        names.Add(name);
    }

    private static void UpdateBitSize(string property, int count) =>
        AccessTools.Property(typeof(ModelIdSerializationCache), property)
            .SetValue(null, count > 1 ? (int)Math.Ceiling(Math.Log2(count)) : 0);

    private static MethodInfo? ResolveAfterModels(Assembly assembly, string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return null;
        var separator = entry.LastIndexOf('.');
        if (separator <= 0) throw new InvalidDataException("角色卡的后置初始化入口无效。");
        return ResolveStaticMethod(assembly.GetType(entry[..separator], throwOnError: true)!, entry[(separator + 1)..]);
    }

    private static MethodInfo ResolveStaticMethod(Type type, string name)
    {
        var method = type.GetMethod(name, 0, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, callConvention: CallingConventions.Standard, types: Type.EmptyTypes, modifiers: null);
        return method is { ContainsGenericParameters: false, IsAbstract: false, ReturnType: { } returnType } && returnType == typeof(void)
            ? method
            : throw new InvalidDataException($"初始化入口 {type.FullName}.{name} 必须是无参数、非泛型的静态 void 方法。");
    }

    private static void AtomicWrite(string path, byte[] data)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[CharaLib] Could not remove {path}: {error.GetBaseException().Message}");
        }
    }
}
