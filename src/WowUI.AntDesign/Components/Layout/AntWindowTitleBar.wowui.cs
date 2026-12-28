using System.Diagnostics;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>
/// Cross-platform Avalonia / VelaShell-inspired borderless window title bar (<c>AntWindowTitleBar.wowui</c> + <c>.wowui.cs</c>)
/// featuring adaptive OS caption controls (Windows Fluent square buttons with Win11 Snap Layout support,
/// macOS left-aligned red/yellow/green traffic lights or native AppKit spacer, Linux GNOME/Adwaita circular buttons),
/// drag-to-move, double-click-to-maximize, maximized drag-to-restore, and extensible <see cref="ActionsSlot"/>
/// (placed immediately to the left of the Minimize button on Windows/Linux and on the right on macOS),
/// <see cref="LeadingSlot"/>, and <see cref="CenterSlot"/>.
/// </summary>
public partial class AntWindowTitleBar
{
    private const float DragThresholdPx = 4f;
    private const double DoubleClickMaxMs = 400.0;
    private readonly ScopedState<bool> _isMaximized = new(false);
    private readonly ScopedState<bool> _isTrafficGroupHovered = new(false);
    private readonly ScopedState<bool> _isMaximizeNcHovered = new(false);
    private readonly ScopedState<WindowChromeStyle> _chromeStyleOverride = new(WindowChromeStyle.Auto);
    private bool _controllerAttached;
    private bool _pendingMaximizedDrag;
    private float _dragStartX;
    private float _dragStartY;
    private long _lastClickTimestamp;
    private float _lastClickX;
    private float _lastClickY;

    /// <summary>
    /// Native or in-memory window controller wired to Minimize, Maximize/Restore, Close,
    /// Move drag, and Windows 11 <c>HTMAXBUTTON</c> Snap Layout integration.
    /// </summary>
    public IWindowChromeController? WindowController
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            DetachController();
            field = value;
            AttachController();
        }
    }

    /// <summary>
    /// Optional custom slot rendered immediately to the left of the Minimize / window control buttons
    /// on Windows and Linux (and on the right side on macOS). Children placed in <see cref="WowComponent.DefaultSlot"/>
    /// also render in this extensible actions area.
    /// </summary>
    public WowSlot? ActionsSlot
    {
        get => GetSlot("actions");
        set => SetSlot("actions", value);
    }

    /// <summary>Optional custom slot rendered on the left side after the brand icon and title.</summary>
    public WowSlot? LeadingSlot
    {
        get => GetSlot("leading");
        set => SetSlot("leading", value);
    }

    /// <summary>Optional custom slot rendered in the flexible center region of the title bar.</summary>
    public WowSlot? CenterSlot
    {
        get => GetSlot("center");
        set => SetSlot("center", value);
    }

    /// <summary>Root title bar container node.</summary>
    public NodeId BarNode { get; private set; } = NodeId.None;

    /// <summary>Minimize caption button node (or <see cref="NodeId.None"/> when hidden/native).</summary>
    public NodeId MinimizeButtonNode { get; private set; } = NodeId.None;

    /// <summary>Maximize/Restore caption button node (or <see cref="NodeId.None"/> when hidden/native).</summary>
    public NodeId MaximizeButtonNode { get; private set; } = NodeId.None;

    /// <summary>Close caption button node (or <see cref="NodeId.None"/> when hidden/native).</summary>
    public NodeId CloseButtonNode { get; private set; } = NodeId.None;

    /// <summary>Effective resolved OS chrome style (<c>Windows</c>, <c>MacOS</c>, or <c>Linux</c>).</summary>
    public WindowChromeStyle EffectiveChromeStyle
    {
        get
        {
            var requested = _chromeStyleOverride.Value != WindowChromeStyle.Auto
                ? _chromeStyleOverride.Value
                : ChromeStyle;
            if (requested != WindowChromeStyle.Auto)
            {
                return requested;
            }

            var platform = WindowController?.Platform ?? DetectCurrentPlatform();
            return platform switch
            {
                TargetPlatformKind.MacOS => WindowChromeStyle.MacOS,
                TargetPlatformKind.Linux => WindowChromeStyle.Linux,
                _ => WindowChromeStyle.Windows
            };
        }
    }

    /// <summary>Dynamically switches the active chrome style at runtime (e.g. to preview Windows / macOS / Linux caption bars).</summary>
    public void SetChromeStyle(WindowChromeStyle style)
    {
        ChromeStyle = style;
        _chromeStyleOverride.Value = style;
        SyncWin11MaximizeHitProvider();
    }

    /// <summary>True while the attached window is maximized.</summary>
    public bool IsWindowMaximized => _isMaximized.Value;

    private bool IsWindowsStyle => EffectiveChromeStyle == WindowChromeStyle.Windows;
    private bool IsMacOsStyle => EffectiveChromeStyle == WindowChromeStyle.MacOS;
    private bool IsLinuxStyle => EffectiveChromeStyle == WindowChromeStyle.Linux;
    private bool UsesNativeMacTrafficLights => IsMacOsStyle && (WindowController?.UsesNativeTrafficLights ?? false);
    private bool IsTrafficGroupHovered => _isTrafficGroupHovered.Value;
    private bool IsMaximizeNcHovered => _isMaximizeNcHovered.Value;
    private bool HasAnyWindowButton => ShowMinimize || ShowMaximize || ShowClose;
    private bool HasLeadingSlot => HasSlot("leading");
    private bool HasCenterSlot => HasSlot("center");
    private bool HasActionsContent => HasSlot("actions") || HasSlot();
    private AntIconName MaximizeIconName => IsWindowMaximized ? AntIconName.WindowRestore : AntIconName.WindowMaximize;
    private static ColorRgba TrafficGlyphColor { get; } = ColorRgba.FromHex("#4D0000").WithAlpha(0.75f);
    private float EffectiveCaptionHeight => MathF.Max(20f, ShowDivider ? EffectiveHeight - 1f : EffectiveHeight);

    private float EffectiveHeight
    {
        get
        {
            if (Height is > 0f) return Height.Value;
            if (UsesNativeMacTrafficLights && WindowController is { NativeTitleBarHeight: > 0f } ctrl)
            {
                return ctrl.NativeTitleBarHeight;
            }
            return WindowTitleBarToken.FromAlias(CurrentTheme.Alias).Height;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _chromeStyleOverride.Value = ChromeStyle;
        if (WindowController is not null)
        {
            _isMaximized.Value = WindowController.IsMaximized;
        }
        _isMaximized.Attach(ref disposables);
        _isTrafficGroupHovered.Attach(ref disposables);
        _isMaximizeNcHovered.Attach(ref disposables);
        _chromeStyleOverride.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        AttachController();
        disposables.Add(new ActionDisposable(DetachController));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ConfigProvider? config)
    {
        var token = WindowTitleBarToken.FromAlias(theme.Alias);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, 0u);
    }

    private void AttachController()
    {
        if (WindowController is null || _controllerAttached) return;
        _controllerAttached = true;
        _isMaximized.Value = WindowController.IsMaximized;
        WindowController.WindowStateChanged += OnControllerWindowStateChanged;
        WindowController.MaximizeButtonNcHoverChanged += OnControllerMaximizeNcHoverChanged;
        SyncWin11MaximizeHitProvider();
    }

    private void DetachController()
    {
        if (WindowController is null || !_controllerAttached) return;
        _controllerAttached = false;
        WindowController.WindowStateChanged -= OnControllerWindowStateChanged;
        WindowController.MaximizeButtonNcHoverChanged -= OnControllerMaximizeNcHoverChanged;
        WindowController.MaximizeButtonRectProvider = null;
    }

    private void SyncWin11MaximizeHitProvider()
    {
        if (WindowController is null) return;
        if (IsWindowsStyle && ShowMaximize)
        {
            WindowController.MaximizeButtonRectProvider = ComputeMaximizeButtonRect;
        }
        else
        {
            WindowController.MaximizeButtonRectProvider = null;
            _isMaximizeNcHovered.Value = false;
        }
    }

    private LayoutRect? ComputeMaximizeButtonRect()
    {
        if (!IsWindowsStyle || !ShowMaximize || MountedArena is not { } arena || MaximizeButtonNode.IsNone || !arena.IsAlive(MaximizeButtonNode))
        {
            return null;
        }
        var rect = OverlayPositioner.ComputeNodeViewportRect(arena, MaximizeButtonNode);
        return rect.Width > 0f && rect.Height > 0f ? rect : null;
    }

    private void OnControllerWindowStateChanged(WindowVisualState state)
    {
        _isMaximized.Value = state == WindowVisualState.Maximized;
    }

    private void OnControllerMaximizeNcHoverChanged(bool hovered)
    {
        _isMaximizeNcHovered.Value = hovered;
    }

    private void HandleMinimizeClick(RoutedEvent evt)
    {
        evt.StopPropagation();
        if (OnMinimize is not null) OnMinimize();
        else WindowController?.Minimize();
    }

    private void HandleMaximizeClick(RoutedEvent evt)
    {
        evt.StopPropagation();
        HandleMaximizeAction();
    }

    private void HandleMaximizeAction()
    {
        if (OnMaximize is not null) OnMaximize();
        else WindowController?.ToggleMaximize();
    }

    private void HandleCloseClick(RoutedEvent evt)
    {
        evt.StopPropagation();
        if (OnClose is not null) OnClose();
        else WindowController?.RequestClose();
    }

    private void HandleTrafficGroupEnter() => _isTrafficGroupHovered.Value = true;
    private void HandleTrafficGroupLeave() => _isTrafficGroupHovered.Value = false;

    private void HandleBarPointerDown(RoutedEvent evt)
    {
        if (MountedArena is not { } arena || IsInteractiveTarget(arena, evt.Target))
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsedMs = _lastClickTimestamp != 0
            ? (now - _lastClickTimestamp) * 1000.0 / Stopwatch.Frequency
            : double.MaxValue;
        var dx = MathF.Abs(evt.PointerX - _lastClickX);
        var dy = MathF.Abs(evt.PointerY - _lastClickY);

        if (elapsedMs <= DoubleClickMaxMs && dx <= DragThresholdPx && dy <= DragThresholdPx)
        {
            _lastClickTimestamp = 0;
            _pendingMaximizedDrag = false;
            HandleMaximizeAction();
            return;
        }

        _lastClickTimestamp = now;
        _lastClickX = evt.PointerX;
        _lastClickY = evt.PointerY;

        if (WindowController is null) return;

        if (WindowController.IsMaximized)
        {
            // Match Windows / VelaShell native feel: clicking maximized title bar waits for a 4px drag
            // before restoring and starting the OS move loop.
            _pendingMaximizedDrag = true;
            _dragStartX = evt.PointerX;
            _dragStartY = evt.PointerY;
            return;
        }

        WindowController.BeginMoveDrag();
    }

    private void HandleBarPointerMove(RoutedEvent evt)
    {
        if (!_pendingMaximizedDrag || WindowController is null) return;
        if (MathF.Abs(evt.PointerX - _dragStartX) < DragThresholdPx
            && MathF.Abs(evt.PointerY - _dragStartY) < DragThresholdPx)
        {
            return;
        }

        _pendingMaximizedDrag = false;
        WindowController.Restore();
        WindowController.BeginMoveDrag();
    }

    private void HandleBarPointerUp(RoutedEvent _)
    {
        _pendingMaximizedDrag = false;
    }

    private bool IsInteractiveTarget(NodeArena arena, NodeId target)
    {
        var cur = target;
        while (!cur.IsNone && arena.IsAlive(cur) && cur != BarNode)
        {
            var tag = arena.GetTag(cur);
            if (tag is ElementTag.Button or ElementTag.Input || arena.IsFocusable(cur))
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private static TargetPlatformKind DetectCurrentPlatform()
    {
        if (OperatingSystem.IsMacOS()) return TargetPlatformKind.MacOS;
        if (OperatingSystem.IsLinux()) return TargetPlatformKind.Linux;
        return TargetPlatformKind.Windows;
    }
}
