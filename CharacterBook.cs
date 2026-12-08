using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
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
        => CharacterBook.Find(__instance)?.UpdateEntry();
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
    private const int CardsPerPage = 12;
    private const int CachedCovers = CardsPerPage * 2;
    private static readonly Color PanelFill = new("0c1421f5");
    private static readonly SystemFont HeadingTypeface = new()
    {
        FontNames = ["Kreon", "Noto Serif SC", "Songti SC", "SimSun"], FontWeight = 800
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
    private readonly GridContainer _cards;
    private readonly ScrollContainer _coverScroll;
    private readonly ScrollContainer _detailsScroll;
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
    private static readonly Shader DefaultCover = new()
    {
        Code = """
            shader_type canvas_item;
            uniform vec4 top : source_color = vec4(0.16, 0.22, 0.33, 1);
            uniform vec4 bottom : source_color = vec4(0.03, 0.05, 0.09, 1);
            void fragment() {
                vec2 uv = UV - vec2(0.5, 0.36);
                float glow = 1.0 - smoothstep(0.03, 0.62, length(uv * vec2(1.15, 0.9)));
                float grain = fract(sin(dot(FRAGCOORD.xy, vec2(12.9898, 78.233))) * 43758.5453);
                COLOR = mix(bottom, top, glow) + vec4(vec3(grain * 0.023), 0);
            }
            """
    };
    private static readonly Shader CardArtShade = new()
    {
        Code = """
            shader_type canvas_item;
            void fragment() {
                vec2 edge = abs(UV - 0.5) * vec2(2.0, 1.35);
                float vignette = smoothstep(.43, 1.15, length(edge)) * .49;
                float spine = (1.0 - smoothstep(.08, .55, UV.x)) * .81;
                float foot = smoothstep(.73, 1.0, UV.y) * .42;
                COLOR = vec4(.024, .033, .057, max(max(vignette, foot), spine));
            }
            """
    };
    private static readonly Shader CardPaper = new()
    {
        Code = """
            shader_type canvas_item;
            void fragment() {
                float grain = fract(sin(dot(floor(FRAGCOORD.xy), vec2(12.9898, 78.233))) * 43758.5453);
                vec3 ivory = mix(vec3(.949, .941, .916), vec3(.890, .869, .822), UV.y);
                COLOR = vec4(ivory + grain * .021, 1.0);
            }
            """
    };
    private readonly Dictionary<string, (string VersionKey, Texture2D Texture, long LastUsed)> _covers = new();
    private readonly Dictionary<string, Button> _tiles = new();
    private readonly Dictionary<Control, FocusModeEnum> _savedFocusModes = [];
    private readonly List<(TextureRect Native, TextureRect Preview, Texture2D? Original, Control? CoverMark)> _liveCovers = [];
    private RuntimeCards.AlbumCard? _current;
    private Control? _returnFocus;
    private SceneTree? _liveArtworkTree;
    private Tween? _transition;
    private bool _opening;
    private bool _nativeFocusBlocked;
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
            var entry = Button(Local("▦\n卡册", "▦\nAlbum"), "OpenCharacterCardAlbum");
            entry.CustomMinimumSize = new Vector2(102, 145);
            entry.AddThemeColorOverride("font_color", Gold);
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
            AnchorLeft = 176f / 1920, AnchorRight = 1744f / 1920, AnchorTop = 24f / 1080, AnchorBottom = 860f / 1080,
            MouseFilter = MouseFilterEnum.Ignore
        };
        AddChild(_panelMotion);
        _columns = new HBoxContainer { Name = "AlbumAnimatedColumns" };
        _columns.AddThemeConstantOverride("separation", 22);
        _panelMotion.AddChild(_columns);
        _panelMotion.Resized += LayoutMotion;
        Resized += LayoutMotion;
        var left = Column(_columns, 760, 34);
        var right = Column(_columns, 788, 36);

        var header = new HBoxContainer();
        left.AddChild(header);
        var title = Heading(Local("角色卡册", "Character album"), 44);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        header.AddChild(title);
        _status = Text("", SmallSize, Muted);
        _status.Name = "AlbumResultCount";
        header.AddChild(_status);
        _headerImport = Button(Local("＋ 导入 PNG", "+ Import PNG"), "ImportFromAlbumToolbar");
        _headerImport.TooltipText = Local("拖入原始 PNG，或点击选择文件", "Drop the original PNG here or click to browse");
        _headerImport.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        _headerImport.Pressed += OpenImportPicker;
        _import = Button(Local("+\n导入角色卡\n拖入 PNG", "+\nImport card\nChoose PNG"), "ImportFromAlbum");
        _import.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _import.TooltipText = _headerImport.TooltipText;
        _import.AddThemeStyleboxOverride("normal", Plate(Field, Border, ControlRadius, 4, 8));
        _import.AddThemeColorOverride("font_color", Gold);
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
        _coverScroll = new ScrollContainer
        {
            Name = "AlbumCards",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            FollowFocus = true
        };
        _roleSearch.TextChanged += _ =>
        {
            _page = 0;
            Refresh();
            _coverScroll.ScrollVertical = 0;
        };
        CharaDialog.OnSearchSubmit(_roleSearch, () => { if (_current != null) FocusCurrentTile(); });
        left.AddChild(_coverScroll);
        _cards = new GridContainer { Columns = 3, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _cards.AddThemeConstantOverride("h_separation", 24);
        _cards.AddThemeConstantOverride("v_separation", 22);
        _coverScroll.AddChild(_cards);
        _cards.AddChild(_import);
        _emptyHint = Text(Local("卡册里还没有角色。导入一张 PNG，或启用带独立角色的模组。",
            "Your album is empty. Import a PNG or enable a character mod."), BodySize, Muted);
        _emptyHint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        left.AddChild(_emptyHint);
        left.MoveChild(_emptyHint, _coverScroll.GetIndex());
        _pages = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, Visible = false };
        _previousPage = Button(Local("上一页", "Previous"), "PreviousAlbumPage");
        _previousPage.Pressed += () => MovePage(-1);
        _pages.AddChild(_previousPage);
        _pageLabel = Text("", SmallSize, Muted);
        _pages.AddChild(_pageLabel);
        _nextPage = Button(Local("下一页", "Next"), "NextAlbumPage");
        _nextPage.Pressed += () => MovePage(1);
        _pages.AddChild(_nextPage);
        left.AddChild(_pages);
        var leftFooter = new HBoxContainer();
        var notice = Text(Local("PNG 与卡册专属角色仅支持单人。", "PNG and album-exclusive characters are single-player only."), SmallSize, Muted);
        notice.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        notice.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        leftFooter.AddChild(notice);
        _showHidden = new CheckButton { Name = "ShowArchivedCards", Text = Local("已移出", "Archived") };
        _showHidden.Toggled += _ => Refresh();
        leftFooter.AddChild(_showHidden);
        left.AddChild(leftFooter);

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
        close.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        close.TooltipText = Local("收起角色卡册", "Close character album");
        close.Pressed += Close;
        headingActions.AddChild(close);
        _stats = Text("", BodySize, Ink);
        right.AddChild(_stats);

        _detailsScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled, SizeFlagsVertical = SizeFlags.ExpandFill
        };
        right.AddChild(_detailsScroll);
        var details = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        details.AddThemeConstantOverride("separation", 11);
        _detailsScroll.AddChild(details);
        _description = Text("", BodySize, Ink);
        _description.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        details.AddChild(_description);
        var relic = new HBoxContainer();
        relic.AddThemeConstantOverride("separation", 11);
        _relicImage = new TextureRect { CustomMinimumSize = new Vector2(56, 56),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
        relic.AddChild(_relicImage);
        var relicText = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _relicName = Text("", BodySize, Gold);
        _relicText = new MegaRichTextLabel
        {
            BbcodeEnabled = true, FitContent = true, ScrollActive = false, AutoSizeEnabled = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        var nativeRelicText = _screen.GetNode<MegaRichTextLabel>("InfoPanel/VBoxContainer/Relic/Description");
        _relicText.AddThemeFontOverride("normal_font", nativeRelicText.GetThemeFont("normal_font"));
        _relicText.AddThemeFontSizeOverride("normal_font_size", 22);
        _relicText.AddThemeColorOverride("default_color", Ink);
        relicText.AddChild(_relicName);
        relicText.AddChild(_relicText);
        relic.AddChild(relicText);
        details.AddChild(relic);

        _poolSection = new VBoxContainer();
        _poolSection.AddThemeConstantOverride("separation", 11);
        details.AddChild(_poolSection);
        var previewHeader = new HBoxContainer();
        var previewTitle = Text(Local("卡牌预览", "Card preview"), BodySize, Gold);
        previewTitle.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        previewHeader.AddChild(previewTitle);
        _allCards = Button(Local("查看全部 ›", "View all ›"), "ViewAllRoleCards");
        _allCards.Pressed += OpenCardList;
        previewHeader.AddChild(_allCards);
        _poolSection.AddChild(previewHeader);
        _preview = new HBoxContainer { Name = "NativeCardPreviews", CustomMinimumSize = new Vector2(0, 170) };
        _preview.AddThemeConstantOverride("separation", 5);
        _poolSection.AddChild(_preview);
        _poolSection.AddChild(Text(Local("卡池构成", "Pool composition"), BodySize, Gold));
        _distribution = new VBoxContainer();
        _poolSection.AddChild(_distribution);

        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 12);
        _characterInfo = Text("", SmallSize, Muted);
        _characterInfo.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        right.AddChild(_characterInfo);
        _pendingUpdate = new HBoxContainer { Visible = false };
        _pendingUpdate.AddThemeConstantOverride("separation", 12);
        _pendingVersion = Text("", SmallSize, Gold);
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
        _current = RuntimeCards.CardFor(SelectedButton(_screen)?.Character);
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
        _coverScroll.ScrollVertical = 0;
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
        _opening = false;
        Animate(open: false);
    }

    internal void Dismiss()
    {
        _opening = false;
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

    private async void FocusCurrentTile()
    {
        var tile = _current == null ? null : _tiles.GetValueOrDefault(_current.Id);
        var target = tile ?? (_browseBar.Visible ? _headerImport : _import);
        if (!_coverScroll.IsAncestorOf(target))
        {
            CharaStyle.Focus(target);
            return;
        }

        // A new tile can receive focus before the grid assigns it a position.
        _coverScroll.FollowFocus = false;
        CharaStyle.Focus(target);
        _coverScroll.FollowFocus = true;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (_opening && IsInstanceValid(target) && target.HasFocus())
            _coverScroll.EnsureControlVisible(target);
    }

    private static void OpenImportPicker()
    {
        if (NGame.Instance?.MainMenu is { } menu) MainMenu.OpenPicker(menu);
    }

    internal bool ContainsFocus(Control? focused) =>
        focused == _entry || focused == _handle || (Visible && focused != null && IsAncestorOf(focused));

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
            preview.Texture = texture == null ? null : FramedPortrait(texture);
            if (coverMark != null) coverMark.Visible = texture == null;
        }
    }

    internal void UpdateEntry()
    {
        var selected = RuntimeCards.CardFor(SelectedButton(_screen)?.Character);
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
        var plate = Plate(new Color("08101ceb"), new Color("84aac452"), 14);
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
        var arrow = Text("›", 31, new Color("161514"));
        arrow.HorizontalAlignment = HorizontalAlignment.Center;
        arrow.MouseFilter = MouseFilterEnum.Ignore;
        var badge = new PanelContainer
        {
            Name = "FoldedAlbumArrow", CustomMinimumSize = new Vector2(42, 42),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter, MouseFilter = MouseFilterEnum.Ignore
        };
        badge.AddThemeStyleboxOverride("panel", Plate(Gold, Gold, 21));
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
        _coverScroll.ScrollVertical = 0;
        Refresh();
        if ((_page == 0 && direction < 0) || (_nextPage.Disabled && direction > 0))
            FocusCurrentTile();
    }

    private void Refresh(bool revealCurrent = false)
    {
        var wasFocused = GetViewport().GuiGetFocusOwner() is { } focused && _cards.IsAncestorOf(focused);
        ClearTiles();
        var catalogue = RuntimeCards.Album.ToArray();
        var visible = catalogue.Where(card => _showHidden.ButtonPressed || !RuntimeCards.IsHidden(card)).ToArray();
        var query = _roleSearch.Text.Trim();
        var matches = string.IsNullOrEmpty(query) ? visible : visible.Where(card =>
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
        var next = cards.FirstOrDefault(card => card.Id == _current?.Id) ?? cards.FirstOrDefault();
        if (next?.Id != _current?.Id) _detailsScroll.ScrollVertical = 0;
        _current = next;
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
        var currentKeys = cards.Concat(catalogue.Where(card => card.Digest != null))
            .DistinctBy(card => card.Id).ToDictionary(card => card.Id, CoverVersion);
        foreach (var (id, cover) in _covers.ToArray())
            if (!currentKeys.TryGetValue(id, out var version) || version != cover.VersionKey)
                _covers.Remove(id);

        foreach (var card in cards)
        {
            var tile = Button("", "AlbumCard_" + card.Id);
            tile.CustomMinimumSize = new Vector2(112, 298);
            tile.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            tile.AddThemeStyleboxOverride("normal", Plate(Surface, Border, ControlRadius));
            var focus = Plate(Colors.Transparent, new Color("efc851a0"), ControlRadius);
            focus.SetBorderWidthAll(2);
            tile.AddThemeStyleboxOverride("focus", focus);
            tile.TooltipText = SafeTitle(card);
            tile.Pressed += () =>
            {
                _current = card;
                _detailsScroll.ScrollVertical = 0;
                UpdateSelection();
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
                var badge = Text(Local("使用中", "Selected"), 15, Gold);
                badge.HorizontalAlignment = HorizontalAlignment.Center;
                badge.MouseFilter = MouseFilterEnum.Ignore;
                var tag = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
                tag.AddThemeStyleboxOverride("panel", Plate(Background, new Color("efc8518a"), 8, 6, 1));
                tile.AddChild(tag);
                tag.AddChild(badge);
                tag.SetAnchorsAndOffsetsPreset(LayoutPreset.TopRight);
                tag.OffsetLeft = -94;
                tag.OffsetRight = -9;
                tag.OffsetTop = 27;
                tag.OffsetBottom = 50;
            }
        }
        _cards.Columns = cards.Length == 0 ? 1 : 3;
        _import.CustomMinimumSize = new Vector2(112, cards.Length == 0 ? 176 : 298);
        _import.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _import.Visible = !_browseBar.Visible;
        _cards.MoveChild(_import, -1);
        var visibleSlots = cards.Length + (_import.Visible ? 1 : 0);
        var emptySlots = (3 - visibleSlots % 3) % 3;
        for (var i = 0; i < emptySlots && cards.Length > 0; i++)
        {
            var placeholder = new Panel { CustomMinimumSize = new Vector2(112, 298),
                SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            placeholder.AddThemeStyleboxOverride("panel", Plate(Colors.Transparent, Colors.Transparent, ControlRadius));
            _cards.AddChild(placeholder);
        }
        UpdateSelection();
        if (wasFocused && _opening) FocusCurrentTile();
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
        card.Digest ?? card.Id + (card.Character == null ? "/preview" : "/loaded");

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
        var useDefault = card.Digest == null && (card.Registration?.Cover == null || image == null);
        var art = new Control { MouseFilter = MouseFilterEnum.Ignore, ClipContents = true };
        tile.AddChild(art);
        art.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var inset = useDefault ? 4 : 6;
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
        var accent = (role?.NameColor ?? new Color("c3a2e8")).Lerp(new Color("c3a2e8"), .66f);
        var background = new ShaderMaterial { Shader = DefaultCover };
        background.SetShaderParameter("top", accent.Darkened(.5f));
        AddCoverLayer(art, new ColorRect { Material = background });

        var portrait = new TextureRect
        {
            Name = "DefaultPortrait", Texture = image == null ? null : FramedPortrait(image),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered
        };
        AddCoverLayer(art, portrait);
        portrait.OffsetBottom = -50;
        var shade = new ColorRect { Material = new ShaderMaterial { Shader = CardArtShade } };
        AddCoverLayer(art, shade);
        shade.OffsetBottom = -50;

        var native = NativeButton(role)?.GetNodeOrNull<TextureRect>("%Icon");
        if (native?.Texture is { } texture) portrait.Texture = FramedPortrait(texture);
        var coverMark = image == null ? AddCoverMark(art, title, accent) : null;
        if (coverMark != null) coverMark.Visible = portrait.Texture == null;
        if (native != null) _liveCovers.Add((native, portrait, image, coverMark));

        var label = new PanelContainer();
        label.AddThemeStyleboxOverride("panel", Plate(accent.Lightened(.28f), Colors.Transparent, 2));
        AddCoverLayer(art, label, LayoutPreset.TopLeft);
        label.Position = new Vector2(11, 9);
        label.CustomMinimumSize = new Vector2(54, 14);
        var source = Text(card.Registration == null ? Local("模组角色", "Mod") : Local("卡册角色", "Album"), 11, new Color("171420"));
        source.HorizontalAlignment = HorizontalAlignment.Center;
        source.MouseFilter = MouseFilterEnum.Ignore;
        label.AddChild(source);

        var eyelet = new Panel { CustomMinimumSize = new Vector2(9, 9) };
        var ring = Plate(new Color("151b2a"), new Color("f3f2ee"), 5);
        ring.SetBorderWidthAll(2);
        eyelet.AddThemeStyleboxOverride("panel", ring);
        AddCoverLayer(art, eyelet, LayoutPreset.CenterTop);
        eyelet.OffsetTop = 12;
        eyelet.OffsetBottom = 21;

        if (DisplayVersion(card.Version) is { } version)
        {
            var edition = Text(version, 10, new Color("f3f2ee"));
            edition.HorizontalAlignment = HorizontalAlignment.Right;
            edition.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            AddCoverLayer(art, edition, LayoutPreset.TopRight);
            edition.OffsetLeft = -82;
            edition.OffsetRight = -10;
            edition.OffsetTop = 8;
            edition.OffsetBottom = 24;
        }

        var vertical = title.Any(character => character is >= '\u3400' and <= '\u9fff');
        var caption = Text(vertical ? VerticalTitle(title, 7) : title,
            vertical ? Math.Min(31, 167 / Math.Clamp(title.Length, 2, 7)) : 25, Colors.White);
        caption.Name = "DefaultCoverTitle";
        caption.VerticalAlignment = VerticalAlignment.Top;
        caption.AddThemeFontOverride("font", HeadingTypeface);
        caption.AddThemeColorOverride("font_shadow_color", new Color("060913b0"));
        caption.AddThemeConstantOverride("shadow_offset_y", 2);
        caption.AddThemeConstantOverride("line_spacing", -5);
        if (!vertical)
        {
            caption.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            caption.MaxLinesVisible = 2;
            caption.Resized += () => FitTitleFont(caption, 25, 19);
        }
        caption.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        AddCoverLayer(art, caption, LayoutPreset.TopWide);
        caption.OffsetLeft = 11;
        caption.OffsetRight = -14;
        caption.OffsetTop = 32;
        caption.OffsetBottom = 223;
        if (!vertical) FitTitleFont(caption, 25, 19);

        var foil = new ColorRect { Color = accent };
        AddCoverLayer(art, foil, LayoutPreset.BottomWide);
        foil.OffsetTop = -52;
        foil.OffsetBottom = -49;
        var paper = new ColorRect { Name = "DefaultCardPaper", Material = new ShaderMaterial { Shader = CardPaper } };
        AddCoverLayer(art, paper, LayoutPreset.BottomWide);
        paper.OffsetTop = -49;
        RenderCoverInformation(paper, card);

        var frame = new Panel();
        frame.AddThemeStyleboxOverride("panel", Plate(Colors.Transparent, new Color("d7c7e454"), 6));
        AddCoverLayer(art, frame);
    }

    private static Control AddCoverMark(Control art, string title, Color accent)
    {
        const int diameter = 84;
        var mark = new Panel { Name = "DefaultCoverMark" };
        mark.AddThemeStyleboxOverride("panel", Plate(new Color("141524"), accent.Darkened(.28f), diameter / 2));
        AddCoverLayer(art, mark, LayoutPreset.Center);
        mark.OffsetLeft = -diameter / 2;
        mark.OffsetRight = diameter / 2;
        mark.OffsetTop = -diameter / 2 - 8;
        mark.OffsetBottom = diameter / 2 - 8;
        var name = title.Trim();
        if (name.StartsWith("The ", StringComparison.OrdinalIgnoreCase)) name = name[4..].TrimStart();
        var firstCharacter = name.Length == 0 ? "◇" : System.Globalization.StringInfo.GetNextTextElement(name);
        var glyph = Heading(firstCharacter, 44);
        glyph.AddThemeColorOverride("font_color", accent.Lightened(.46f));
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        AddCoverLayer(mark, glyph);
        return mark;
    }

    private static Texture2D FramedPortrait(Texture2D texture)
    {
        var size = texture.GetSize();
        var height = size.X * (240f / 204);
        if (size.X <= 0 || height >= size.Y) return texture;
        // Preserve the face or the top of a tall portrait when fitting it into the art area.
        return new AtlasTexture { Atlas = texture, FilterClip = true,
            Region = new Rect2(0, (size.Y - height) * .16f, size.X, height) };
    }

    private static void RenderCoverInformation(Control paper, RuntimeCards.AlbumCard card)
    {
        var footer = new HBoxContainer();
        AddCoverLayer(paper, footer);
        footer.OffsetLeft = 9;
        footer.OffsetRight = -8;
        footer.OffsetTop = 5;
        footer.OffsetBottom = -5;
        var ink = new Color("242129");
        var context = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore };
        context.AddThemeConstantOverride("separation", 1);
        footer.AddChild(context);
        var prefix = SafeTitle(card) + " · ";
        var sourceName = card.Source.StartsWith(prefix, StringComparison.Ordinal) ? card.Source[prefix.Length..] : card.Source;
        var source = Text(sourceName, 13, ink);
        source.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        source.MouseFilter = MouseFilterEnum.Ignore;
        context.AddChild(source);
        if (card.Author?.Trim() is { Length: > 0 } authorName && !sourceName.Equals(authorName, StringComparison.OrdinalIgnoreCase))
        {
            var author = Text(authorName, 10, new Color("5a5260"));
            author.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            author.MouseFilter = MouseFilterEnum.Ignore;
            context.AddChild(author);
        }
        if (card.Character is { } role)
        {
            AddMetric(footer, role.StartingHp, Local("生命", "HP"), ink);
        }
    }

    private static string? DisplayVersion(string? version) => version?.Trim() switch
    {
        null or "" => null,
        var text when text.StartsWith("v", StringComparison.OrdinalIgnoreCase) => text,
        var text => "v" + text
    };

    private static void AddMetric(HBoxContainer footer, int value, string label, Color ink)
    {
        var column = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(31, 0) };
        column.AddThemeConstantOverride("separation", -4);
        footer.AddChild(column);
        var number = Text(value.ToString(), 19, ink);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        number.MouseFilter = MouseFilterEnum.Ignore;
        column.AddChild(number);
        var caption = Text(label, 10, ink);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        caption.MouseFilter = MouseFilterEnum.Ignore;
        column.AddChild(caption);
    }

    private static void AddCoverLayer(Control parent, Control child, LayoutPreset layout = LayoutPreset.FullRect)
    {
        child.MouseFilter = MouseFilterEnum.Ignore;
        parent.AddChild(child);
        child.SetAnchorsAndOffsetsPreset(layout);
    }

    private void UpdateSelection()
    {
        foreach (var (id, tile) in _tiles)
        {
            var selected = id == _current?.Id;
            var style = Plate(Surface, selected ? Gold : Border, ControlRadius);
            if (selected) style.SetBorderWidthAll(3);
            tile.AddThemeStyleboxOverride("normal", style);
        }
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
        _stats.Text = role == null ? (_current == null ? "" : hidden
            ? Local("放回卡册后可查看卡池", "Restore this card to view its card pool")
            : Local("选用后加载角色和卡池", "Character loads on selection")) :
            Local($"生命 {role.StartingHp}/{role.StartingHp}      卡牌 {collection.Length} 张",
                $"{role.StartingHp}/{role.StartingHp} HP      {collection.Length} cards");
        var description = role == null ? "" : new LocString("characters", role.CharacterSelectDesc).GetFormattedText();
        _description.Text = _current == null
            ? Local("选择一张卡查看角色、初始遗物和完整卡池。", "Select a card to see its character, starting relic and card pool.")
            : _current.Description ?? description;
        _description.Visible = !string.IsNullOrWhiteSpace(_description.Text);
        var relic = role?.StartingRelics.FirstOrDefault();
        _relicName.Text = relic?.Title.GetFormattedText() ?? "";
        _relicText.Text = relic == null ? "" : RelicDescription(relic, role!,
            hidden || RegisteredCharacters.IsInactive(role!.GetType()));
        _relicImage.Texture = relic?.Icon;
        (_relicImage.GetParent() as Control)!.Visible = relic != null;
        _characterInfo.Text = _current == null ? "" : string.Join("  ·  ", new[] {
            _current.Source, _current.Author, DisplayVersion(_current.Version),
            hidden ? Local("已移出", "Archived") : null }.Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        _allCards.Text = Local($"查看全部 {collection.Length} 张 ›", $"View {collection.Length} cards ›");
        _allCards.Disabled = collection.Length == 0;
        _poolSection.Visible = collection.Length != 0;
        ClearPreviews(_preview);
        var sample = (role?.StartingDeck ?? []).Concat(collection).DistinctBy(card => card.Id).Take(5);
        foreach (var card in sample)
        {
            var holder = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            _preview.AddChild(holder);
            DrawCard(holder, card);
        }
        ClearChildren(_distribution);
        if (collection.Length > 0)
        {
            RenderBreakdown(Local("类型", "Type"), collection.GroupBy(card => card.Type).Select(group => (group.Key.ToString(), group.Count())));
            RenderBreakdown(Local("稀有度", "Rarity"), collection.GroupBy(card => card.Rarity).Select(group => (group.Key.ToString(), group.Count())));
        }
        UpdateActions(role);
    }

    private void UpdateActions(CharacterModel? role)
    {
        var hidden = _current != null && RuntimeCards.IsHidden(_current);
        _archive.Visible = _current?.CanArchive == true;
        _archive.Text = hidden ? Local("放回卡册", "Restore card") : Local("移出卡册", "Archive card");
        var locked = NativeButton(role)?.IsLocked == true;
        _select.Disabled = _current == null || hidden || locked || RuntimeCards.NeedsRestart;
        _select.Text = locked ? Local("尚未解锁", "Locked") : Local("选用这张卡", "Select character");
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
            var character = requested.Registration == null
                ? requested.Character
                : RegisteredCharacters.Activate(requested.ModelId);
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
        var cards = PoolCards();
        if (cards.Length == 0) return;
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
        var choices = cards.Select(card => (Card: card, Title: card.Title)).ToArray();
        CardModel[] visible = [];
        CardModel? lastSelected = null;

        void ResetPreview()
        {
            foreach (var rendered in preview.GetChildren().OfType<NCard>().ToArray()) ReturnPreview(rendered);
        }
        void Display(int index)
        {
            ResetPreview();
            if ((uint)index < visible.Length)
                DrawCard(preview, visible[index]);
        }

        void Filter(string input)
        {
            var query = input.Trim();
            var matches = choices.Where(choice => choice.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                choice.Card.Id.Entry.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            visible = matches.Select(choice => choice.Card).ToArray();
            list.Clear();
            foreach (var choice in matches) list.AddItem(choice.Title);
            resultCount.Text = $"{visible.Length} / {cards.Length}";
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
            var bar = new ColorRect { Color = color, SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = count };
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
