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
    public Func<Texture2D?>? Cover { get; init; }
    public Action<Control>? Settings { get; init; }
    public Action<CharacterModel>? OnLoaded { get; init; }
    public bool SynchronousRunPreload { get; init; }
}

/// <summary>Character-only registration and read-only lookups for STS2 mods.</summary>
public static class CharaLibApi
{
    public const int ApiVersion = 1;

    /// <summary>
    /// True on the thread running a PNG role card's mod initializer. A single-role provider can skip
    /// <see cref="Register"/> in this context because the PNG loader activates its models itself.
    /// </summary>
    public static bool IsLoadingRoleCard => RuntimeCards.IsLoadingRoleCard;

    /// <summary>Register during your ModInitializer. Models contains your character's private, concrete model types.</summary>
    public static ModelId Register(CharacterRegistration registration) => RegisteredCharacters.Register(registration);

    /// <summary>Get an independent snapshot of SDK registrations without constructing their models.</summary>
    public static IReadOnlyList<ModelId> RegisteredIds => RegisteredCharacters.Ids.ToArray();

    /// <summary>The currently selected CharaLib-exclusive character, if any.</summary>
    public static CharacterModel? SelectedCharacter => RegisteredCharacters.Active;

    public static bool IsSelected<TCharacter>() where TCharacter : CharacterModel =>
        SelectedCharacter is TCharacter;

    /// <summary>Read the canonical cards of an available character. Querying does not activate an SDK character.</summary>
    public static IReadOnlyList<CardModel> GetCards<TCharacter>() where TCharacter : CharacterModel
    {
        if (RegisteredCharacters.IsInactive(typeof(TCharacter))) return [];
        return ModelDb.GetByIdOrNull<CharacterModel>(ModelDb.GetId<TCharacter>())?.CardPool.AllCards
            .DistinctBy(card => card.Id).ToArray() ?? [];
    }
}
