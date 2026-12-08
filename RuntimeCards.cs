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
    private sealed record InstalledCard(string Id, string Digest, bool Hidden = false, string? Filename = null,
        string? ContentDigest = null, string? CharacterId = null, string? DisplayName = null);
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
        internal bool CanArchive => Digest != null;
    }

    private static readonly Dictionary<string, AlbumCard> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<Type> NewTypes = [];
    private static readonly HashSet<string> SynchronousPreloads = new(StringComparer.Ordinal);
    private static readonly HashSet<ModelId> ArchivedCharactersInUse = [];
    private static readonly List<string> StartupErrors = [];
    private static readonly Dictionary<string, string> CardRestoreErrors = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ModelCaches =
    [
        "_allCards", "_allCardPools", "_allCharacterCardPools", "_allCharacterPotionPools",
        "_allCharacterRelicPools", "_allPotionPools", "_allPotions", "_allRelics", "_allPowers"
    ];
    private static List<InstalledCard>? _library;
    private static bool _libraryUnreadable;
    private static CharacterModel? _initializingCharacter;
    [ThreadStatic]
    private static bool _loadingRoleCard;
    internal static IEnumerable<CharacterModel> ImportedCharacters => Loaded.Values
        .Where(card => !IsHidden(card) || ArchivedCharactersInUse.Contains(card.ModelId)).Select(entry => entry.Model!)
        .Concat(_initializingCharacter is { } initializing ? [initializing] : []);
    internal static IEnumerable<AlbumCard> Album => Loaded.Values
        .Concat(ColdArchives.Select(DescribeArchive))
        .Concat(RegisteredCharacters.Definitions.Select(Describe))
        .Concat(ModelDb.AllCharacters.Where(character => character.GetType().Assembly != typeof(ModelDb).Assembly &&
            RegisteredCharacters.DefinitionFor(character.Id) == null &&
            !Loaded.Values.Any(card => card.Model == character))
            .Select(Describe).OrderBy(card => card.ModelId.Entry, StringComparer.Ordinal));
    internal static IEnumerable<Type> AddedTypes => NewTypes;
    internal static IReadOnlyList<string> RestoreErrors => StartupErrors.Concat(CardRestoreErrors.Values).ToArray();
    internal static bool HasImports => Loaded.Count != 0;
    internal static bool HasHotModels => NewTypes.Count != 0;
    internal static bool IsLoadingRoleCard => _loadingRoleCard;
    internal static bool NeedsRestart { get; private set; }
    internal static void RequireRestart() => NeedsRestart = true;
    internal static void RequireSynchronousPreload(string role) => SynchronousPreloads.Add(role);
    internal static bool NeedsSynchronousPreload(string name) =>
        name.StartsWith("characters=", StringComparison.Ordinal) &&
        name["characters=".Length..].Split(',').Any(SynchronousPreloads.Contains);
    private static string Root => ProjectSettings.GlobalizePath("user://character-cards");
    private static string Index => Path.Combine(Root, "library.json");
    private static string PackPath(string digest) => Path.Combine(Root, digest, "character.png");
    private static string ActivationMarker(string digest) => Path.Combine(Root, digest, ".activation-pending");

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
            registration.Version, registration.Author, registration.Description, registration.Settings, registration);

    private static AlbumCard Describe(CharacterModel character)
    {
        var mod = MegaCrit.Sts2.Core.Modding.AssemblyInfo.ModForType(character.GetType(), out _);
        return new("mod_" + character.Id.Entry, null, character, mod?.manifest?.name ?? "已安装的模组",
            mod?.manifest?.version, mod?.manifest?.author, null, null);
    }

    private static AlbumCard DescribeArchive(InstalledCard item) =>
        new(item.Id, item.Digest, null, item.Filename ?? item.Id + ".png", null, null, null, null,
            DisplayName: item.DisplayName);

    internal static bool IsHidden(AlbumCard card) =>
        card.CanArchive && _library?.Any(item => item.Digest == card.Digest && item.Hidden) == true;

    internal static bool IsArchived(CharacterModel character) =>
        !ArchivedCharactersInUse.Contains(character.Id) &&
        Loaded.Values.Any(card => card.Model == character && IsHidden(card));

    internal static void IncludeArchivedCharacterForResume(ModelId id)
    {
        if (Loaded.Values.Any(card => card.ModelId == id && IsHidden(card)) && ArchivedCharactersInUse.Add(id))
            ClearModelCaches();
    }

    private static IEnumerable<InstalledCard> ColdArchives =>
        (_library ?? []).Where(item => item.Hidden && !Loaded.ContainsKey(item.Id));

    private static InstalledCard[] MatchingArchives(ModelId id) =>
        ColdArchives.Where(item => item.CharacterId == id.ToString()).ToArray();

    internal static bool MayHaveArchivedCharacter(ModelId id) =>
        ColdArchives.Any(item => item.CharacterId == null || item.CharacterId == id.ToString());

    internal static AlbumCard[] ArchivesRequiringChoice(ModelId id)
    {
        var matches = MatchingArchives(id);
        return matches.Length switch
        {
            0 => ColdArchives.Where(item => item.CharacterId == null).Select(DescribeArchive).ToArray(),
            1 => [],
            _ => matches.Select(DescribeArchive).ToArray()
        };
    }

    internal static void RestoreArchivedCharacter(ModelId id)
    {
        if (MatchingArchives(id) is [var item])
            RestoreArchive(DescribeArchive(item), id);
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
        var item = _library!.FirstOrDefault(item => item.Digest == card.Digest) ??
            throw new InvalidOperationException(CharaStyle.Local("这张角色卡已不在收藏记录中。",
                "This character card is no longer in the collection."));
        if (!hidden && !Loaded.ContainsKey(item.Id))
            return RestoreStored(item, unarchive: true);
        PersistLibrary(ReplaceEntry(item, item with { Hidden = hidden }));
        ClearModelCaches();
        return hidden ? null : Loaded.GetValueOrDefault(item.Id)?.Model;
    }

    internal static Texture2D? Cover(AlbumCard card)
    {
        try
        {
            if (card.Digest is { } digest)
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

    internal static CharacterModel Import(CharacterCard card)
    {
        if (RunManager.Instance.IsInProgress)
            throw new InvalidOperationException("请在主菜单导入角色卡。");
        Restore();
        if (NeedsRestart)
            throw new InvalidOperationException("本次游戏的角色初始化已中断。请重启后再导入。");
        using var lease = LockLibraryForWrite();
        var library = _library!;
        var contentDigest = card.GetContentDigest();
        var existing = Loaded.GetValueOrDefault(card.Id);
        var installed = library.FirstOrDefault(item => item.Id.Equals(card.Id, StringComparison.OrdinalIgnoreCase));
        if (installed != null && installed.Digest != card.Digest && installed.ContentDigest != contentDigest)
            throw new InvalidOperationException(CharaStyle.Local(
                "已收藏该角色的另一份代码或资源。请使用原版角色包恢复存档。",
                "The album has different code or assets for this character. Use the original character package to restore its saves."));

        if (existing != null)
        {
            StorePackage(card);
            if (installed == null || installed.Hidden || installed.Digest != card.Digest ||
                installed.ContentDigest != contentDigest)
            {
                PersistLibrary(ReplaceEntry(installed, DescribeInstalled(card, existing.Model!, contentDigest, hidden: false)));
                Loaded[card.Id] = existing with { Digest = card.Digest, Source = card.Filename,
                    Description = card.Metadata.Description };
                ClearModelCaches();
            }
            return existing.Model!;
        }

        CheckPreconditions(card);
        StorePackage(card);
        return Activate(card, explicitRetry: true,
            commit: model => PersistLibrary(ReplaceEntry(installed, DescribeInstalled(card, model, contentDigest, hidden: false))));
    }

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
                item.Digest is { Length: 64 } digest && digest.All(Uri.IsHexDigit)).ToList();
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
        foreach (var item in cards.Where(item => !item.Hidden))
        {
            try
            {
                RestoreStored(item);
            }
            catch (Exception error)
            {
                RecordRestoreError(item, error);
                if (NeedsRestart) break;
            }
        }
    }

    private static CharacterModel RestoreStored(InstalledCard item, bool unarchive = false,
        HashSet<string>? chain = null, CharacterCard? card = null)
    {
        if (Loaded.TryGetValue(item.Id, out var existing)) return existing.Model!;
        card ??= ReadStoredCard(item);
        CheckPreconditions(card, chain);
        var contentDigest = _libraryUnreadable ? null : card.GetContentDigest();
        return Activate(card, commit: model =>
        {
            if (contentDigest == null) return;
            var updated = DescribeInstalled(card, model, contentDigest, item.Hidden && !unarchive);
            if (item == updated) return;
            try
            {
                PersistLibrary(ReplaceEntry(item, updated));
            }
            catch (Exception error) when (!unarchive && error is (IOException or UnauthorizedAccessException))
            {
                Log.Warn($"[CharaLib] Could not update metadata for {item.Id}: {error.GetBaseException().Message}");
            }
        });
    }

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

    private static InstalledCard DescribeInstalled(CharacterCard card, CharacterModel model, string contentDigest, bool hidden) =>
        new(card.Id, card.Digest, hidden, card.Filename, contentDigest, model.Id.ToString(), card.DisplayName);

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
        if (File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            if (stream.Length == card.Png.Length &&
                Convert.ToHexString(SHA256.HashData(stream)).Equals(card.Digest, StringComparison.OrdinalIgnoreCase))
                return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicWrite(path, card.Png);
    }

    private static void CheckPreconditions(CharacterCard card, HashSet<string>? chain = null)
    {
        if (ReleaseInfoManager.Instance.ReleaseInfo?.Version?.TrimStart('v') != card.Metadata.Game)
            throw new InvalidOperationException($"角色卡需要 STS2 {card.Metadata.Game}。");
        if (NeedsRestart)
            throw new InvalidOperationException("此角色的初始化中途失败。请重启游戏后重试。");
        if (Loaded.ContainsKey(card.Id) || ModManager.GetLoadedMods().Any(mod =>
            string.Equals(mod.manifest?.id, card.Id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"已加载 {card.DisplayName}。导入前请关闭普通模组版并重启游戏。");
        if (card.Pck is { } pck && !pck.AsSpan().StartsWith("GDPC"u8))
            throw new InvalidDataException("角色资源包的文件头无效。");
        if (card.Manifest.dependencies is not { Count: > 0 } dependencies) return;
        chain ??= new(StringComparer.OrdinalIgnoreCase);
        if (!chain.Add(card.Id))
            throw new InvalidOperationException($"Circular PNG character dependency: {card.Id}.");
        try
        {
            foreach (var dependency in dependencies)
            {
                var minimum = dependency.minVersion == null ? null : SemanticVersion.FromString(dependency.minVersion);
                var loaded = ModManager.GetLoadedMods().FirstOrDefault(mod =>
                    string.Equals(mod.manifest?.id, dependency.id, StringComparison.OrdinalIgnoreCase));
                if (loaded == null && _library?.FirstOrDefault(item =>
                        item.Id.Equals(dependency.id, StringComparison.OrdinalIgnoreCase)) is { } stored)
                {
                    var package = ReadStoredCard(stored);
                    if (SupportsVersion(SemanticVersion.FromString(package.Manifest.version!), minimum))
                    {
                        RestoreStored(stored, chain: chain, card: package);
                        continue;
                    }
                }
                if (loaded == null || !SupportsVersion(loaded.version, minimum))
                    throw new InvalidOperationException($"请启用依赖 {dependency.id} {dependency.minVersion} 并重启游戏。");
            }
        }
        finally
        {
            chain.Remove(card.Id);
        }
    }

    private static bool SupportsVersion(SemanticVersion? version, SemanticVersion? minimum) =>
        minimum == null || version != null && version.CompareTo(minimum) >= 0;

    private static CharacterModel Activate(CharacterCard card, bool explicitRetry = false, Action<CharacterModel>? commit = null)
    {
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
        if (!explicitRetry && File.Exists(marker))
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
                settings == null ? null : host => settings.Invoke(null, [host])));
            CardRestoreErrors.Remove(card.Id);
            if (card.Metadata.SynchronousRunPreload)
                RequireSynchronousPreload(character.Id.Entry);
            completed = true;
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
        foreach (var type in types)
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
        var method = type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, types: Type.EmptyTypes, modifiers: null);
        return method is { ReturnType: { } returnType } && returnType == typeof(void)
            ? method
            : throw new InvalidDataException($"初始化入口 {type.FullName}.{name} 必须是无参数的静态 void 方法。");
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
