using Godot;
using MegaCrit.Sts2.Core.Models;

namespace CharaLib;

/// <summary>Information the album can display before it constructs a character's models.</summary>
public sealed record CharacterRegistration(
    Type CharacterType,
    IReadOnlyCollection<Type> Models,
    string Title)
{
    public string? Description { get; init; }
    public string? Author { get; init; }
    public string? Version { get; init; }
    public CharacterPreview? Preview { get; init; }
    public Func<Texture2D?>? Cover { get; init; }
    public Action<Control>? Settings { get; init; }
    public Action<CharacterModel>? OnLoaded { get; init; }
    public bool SynchronousRunPreload { get; init; }
}

/// <summary>Character-only registration and read-only lookups for STS2 mods.</summary>
public static class CharaLibApi
{
    public const int ApiVersion = 3;
    private static readonly Dictionary<Type, Action<Control>> SettingsProviders = [];

    /// <summary>
    /// True on the thread running a PNG role card's mod initializer. A single-role provider can skip
    /// <see cref="Register"/> in this context because the PNG loader activates its models itself.
    /// </summary>
    public static bool IsLoadingRoleCard => RuntimeCards.IsLoadingRoleCard;

    /// <summary>Register during your ModInitializer. Models contains your character's private, concrete model types.</summary>
    public static ModelId Register(CharacterRegistration registration) => RegisteredCharacters.Register(registration);

    /// <summary>
    /// Adds a settings panel for a mod character without changing its model registration or card pools.
    /// The provider builds controls in the supplied container and owns its configuration persistence.
    /// </summary>
    public static void RegisterSettings(Type characterType, Action<Control> provider)
    {
        ArgumentNullException.ThrowIfNull(characterType);
        ArgumentNullException.ThrowIfNull(provider);
        if (characterType.IsAbstract || characterType.ContainsGenericParameters ||
            !characterType.IsSubclassOf(typeof(CharacterModel)) || characterType.Assembly == typeof(ModelDb).Assembly)
            throw new ArgumentException("A concrete mod character type is required.", nameof(characterType));
        if (!SettingsProviders.TryAdd(characterType, provider))
            throw new InvalidOperationException($"A settings provider is already registered for {characterType}.");
    }

    internal static Action<Control>? SettingsFor(Type characterType) => SettingsProviders.GetValueOrDefault(characterType);

    /// <summary>Get an independent snapshot of SDK registrations without constructing their models.</summary>
    public static IReadOnlyList<ModelId> RegisteredIds => RegisteredCharacters.Ids.ToArray();

    /// <summary>The currently selected CharaLib-exclusive character, if any.</summary>
    public static CharacterModel? SelectedCharacter => RegisteredCharacters.Active;

    public static bool IsSelected<TCharacter>() where TCharacter : CharacterModel =>
        SelectedCharacter is TCharacter;

    /// <summary>Export the album display data of an already available character for pack.py.</summary>
    public static byte[] ExportPreview(CharacterModel character) =>
        CharacterPreviewJson.Write(CharacterPreviewJson.Capture(character));

    /// <summary>Read the canonical cards of an available character. Querying does not activate an SDK character.</summary>
    public static IReadOnlyList<CardModel> GetCards<TCharacter>() where TCharacter : CharacterModel
    {
        if (RegisteredCharacters.IsInactive(typeof(TCharacter))) return [];
        return ModelDb.GetByIdOrNull<CharacterModel>(ModelDb.GetId<TCharacter>())?.CardPool.AllCards
            .DistinctBy(card => card.Id).ToArray() ?? [];
    }
}
