using Godot;
using MegaCrit.Sts2.Core.Localization;

namespace CharaLib;

internal static class CharaStyle
{
    internal const int BodySize = 24;
    internal const int SmallSize = 20;
    internal const int ControlHeight = 54;
    internal const int ControlRadius = 11;
    internal const int SurfaceRadius = 24;
    internal static readonly Color Ink = new("f3f2ee");
    internal static readonly Color Muted = new("adb0b9");
    internal static readonly Color Gold = new("e9c45a");
    internal static readonly Color Background = new("12141a");
    internal static readonly Color Surface = new("1a1d24");
    internal static readonly Color Border = new("3a3e48");
    internal static readonly Color Field = new("16181e");
    private static readonly Color Hover = new("242831");
    private static readonly Color Pressed = new("30343e");
    private static readonly Color PrimaryText = new("111214");
    private static readonly Color GoldHover = new("f2d27a");
    private static readonly Color GoldPressed = new("c9a443");
    private static readonly Color DisabledText = new("92959e");
    private static readonly Color DisabledFill = new("20232b");
    private static Theme? _theme;
    private static SystemFont? _displayFont;
    private static SystemFont? _metadataFont;

    internal static Theme Theme => _theme ??= CreateTheme();
    internal static string Local(string chinese, string english) =>
        LocManager.Instance.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? chinese : english;

    internal static void Focus(Control? control, bool deferred = false)
    {
        void Grab()
        {
            if (!GodotObject.IsInstanceValid(control) || !control!.IsInsideTree() || !control.IsVisibleInTree() ||
                control.FocusMode == Control.FocusModeEnum.None || control is BaseButton { Disabled: true }) return;
            control.GrabFocus();
        }
        if (deferred) Callable.From(Grab).CallDeferred();
        else Grab();
    }
    private static SystemFont DisplayFont => _displayFont ??= new()
    {
        FontNames = ["Kreon", "Noto Serif SC", "Songti SC", "SimSun"],
        FontWeight = 800
    };
    internal static SystemFont MetadataFont => _metadataFont ??= new()
    {
        FontNames = ["IBM Plex Mono", "Consolas", "Noto Sans Mono", "Microsoft YaHei UI", "Noto Sans CJK SC"],
        FontWeight = 500
    };

    internal static Label Text(string text, int size, Color color)
    {
        var label = new Label { Text = text, VerticalAlignment = VerticalAlignment.Center };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    internal static Label Heading(string text, int size)
    {
        var heading = Text(text, size, Ink);
        heading.AddThemeFontOverride("font", DisplayFont);
        return heading;
    }

    internal static Label Metadata(string text, int size, Color color)
    {
        var label = Text(text, size, color);
        label.AddThemeFontOverride("font", MetadataFont);
        return label;
    }

    internal static Button Button(string text, string name, bool primary = false)
    {
        var button = new Button { Text = text, Name = name, CustomMinimumSize = new Vector2(110, ControlHeight),
            Theme = Theme, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
        if (primary) button.ThemeTypeVariation = "CharaPrimaryButton";
        return button;
    }

    internal static StyleBoxFlat Plate(Color color, Color border, int radius, float horizontal = 0, float vertical = 0,
        int borderWidth = 1)
    {
        var style = new StyleBoxFlat
        {
            BgColor = color, BorderColor = border,
            ContentMarginLeft = horizontal, ContentMarginRight = horizontal,
            ContentMarginTop = vertical, ContentMarginBottom = vertical
        };
        style.SetBorderWidthAll(borderWidth);
        style.SetCornerRadiusAll(radius);
        return style;
    }

    private static Theme CreateTheme()
    {
        var theme = new Theme
        {
            DefaultFont = new SystemFont { FontNames = ["Microsoft YaHei UI", "Noto Sans CJK SC", "Segoe UI", "Arial"] },
            DefaultFontSize = BodySize
        };
        theme.SetTypeVariation("CharaPrimaryButton", "Button");
        var focus = Plate(Colors.Transparent, Ink, ControlRadius);
        focus.SetBorderWidthAll(2);
        focus.ExpandMarginLeft = 2;
        focus.ExpandMarginRight = 2;
        focus.ExpandMarginTop = 2;
        focus.ExpandMarginBottom = 2;
        var normal = Plate(Surface, Border, ControlRadius, 16, 9);
        var hover = Plate(Hover, Ink.Darkened(.35f), ControlRadius, 16, 9);
        var pressed = Plate(Pressed, Muted, ControlRadius, 16, 9);
        var disabled = Plate(DisabledFill, Border, ControlRadius, 16, 9);
        foreach (var type in new[] { "Button", "OptionButton", "CheckBox", "CheckButton", "LineEdit", "MenuButton" })
        {
            theme.SetColor("font_color", type, Ink);
            theme.SetColor("font_hover_color", type, Ink);
            theme.SetColor("font_pressed_color", type, Ink);
            theme.SetColor("font_focus_color", type, Ink);
            theme.SetColor("font_disabled_color", type, DisabledText);
            theme.SetStylebox("normal", type, normal);
            theme.SetStylebox("hover", type, hover);
            theme.SetStylebox("pressed", type, pressed);
            theme.SetStylebox("disabled", type, disabled);
            theme.SetStylebox("focus", type, focus);
        }
        const string primary = "CharaPrimaryButton";
        theme.SetStylebox("normal", primary, Plate(Gold, Gold, ControlRadius, 18, 9));
        theme.SetStylebox("hover", primary, Plate(GoldHover, GoldHover, ControlRadius, 18, 9));
        theme.SetStylebox("pressed", primary, Plate(GoldPressed, Gold, ControlRadius, 18, 9));
        foreach (var state in new[] { "font_color", "font_hover_color", "font_pressed_color", "font_focus_color" })
            theme.SetColor(state, primary, PrimaryText);

        var field = Plate(Field, Border, ControlRadius, 14, 9);
        theme.SetStylebox("normal", "LineEdit", field);
        theme.SetColor("font_placeholder_color", "LineEdit", Muted);
        theme.SetColor("selection_color", "LineEdit", Pressed);
        theme.SetColor("caret_color", "LineEdit", Ink);
        theme.SetColor("font_color", "Label", Ink);
        theme.SetColor("default_color", "RichTextLabel", Ink);
        theme.SetConstant("line_spacing", "RichTextLabel", 5);
        theme.SetColor("font_color", "ItemList", Ink);
        theme.SetColor("font_selected_color", "ItemList", Ink);
        theme.SetColor("font_hovered_color", "ItemList", Ink);
        theme.SetStylebox("panel", "ItemList", field);
        theme.SetStylebox("focus", "ItemList", focus);
        theme.SetStylebox("hovered", "ItemList", Plate(Hover, Border, 10));
        theme.SetStylebox("selected", "ItemList", Plate(Pressed, Border, 10));
        theme.SetStylebox("selected_focus", "ItemList", Plate(Pressed, Muted, 10));
        theme.SetConstant("v_separation", "ItemList", 11);
        theme.SetColor("font_color", "Tree", Ink);
        theme.SetStylebox("panel", "Tree", field);
        theme.SetStylebox("selected", "Tree", Plate(Pressed, Border, 10));
        theme.SetStylebox("selected_focus", "Tree", Plate(Pressed, Muted, 10));
        theme.SetConstant("v_separation", "Tree", 8);
        theme.SetStylebox("panel", "PopupMenu", Plate(Background, Border, ControlRadius, 12, 9));
        theme.SetStylebox("hover", "PopupMenu", Plate(Hover, Border, 9));
        theme.SetColor("font_color", "PopupMenu", Ink);
        theme.SetConstant("v_separation", "PopupMenu", 12);
        theme.SetStylebox("scroll", "VScrollBar", Plate(Field, Field, 7, 7, 0));
        theme.SetStylebox("grabber", "VScrollBar", Plate(Border, Border, 7, 6, 0));
        theme.SetStylebox("grabber_highlight", "VScrollBar", Plate(Muted, Muted, 7, 6, 0));
        theme.SetStylebox("grabber_pressed", "VScrollBar", Plate(Ink, Ink, 7, 6, 0));
        theme.SetConstant("separation", "VBoxContainer", 14);
        theme.SetConstant("separation", "HBoxContainer", 14);
        theme.SetStylebox("panel", "PanelContainer", Plate(Surface, Border, SurfaceRadius));
        theme.SetStylebox("panel", "AcceptDialog", Plate(Background, Border, SurfaceRadius, 26, 20));
        theme.SetConstant("buttons_separation", "AcceptDialog", 14);
        theme.SetFont("title_font", "Window", DisplayFont);
        theme.SetFontSize("title_font_size", "Window", 30);
        theme.SetConstant("title_height", "Window", 56);
        theme.SetConstant("close_h_offset", "Window", 27);
        theme.SetConstant("close_v_offset", "Window", 35);
        theme.SetColor("title_color", "Window", Ink);
        var window = Plate(Background, Border, SurfaceRadius);
        window.ExpandMarginTop = 56;
        theme.SetStylebox("embedded_border", "Window", window);
        theme.SetStylebox("embedded_unfocused_border", "Window", window);
        return theme;
    }
}
