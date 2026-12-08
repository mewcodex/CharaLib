using BaseLib.Abstracts;
using CharaLib;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Characters;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.PotionPools;
using MegaCrit.Sts2.Core.Models.RelicPools;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CharaLibFixture;

[ModInitializer(nameof(Initialize))]
public static class Fixture
{
    public static void Initialize()
    {
        CharaLibApi.Register(new CharacterRegistration(typeof(PrivateAmber),
            [typeof(AmberPool), typeof(AmberSkill)], "Amber")
        {
            Description = "Private pool A",
            Cover = () => ModelDb.Character<Ironclad>().CharacterSelectIcon,
            Settings = host => host.AddChild(new CheckButton { Name = "FixtureSetting", Text = "Amber setting" }),
            OnLoaded = character => AddNames(character, "Amber")
        });
        CharaLibApi.Register(new CharacterRegistration(typeof(PrivateJade),
            [typeof(JadePool), typeof(JadeSkill)], "Jade")
        {
            Description = "Private pool B",
            OnLoaded = character =>
            {
                PrivateJade.ActivationCount++;
                AddNames(character, "Jade");
            }
        });
#if CHARALIB_CATALOGUE_FIXTURE
        Type[] roles =
        [
            typeof(CatalogueRole01), typeof(CatalogueRole02), typeof(CatalogueRole03), typeof(CatalogueRole04),
            typeof(CatalogueRole05), typeof(CatalogueRole06), typeof(CatalogueRole07), typeof(CatalogueRole08),
            typeof(CatalogueRole09), typeof(CatalogueRole10), typeof(CatalogueRole11), typeof(CatalogueRole12),
            typeof(CatalogueRole13)
        ];
        for (var i = 0; i < roles.Length; i++)
        {
            var title = i switch
            {
                0 => "Scout",
                1 => "The Cartographer of the Spire",
                2 => "The Cartographer of the Forgotten Spire",
                _ => $"Catalogue role {i + 1:00}"
            };
            CharaLibApi.Register(new CharacterRegistration(roles[i], [], title));
        }
#endif
        try
        {
            ModHelper.AddModelToPool<ColorlessCardPool, AmberSkill>();
        }
        catch (InvalidOperationException error) when (error.Message.Contains("external pool"))
        {
            GD.Print("CHARALIB_CROSS_POOL_REGISTRATION_REJECTED");
            return;
        }
        throw new InvalidOperationException("The fixture card was allowed into the shared colorless pool.");
    }

    private static void AddNames(CharacterModel role, string name)
    {
        LocManager.Instance.GetTable("characters").MergeWith(new Dictionary<string, string>
        {
            [role.CharacterSelectTitle] = name,
            [role.CharacterSelectDesc] = "A CharaLib fixture.",
            [role.Id.Entry + ".titleObject"] = name,
            [role.Id.Entry + ".possessiveAdjective"] = "their",
            [role.Id.Entry + ".pronounObject"] = "them",
            [role.Id.Entry + ".pronounPossessive"] = "theirs",
            [role.Id.Entry + ".pronounSubject"] = "they"
        });
        foreach (var card in role.CardPool.AllCards.Where(card => card.GetType().Assembly == role.GetType().Assembly))
            LocManager.Instance.GetTable("cards").MergeWith(new Dictionary<string, string>
            {
                [card.Id.Entry + ".title"] = name + " skill",
                [card.Id.Entry + ".description"] = "Fixture card."
            });
    }
}

public abstract class PrivateRole<TPool, TCard> : PlaceholderCharacterModel
    where TPool : CardPoolModel where TCard : CardModel
{
    public override string PlaceholderID => "ironclad";
    public override CharacterGender Gender => CharacterGender.Neutral;
    public override Color NameColor => Colors.Goldenrod;
    public override int StartingHp => 80;
    public override int StartingGold => 99;
    public override CardPoolModel CardPool => ModelDb.CardPool<TPool>();
    public override PotionPoolModel PotionPool => ModelDb.PotionPool<IroncladPotionPool>();
    public override RelicPoolModel RelicPool => ModelDb.RelicPool<IroncladRelicPool>();
    public override IEnumerable<CardModel> StartingDeck => Enumerable.Repeat(ModelDb.Card<TCard>(), 8);
    public override IReadOnlyList<RelicModel> StartingRelics => [ModelDb.Relic<BurningBlood>()];
}

public sealed class PrivateAmber : PrivateRole<AmberPool, AmberSkill>;
public sealed class PrivateJade : PrivateRole<JadePool, JadeSkill>
{
    public static bool OmitStartingRelic { get; set; }
    public static int ActivationCount { get; internal set; }
    public override IReadOnlyList<RelicModel> StartingRelics => OmitStartingRelic ? [] : base.StartingRelics;
}

#if CHARALIB_CATALOGUE_FIXTURE
public abstract class CatalogueRole : PrivateRole<IroncladCardPool, StrikeIronclad>;
public sealed class CatalogueRole01 : CatalogueRole;
public sealed class CatalogueRole02 : CatalogueRole;
public sealed class CatalogueRole03 : CatalogueRole;
public sealed class CatalogueRole04 : CatalogueRole;
public sealed class CatalogueRole05 : CatalogueRole;
public sealed class CatalogueRole06 : CatalogueRole;
public sealed class CatalogueRole07 : CatalogueRole;
public sealed class CatalogueRole08 : CatalogueRole;
public sealed class CatalogueRole09 : CatalogueRole;
public sealed class CatalogueRole10 : CatalogueRole;
public sealed class CatalogueRole11 : CatalogueRole;
public sealed class CatalogueRole12 : CatalogueRole;
public sealed class CatalogueRole13 : CatalogueRole;
#endif

public abstract class PrivatePool<TCard> : CardPoolModel where TCard : CardModel
{
    public override string Title => Id.Entry;
    public override string EnergyColorName => "ironclad";
    public override string CardFrameMaterialPath => "card_frame_red";
    public override Color DeckEntryCardColor => Colors.Goldenrod;
    public override bool IsColorless => false;
    protected override CardModel[] GenerateAllCards() => [ModelDb.Card<TCard>()];
}

public sealed class AmberPool : PrivatePool<AmberSkill>
{
    protected override CardModel[] GenerateAllCards() =>
        [..base.GenerateAllCards(), ModelDb.CardPool<ColorlessCardPool>().AllCards.First()];
}
public sealed class JadePool : PrivatePool<JadeSkill>;

public abstract class PrivateSkill() : CardModel(1, CardType.Skill, CardRarity.Common, TargetType.Self)
{
    public override string PortraitPath => MissingPortraitPath;
}

public sealed class AmberSkill : PrivateSkill
{
    public override CardPoolModel VisualCardPool => ModelDb.CardPool<ColorlessCardPool>();
}
public sealed class JadeSkill : PrivateSkill
{
    public static bool UseSharedPool { get; set; }
    public override CardPoolModel Pool => UseSharedPool ? ModelDb.CardPool<ColorlessCardPool>() : base.Pool;
}
