using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Pooling;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using static CharaLib.CharaStyle;

namespace CharaLib;

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeSingleplayer))]
internal static class CharacterBookEntry
{
    private static void Postfix(NCharacterSelectScreen __instance) => CharacterBook.Attach(__instance);
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeMultiplayerAsHost))]
internal static class CharacterBookMultiplayerHostEntry
{
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        AlbumMultiplayer.Attach(__instance.Lobby);
        CharacterBook.Attach(__instance);
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.InitializeMultiplayerAsClient))]
internal static class CharacterBookMultiplayerClientEntry
{
    private static void Postfix(NCharacterSelectScreen __instance)
    {
        AlbumMultiplayer.Attach(__instance.Lobby);
        CharacterBook.Attach(__instance);
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuOpened))]
internal static class CharacterBookEntryOpen
{
    private static void Postfix(NCharacterSelectScreen __instance) => CharacterBook.Find(__instance)?.Synchronize();
}

[HarmonyPatch(typeof(NCharacterSelectScreen), "OnEmbarkPressed")]
internal static class CharacterBookEmbark
{
    private static bool Prefix(NCharacterSelectScreen __instance) =>
        CharacterBook.Find(__instance) is not { Visible: true } && !RuntimeCards.NeedsRestart;
}

[HarmonyPatch(typeof(NCharacterSelectScreen), "GetPreferredCharacterButton")]
internal static class CharacterBookPreferred
{
    private static bool Prepare() =>
        AccessTools.DeclaredMethod(typeof(NCharacterSelectScreen), "GetPreferredCharacterButton") != null;

    private static void Postfix(NCharacterSelectScreen __instance, ref NCharacterSelectButton? __result)
    {
        if (RuntimeCards.CardFor(__result?.Character) is { } card && RuntimeCards.IsHidden(card))
            __result = null;
        if (__result == null && CharacterBook.Find(__instance) is { } book)
            __result = book.PreferredNativeButton();
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.OnSubmenuClosed))]
internal static class CharacterBookEntryClose
{
    private static void Postfix(NCharacterSelectScreen __instance) => CharacterBook.Find(__instance)?.Dismiss();
}

[HarmonyPatch(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.SelectCharacter))]
internal static class CharacterBookSelection
{
    private static void Prefix(NCharacterSelectScreen __instance, NCharacterSelectButton charSelectButton)
    {
        if (CharacterBook.Find(__instance) != null &&
            (charSelectButton.IsRandom || charSelectButton.Character != RegisteredCharacters.Active))
            RegisteredCharacters.ClearSelection();
    }

    private static void Postfix(NCharacterSelectScreen __instance)
    {
        AlbumMultiplayer.ClearLocalChoice(__instance.Lobby);
        CharacterBook.Find(__instance)?.UpdateEntry();
    }
}

[HarmonyPatch(typeof(NCharacterSelectScreen), "InitialFocusedControl", MethodType.Getter)]
internal static class CharacterBookFocus
{
    private static void Postfix(NCharacterSelectScreen __instance, ref Control __result)
    {
        if (__result is NCharacterSelectButton { Visible: false } &&
            CharacterBook.Find(__instance) is { } book)
            __result = book.EntryButton;
    }
}

[HarmonyPatch(typeof(NGame), nameof(NGame._Input))]
internal static class CharacterBookKeys
{
    private static bool Prefix(NGame __instance, InputEvent inputEvent)
    {
        if (CharaDialog.RouteCancel(__instance, inputEvent))
        {
            __instance.GetViewport().SetInputAsHandled();
            return false;
        }
        if (__instance.MainMenu is not { } menu) return true;
        var book = menu.SubmenuStack?.Peek() is NCharacterSelectScreen screen ? CharacterBook.Find(screen) : null;
        var viewport = menu.GetViewport();
        var focus = viewport.GuiGetFocusOwner();
        book?.TrackFocusInput(inputEvent, focus);
        if ((book?.ContainsFocus(focus) == true || MainMenu.OwnsEntry(menu, focus)) &&
            CharaDialog.RouteConfirm(viewport, inputEvent))
            return false;
        if (book is not { Visible: true }) return true;
        if (!CharaDialog.HandleBack(inputEvent, book.Close)) return true;
        viewport.SetInputAsHandled();
        return false;
    }
}

internal sealed class CharacterBook : ColorRect
{
    private const float FoldedScale = .04f;
    private const float MotionSeconds = .4f;
    private const float OpacitySeconds = .3f;
    private const int CardColumns = 3;
    private const int ExpandedCardColumns = 6;
    private const int CardRows = 2;
    private const float SplitPanelBottom = 860f / 1080;
    private const float ExpandedPanelBottom = 904f / 1080;
    private const int CoverHeight = 298;
    private const int CoverRowGap = 22;
    private const int CardFocusOutset = 10;
    private const int PageGap = 20;
    private const float CoverAspect = 5f / 7f;
    private const int CachedCovers = ExpandedCardColumns * CardRows * 2;
    private static readonly System.Text.RegularExpressions.Regex DescriptionMarkup = new(
        @"\[/?(?:color(?:=[^\]\r\n]+)?|red|green|blue|gold|pink|orange|purple|yellow|white|gray|grey|cyan|cream|b|i|u)\]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly Color PanelFill = new(Background, .98f);
    private static readonly StyleBoxFlat CardFace = Plate(Background, Border, ControlRadius);
    private static readonly StyleBoxFlat CardHover = Plate(Colors.Transparent, Muted, ControlRadius + 3);
    private static readonly StyleBoxFlat CardSelection = Plate(Colors.Transparent, Ink, ControlRadius + 5, borderWidth: 2);
    private static readonly StyleBoxEmpty CardFocus = new();
    private static readonly Color CoverInk = new("111214");
    private static readonly Color CoverMuted = new("55575e");
    private static readonly Color CoverPaper = new("f3f2ee");
    private static readonly Color CoverAccent = new("c3a2e8");
    private static readonly SystemFont CoverSerif = new()
    {
        FontNames = ["Noto Serif SC", "Songti SC", "SimSun"], FontWeight = 900
    };
    private static readonly SystemFont CoverMono = new()
    {
        FontNames = ["IBM Plex Mono", "Consolas", "Noto Sans SC"], FontWeight = 500
    };
    private static readonly AccessTools.FieldRef<NCharacterSelectScreen, NCharacterSelectButton?> SelectedButton =
        AccessTools.FieldRefAccess<NCharacterSelectScreen, NCharacterSelectButton?>("_selectedButton");
    private static readonly AccessTools.FieldRef<NCharacterSelectScreen, PackedScene> ButtonScene =
        AccessTools.FieldRefAccess<NCharacterSelectScreen, PackedScene>("_charSelectButtonScene");

    private readonly NCharacterSelectScreen _screen;
    private readonly Button _entry;
    private readonly Button _handle;
    private readonly Label _handleTitle;
    private readonly BackBufferCopy _backBuffer;
    private readonly ShaderMaterial _backdrop;
    private readonly Control _panelMotion;
    private readonly HBoxContainer _columns;
    private readonly Button _import;
    private readonly Button _headerImport;
    private readonly Button _expandAlbum;
    private readonly Control _detailColumn;
    private readonly GridContainer _cards;
    private CharacterPreview? _coldPreview;
    private readonly Control _cardArea;
    private readonly HBoxContainer _browseBar;
    private readonly LineEdit _roleSearch;
    private readonly HBoxContainer _pages;
    private readonly Button _previousPage;
    private readonly Button _nextPage;
    private readonly Label _pageLabel;
    private readonly Label _status;
    private readonly Label _characterName;
    private readonly Label _characterInfo;
    private readonly Label _stats;
    private readonly Label _description;
    private readonly Label _relicName;
    private readonly Button _nextRelic;
    private int _relicIndex;
    private readonly MegaRichTextLabel _relicText;
    private readonly TextureRect _relicImage;
    private readonly Button _allCards;
    private readonly VBoxContainer _poolSection;
    private readonly HBoxContainer _preview;
    private readonly VBoxContainer _distribution;
    private readonly Button _select;
    private readonly Button _archive;
    private readonly HBoxContainer _pendingUpdate;
    private readonly Label _pendingVersion;
    private readonly CheckButton _showHidden;
    private readonly Label _emptyHint;
    private static readonly Shader CoverTopCorners = new()
    {
        Code = """
            shader_type canvas_item;
            varying vec2 local_position;
            void vertex() { local_position = VERTEX; }
            void fragment() {
                vec2 corner = max(vec2(36.0 - min(local_position.x, 750.0-local_position.x),
                    36.0-local_position.y), vec2(0.0));
                COLOR.a *= 1.0 - smoothstep(34.5, 36.0, length(corner));
            }
            """
    };
    private static readonly Shader CardArtShade = new()
    {
        Code = """
            shader_type canvas_item;
            void fragment() {
                vec2 p = UV * vec2(750.0, 870.0);
                float left = p.x < 150.0 ? mix(.84, .55, p.x / 150.0) :
                    .55 * (1.0 - clamp((p.x - 150.0) / 160.0, 0.0, 1.0));
                float top = .72 * (1.0 - clamp(p.y / 140.0, 0.0, 1.0));
                vec2 corner = max(vec2(36.0 - min(p.x, 750.0-p.x), 36.0-p.y), vec2(0.0));
                float mask = 1.0 - smoothstep(34.5, 36.0, length(corner));
                COLOR = vec4(7.0/255.0, 10.0/255.0, 18.0/255.0, mask * (1.0-(1.0-left)*(1.0-top)));
            }
            """
    };
    private static readonly Shader CardPaper = new()
    {
        Code = """
            shader_type canvas_item;
            void fragment() {
                vec2 p = UV * vec2(750.0, 172.0);
                vec2 corner = max(vec2(36.0 - min(p.x, 750.0-p.x), p.y - 136.0), vec2(0.0));
                COLOR = vec4(243.0/255.0, 242.0/255.0, 238.0/255.0,
                    1.0 - smoothstep(34.5, 36.0, length(corner)));
            }
            """
    };
    private readonly Dictionary<string, (string VersionKey, Texture2D Texture, long LastUsed)> _covers = new();
    private readonly Dictionary<string, Button> _tiles = new();
    private readonly Dictionary<Control, FocusModeEnum> _savedFocusModes = [];
    private readonly List<(TextureRect Native, TextureRect Preview, Texture2D? Original, Control? CoverMark)> _liveCovers = [];
    private RuntimeCards.AlbumCard? _current;
    private Control? _returnFocus;
    private bool _showCardFocus;
    private SceneTree? _liveArtworkTree;
    private Tween? _transition;
    private bool _opening;
    private bool _nativeFocusBlocked;
    private bool _catalogueExpanded;
    private int CatalogueColumns => _catalogueExpanded ? ExpandedCardColumns : CardColumns;
    private int CardsPerPage => CatalogueColumns * CardRows;
    private int _page;
    private long _coverUse;
    private float _panelProgress;
    private float _panelOpacity;
    private float _backdropProgress;
    private float _handleProgress = 1f;

    internal static CharacterBook? Find(NCharacterSelectScreen screen) =>
        screen.GetNodeOrNull<CharacterBook>("CharacterCardAlbum");
    internal Button EntryButton => _entry;
    internal bool IsOpen => _opening;

    internal static void Attach(NCharacterSelectScreen screen)
    {
        var book = Find(screen);
        if (book == null)
        {
            var container = screen.GetNode<Control>("CharSelectButtons/ButtonContainer");
            IncludeAlbumInRitsuStrip(container);
            var entry = Button(Local("▦\n卡册", "▦\nAlbum"), "OpenCharacterCardAlbum");
            entry.CustomMinimumSize = new Vector2(102, 145);
            entry.AddThemeStyleboxOverride("normal", Plate(Background, Border, ControlRadius));
            entry.TooltipText = Local("打开角色卡册", "Open character album");
            container.AddChild(entry);
            container.MoveChild(entry, Math.Max(0, container.GetChildCount() - 2));
            book = new CharacterBook(screen, entry);
            screen.AddChild(book);
            book.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            entry.Pressed += book.Open;
        }
        book.Synchronize();
    }

    private static void IncludeAlbumInRitsuStrip(Control container)
    {
        const string patchId = "chara-lib-ritsu-strip";
        var type = container.GetParent()?.GetType();
        if (type?.FullName != "STS2RitsuLib.Scaffolding.Characters.Patches.NCharacterButtonStripScroller") return;
        var method = AccessTools.DeclaredMethod(type, "MeasureContentWidth", [typeof(Control)]);
        if (method is not { IsStatic: true } || method.ReturnType != typeof(float) ||
            Harmony.GetPatchInfo(method)?.Owners.Contains(patchId) == true) return;
        new Harmony(patchId).Patch(method, postfix: new HarmonyMethod(typeof(CharacterBook), nameof(IncludeAlbumWidth)));
    }

    private static void IncludeAlbumWidth(Control __0, ref float __result)
    {
        if (__0.GetNodeOrNull<Button>("OpenCharacterCardAlbum") is not { Visible: true } entry ||
            !__0.GetChildren().OfType<NCharacterSelectButton>().Any(button => button.Visible)) return;
        var separation = __0.GetThemeConstant("separation");
        __result += Math.Max(entry.Size.X, entry.GetCombinedMinimumSize().X) + (separation > 0 ? separation : 16);
    }

    private CharacterBook(NCharacterSelectScreen screen, Button entry)
    {
        _screen = screen;
        _entry = entry;
        Name = "CharacterCardAlbum";
        Theme = CharaStyle.Theme;
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        GuiInput += OnBackdropInput;
        TreeExiting += StopLiveArtwork;
        ZIndex = 35;
        _backBuffer = new BackBufferCopy
        {
            Name = "CharacterCardAlbumBackdropCopy", CopyMode = BackBufferCopy.CopyModeEnum.Viewport,
            ZIndex = 34, Visible = false
        };
        screen.AddChild(_backBuffer);
        _backdrop = new ShaderMaterial
        {
            Shader = new Shader
            {
                Code = """
                    shader_type canvas_item;
                    render_mode unshaded;
                    uniform sampler2D screen_image : hint_screen_texture, filter_linear_mipmap;
                    uniform float reveal : hint_range(0, 1) = 0;
                    void fragment() {
                        vec3 scene = texture(screen_image, SCREEN_UV).rgb;
                        vec3 defocused = textureLod(screen_image, SCREEN_UV, 3.5).rgb * vec3(.61, .64, .70);
                        float nav = smoothstep(.79, .83, SCREEN_UV.y);
                        float edges = 1.0 - smoothstep(.075, .09, min(SCREEN_UV.x, 1.0 - SCREEN_UV.x));
                        float arrows = edges * smoothstep(.65, .68, SCREEN_UV.y) * (1.0 - smoothstep(.77, .80, SCREEN_UV.y));
                        defocused = mix(defocused, scene * .82, max(nav, arrows));
                        COLOR = vec4(mix(scene, defocused, reveal), 1.0);
                    }
                    """
            }
        };
        Material = _backdrop;
        (_handle, _handleTitle) = CreateHandle();
        _handleTitle.GetParent<Control>().Resized += UpdateEntry;
        screen.AddChild(_handle);
        _handle.Pressed += Open;

        _panelMotion = new Control
        {
            AnchorLeft = 176f / 1920, AnchorRight = 1744f / 1920, AnchorTop = 24f / 1080, AnchorBottom = SplitPanelBottom,
            MouseFilter = MouseFilterEnum.Ignore
        };
        AddChild(_panelMotion);
        _columns = new HBoxContainer { Name = "AlbumAnimatedColumns" };
        _columns.AddThemeConstantOverride("separation", 22);
        _panelMotion.AddChild(_columns);
        _panelMotion.Resized += LayoutMotion;
        Resized += LayoutMotion;
        var left = Column(_columns, 760, 32);
        var right = Column(_columns, 788, 34);
        _detailColumn = right.GetParent<MarginContainer>().GetParent<PanelContainer>();

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 12);
        left.AddChild(header);
        var title = Heading(Local("角色卡册", "Character album"), 44);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        header.AddChild(title);
        _status = Text("", SmallSize, Muted);
        _status.Name = "AlbumResultCount";
        header.AddChild(_status);
        _expandAlbum = Button(Local("全屏", "Expand"), "ExpandAlbumCatalogue");
        _expandAlbum.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        _expandAlbum.AddThemeFontSizeOverride("font_size", SmallSize);
        _expandAlbum.Pressed += () => SetCatalogueExpanded(!_catalogueExpanded);
        header.AddChild(_expandAlbum);
        _headerImport = Button(Local("＋ 导入 PNG", "+ Import PNG"), "ImportFromAlbumToolbar");
        _headerImport.TooltipText = Local("拖入原始 PNG，或点击选择文件", "Drop the original PNG here or click to browse");
        _headerImport.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        _headerImport.Pressed += OpenImportPicker;
        _import = Button(Local("+\n导入角色卡\n拖入 PNG", "+\nImport card\nChoose PNG"), "ImportFromAlbum");
        _import.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _import.TooltipText = _headerImport.TooltipText;
        _import.AddThemeStyleboxOverride("normal", Plate(Field, Border, ControlRadius, 4, 8));
        _import.Pressed += OpenImportPicker;
        _browseBar = new HBoxContainer { Visible = false };
        _browseBar.AddThemeConstantOverride("separation", 10);
        left.AddChild(_browseBar);
        _roleSearch = new LineEdit
        {
            Name = "SearchAlbumRoles", PlaceholderText = Local("搜索角色与模组", "Search characters and mods"),
            CustomMinimumSize = new Vector2(0, ControlHeight), ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _browseBar.AddChild(_roleSearch);
        _browseBar.AddChild(_headerImport);
        _cardArea = new Control
        {
            Name = "AlbumCards",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _roleSearch.TextChanged += _ =>
        {
            _page = 0;
            Refresh();
        };
        CharaDialog.OnSearchSubmit(_roleSearch, () => { if (_current != null) FocusCurrentTile(); });
        left.AddChild(_cardArea);
        _cards = new GridContainer { Name = "AlbumCardGrid", Columns = CardColumns };
        _cards.AddThemeConstantOverride("h_separation", 24);
        _cards.AddThemeConstantOverride("v_separation", CoverRowGap);
        _cardArea.AddChild(_cards);
        _cards.SetAnchorsAndOffsetsPreset(LayoutPreset.TopLeft);
        _cards.AddChild(_import);
        _emptyHint = Text(Local("卡册里还没有角色。导入一张 PNG，或启用带独立角色的模组。",
            "Your album is empty. Import a PNG or enable a character mod."), BodySize, Muted);
        _emptyHint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        left.AddChild(_emptyHint);
        left.MoveChild(_emptyHint, _cardArea.GetIndex());
        _pages = new HBoxContainer { Name = "AlbumPagination", Alignment = BoxContainer.AlignmentMode.Center, Visible = false };
        _pages.AddThemeConstantOverride("separation", 12);
        _previousPage = Button(Local("上一页", "Previous"), "PreviousAlbumPage");
        _previousPage.AddThemeFontSizeOverride("font_size", SmallSize);
        _previousPage.Pressed += () => MovePage(-1);
        _pages.AddChild(_previousPage);
        _pageLabel = Metadata("", SmallSize, Muted);
        _pageLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _pageLabel.CustomMinimumSize = new Vector2(76, 0);
        _pages.AddChild(_pageLabel);
        _nextPage = Button(Local("下一页", "Next"), "NextAlbumPage");
        _nextPage.AddThemeFontSizeOverride("font_size", SmallSize);
        _nextPage.Pressed += () => MovePage(1);
        _pages.AddChild(_nextPage);
        _cardArea.AddChild(_pages);
        _cardArea.Resized += FitAlbumCards;
        _pages.MinimumSizeChanged += FitAlbumCards;
        _showHidden = new CheckButton { Name = "ShowArchivedCards", Text = Local("已移出", "Archived"),
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd, Visible = false };
        _showHidden.Toggled += _ => Refresh();
        left.AddChild(_showHidden);

        var heading = new HBoxContainer();
        heading.AddThemeConstantOverride("separation", 10);
        right.AddChild(heading);
        _characterName = Heading("", 52);
        _characterName.Name = "AlbumCharacterTitle";
        _characterName.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _characterName.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _characterName.MaxLinesVisible = 3;
        _characterName.VerticalAlignment = VerticalAlignment.Center;
        _characterName.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _characterName.Resized += FitCharacterTitle;
        heading.AddChild(_characterName);
        var headingActions = new HBoxContainer
        {
            CustomMinimumSize = new Vector2(0, ControlHeight + 14),
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        headingActions.AddThemeConstantOverride("separation", 10);
        heading.AddChild(headingActions);
        var settings = Button(Local("⚙ 设置", "⚙ Settings"), "CharacterCardSettings");
        settings.CustomMinimumSize = new Vector2(110, ControlHeight);
        settings.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        settings.AddThemeFontSizeOverride("font_size", SmallSize);
        settings.TooltipText = Local("打开作者提供的角色设置", "Open settings provided by character authors");
        settings.Pressed += OpenSettings;
        headingActions.AddChild(settings);
        var close = Button("×", "CloseCharacterCardAlbum");
        close.CustomMinimumSize = new Vector2(ControlHeight, ControlHeight);
        close.AddThemeFontSizeOverride("font_size", SmallSize);
        close.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        close.TooltipText = Local("收起角色卡册", "Close character album");
        close.Pressed += Close;
        headingActions.AddChild(close);
        _stats = Metadata("", BodySize, Ink);
        right.AddChild(_stats);

        var detailsArea = new Control
        {
            Name = "AlbumDetails", SizeFlagsVertical = SizeFlags.ExpandFill, ClipContents = true,
            MouseFilter = MouseFilterEnum.Ignore
        };
        right.AddChild(detailsArea);
        var details = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        details.AddThemeConstantOverride("separation", 8);
        detailsArea.AddChild(details);
        details.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _description = Text("", BodySize, Ink);
        _description.Name = "AlbumCharacterDescription";
        _description.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _description.MaxLinesVisible = 2;
        _description.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        details.AddChild(_description);
        var relic = new HBoxContainer();
        relic.AddThemeConstantOverride("separation", 11);
        _relicImage = new TextureRect { CustomMinimumSize = new Vector2(56, 56),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
        relic.AddChild(_relicImage);
        var relicText = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _relicName = Text("", BodySize, Ink);
        _relicText = new MegaRichTextLabel
        {
            BbcodeEnabled = true, ScrollActive = false, AutoSizeEnabled = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(0, 57)
        };
        var nativeRelicText = _screen.GetNode<MegaRichTextLabel>("InfoPanel/VBoxContainer/Relic/Description");
        _relicText.AddThemeFontOverride("normal_font", nativeRelicText.GetThemeFont("normal_font"));
        _relicText.AddThemeFontSizeOverride("normal_font_size", 22);
        _relicText.AddThemeColorOverride("default_color", Ink);
        var relicHeading = new HBoxContainer();
        _relicName.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _relicName.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        relicHeading.AddChild(_relicName);
        _nextRelic = Button("", "NextStartingRelic");
        _nextRelic.TooltipText = Local("下一件初始遗物", "Next starting relic");
        _nextRelic.Pressed += () => ShowRelic(_relicIndex + 1);
        relicHeading.AddChild(_nextRelic);
        relicText.AddChild(relicHeading);
        relicText.AddChild(_relicText);
        relic.AddChild(relicText);
        details.AddChild(relic);

        _poolSection = new VBoxContainer();
        _poolSection.AddThemeConstantOverride("separation", 8);
        details.AddChild(_poolSection);
        var previewHeader = new HBoxContainer();
        var previewTitle = Text(Local("卡牌预览", "Card preview"), SmallSize, Muted);
        previewTitle.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        previewHeader.AddChild(previewTitle);
        _allCards = Button(Local("查看全部 ›", "View all ›"), "ViewAllRoleCards");
        _allCards.AddThemeFontSizeOverride("font_size", SmallSize);
        _allCards.Pressed += OpenCardList;
        previewHeader.AddChild(_allCards);
        _poolSection.AddChild(previewHeader);
        _preview = new HBoxContainer { Name = "NativeCardPreviews", CustomMinimumSize = new Vector2(0, 150) };
        _preview.AddThemeConstantOverride("separation", 5);
        _poolSection.AddChild(_preview);
        _poolSection.AddChild(Text(Local("卡池构成", "Pool composition"), SmallSize, Muted));
        _distribution = new VBoxContainer();
        _poolSection.AddChild(_distribution);
        void FitPreviewHeight()
        {
            if (!detailsArea.IsVisibleInTree() || !_poolSection.Visible || detailsArea.Size.Y <= 0) return;
            var otherHeight = details.GetCombinedMinimumSize().Y - _preview.CustomMinimumSize.Y;
            _preview.CustomMinimumSize = new Vector2(0, Math.Clamp(MathF.Floor(detailsArea.Size.Y - otherHeight), 0, 168));
        }
        detailsArea.Resized += FitPreviewHeight;
        details.MinimumSizeChanged += FitPreviewHeight;

        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 12);
        _characterInfo = Metadata("", SmallSize, Muted);
        _characterInfo.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        right.AddChild(_characterInfo);
        _pendingUpdate = new HBoxContainer { Visible = false };
        _pendingUpdate.AddThemeConstantOverride("separation", 12);
        _pendingVersion = Metadata("", SmallSize, Muted);
        _pendingVersion.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _pendingVersion.VerticalAlignment = VerticalAlignment.Center;
        _pendingVersion.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _pendingUpdate.AddChild(_pendingVersion);
        var cancelUpdate = Button(Local("取消更新", "Cancel update"), "CancelCharacterUpdate");
        cancelUpdate.Pressed += CancelUpdate;
        _pendingUpdate.AddChild(cancelUpdate);
        right.AddChild(_pendingUpdate);
        right.AddChild(footer);
        _select = CharaStyle.Button(Local("选用这张卡", "Select character"), "SelectAlbumCharacter", primary: true);
        _select.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _select.Pressed += Select;
        footer.AddChild(_select);
        _archive = Button(Local("移出卡册", "Archive card"), "ArchiveCharacterCard");
        _archive.Pressed += ToggleHidden;
        footer.AddChild(_archive);
    }

    internal void Open()
    {
        if (_opening) return;
        _opening = true;
        _current = AlbumMultiplayer.LocalChoice(_screen.Lobby) ?? RuntimeCards.CardFor(SelectedButton(_screen)?.Character);
        if (_current == null)
        {
            var preferred = GameCompatibility.PreferredCharacter;
            _current = RuntimeCards.Album.FirstOrDefault(card => card.Registration != null && card.ModelId == preferred);
        }
        _returnFocus = GetViewport().GuiGetFocusOwner() == _handle ? _handle : _entry;
        BlockNativeFocus();
        _backBuffer.Show();
        Show();
        _roleSearch.Text = "";
        _page = 0;
        Refresh(revealCurrent: true);
        FocusCurrentTile();
        if (_liveArtworkTree == null)
        {
            _liveArtworkTree = GetTree();
            _liveArtworkTree.ProcessFrame += RefreshLiveArtwork;
        }
        Animate(open: true);
    }

    internal void Close()
    {
        if (!_opening) return;
        if (_catalogueExpanded)
        {
            SetCatalogueExpanded(false);
            return;
        }
        _opening = false;
        Animate(open: false);
    }

    internal void Dismiss()
    {
        _opening = false;
        SetCatalogueExpanded(false);
        _transition?.Kill();
        _transition = null;
        ApplyMotion(0, 0, 0, 1);
        Hide();
        _backBuffer.Hide();
        ClearPreviews(_preview);
        ClearTiles();
        _covers.Clear();
        _coverUse = 0;
        StopLiveArtwork();
        ReleaseNativeFocus();
    }

    private void BlockNativeFocus()
    {
        if (_nativeFocusBlocked) return;
        _nativeFocusBlocked = true;
        foreach (var control in _screen.FindChildren("*", "Control", owned: false).OfType<Control>())
        {
            if (control == this || IsAncestorOf(control) || control.FocusMode == FocusModeEnum.None) continue;
            _savedFocusModes.Add(control, control.FocusMode);
            control.FocusMode = FocusModeEnum.None;
        }
        NHotkeyManager.Instance?.AddBlockingScreen(this);
    }

    private void ReleaseNativeFocus()
    {
        if (!_nativeFocusBlocked) return;
        _nativeFocusBlocked = false;
        NHotkeyManager.Instance?.RemoveBlockingScreen(this);
        foreach (var (control, mode) in _savedFocusModes)
            if (IsInstanceValid(control)) control.FocusMode = mode;
        _savedFocusModes.Clear();
        CharaStyle.Focus(_returnFocus);
        _returnFocus = null;
    }

    private void FocusCurrentTile()
    {
        var tile = _current == null ? null : _tiles.GetValueOrDefault(_current.Id);
        CharaStyle.Focus(tile ?? (_browseBar.Visible ? _headerImport : _import));
    }

    private static void OpenImportPicker()
    {
        if (NGame.Instance?.MainMenu is { } menu) MainMenu.OpenPicker(menu);
    }

    internal bool ContainsFocus(Control? focused) =>
        focused == _entry || focused == _handle || (Visible && focused != null && IsAncestorOf(focused));

    internal void TrackFocusInput(InputEvent inputEvent, Control? focused)
    {
        var show = inputEvent switch
        {
            InputEventMouseButton { Pressed: true } => false,
            InputEventMouseMotion motion when motion.Relative.LengthSquared() >= 4 => false,
            InputEventKey { Pressed: true } or InputEventJoypadButton { Pressed: true } or InputEventAction { Pressed: true } => true,
            InputEventJoypadMotion stick when Math.Abs(stick.AxisValue) > .5f => true,
            _ => _showCardFocus
        };
        if (show == _showCardFocus) return;
        _showCardFocus = show;
        if (focused?.GetParent() == _cards) focused.QueueRedraw();
    }

    private void OnBackdropInput(InputEvent inputEvent)
    {
        if (inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } ||
            !_opening || _columns.GetGlobalRect().HasPoint(GetGlobalMousePosition())) return;
        AcceptEvent();
        Close();
    }

    private void StopLiveArtwork()
    {
        if (IsInstanceValid(_liveArtworkTree)) _liveArtworkTree!.ProcessFrame -= RefreshLiveArtwork;
        _liveArtworkTree = null;
    }

    private void RefreshLiveArtwork()
    {
        if (!Visible) return;
        // A mod can replace its native button portrait after rendering its first scene.
        foreach (var (native, preview, original, coverMark) in _liveCovers)
        {
            if (!IsInstanceValid(native)) continue;
            var texture = native.Texture ?? original;
            if (preview.Texture == texture || preview.Texture is AtlasTexture crop && crop.Atlas == texture) continue;
            SetPortrait(preview, texture);
            if (coverMark != null) coverMark.Visible = texture == null;
        }
    }

    internal void UpdateEntry()
    {
        var selected = AlbumMultiplayer.LocalChoice(_screen.Lobby) ?? RuntimeCards.CardFor(SelectedButton(_screen)?.Character);
        var roleName = selected == null ? null : SafeTitle(selected);
        _entry.TooltipText = roleName == null ? Local("打开角色卡册", "Open character album") :
            Local($"角色卡册 · {roleName}", $"Character album · {roleName}");
        _handle.Visible = selected != null;
        _handle.TooltipText = roleName == null ? "" : Local($"更换角色卡 · {roleName}", $"Switch character · {roleName}");
        _handleTitle.Text = roleName == null ? "" : VerticalTitle(roleName, 9);
        var titleHeight = _handleTitle.GetParent<Control>().Size.Y;
        var visibleLines = Math.Clamp((int)titleHeight / Math.Max(1, _handleTitle.GetLineHeight()), 1, 9);
        _handleTitle.MaxLinesVisible = visibleLines;
        if (roleName != null && visibleLines < 9)
            _handleTitle.Text = VerticalTitle(roleName, visibleLines);
    }

    private void Animate(bool open)
    {
        _transition?.Kill();
        var target = open ? 1f : 0f;
        var start = (_panelProgress, _panelOpacity, _backdropProgress, _handleProgress);
        _handle.Disabled = true;
        _transition = CreateTween().SetTrans(Tween.TransitionType.Linear);
        _transition.TweenMethod(Callable.From<float>(time =>
        {
            var travel = Bezier(time / MotionSeconds, .4f, 0, .2f, 1);
            var fade = Bezier(time / OpacitySeconds, .25f, .1f, .25f, 1);
            var backdrop = Bezier(time / MotionSeconds, .25f, .1f, .25f, 1);
            ApplyMotion(Mathf.Lerp(start._panelProgress, target, travel),
                Mathf.Lerp(start._panelOpacity, target, fade),
                Mathf.Lerp(start._backdropProgress, target, backdrop),
                Mathf.Lerp(start._handleProgress, 1 - target, travel));
        }), 0f, MotionSeconds, MotionSeconds);
        _transition.TweenCallback(Callable.From(() =>
        {
            _transition = null;
            if (open)
                _handle.Hide();
            else
                Dismiss();
        }));
    }

    private void ApplyMotion(float panel, float opacity, float backdrop, float handle)
    {
        _panelProgress = panel;
        _panelOpacity = opacity;
        _backdropProgress = backdrop;
        _handleProgress = handle;
        _backdrop.SetShaderParameter("reveal", backdrop);
        LayoutMotion();
    }

    private void LayoutMotion()
    {
        _columns.Size = _panelMotion.Size;
        _columns.PivotOffset = new Vector2(0, _columns.Size.Y * .5f);
        _columns.Scale = new Vector2(Mathf.Lerp(FoldedScale, 1, _panelProgress), 1);
        _columns.Position = new Vector2(-(1 - _panelProgress) * _panelMotion.Position.X, 0);
        _columns.Modulate = new Color(1, 1, 1, _panelOpacity);
        _handle.Position = new Vector2(-85.8f * (1 - _handleProgress), 150);
        _handle.Disabled = Visible && (_opening || _panelProgress > 0);
    }

    private static float Bezier(float fraction, float x1, float y1, float x2, float y2)
    {
        if (fraction <= 0) return 0;
        if (fraction >= 1) return 1;
        static float Sample(float t, float p1, float p2)
        {
            var inverse = 1 - t;
            return (3 * inverse * inverse * p1 + 3 * inverse * t * p2 + t * t) * t;
        }
        float min = 0, max = 1;
        for (var step = 0; step < 14; step++)
        {
            var t = (min + max) * .5f;
            if (Sample(t, x1, x2) < fraction) min = t;
            else max = t;
        }
        return Sample((min + max) * .5f, y1, y2);
    }

    private static (Button Handle, Label Title) CreateHandle()
    {
        var handle = Button("", "CharacterCardAlbumHandle");
        handle.Visible = false;
        handle.ZIndex = 36;
        handle.CustomMinimumSize = new Vector2(78, 520);
        handle.Position = new Vector2(0, 150);
        var plate = Plate(PanelFill, Border, 14);
        plate.CornerRadiusTopLeft = 0;
        plate.CornerRadiusBottomLeft = 0;
        plate.BorderWidthLeft = 0;
        handle.AddThemeStyleboxOverride("normal", plate);
        handle.AddThemeStyleboxOverride("hover", plate);
        handle.AddThemeStyleboxOverride("pressed", plate);
        handle.AddThemeStyleboxOverride("disabled", plate);

        var contents = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        contents.AddThemeConstantOverride("separation", 14);
        handle.AddChild(contents);
        contents.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        contents.OffsetTop = 24;
        contents.OffsetBottom = -20;

        var titleArea = new Control { SizeFlagsVertical = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        contents.AddChild(titleArea);
        var title = Heading("", 30);
        title.Name = "FoldedRoleTitle";
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.VerticalAlignment = VerticalAlignment.Top;
        title.MouseFilter = MouseFilterEnum.Ignore;
        title.AddThemeConstantOverride("line_spacing", 0);
        titleArea.AddChild(title);
        title.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var caption = Text(Local("角\n色\n卡\n册", "Album"), SmallSize, Ink);
        caption.Name = "FoldedAlbumLabel";
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        caption.MouseFilter = MouseFilterEnum.Ignore;
        contents.AddChild(caption);
        var arrow = Text("›", 31, CoverInk);
        arrow.HorizontalAlignment = HorizontalAlignment.Center;
        arrow.MouseFilter = MouseFilterEnum.Ignore;
        var badge = new PanelContainer
        {
            Name = "FoldedAlbumArrow", CustomMinimumSize = new Vector2(42, 42),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter, MouseFilter = MouseFilterEnum.Ignore
        };
        badge.AddThemeStyleboxOverride("panel", Plate(Ink, Ink, 21));
        badge.AddChild(arrow);
        contents.AddChild(badge);
        return (handle, title);
    }

    private static string VerticalTitle(string text, int maxChars)
    {
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        var visible = new List<string>();
        while (visible.Count < maxChars && elements.MoveNext()) visible.Add(elements.GetTextElement());
        if (elements.MoveNext()) visible[^1] = "…";
        return string.Join("\n", visible);
    }

    internal void Synchronize(CharacterModel? added = null)
    {
        var container = _screen.GetNode<Control>("CharSelectButtons/ButtonContainer");
        var native = container.GetChildren().OfType<NCharacterSelectButton>().ToList();
        if (added != null && native.All(child => child.Character != added))
        {
            var button = ButtonScene(_screen).Instantiate<NCharacterSelectButton>();
            container.AddChild(button);
            try { button.Init(added, _screen); }
            catch
            {
                container.RemoveChild(button);
                button.QueueFree();
                throw;
            }
            native.Add(button);
        }
        foreach (var button in native.Where(button => RuntimeCards.CardFor(button.Character) != null))
        {
            button.Hide();
            button.FocusMode = FocusModeEnum.None;
        }
        var navigation = container.GetChildren().OfType<Control>().Where(button => button.Visible).ToArray();
        for (var i = 0; i < navigation.Length; i++)
        {
            navigation[i].FocusNeighborLeft = navigation[(i + navigation.Length - 1) % navigation.Length].GetPath();
            navigation[i].FocusNeighborRight = navigation[(i + 1) % navigation.Length].GetPath();
        }
        if (RuntimeCards.CardFor(SelectedButton(_screen)?.Character) is { } selected && RuntimeCards.IsHidden(selected))
            native.FirstOrDefault(button => button.Visible && !button.IsLocked)?.Select();
        if (added != null)
        {
            _current = RuntimeCards.CardFor(added);
            _roleSearch.Text = "";
        }
        UpdateEntry();
        if (Visible) Refresh(revealCurrent: added != null);
    }

    internal void ShowCollected(RuntimeCards.AlbumCard card)
    {
        _roleSearch.Text = "";
        _current = card;
        Refresh(revealCurrent: true);
        FocusCurrentTile();
    }

    private NCharacterSelectButton? NativeButton(CharacterModel? character) =>
        character == null ? null : _screen.GetNode("CharSelectButtons/ButtonContainer").GetChildren()
            .OfType<NCharacterSelectButton>().FirstOrDefault(button => button.Character == character);

    internal NCharacterSelectButton? PreferredNativeButton()
    {
        var preferred = GameCompatibility.PreferredCharacter;
        var role = RuntimeCards.Album.FirstOrDefault(card => card.ModelId == preferred &&
            card.Registration == null && !RuntimeCards.IsHidden(card))?.Character;
        return NativeButton(role) is { IsLocked: false } button ? button : null;
    }

    private void MovePage(int direction)
    {
        _page += direction;
        Refresh();
        if ((_page == 0 && direction < 0) || (_nextPage.Disabled && direction > 0))
            FocusCurrentTile();
    }

    private void SetCatalogueExpanded(bool expand)
    {
        if (_catalogueExpanded == expand) return;
        var firstCard = _page * CardsPerPage;
        _catalogueExpanded = expand;
        _page = firstCard / CardsPerPage;
        _panelMotion.SetAnchor(Side.Bottom, expand ? ExpandedPanelBottom : SplitPanelBottom, true);
        _detailColumn.Visible = !expand;
        _expandAlbum.Text = expand ? Local("返回详情", "Show details") : Local("全屏", "Expand");
        if (_opening) Refresh(revealCurrent: true);
    }

    private void Refresh(bool revealCurrent = false)
    {
        var wasFocused = GetViewport().GuiGetFocusOwner() is { } focused && _cards.IsAncestorOf(focused);
        ClearTiles();
        var catalogue = RuntimeCards.Album.ToArray();
        var visible = catalogue.Where(card => _showHidden.ButtonPressed || !RuntimeCards.IsHidden(card)).ToArray();
        var query = _roleSearch.Text.Trim();
        var matches = string.IsNullOrEmpty(query) ? visible : visible.Where(card =>
            card.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            SafeTitle(card).Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            card.Source.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        var pages = Math.Max(1, (matches.Length + CardsPerPage - 1) / CardsPerPage);
        if (revealCurrent && Array.FindIndex(matches, card => card.Id == _current?.Id) is >= 0 and var index)
            _page = index / CardsPerPage;
        _page = Math.Clamp(_page, 0, pages - 1);
        _browseBar.Visible = visible.Length >= 3 || query.Length != 0;
        _pages.Visible = pages > 1;
        _pageLabel.Text = $"{_page + 1} / {pages}";
        _previousPage.Disabled = _page == 0;
        _nextPage.Disabled = _page == pages - 1;
        var cards = matches.Skip(_page * CardsPerPage).Take(CardsPerPage).ToArray();
        _current = cards.FirstOrDefault(card => card.Id == _current?.Id) ?? cards.FirstOrDefault();
        _status.Text = query.Length == 0
            ? Local($"{visible.Length} 张角色卡", visible.Length == 1 ? "1 card" : $"{visible.Length} cards")
            : $"{matches.Length} / {visible.Length}";
        _status.TooltipText = query.Length == 0 ? "" : Local("匹配角色数 / 当前卡册总数", "Matching roles / all visible roles");
        _showHidden.Visible = catalogue.Any(RuntimeCards.IsHidden);
        _emptyHint.Visible = cards.Length == 0;
        _emptyHint.Text = query.Length == 0
            ? Local("卡册里还没有角色。导入一张 PNG，或启用带独立角色的模组。",
                "Your album is empty. Import a PNG or enable a character mod.")
            : Local("没有找到匹配的角色。", "No characters match your search.");
        // Keep decoded PNGs when a filter or page hides them. Authored textures only stay cached on the current page.
        var currentKeys = cards.Concat(catalogue.Where(card => card.CoverDigest != null))
            .DistinctBy(card => card.Id).ToDictionary(card => card.Id, CoverVersion);
        foreach (var (id, cover) in _covers.ToArray())
            if (!currentKeys.TryGetValue(id, out var version) || version != cover.VersionKey)
                _covers.Remove(id);

        foreach (var card in cards)
        {
            var tile = Button("", "AlbumCard_" + card.Id);
            tile.CustomMinimumSize = new Vector2(112, CoverHeight);
            tile.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            foreach (var state in new[] { "normal", "hover", "pressed", "hover_pressed", "disabled" })
                tile.AddThemeStyleboxOverride(state, CardFace);
            tile.AddThemeStyleboxOverride("focus", CardFocus);
            tile.Draw += () => DrawTileState(tile, card.Id == _current?.Id);
            tile.MouseEntered += tile.QueueRedraw;
            tile.MouseExited += tile.QueueRedraw;
            tile.FocusEntered += tile.QueueRedraw;
            tile.FocusExited += tile.QueueRedraw;
            tile.TooltipText = SafeTitle(card);
            tile.Pressed += () =>
            {
                _current = card;
                if (_catalogueExpanded)
                {
                    SetCatalogueExpanded(false);
                    FocusCurrentTile();
                }
                else UpdateSelection();
            };
            _cards.AddChild(tile);
            _tiles[card.Id] = tile;
            try { RenderCover(tile, card); }
            catch (Exception error)
            {
                Log.Warn($"[CharaLib] Cover for {card.Id}: {error}");
                ClearChildren(tile);
                var fallback = Text(SafeTitle(card), BodySize, Ink);
                fallback.HorizontalAlignment = HorizontalAlignment.Center;
                fallback.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
                AddCoverLayer(tile, fallback);
            }
            if (card.Character != null && SelectedButton(_screen)?.Character == card.Character)
            {
                var badge = Text(Local("使用中", "In use"), 16, Ink);
                badge.HorizontalAlignment = HorizontalAlignment.Center;
                badge.MouseFilter = MouseFilterEnum.Ignore;
                var tag = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
                tag.AddThemeStyleboxOverride("panel", Plate(PanelFill, Border, 8, 6, 1));
                tile.AddChild(tag);
                tag.AddChild(badge);
                tag.SetAnchorsAndOffsetsPreset(LayoutPreset.TopRight);
                tag.OffsetLeft = -94;
                tag.OffsetRight = -9;
                tag.OffsetTop = 27;
                tag.OffsetBottom = 50;
            }
        }
        var columns = CatalogueColumns;
        _cards.Columns = cards.Length == 0 ? 1 : columns;
        _import.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _import.Visible = !_browseBar.Visible;
        _cards.MoveChild(_import, -1);
        var visibleSlots = cards.Length + (_import.Visible ? 1 : 0);
        var emptySlots = (columns - visibleSlots % columns) % columns;
        for (var i = 0; i < emptySlots && cards.Length > 0; i++)
        {
            var placeholder = new Panel { CustomMinimumSize = new Vector2(112, CoverHeight),
                SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            placeholder.AddThemeStyleboxOverride("panel", Plate(Colors.Transparent, Colors.Transparent, ControlRadius));
            _cards.AddChild(placeholder);
        }
        LinkCardFocus();
        FitAlbumCards();
        UpdateSelection();
        if (wasFocused && _opening) FocusCurrentTile();
    }

    private void LinkCardFocus()
    {
        var tiles = _cards.GetChildren().OfType<Button>().Where(tile => tile.Visible).ToArray();
        using var automatic = new NodePath("");
        var columns = _cards.Columns;
        for (var index = 0; index < tiles.Length; index++)
        {
            var tile = tiles[index];
            var column = index % columns;
            tile.FocusNeighborLeft = column > 0 ? tile.GetPathTo(tiles[index - 1]) : automatic;
            tile.FocusNeighborRight = column < columns - 1 && index + 1 < tiles.Length
                ? tile.GetPathTo(tiles[index + 1]) : automatic;
            tile.FocusNeighborTop = index >= columns ? tile.GetPathTo(tiles[index - columns]) : automatic;
            tile.FocusNeighborBottom = index + columns < tiles.Length
                ? tile.GetPathTo(tiles[index + columns]) : automatic;
        }
    }

    private void FitAlbumCards()
    {
        var tiles = _cards.GetChildren().OfType<Control>().Where(tile => tile.Visible).ToArray();
        if (tiles.Length == 0 || _cardArea.Size.Y <= 0) return;
        var rows = (tiles.Length + _cards.Columns - 1) / _cards.Columns;
        var pageRows = _pages.Visible ? CardsPerPage / _cards.Columns : rows;
        var columnGap = _cardArea.Size.X < 640 ? 21 : 24;
        if (_cards.GetThemeConstant("h_separation") != columnGap)
            _cards.AddThemeConstantOverride("h_separation", columnGap);
        var gaps = (_cards.Columns - 1) * columnGap;
        var rowGaps = (pageRows - 1) * CoverRowGap;
        var pageSize = _pages.Visible ? _pages.GetCombinedMinimumSize() : Vector2.Zero;
        var pageSpace = _pages.Visible ? pageSize.Y + PageGap : 0;
        var availableWidth = Math.Max(1, (_cardArea.Size.X - gaps - 2 * CardFocusOutset) / _cards.Columns);
        var availableHeight = Math.Max(1, (_cardArea.Size.Y - rowGaps - pageSpace - 2 * CardFocusOutset) / pageRows);
        var limit = _tiles.Count == 0 ? 176f : _catalogueExpanded ? 344 : CoverHeight;
        var height = MathF.Floor(Math.Min(availableHeight, Math.Min(availableWidth / CoverAspect, limit)));
        var width = _tiles.Count == 0 ? availableWidth : height * CoverAspect;
        foreach (var tile in tiles)
            tile.CustomMinimumSize = new Vector2(width, height);
        var gridHeight = rows * height + (rows - 1) * CoverRowGap;
        var pageGridHeight = pageRows * height + rowGaps;
        var gridWidth = _cards.Columns * width + gaps;
        var freeSpace = _cardArea.Size.Y - pageGridHeight - pageSpace - 2 * CardFocusOutset;
        var top = CardFocusOutset + MathF.Floor(Math.Max(0, freeSpace) * (_tiles.Count == 0 ? 0 : .46f));
        _cards.Position = new Vector2((_cardArea.Size.X - gridWidth) / 2, top);
        _cards.Size = new Vector2(gridWidth, gridHeight);
        if (!_pages.Visible) return;
        _pages.Size = pageSize;
        _pages.Position = new Vector2((_cardArea.Size.X - pageSize.X) / 2, top + pageGridHeight + PageGap);
    }

    private void DrawTileState(Button tile, bool selected)
    {
        var bounds = new Rect2(Vector2.Zero, tile.Size);
        if (selected) tile.DrawStyleBox(CardSelection, bounds.Grow(5));
        else if (tile.IsHovered()) tile.DrawStyleBox(CardHover, bounds.Grow(3));
        if (!_showCardFocus || !tile.HasFocus()) return;
        var focus = bounds.Grow(selected ? CardFocusOutset - 1 : 5);
        var topRight = new Vector2(focus.End.X, focus.Position.Y);
        var bottomLeft = new Vector2(focus.Position.X, focus.End.Y);
        tile.DrawDashedLine(focus.Position, topRight, Ink, 2, 5);
        tile.DrawDashedLine(topRight, focus.End, Ink, 2, 5);
        tile.DrawDashedLine(focus.End, bottomLeft, Ink, 2, 5);
        tile.DrawDashedLine(bottomLeft, focus.Position, Ink, 2, 5);
    }

    private void ClearTiles()
    {
        _liveCovers.Clear();
        _tiles.Clear();
        foreach (var child in _cards.GetChildren())
        {
            if (child == _import) continue;
            _cards.RemoveChild(child);
            child.QueueFree();
        }
    }

    private static string SafeTitle(RuntimeCards.AlbumCard card)
    {
        try { return card.Title; }
        catch (Exception error)
        {
            Log.Warn($"[CharaLib] Title for {card.Id}: {error}");
            return card.Source;
        }
    }

    private static string CoverVersion(RuntimeCards.AlbumCard card) =>
        card.CoverDigest ?? card.Id + (card.Character == null ? "/preview" : "/loaded");

    private Texture2D? GetCover(RuntimeCards.AlbumCard card)
    {
        var key = CoverVersion(card);
        var image = _covers.TryGetValue(card.Id, out var cached) && cached.VersionKey == key && IsInstanceValid(cached.Texture)
            ? cached.Texture : RuntimeCards.Cover(card);
        if (image == null) return null;
        if (_covers.Count >= CachedCovers && !_covers.ContainsKey(card.Id))
            _covers.Remove(_covers.MinBy(entry => entry.Value.LastUsed).Key);
        _covers[card.Id] = (key, image, ++_coverUse);
        return image;
    }

    private void RenderCover(Button tile, RuntimeCards.AlbumCard card)
    {
        var image = GetCover(card);
        var useDefault = image == null || card.CoverDigest == null && card.Registration?.Cover == null;
        var art = new Control { MouseFilter = MouseFilterEnum.Ignore, ClipContents = true };
        tile.AddChild(art);
        art.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var inset = useDefault ? 2 : 6;
        art.OffsetLeft = inset;
        art.OffsetRight = -inset;
        art.OffsetTop = inset;
        art.OffsetBottom = -inset;
        if (useDefault)
        {
            RenderDefaultCover(art, card, image);
            return;
        }
        var cover = new TextureRect
        {
            Texture = image, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, MouseFilter = MouseFilterEnum.Ignore
        };
        art.AddChild(cover);
        cover.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        if (image == null)
        {
            var caption = Text(SafeTitle(card), BodySize, Ink);
            caption.MouseFilter = MouseFilterEnum.Ignore;
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            art.AddChild(caption);
            caption.SetAnchorsAndOffsetsPreset(LayoutPreset.Center);
        }
    }

    private void RenderDefaultCover(Control art, RuntimeCards.AlbumCard card, Texture2D? image)
    {
        var role = card.Character;
        var title = SafeTitle(card);
        var accent = (role?.NameColor ?? CoverAccent).Lerp(CoverAccent, .66f);
        // Keep the A artboard's coordinates and scale its artwork and typography together.
        var canvas = new Control { Name = "DefaultCoverCanvas", Size = new Vector2(750, 1050),
            MouseFilter = MouseFilterEnum.Ignore };
        art.AddChild(canvas);
        void FitCanvas()
        {
            var scale = Math.Min(art.Size.X / canvas.Size.X, art.Size.Y / canvas.Size.Y);
            canvas.Scale = Vector2.One * Math.Max(.001f, scale);
            canvas.Position = (art.Size - canvas.Size * scale) / 2;
        }
        art.Resized += FitCanvas;
        FitCanvas();

        PlaceCoverNode(canvas, new ColorRect
        {
            Color = new Color("0a0d14"), Material = new ShaderMaterial { Shader = CoverTopCorners }
        }, 0, 0, 750, 870);
        var portrait = new TextureRect
        {
            Name = "DefaultPortrait", ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            Material = new ShaderMaterial { Shader = CoverTopCorners }
        };
        PlaceCoverNode(canvas, portrait, 0, 0, 750, 870);
        var native = NativeButton(role)?.GetNodeOrNull<TextureRect>("%Icon");
        SetPortrait(portrait, native?.Texture ?? image);
        var coverMark = image == null ? AddCoverMark(canvas, title, accent) : null;
        if (coverMark != null) coverMark.Visible = portrait.Texture == null;
        if (native != null) _liveCovers.Add((native, portrait, image, coverMark));
        PlaceCoverNode(canvas, new ColorRect { Material = new ShaderMaterial { Shader = CardArtShade } }, 0, 0, 750, 870);

        var source = Text(Local("CharaLib · 角色卡", "CharaLib · Role card"), 14, CoverInk);
        source.HorizontalAlignment = HorizontalAlignment.Center;
        PlaceCoverNode(canvas, new ColorRect { Color = accent }, 36, 28, 164, 34);
        PlaceCoverNode(canvas, source, 36, 28, 164, 34);

        var eyelet = new Panel();
        eyelet.AddThemeStyleboxOverride("panel", Plate(CoverPaper, CoverPaper, 16));
        PlaceCoverNode(canvas, eyelet, 359, 29, 32, 32);
        var eyeletCenter = new Panel();
        var dark = new Color("0a0d14");
        eyeletCenter.AddThemeStyleboxOverride("panel", Plate(dark, dark, 7));
        PlaceCoverNode(canvas, eyeletCenter, 368, 38, 14, 14);
        var version = CoverCaption(Local($"适配 {GameCompatibility.CurrentVersion}", $"STS2 {GameCompatibility.CurrentVersion}"),
            12, CoverPaper, CoverMono);
        version.HorizontalAlignment = HorizontalAlignment.Right;
        PlaceCoverNode(canvas, version, 540, 35, 174, 20);

        var vertical = title.Any(character => character is >= '\u3400' and <= '\u9fff');
        var glyphCount = new System.Globalization.StringInfo(title).LengthInTextElements;
        var size = vertical ? Math.Min(104, 632 / Math.Clamp(glyphCount, 1, 12)) : 72;
        var caption = CoverCaption(vertical ? VerticalTitle(title, 12) : title, size, Colors.White, CoverSerif);
        caption.Name = "DefaultCoverTitle";
        caption.VerticalAlignment = VerticalAlignment.Top;
        if (vertical)
        {
            caption.AddThemeConstantOverride("line_spacing", size + 4 - (int)CoverSerif.GetHeight(size));
        }
        else
        {
            caption.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            caption.MaxLinesVisible = 2;
        }
        PlaceCoverNode(canvas, caption, 40, 100, vertical ? size + 30 : 650, vertical ? 660 : 170);

        var shortId = card.ModelId.Entry.Split('-').Last().Replace('_', ' ');
        if (shortId.StartsWith("PLAYABLE ", StringComparison.OrdinalIgnoreCase))
            shortId = shortId["PLAYABLE ".Length..];
        var roman = CoverCaption(vertical ? VerticalTitle(shortId, 24) : shortId, 14, accent, CoverMono);
        roman.VerticalAlignment = VerticalAlignment.Top;
        if (vertical) roman.AddThemeConstantOverride("line_spacing", 17 - (int)CoverMono.GetHeight(14));
        PlaceCoverNode(canvas, roman, vertical ? 54 + size : 42, vertical ? 100 : glyphCount > 15 ? 280 : 195,
            vertical ? 27 : 580, vertical ? 490 : 24);

        PlaceCoverNode(canvas, new ColorRect { Color = accent }, 0, 870, 750, 8);
        var paper = new ColorRect { Name = "DefaultCardPaper", Material = new ShaderMaterial { Shader = CardPaper } };
        PlaceCoverNode(canvas, paper, 0, 878, 750, 172);
        RenderCoverInformation(paper, card);
    }
    private static Control AddCoverMark(Control art, string title, Color accent)
    {
        const int diameter = 240;
        var mark = new Panel { Name = "DefaultCoverMark" };
        mark.AddThemeStyleboxOverride("panel", Plate(new Color("141524"), accent.Darkened(.28f), diameter / 2));
        PlaceCoverNode(art, mark, 356, 315, diameter, diameter);
        var name = title.Trim();
        if (name.StartsWith("The ", StringComparison.OrdinalIgnoreCase)) name = name[4..].TrimStart();
        var firstCharacter = name.Length == 0 ? "◇" : System.Globalization.StringInfo.GetNextTextElement(name);
        var glyph = Heading(firstCharacter, 126);
        glyph.AddThemeColorOverride("font_color", accent.Lightened(.46f));
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        AddCoverLayer(mark, glyph);
        return mark;
    }

    private static void SetPortrait(TextureRect portrait, Texture2D? texture)
    {
        portrait.Texture = texture;
        if (texture == null || portrait.Size.X <= 0 || portrait.Size.Y <= 0) return;
        var size = texture.GetSize();
        if (size.X <= 0 || size.Y <= 0) return;
        var pixelArt = Math.Min(size.X, size.Y) <= 96;
        portrait.TextureFilter = pixelArt ? TextureFilterEnum.Nearest : TextureFilterEnum.Linear;
        portrait.StretchMode = pixelArt ? TextureRect.StretchModeEnum.KeepAspectCentered : TextureRect.StretchModeEnum.KeepAspectCovered;
        if (pixelArt) return;
        var ratio = portrait.Size.X / portrait.Size.Y;
        var crop = new Vector2(Math.Min(size.X, size.Y * ratio), Math.Min(size.Y, size.X / ratio));
        if (crop.IsEqualApprox(size)) return;
        portrait.Texture = new AtlasTexture { Atlas = texture, FilterClip = true,
            Region = new Rect2((size - crop) * new Vector2(.58f, .16f), crop) };
    }

    private static void RenderCoverInformation(Control paper, RuntimeCards.AlbumCard card)
    {
        var role = card.Character;
        var synopsis = DescriptionMarkup.Replace(card.Description ??
            (role == null ? "" : new LocString("characters", role.CharacterSelectDesc).GetFormattedText()), "");
        var lead = synopsis.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? card.Source;
        PlaceCoverNode(paper, CoverCaption(lead, 24, CoverInk, CoverSerif), 36, 20, 474, 32);
        if (!lead.Equals(card.Source, StringComparison.CurrentCultureIgnoreCase))
            PlaceCoverNode(paper, CoverCaption(card.Source, 14, CoverMuted), 36, 54, 474, 22);
        if (role != null)
        {
            PlaceCoverMetric(paper, role.StartingHp, Local("生命", "HP"), 540);
            try
            {
                PlaceCoverMetric(paper, role.CardPool.AllCards.DistinctBy(model => model.Id).Count(),
                    Local("张牌", "cards"), 642);
            }
            catch (Exception error) { Log.Warn($"[CharaLib] Card count for {card.Id}: {error.GetBaseException().Message}"); }
        }

        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(card.ModelId.ToString()));
        var stripeWidth = 164f / 64;
        for (var index = 0; index < 32; index++)
        {
            var width = (bytes[index / 8] & (1 << (index % 8))) == 0 ? stripeWidth * .60f : stripeWidth * 1.6f;
            PlaceCoverNode(paper, new ColorRect { Color = CoverInk }, 36 + index * stripeWidth * 2, 97, width, 34);
        }
        var code = Convert.ToHexString(bytes.AsSpan(0, 2)) + "-" + Convert.ToHexString(bytes.AsSpan(2, 2));
        PlaceCoverNode(paper, CoverCaption(code, 11, CoverInk, CoverMono), 36, 136, 164, 14);
        var author = card.Author?.Trim();
        if (!string.IsNullOrWhiteSpace(author))
            PlaceCoverNode(paper, CoverCaption($"BY {author}", 12, CoverMuted, CoverMono), 216, 118, 260, 16);
        if (DisplayVersion(card.Version) is { } version)
            PlaceCoverNode(paper, CoverCaption(version, 12, CoverMuted, CoverMono), 216, 134, 260, 16);
        var status = CoverCaption(card.Registration == null ? Local("已安装", "Installed") :
            Local("卡册专属", "Album role"), 12, CoverInk, CoverMono);
        status.HorizontalAlignment = HorizontalAlignment.Right;
        PlaceCoverNode(paper, status, 555, 134, 159, 16);
    }

    private static void PlaceCoverMetric(Control paper, int value, string caption, int x)
    {
        var digits = value.ToString();
        var numberSize = Math.Min(34, 92 / Math.Max(1, digits.Length));
        var numberWidth = (int)MathF.Ceiling(CoverMono.GetStringSize(digits, fontSize: numberSize).X);
        PlaceCoverNode(paper, CoverCaption(digits, numberSize, CoverInk, CoverMono), x, 20, numberWidth + 2, 40);
        PlaceCoverNode(paper, CoverCaption(caption, 13, CoverMuted), x + numberWidth + 6, 36, 47, 20);
    }

    private static Label CoverCaption(string text, int size, Color color, Font? font = null)
    {
        var label = Text(text, size, color);
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        label.ClipText = true;
        if (font != null) label.AddThemeFontOverride("font", font);
        return label;
    }

    private static void PlaceCoverNode(Control parent, Control child, float x, float y, float width, float height)
    {
        child.MouseFilter = MouseFilterEnum.Ignore;
        parent.AddChild(child);
        child.Position = new Vector2(x, y);
        child.Size = new Vector2(width, height);
    }
    private static string? DisplayVersion(string? version) => version?.Trim() switch
    {
        null or "" => null,
        var text when text.StartsWith("v", StringComparison.OrdinalIgnoreCase) => text,
        var text => "v" + text
    };

    private static void AddCoverLayer(Control parent, Control child, LayoutPreset layout = LayoutPreset.FullRect)
    {
        child.MouseFilter = MouseFilterEnum.Ignore;
        parent.AddChild(child);
        child.SetAnchorsAndOffsetsPreset(layout);
    }

    private void UpdateSelection()
    {
        _coldPreview = null;
        foreach (var tile in _tiles.Values) tile.QueueRedraw();
        _characterName.Text = _current == null ? Local("角色详情", "Character details") : SafeTitle(_current);
        _characterName.TooltipText = _current == null ? "" : _characterName.Text;
        FitCharacterTitle();
        try { RenderCharacterDetails(); }
        catch (Exception error)
        {
            Log.Warn($"[CharaLib] Details for {_current?.Id}: {error}");
            _stats.Text = "";
            _description.Text = Local("此角色的预览暂时不可用。", "A preview is unavailable for this character.");
            _description.Visible = true;
            (_relicImage.GetParent() as Control)!.Hide();
            _poolSection.Hide();
            ClearPreviews(_preview);
            ClearChildren(_distribution);
            _characterInfo.Text = "";
            UpdateActions(_current?.Character);
        }
    }

    private void FitCharacterTitle()
    {
        FitTitleFont(_characterName, 52, 46, 1);
        if (_characterName.GetLineCount() > 1)
            FitTitleFont(_characterName, 52, 38, 2);
        var lines = Math.Clamp(_characterName.GetLineCount(), 1, _characterName.MaxLinesVisible);
        var lineSpacing = _characterName.GetThemeConstant("line_spacing");
        var height = lines * _characterName.GetLineHeight() + (lines - 1) * lineSpacing + 4;
        _characterName.CustomMinimumSize = new Vector2(0, height);
    }

    private static void FitTitleFont(Label label, int largestSize, int smallestSize, int? maxLines = null)
    {
        if (label.Size.X <= 0) return;
        for (var size = largestSize; size >= smallestSize; size--)
        {
            label.AddThemeFontSizeOverride("font_size", size);
            if (label.GetLineCount() <= (maxLines ?? label.MaxLinesVisible)) break;
        }
    }

    private void RenderCharacterDetails()
    {
        var hidden = _current != null && RuntimeCards.IsHidden(_current);
        var role = _current?.Character;
        var collection = PoolCards();
        _coldPreview = role == null && _current != null ? RuntimeCards.PreviewFor(_current) : null;
        var storedCards = _coldPreview?.Cards ?? [];
        var cardCount = _coldPreview?.Cards.Length ?? collection.Length;
        var hp = role?.StartingHp ?? _coldPreview?.StartingHp;
        _stats.Text = hp is { } value ? Local($"生命 {value}/{value}      卡牌 {cardCount} 张",
            $"{value}/{value} HP      {cardCount} cards")
            : _current == null ? "" : Local("这张卡尚无详细卡池预览", "A detailed card pool preview isn't available yet");
        if (!string.IsNullOrWhiteSpace(_coldPreview?.Title))
        {
            _characterName.Text = _coldPreview.Title;
            _characterName.TooltipText = _characterName.Text;
            FitCharacterTitle();
        }
        var description = role == null ? _coldPreview?.Description ?? ""
            : new LocString("characters", role.CharacterSelectDesc).GetFormattedText();
        _description.Text = DescriptionMarkup.Replace(_current == null
            ? Local("选择一张卡查看角色、初始遗物和完整卡池。", "Select a card to see its character, starting relic and card pool.")
            : string.IsNullOrWhiteSpace(description) ? _current.Description ?? "" : description, "");
        _description.TooltipText = _description.Text;
        _description.Visible = !string.IsNullOrWhiteSpace(_description.Text);
        _description.CustomMinimumSize = new Vector2(0, _description.Visible
            ? 2 * _description.GetLineHeight() + _description.GetThemeConstant("line_spacing") + 2 : 0);
        ShowRelic(0);
        _characterInfo.Text = _current == null ? "" : string.Join("  ·  ", new[] {
            _current.Source, _current.Author, DisplayVersion(_current.Version),
            hidden ? Local("已移出", "Archived") : null }.Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        _allCards.Text = Local($"查看全部 {cardCount} 张 ›", $"View {cardCount} cards ›");
        _allCards.Disabled = cardCount == 0;
        _poolSection.Visible = cardCount != 0;
        ClearPreviews(_preview);
        var sample = (role?.StartingDeck ?? []).Concat(collection).DistinctBy(card => card.Id).Take(5);
        foreach (var card in sample)
        {
            var holder = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            _preview.AddChild(holder);
            DrawCard(holder, card);
        }
        foreach (var card in storedCards.OrderByDescending(card => card.Starter).Take(5))
        {
            var holder = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            _preview.AddChild(holder);
            DrawStoredCard(holder, card, compact: true);
        }
        ClearChildren(_distribution);
        if (collection.Length > 0)
        {
            RenderBreakdown(Local("类型", "Type"), collection.GroupBy(card => card.Type).Select(group => (group.Key.ToString(), group.Count())));
            RenderBreakdown(Local("稀有度", "Rarity"), collection.GroupBy(card => card.Rarity).Select(group => (group.Key.ToString(), group.Count())));
        }
        else if (storedCards.Length > 0)
        {
            RenderBreakdown(Local("类型", "Type"), storedCards.GroupBy(card => card.Type).Select(group => (group.Key, group.Count())));
            RenderBreakdown(Local("稀有度", "Rarity"), storedCards.GroupBy(card => card.Rarity).Select(group => (group.Key, group.Count())));
        }
        UpdateActions(role);
    }

    private void ShowRelic(int index)
    {
        var role = _current?.Character;
        var live = role?.StartingRelics.ToArray();
        var preview = _coldPreview;
        var count = live?.Length ?? (preview?.Relic == null ? 0 : 1 + preview.AdditionalRelics.Length);
        (_relicImage.GetParent() as Control)!.Visible = count > 0;
        _nextRelic.Visible = count > 1;
        if (count == 0) return;
        _relicIndex = index % count;
        _nextRelic.Text = $"{_relicIndex + 1} / {count} ›";
        var relic = live?[_relicIndex];
        var stored = _relicIndex == 0 ? preview?.Relic : preview?.AdditionalRelics[_relicIndex - 1];
        _relicName.Text = relic?.Title.GetFormattedText() ?? stored?.Title ?? "";
        _relicName.TooltipText = _relicName.Text;
        _relicText.BbcodeEnabled = relic != null;
        _relicText.Text = relic == null ? stored?.Description ?? "" : RelicDescription(relic, role!,
            RuntimeCards.IsHidden(_current!) || RegisteredCharacters.IsInactive(role!.GetType()));
        _relicText.TooltipText = DescriptionMarkup.Replace(_relicText.Text, "");
        _relicImage.Texture = relic?.Icon;
        _relicImage.Visible = relic != null;
    }

    private void UpdateActions(CharacterModel? role)
    {
        var hidden = _current != null && RuntimeCards.IsHidden(_current);
        _archive.Visible = _current?.CanArchive == true;
        _archive.Text = _current?.ArtworkDigest != null ? Local("移除封面", "Remove cover")
            : hidden ? Local("放回卡册", "Restore card") : Local("移出卡册", "Archive card");
        var locked = NativeButton(role)?.IsLocked == true;
        var multiplayer = _screen.Lobby.NetService.Type.IsMultiplayer();
        var sdkInMultiplayer = multiplayer && _current?.Registration != null;
        var previewOnly = GameCompatibility.Workshop && _current?.Digest != null;
        _select.Disabled = previewOnly || _current == null || hidden || locked || sdkInMultiplayer || RuntimeCards.NeedsRestart;
        _select.Text = previewOnly ? Local("需启用对应角色模组", "Enable the character mod")
            : sdkInMultiplayer ? Local("此 SDK 角色需单人选用", "Single-player SDK role")
            : locked ? Local("尚未解锁", "Locked") : Local("选用这张卡", "Select character");
        var queuedVersion = _current == null ? null : RuntimeCards.QueuedVersion(_current);
        _pendingUpdate.Visible = queuedVersion != null;
        _pendingVersion.Text = queuedVersion == null ? "" : Local($"待更新 · {queuedVersion}", $"Update queued · {queuedVersion}");
    }

    private void CancelUpdate()
    {
        if (_current == null) return;
        try
        {
            RuntimeCards.CancelUpdate(_current.Id);
            if (NGame.Instance?.MainMenu is { } menu) MainMenu.RefreshUpdateEntry(menu);
            UpdateActions(_current.Character);
        }
        catch (Exception error)
        {
            Log.Error($"[CharaLib] {error}");
            CharaDialog.Message(this, "AlbumUpdateError", Local("无法取消更新", "Couldn't cancel the update"), error.Message);
        }
    }

    private void ToggleHidden()
    {
        if (_current?.CanArchive != true) return;
        try
        {
            var restored = RuntimeCards.SetHidden(_current, !RuntimeCards.IsHidden(_current));
            if (restored != null && NGame.Instance?.MainMenu is { } menu)
                MainMenu.RefreshAfterImport(menu, this, restored);
            else
                Synchronize(restored);
        }
        catch (Exception error)
        {
            Log.Error($"[CharaLib] {error}");
            if (NGame.Instance?.MainMenu is { } menu) menu.RefreshButtons();
            CharaDialog.Message(this, "AlbumArchiveError", Local("无法更新卡册", "Couldn't update the album"), error.Message);
        }
    }

    private void Select()
    {
        if (_select.Disabled || _current == null) return;
        var requested = _current;
        var previousButton = SelectedButton(_screen);
        var previousCharacter = RegisteredCharacters.Active;
        var nativeSelectionStarted = false;
        try
        {
            if (requested.Digest != null && _screen.Lobby.NetService.Type.IsMultiplayer())
            {
                AlbumMultiplayer.Select(_screen.Lobby, requested);
                UpdateEntry();
                Close();
                return;
            }
            var character = requested.Digest != null ? RuntimeCards.LoadStored(requested)
                : requested.Registration == null ? requested.Character : RegisteredCharacters.Activate(requested.ModelId);
            if (character != null && NativeButton(character) == null) Synchronize(character);
            var button = NativeButton(character) ?? throw new InvalidOperationException(
                Local("无法准备这个角色的选人界面。", "The character could not be prepared for selection."));
            if (button.IsLocked)
                throw new InvalidOperationException(Local("这个角色尚未解锁。", "This character is still locked."));
            nativeSelectionStarted = true;
            button.Select();
            Close();
        }
        catch (Exception error)
        {
            Log.Error($"[CharaLib] Select {requested.Id}: {error}");
            try
            {
                RegisteredCharacters.RestoreActiveCharacter(previousCharacter);
                // The native selector can change its selected button before building the character panel.
                if (nativeSelectionStarted)
                {
                    if (!IsInstanceValid(previousButton))
                        throw new InvalidOperationException("The previous character button is unavailable.");
                    previousButton!.Deselect();
                    previousButton.Select();
                }
            }
            catch (Exception recoveryError)
            {
                RuntimeCards.RequireRestart();
                Log.Error($"[CharaLib] Could not restore the previous selection: {recoveryError}");
            }
            var message = RuntimeCards.NeedsRestart
                ? Local("请重启游戏后重试。", "Restart the game before trying again.") + "\n\n" + error.Message
                : error.Message;
            CharaDialog.Message(this, "AlbumSelectionError", Local("无法选用这个角色", "Couldn't select this character"),
                message);
            _select.Disabled = RuntimeCards.NeedsRestart;
        }
    }

    private void OpenSettings()
    {
        if (!_opening || CharaDialog.AnyOpen(this)) return;
        var dialog = new CharaDialog("AlbumSettingsDialog", Local("角色设置", "Character settings"));
        var cards = RuntimeCards.Album.ToArray();
        var native = BaseLibCharacterSettings.Find(cards);
        var providers = cards.Where(card => card.Settings != null)
            .Select(card => new SettingsPage(SafeTitle(card), [card.Id], card.Settings, null))
            .Concat(native.GroupBy(match => match.Value.ModId, StringComparer.OrdinalIgnoreCase)
                .Select(group => new SettingsPage(group.First().Value.Title, group.Select(match => match.Key).ToArray(),
                    null, group.First().Value)))
            .OrderBy(page => page.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (providers.Length == 0)
        {
            dialog.AddMessage(Local("卡册里的角色暂未提供设置。", "The characters in your album don't provide settings yet."));
            dialog.ShowWithin(this, new Vector2I(720, 328));
            return;
        }
        var options = new OptionButton
        {
            FitToLongestItem = false,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            CustomMinimumSize = new Vector2(0, ControlHeight)
        };
        var content = new VBoxContainer();
        dialog.Content.AddChild(options);
        dialog.Content.AddChild(content);
        foreach (var page in providers) options.AddItem(page.Title);
        var roleMenu = options.GetPopup();
        roleMenu.WindowInput += inputEvent =>
        {
            if (!CharaDialog.NeedsConfirmRouting(inputEvent, allowEnter: true)) return;
            roleMenu.SetInputAsHandled();
            var item = roleMenu.GetFocusedItem();
            if (!inputEvent.IsPressed() || inputEvent.IsEcho() || item < 0 || roleMenu.IsItemDisabled(item)) return;
            roleMenu.Hide();
            if (item == options.Selected) return;
            options.Select(item);
            options.EmitSignal(OptionButton.SignalName.ItemSelected, item);
        };

        void Render(int index)
        {
            ClearChildren(content);
            var page = providers[index];
            if (page.Native is { } external)
            {
                var message = Text(Local("此模组通过 BaseLib 的设置页面保存选项。",
                    "This mod saves its options through the BaseLib settings screen."), BodySize, Muted);
                message.AutowrapMode = TextServer.AutowrapMode.WordSmart;
                content.AddChild(message);
                var open = Button(Local("打开模组设置", "Open mod settings"), "OpenNativeCharacterSettings");
                open.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
                open.Pressed += () => OpenBaseLibSettings(dialog, external);
                content.AddChild(open);
                return;
            }
            try { page.Build!(content); }
            catch (Exception error)
            {
                Log.Error($"[CharaLib] Settings for {page.Title}: {error}");
                ClearChildren(content);
                var failure = Text(Local("这个角色的设置暂时无法打开。", "This character's settings couldn't be opened."),
                    BodySize, Muted);
                failure.AutowrapMode = TextServer.AutowrapMode.WordSmart;
                content.AddChild(failure);
            }
        }
        options.ItemSelected += index => Render((int)index);
        var current = Array.FindIndex(providers, provider => provider.CardIds.Contains(_current?.Id));
        options.Select(Math.Max(current, 0));
        dialog.ShowWithin(this, new Vector2I(820, 446), options);
        Render(options.Selected);
    }

    private sealed record SettingsPage(string Title, string[] CardIds, Action<Control>? Build, BaseLibCharacterSettings? Native);

    private void OpenBaseLibSettings(CharaDialog dialog, BaseLibCharacterSettings settings)
    {
        if (NGame.Instance?.MainMenu is not { } menu || menu.SubmenuStack.Peek() != _screen) return;
        var current = _current;
        var stack = menu.SubmenuStack;
        dialog.Dismiss();
        Dismiss();
        try
        {
            settings.Open(stack);
            stack.StackModified += ReturnToAlbum;
        }
        catch (Exception error)
        {
            Log.Error($"[CharaLib] BaseLib settings for {settings.ModId}: {error}");
            Reopen();
            CharaDialog.Message(this, "CharacterSettingsError",
                Local("无法打开模组设置", "Couldn't open mod settings"), error.GetBaseException().Message);
        }

        void ReturnToAlbum()
        {
            var top = stack.Peek();
            if (top != _screen && top != null) return;
            stack.StackModified -= ReturnToAlbum;
            if (top == _screen) Callable.From(Reopen).CallDeferred();
        }

        void Reopen()
        {
            if (!IsInstanceValid(this) || !IsInsideTree() || stack.Peek() != _screen) return;
            Open();
            _current = current;
            Refresh(revealCurrent: true);
        }
    }

    private CardModel[] PoolCards() => _current?.Character?.CardPool.AllCards.DistinctBy(card => card.Id).ToArray() ?? [];

    private static string RelicDescription(RelicModel relic, CharacterModel role, bool archived)
    {
        if (!archived) return relic.DynamicDescription.GetFormattedText();
        // The archived role no longer appears in the game's public character/relic pools.
        var description = new LocString("relics", relic.Id.Entry + ".description");
        relic.DynamicVars.AddTo(description);
        description.Add("energyPrefix", role.RelicPool.EnergyColorName);
        description.Add("singleStarIcon", "[img]res://images/packed/sprite_fonts/star_icon.png[/img]");
        return description.GetFormattedText();
    }

    private void OpenCardList()
    {
        if (!_opening || CharaDialog.AnyOpen(this)) return;
        var choices = PoolCards().Select(card => new PreviewChoice(card.Id.Entry, card.Title, host => DrawCard(host, card)))
            .Concat((_coldPreview?.Cards ?? []).Select(card => new PreviewChoice(card.Id, card.Title,
                host => DrawStoredCard(host, card, compact: false)))).ToArray();
        if (choices.Length == 0) return;
        var dialog = new CharaDialog("AlbumCardList", Local($"{_characterName.Text} · 卡池", $"{_characterName.Text} · Card pool"));
        var row = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 392) };
        row.AddThemeConstantOverride("separation", 24);
        var navigation = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        var search = new LineEdit
        {
            Name = "SearchRoleCards", PlaceholderText = Local("搜索卡牌", "Search cards"),
            CustomMinimumSize = new Vector2(0, ControlHeight), ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        var list = new ItemList { Name = "RoleCardResults", SizeFlagsVertical = SizeFlags.ExpandFill, TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        var searchRow = new HBoxContainer();
        searchRow.AddThemeConstantOverride("separation", 10);
        var resultCount = Text("", SmallSize, Muted);
        resultCount.Name = "RoleCardResultCount";
        resultCount.TooltipText = Local("匹配卡牌数 / 卡池总数", "Matching cards / total cards");
        searchRow.AddChild(search);
        searchRow.AddChild(resultCount);
        navigation.AddChild(searchRow);
        navigation.AddChild(list);
        row.AddChild(navigation);
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", Plate(Field, Border, SurfaceRadius, 12, 12));
        var preview = new Control { MouseFilter = MouseFilterEnum.Ignore };
        panel.AddChild(preview);
        row.AddChild(panel);
        dialog.Content.AddChild(row);
        var noResults = Text(Local("没有符合条件的卡牌。", "No matching cards."), BodySize, Muted);
        noResults.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        noResults.HorizontalAlignment = HorizontalAlignment.Center;
        AddCoverLayer(preview, noResults);
        PreviewChoice[] visible = [];
        PreviewChoice? lastSelected = null;

        void ResetPreview()
        {
            foreach (var rendered in preview.GetChildren().OfType<NCard>().ToArray()) ReturnPreview(rendered);
            if (preview.GetNodeOrNull<PanelContainer>("StoredCardPreview") is { } stored)
            {
                preview.RemoveChild(stored);
                stored.QueueFree();
            }
        }
        void Display(int index)
        {
            ResetPreview();
            if ((uint)index < visible.Length)
                visible[index].Draw(preview);
        }

        void Filter(string input)
        {
            var query = input.Trim();
            visible = choices.Where(choice => choice.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                choice.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.Clear();
            foreach (var choice in visible) list.AddItem(choice.Title);
            resultCount.Text = $"{visible.Length} / {choices.Length}";
            noResults.Visible = visible.Length == 0;
            if (visible.Length == 0)
            {
                ResetPreview();
                return;
            }
            var index = Math.Max(0, Array.IndexOf(visible, lastSelected));
            list.Select(index);
            list.EnsureCurrentIsVisible();
            Display(index);
        }
        list.ItemSelected += index =>
        {
            lastSelected = visible[(int)index];
            Display((int)index);
        };
        search.TextChanged += Filter;
        CharaDialog.OnSearchSubmit(search, () => { if (visible.Length > 0) CharaStyle.Focus(list); });
        dialog.Dismissed += ResetPreview;
        dialog.ShowWithin(this, new Vector2I(1010, 645), list);
        Filter("");
    }

    private sealed record PreviewChoice(string Id, string Title, Action<Control> Draw);

    private static void DrawStoredCard(Control host, CharacterPreviewCard card, bool compact)
    {
        var panel = new PanelContainer { Name = "StoredCardPreview", ClipContents = true };
        panel.AddThemeStyleboxOverride("panel", Plate(Surface, compact ? Border : Surface, ControlRadius,
            compact ? 9 : 20, compact ? 8 : 17, borderWidth: compact ? 1 : 0));
        AddCoverLayer(host, panel);
        var fields = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        fields.AddThemeConstantOverride("separation", compact ? 6 : 10);
        panel.AddChild(fields);
        var title = Text(card.Title, compact ? SmallSize : 29, Ink);
        title.Name = "StoredCardTitle";
        title.CustomMinimumSize = new Vector2(0, compact ? 48 : 42);
        if (compact)
        {
            title.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            title.MaxLinesVisible = 2;
        }
        title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        fields.AddChild(title);
        var tags = new[] { compact || card.Cost == "–" ? card.Cost : Local($"{card.Cost} 费", $"{card.Cost} energy"),
            !compact && card.StarCost is { } stars ? Local($"{stars} 星", $"{stars} stars") : null,
            PreviewType(card.Type), compact ? null : PreviewType(card.Rarity),
            !compact && card.Starter ? Local("初始牌组", "Starting deck") : null };
        var metadata = Metadata(string.Join(" · ", tags.Where(tag => !string.IsNullOrEmpty(tag))),
            compact ? 16 : SmallSize, Muted);
        metadata.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        fields.AddChild(metadata);
        if (compact) return;
        fields.AddChild(new RichTextLabel
        {
            Name = "StoredCardRules", Text = card.Description,
            SizeFlagsVertical = SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
    }

    private static string PreviewType(string value) => value switch
    {
        "Attack" => Local("攻击", value), "Skill" => Local("技能", value), "Power" => Local("能力", value),
        "Basic" => Local("基础", value), "Common" => Local("普通", value), "Uncommon" => Local("罕见", value),
        "Rare" => Local("稀有", value), "Ancient" => Local("先古", value), _ => value
    };

    private static void DrawCard(Control host, CardModel model)
    {
        NCard? card = null;
        try
        {
            card = NCard.Create(model.ToMutable());
            if (card == null) return;
            host.AddChild(card);
            card.SetAnchorsPreset(LayoutPreset.TopLeft);
            card.MouseFilter = MouseFilterEnum.Ignore;
            card.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
            var rendered = card;
            void Resize()
            {
                var scale = Math.Min(.95f, Math.Min(host.Size.X / 310, host.Size.Y / 430));
                rendered.PivotOffset = Vector2.Zero;
                rendered.Scale = Vector2.One * scale;
                rendered.Position = host.Size / 2;
            }
            host.Resized += Resize;
            rendered.TreeExiting += () => host.Resized -= Resize;
            Resize();
        }
        catch (Exception error)
        {
            if (card != null) ReturnPreview(card);
            Log.Warn($"[CharaLib] Preview {model.Id}: {error.GetBaseException().Message}");
        }
    }

    private static void ClearPreviews(Control row)
    {
        foreach (var holder in row.GetChildren())
            foreach (var card in holder.GetChildren().OfType<NCard>().ToArray()) ReturnPreview(card);
        ClearChildren(row);
    }

    private static void ReturnPreview(NCard card)
    {
        card.GetParent()?.RemoveChild(card);
        NodePool.Free(card);
    }

    private static void ClearChildren(Node node)
    {
        foreach (var child in node.GetChildren())
        {
            node.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void RenderBreakdown(string heading, IEnumerable<(string Key, int Count)> groups)
    {
        var track = new HBoxContainer { CustomMinimumSize = new Vector2(0, 9) };
        track.AddThemeConstantOverride("separation", 0);
        var items = groups.OrderBy(item => item.Key switch
        {
            "Attack" or "Basic" => 0, "Skill" or "Common" => 1, "Power" or "Uncommon" => 2,
            "Rare" => 3, "Ancient" => 4, _ => 5
        }).ToArray();
        var legend = new HFlowContainer();
        legend.AddThemeConstantOverride("h_separation", 15);
        legend.AddThemeConstantOverride("v_separation", 4);
        legend.AddChild(Text(heading, SmallSize, Muted));
        foreach (var (key, count) in items)
        {
            var (label, color) = key switch
            {
                "Attack" => ("攻击", new Color("d89078")), "Skill" => ("技能", new Color("81b8b1")),
                "Power" => ("能力", new Color("c6b3e3")), "Basic" => ("基础", new Color("88979f")),
                "Common" => ("普通", new Color("c9ccd3")), "Uncommon" => ("罕见", new Color("75b2d9")),
                "Rare" => ("稀有", new Color("e1bc66")), "Ancient" => ("先古", new Color("d28ac7")),
                "Event" => ("事件", new Color("b6b8ba")), "Token" => ("衍生", new Color("b6b8ba")),
                "Status" => ("状态", new Color("b6b8ba")), "Curse" => ("诅咒", new Color("b6b8ba")),
                "Quest" => ("任务", new Color("b6b8ba")),
                _ => (key, new Color("b6b8ba"))
            };
            var swatch = color.Lerp(new Color(color.V, color.V, color.V), .16f);
            var bar = new ColorRect { Color = swatch, SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = count };
            track.AddChild(bar);
            legend.AddChild(Text(Local($"{label} {count}", $"{key} {count}"), SmallSize, color));
        }
        _distribution.AddChild(track);
        _distribution.AddChild(legend);
    }

    private static VBoxContainer Column(Container parent, float width, int padding)
    {
        var frame = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = width };
        frame.AddThemeStyleboxOverride("panel", Plate(PanelFill, Border, SurfaceRadius));
        parent.AddChild(frame);
        var margin = new MarginContainer();
        margin.AddThemeConstantOverride("margin_left", padding);
        margin.AddThemeConstantOverride("margin_right", padding);
        margin.AddThemeConstantOverride("margin_top", 30);
        margin.AddThemeConstantOverride("margin_bottom", 30);
        frame.AddChild(margin);
        var layout = new VBoxContainer();
        layout.AddThemeConstantOverride("separation", 14);
        margin.AddChild(layout);
        return layout;
    }

}
