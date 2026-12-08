using Godot;
using MegaCrit.Sts2.Core.ControllerInput;

namespace CharaLib;

internal sealed class CharaDialog : Window
{
    private const string WindowGroup = "CharaLibWindows";
    private static readonly StringName UiAccept = "ui_accept";
    private static readonly HashSet<(int Device, string Key)> CapturedBackKeys = [];
    private readonly Button _defaultFocus;
    private readonly Button _close;
    private Control? _returnFocus;
    private CanvasLayer? _backdrop;
    private bool _closed;
    private bool _busy;

    internal VBoxContainer Content { get; }
    internal Button PrimaryButton { get; }
    internal event Action? Dismissed;

    internal CharaDialog(string name, string title, string action = "关闭", Action? confirm = null)
    {
        Name = name;
        Title = title;
        Borderless = true;
        Transparent = true;
        TransparentBg = true;
        Unresizable = true;
        Transient = true;
        Exclusive = true;
        Visible = false;
        Theme = CharaStyle.Theme;
        CloseRequested += RequestClose;
        WindowInput += OnWindowInput;

        var panel = new PanelContainer();
        var plate = CharaStyle.Plate(CharaStyle.Background, CharaStyle.Border, CharaStyle.SurfaceRadius, 34, 30);
        panel.AddThemeStyleboxOverride("panel", plate);
        AddChild(panel);
        panel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var layout = new VBoxContainer();
        layout.AddThemeConstantOverride("separation", 22);
        panel.AddChild(layout);

        var header = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Begin };
        layout.AddChild(header);
        var heading = CharaStyle.Heading(title, 36);
        heading.CustomMinimumSize = new Vector2(0, CharaStyle.ControlHeight);
        heading.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        heading.TooltipText = title;
        heading.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(heading);
        _close = CharaStyle.Button("×", "DismissDialog");
        _close.CustomMinimumSize = new Vector2(CharaStyle.ControlHeight, CharaStyle.ControlHeight);
        _close.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        _close.TooltipText = CharaStyle.Local("关闭", "Close");
        _close.Pressed += RequestClose;
        header.AddChild(_close);

        var scroll = new ScrollContainer
        {
            Name = "DialogScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            FollowFocus = true
        };
        layout.AddChild(scroll);
        Content = new VBoxContainer
        {
            Name = "DialogContent",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        scroll.AddChild(Content);
        var footer = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.End };
        layout.AddChild(footer);
        PrimaryButton = CharaStyle.Button(action == "关闭" ? CharaStyle.Local("关闭", "Close") : action,
            "ConfirmDialog", primary: true);
        PrimaryButton.Pressed += () =>
        {
            if (_closed || _busy) return;
            Dismiss();
            confirm?.Invoke();
        };
        _defaultFocus = PrimaryButton;
        if (confirm != null)
        {
            var cancel = CharaStyle.Button(CharaStyle.Local("取消", "Cancel"), "CancelDialog");
            cancel.Pressed += RequestClose;
            footer.AddChild(cancel);
            _defaultFocus = cancel;
        }
        footer.AddChild(PrimaryButton);
    }

    internal static bool AnyOpen(Node host) =>
        host.IsInsideTree() && host.GetTree().GetNodesInGroup(WindowGroup).OfType<Window>().Any(window => window.Visible);

    internal void ShowWithin(Node host, Vector2I size, Control? firstFocus = null)
    {
        _returnFocus = host.GetViewport().GuiGetFocusOwner();
        host.AddChild(this);
        _backdrop = AddBackdrop(host, this);
        PopupCenteredClamped(size, .91f);
        CharaStyle.Focus(firstFocus ?? _defaultFocus, deferred: true);
    }

    internal void Dismiss()
    {
        if (_closed) return;
        _closed = true;
        Hide();
        _backdrop?.Hide();
        Dismissed?.Invoke();
        CharaStyle.Focus(_returnFocus, deferred: true);
        QueueFree();
    }

    internal void SetBusy()
    {
        _busy = true;
        _close.Disabled = true;
        PrimaryButton.Disabled = true;
    }

    private void RequestClose()
    {
        if (!_busy) Dismiss();
    }

    private void OnWindowInput(InputEvent inputEvent)
    {
        if (!Visible || !HandleBack(inputEvent, RequestClose)) return;
        SetInputAsHandled();
    }

    internal static bool RouteCancel(Node host, InputEvent inputEvent)
    {
        if (ConsumeBackRelease(inputEvent)) return true;
        if (!IsCancel(inputEvent)) return false;
        if (!host.IsInsideTree()) return false;
        var active = host.GetTree().GetNodesInGroup(WindowGroup).OfType<Window>().LastOrDefault(window => window.Visible);
        if (active == null) return false;
        return HandleBack(inputEvent, () => active.EmitSignal(Window.SignalName.CloseRequested));
    }

    // Steam Input sends the game's ui_select action. Godot widgets listen for ui_accept.
    internal static bool NeedsConfirmRouting(InputEvent inputEvent, bool allowEnter = false) =>
        !inputEvent.IsAction(UiAccept) && (inputEvent.IsAction(MegaInput.select) ||
            allowEnter && inputEvent is InputEventKey { AltPressed: false, CtrlPressed: false,
                MetaPressed: false, ShiftPressed: false } key &&
            (key.Keycode is Key.Enter or Key.KpEnter ||
                (key.Keycode == Key.None && key.PhysicalKeycode is Key.Enter or Key.KpEnter)));

    internal static bool RouteConfirm(Viewport viewport, InputEvent inputEvent)
    {
        var focus = viewport.GuiGetFocusOwner();
        if (!NeedsConfirmRouting(inputEvent, focus is BaseButton or ItemList)) return false;
        viewport.SetInputAsHandled();
        if (inputEvent.IsEcho()) return true;
        var pressed = inputEvent.IsPressed();
        var device = inputEvent.Device;
        Callable.From(() =>
        {
            if (!IsInstanceValid(viewport) || !viewport.IsInsideTree() ||
                viewport is Window { Visible: false } || focus != viewport.GuiGetFocusOwner()) return;
            using var translated = new InputEventAction { Action = UiAccept, Device = device, Pressed = pressed };
            viewport.PushInput(translated, true);
        }).CallDeferred();
        return true;
    }

    internal static void OnSearchSubmit(LineEdit search, Action submit)
    {
        search.TextSubmitted += _ => submit();
        search.GuiInput += inputEvent =>
        {
            // LineEdit recognizes physical Enter, but ignores the routed controller action.
            if (inputEvent is InputEventKey || !inputEvent.IsActionPressed(UiAccept)) return;
            search.AcceptEvent();
            submit();
        };
    }

    internal static bool HandleBack(InputEvent inputEvent, Action dismiss)
    {
        if (ConsumeBackRelease(inputEvent)) return true;
        if (!IsCancel(inputEvent)) return false;
        if (BackKey(inputEvent) is { } key) CapturedBackKeys.Add(key);
        dismiss();
        return true;
    }

    private static bool IsCancel(InputEvent inputEvent) =>
        inputEvent.IsActionPressed(MegaInput.cancel) ||
        inputEvent.IsActionPressed(MegaInput.back) ||
        inputEvent.IsActionPressed(MegaInput.pauseAndBack);

    private static bool ConsumeBackRelease(InputEvent inputEvent)
    {
        if (!inputEvent.IsActionReleased(MegaInput.cancel) && !inputEvent.IsActionReleased(MegaInput.back) &&
            !inputEvent.IsActionReleased(MegaInput.pauseAndBack)) return false;
        return BackKey(inputEvent) is { } key && CapturedBackKeys.Remove(key);
    }

    private static (int Device, string Key)? BackKey(InputEvent inputEvent) => inputEvent switch
    {
        InputEventKey key => (key.Device, $"Key:{(key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode)}"),
        InputEventJoypadButton button => (button.Device, $"Pad:{button.ButtonIndex}"),
        InputEventJoypadMotion motion => (motion.Device, $"Axis:{motion.Axis}"),
        InputEventMouseButton button => (button.Device, $"Mouse:{button.ButtonIndex}"),
        InputEventAction action => (action.Device, $"Action:{action.Action}"),
        _ => null
    };

    internal static CharaDialog Message(Node host, string name, string title, string message, Vector2I? size = null)
    {
        var dialog = new CharaDialog(name, title);
        dialog.AddMessage(message);
        dialog.ShowWithin(host, size ?? new Vector2I(710, 348));
        return dialog;
    }

    internal Label AddMessage(string message, Color? color = null)
    {
        var label = CharaStyle.Text(message, CharaStyle.BodySize, color ?? CharaStyle.Ink);
        label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        label.AddThemeConstantOverride("line_spacing", 6);
        Content.AddChild(label);
        return label;
    }

    internal static CanvasLayer AddBackdrop(Node host, Window window)
    {
        window.AddToGroup(WindowGroup);
        window.WindowInput += inputEvent => RouteConfirm(window, inputEvent);
        var backdrop = new CanvasLayer { Layer = 105, Visible = window.Visible };
        host.AddChild(backdrop);
        var shade = new ColorRect
        {
            Color = new Color("050a14a8"),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        backdrop.AddChild(shade);
        shade.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        window.VisibilityChanged += () =>
        {
            if (IsInstanceValid(backdrop)) backdrop.Visible = window.Visible;
        };
        window.TreeExiting += () =>
        {
            if (IsInstanceValid(backdrop)) backdrop.QueueFree();
        };
        return backdrop;
    }
}
