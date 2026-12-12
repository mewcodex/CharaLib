using System.Text.Json;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace CharaLib;

/// <summary>Display data the album can read without constructing any gameplay models.</summary>
public sealed record CharacterPreview(int StartingHp, CharacterPreviewCard[] Cards)
{
    public string? Language { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public CharacterPreviewRelic? Relic { get; init; }
    public CharacterPreviewRelic[] AdditionalRelics { get; init; } = [];
}

public sealed record CharacterPreviewCard(string Id, string Title, string Description, string Cost,
    string Type, string Rarity, bool Starter = false, string? StarCost = null);

public sealed record CharacterPreviewRelic(string Title, string Description);

internal static partial class CharacterPreviewJson
{
    internal const int SizeLimit = 512 * 1024;
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\[img[^\]]*\].*?\[/img\]|\[/?[a-z][a-z0-9_-]*(?:=[^\]\r\n]*)?\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Markup();
    [GeneratedRegex(@"\[/?(?!img\b)[a-z][a-z0-9_-]*(?:=[^\]\r\n]*)?\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TextMarkup();
    [GeneratedRegex(@"(?<amount>-?[0-9]+)?(?<icon>\[img\]res://images/packed/sprite_fonts/[^\[\]\r\n]+_energy_icon\.png\[/img\])+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnergyIcons();
    [GeneratedRegex(@"(?<amount>-?[0-9]+)?(?<icon>\[img\]res://images/packed/sprite_fonts/star_icon\.png\[/img\])+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StarIcons();

    internal static CharacterPreview? Read(ReadOnlySpan<byte> json)
    {
        if (json.Length > SizeLimit) return null;
        try
        {
            var data = JsonSerializer.Deserialize<CharacterPreview>(json, Format);
            if (data is not { StartingHp: > 0 and <= 100000, Cards.Length: <= 1024 } ||
                data.Title?.Length > 256 || data.Description?.Length > 6000 || data.Language?.Length > 16 ||
                data.Relic is { } relic && (!Valid(relic.Title, 256) || !Valid(relic.Description, 3000)) ||
                data.AdditionalRelics is not { Length: <= 63 } ||
                data.AdditionalRelics.Length > 0 && data.Relic == null ||
                data.AdditionalRelics.Any(item => item == null || !Valid(item.Title, 256) || !Valid(item.Description, 3000)) ||
                data.Cards.Any(card => card == null || !Valid(card.Id, 240) || !Valid(card.Title, 256) ||
                    !Valid(card.Description, 3000) || !Valid(card.Cost, 32) ||
                    !Valid(card.Type, 40) || !Valid(card.Rarity, 40) || card.StarCost?.Length > 32) ||
                data.Cards.Select(card => card.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != data.Cards.Length)
                return null;
            return data;
        }
        catch (JsonException) { return null; }
    }

    private static bool Valid(string? value, int maximum) => value != null && value.Length <= maximum;

    internal static byte[] Write(CharacterPreview data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Format);
        if (Read(bytes) == null) throw new InvalidDataException("Invalid or oversized character preview.");
        return bytes;
    }

    internal static CharacterPreview Capture(CharacterModel character)
    {
        var starter = character.StartingDeck.Select(card => card.Id).ToHashSet();
        var cards = character.CardPool.AllCards.DistinctBy(card => card.Id)
            .Select(card => new CharacterPreviewCard(card.Id.Entry, card.Title,
                TextOrEmpty(() => card.ToMutable().GetDescriptionForPile(PileType.None)),
                card.EnergyCost.CostsX ? "X" : card.EnergyCost.Canonical >= 0 ? card.EnergyCost.Canonical.ToString() : "–",
                card.Type.ToString(), card.Rarity.ToString(), starter.Contains(card.Id),
                card.HasStarCostX ? "X" : card.CanonicalStarCost >= 0 ? card.CanonicalStarCost.ToString() : null)).ToArray();
        var relics = character.StartingRelics.Select(relic => new CharacterPreviewRelic(
            relic.Title.GetFormattedText(), TextOrEmpty(() => relic.DynamicDescription.GetFormattedText()))).ToArray();
        return new CharacterPreview(character.StartingHp, cards)
        {
            Language = LocManager.Instance.Language,
            Title = character.Title.GetFormattedText(),
            Description = TextOrEmpty(() => new LocString("characters", character.CharacterSelectDesc).GetFormattedText()),
            Relic = relics.FirstOrDefault(),
            AdditionalRelics = relics.Skip(1).ToArray()
        };
    }

    private static string TextOrEmpty(Func<string> read)
    {
        try
        {
            var plain = TextMarkup().Replace(read(), "");
            plain = EnergyIcons().Replace(plain, match =>
                Quantity(match, CharaStyle.Local("点能量", " energy")));
            plain = StarIcons().Replace(plain, match => Quantity(match, CharaStyle.Local("颗星", " stars")));
            return Markup().Replace(plain, "");
        }
        catch (Exception) { return ""; }
    }

    private static string Quantity(Match match, string unit) => (match.Groups["amount"].Success
        ? match.Groups["amount"].Value : match.Groups["icon"].Captures.Count.ToString()) + unit;
}
