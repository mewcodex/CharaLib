using System.Collections;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace CharaLib;

internal static class RegisteredCharacters
{
    private sealed class Entry(CharacterRegistration definition, Type[] types)
    {
        internal CharacterRegistration Definition { get; } = definition;
        internal Type[] Types { get; } = types;
        internal CharacterModel? Character { get; set; }
    }

    private static readonly Dictionary<ModelId, Entry> Catalog = [];
    private static readonly Dictionary<Type, Entry> Owners = [];
    private static readonly HashSet<ModelId> ModelIds = [];
    private static Entry? _active;
    private static bool _sealed;

    internal static IEnumerable<ModelId> Ids => Catalog.Keys;
    internal static IEnumerable<CharacterRegistration> Definitions => Catalog.Values.Select(entry => entry.Definition);
    internal static CharacterModel? Active => _active?.Character;
    internal static bool IsInactive(Type type) => Owners.TryGetValue(type, out var owner) && owner != _active;
    internal static bool OwnsModelId(ModelId id) => ModelIds.Contains(id);
    internal static CharacterRegistration? DefinitionFor(ModelId id) => Catalog.GetValueOrDefault(id)?.Definition;
    internal static CharacterModel? LoadedCharacter(ModelId id) => Catalog.GetValueOrDefault(id)?.Character;
    internal static void Seal() => _sealed = true;

    internal static ModelId Register(CharacterRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (_sealed)
            throw new InvalidOperationException("Register CharaLib characters in the native ModInitializer, before ModelDb.Init.");
        var role = registration.CharacterType;
        if (string.IsNullOrWhiteSpace(registration.Title) || role == null || !role.IsSubclassOf(typeof(CharacterModel)) ||
            registration.Models == null)
            throw new ArgumentException("A character type and a preview title are required.", nameof(registration));
        var types = registration.Models.Append(role).Distinct().ToArray();
        foreach (var type in types)
        {
            if (type == null || type.IsAbstract || type.ContainsGenericParameters || !type.IsSubclassOf(typeof(AbstractModel)) ||
                type.Assembly != role.Assembly || type.Assembly == typeof(ModelDb).Assembly ||
                type.GetConstructor(Type.EmptyTypes) == null ||
                (type != role && type.IsSubclassOf(typeof(CharacterModel))))
                throw new ArgumentException($"Invalid private model type {type}.", nameof(registration));
        }
        var ids = types.Select(ModelDb.GetId).ToArray();
        if (ids.Distinct().Count() != ids.Length || ids.Any(ModelIds.Contains) || types.Any(Owners.ContainsKey))
            throw new ArgumentException("Each role owns a distinct set of model types and IDs.", nameof(registration));

        var addedPools = (IDictionary)AccessTools.DeclaredField(typeof(ModHelper), "_moddedContentForPools").GetValue(null)!;
        foreach (DictionaryEntry pool in addedPools)
        {
            var added = (List<Type>?)AccessTools.DeclaredField(pool.Value!.GetType(), "modelsToAdd").GetValue(pool.Value);
            if (added != null && added.Any(type => types.Contains(type) && !types.Contains((Type)pool.Key)))
                throw new InvalidOperationException("Remove private CharaLib models from external pools before registering.");
        }
        var entry = new Entry(registration with { Models = Array.AsReadOnly(types) }, types);
        var roleId = ModelDb.GetId(role);
        Catalog.Add(roleId, entry);
        foreach (var type in types) Owners.Add(type, entry);
        ModelIds.UnionWith(ids);
        Log.Info($"[CharaLib] REGISTER {roleId}: {types.Length} private models");
        return roleId;
    }

    internal static void CheckPoolRegistration(Type pool, Type model)
    {
        if (Owners.TryGetValue(model, out var owner) &&
            (!Owners.TryGetValue(pool, out var poolOwner) || owner != poolOwner))
            throw new InvalidOperationException($"CharaLib model {model.Name} cannot be added to external pool {pool.Name}.");
    }

    internal static CharacterModel Activate(ModelId id)
    {
        if (RuntimeCards.NeedsRestart || RunManager.Instance.IsInProgress)
            throw new InvalidOperationException("请在单人选人界面载入角色。");
        if (!Catalog.TryGetValue(id, out var entry))
            throw new InvalidOperationException($"找不到角色 {id}。请确认已启用相应的角色模组。");
        if (entry == _active && entry.Character != null) return entry.Character;
        if (entry.Character == null)
        {
            RuntimeCards.ValidateModelTypes(entry.Types);
            var previous = _active;
            try
            {
                SetActive(entry);
                RuntimeCards.InjectModels(entry.Types);
                RegisterSceneConversions(entry.Types);
                var character = ModelDb.GetById<CharacterModel>(id);
                if (!character.IsPlayable)
                    throw new InvalidOperationException("这个模组没有提供可玩的角色。");
                entry.Definition.OnLoaded?.Invoke(character);
                _ = character.Title.GetFormattedText();
                ValidatePoolMembership(entry, character);
                entry.Character = character;
                if (entry.Definition.SynchronousRunPreload)
                    RuntimeCards.RequireSynchronousPreload(id.Entry);
                Log.Info($"[CharaLib] ACTIVATE {id}");
            }
            catch
            {
                RuntimeCards.RequireRestart();
                SetActive(previous);
                RuntimeCards.RemoveInjectedModels(entry.Types);
                throw;
            }
        }
        SetActive(entry);
        return entry.Character;
    }

    private static void ValidatePoolMembership(Entry entry, CharacterModel character)
    {
        var cardPool = character.CardPool;
        if (!ReferenceEquals(Owners.GetValueOrDefault(cardPool.GetType()), entry))
            throw new InvalidOperationException("角色必须使用自己注册的战斗卡池。");
        var relicPool = character.RelicPool;
        var potionPool = character.PotionPool;
        var exposed = ((IEnumerable<AbstractModel>)character.StartingDeck)
            .Concat(character.StartingRelics)
            .Concat(character.StartingPotions)
            .Append(relicPool)
            .Append(potionPool)
            .Concat(cardPool.AllCards)
            .Concat(relicPool.AllRelics)
            .Concat(potionPool.AllPotions);
        foreach (var model in exposed)
        {
            if (model == null)
                throw new InvalidOperationException("角色的初始内容或卡池包含空模型。");
            if (Owners.TryGetValue(model.GetType(), out var owner) && !ReferenceEquals(owner, entry))
                throw new InvalidOperationException($"角色的初始内容或卡池引用了其他角色的专属模型 {model.Id}。");
        }
        foreach (var type in entry.Types)
        {
            if (!type.IsSubclassOf(typeof(CardModel))) continue;
            var card = ModelDb.GetById<CardModel>(ModelDb.GetId(type));
            // Native transformation and shop rules read CardModel.Pool even when the card was drawn from a different pool.
            var pool = card.Pool;
            if (pool != null && ReferenceEquals(Owners.GetValueOrDefault(pool.GetType()), entry)) continue;
            var poolName = pool?.Id.ToString() ?? CharaStyle.Local("未指定", "none");
            throw new InvalidOperationException(CharaStyle.Local(
                $"私有卡 {card.Id} 的 Pool 指向 {poolName}。请将 Pool 指向同一角色注册项的私有卡池。借用其他卡池的外观请使用 VisualCardPool。",
                $"Private card {card.Id} declares Pool {poolName}. Use a pool owned by the same character registration. Use VisualCardPool to borrow another pool's appearance."));
        }
    }

    internal static void ClearSelection() => SetActive(null);

    internal static void RestoreActiveCharacter(CharacterModel? character)
    {
        if (character == null)
        {
            ClearSelection();
            return;
        }
        var entry = Catalog.GetValueOrDefault(character.Id);
        if (entry?.Character != character)
            throw new InvalidOperationException($"Could not restore the active CharaLib character {character.Id}.");
        SetActive(entry);
    }

    private static void RegisterSceneConversions(IEnumerable<Type> types)
    {
        // BaseLib registers these during startup for its native characters.
        var conversions = AccessTools.TypeByName("BaseLib.Abstracts.ISceneConversions");
        var register = conversions?.GetMethod("RegisterSceneConversions");
        if (register == null) return;
        foreach (var type in types.Where(conversions!.IsAssignableFrom))
            register.Invoke(ModelDb.GetById<AbstractModel>(ModelDb.GetId(type)), null);
    }

    private static void SetActive(Entry? entry)
    {
        if (_active == entry) return;
        _active = entry;
        RuntimeCards.ClearModelCaches();
    }
}
