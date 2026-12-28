using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace WowUI.AntDesign.Mobile;

/// <summary>
/// Declarative route/page-scoped mobile system-bar controller (<c>&lt;AdmSystemBars /&gt;</c>).
/// Pushes top status-bar and bottom gesture-bar coloring, full-bleed immersive penetration, and
/// OS icon brightness overrides onto the active <see cref="IMobileSystemBarsController"/> while mounted,
/// updates reactively when parameters change, and automatically restores the previous policy on unmount.
/// </summary>
public sealed class AdmSystemBars : AdmComponentBase
{
    /// <summary>Scoped style key for <see cref="AdmSystemBars"/>.</summary>
    public static readonly ComponentStyleKey ComponentKey = ComponentStyleKey.Register("WowUI.AntDesign.Mobile.AdmSystemBars");
    private IMobileSystemBarsController? _controller;
    private int _overrideHandle;

    /// <inheritdoc />
    public override ComponentStyleKey StyleKey => ComponentKey;

    /// <summary>Explicit top status-bar mode override (<c>null</c> infers from <see cref="TopImmersive"/> and <see cref="TopColor"/>).</summary>
    public MobileSystemBarColorMode? TopMode
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional CSS color string (<c>"#2B7FF7"</c>, <c>"rgba(...)"</c>, or <c>"transparent"</c>) for the top status-bar safe area.</summary>
    public string? TopColor
    {
        get;
        set { if (!string.Equals(field, value, StringComparison.Ordinal)) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional strongly-typed <see cref="ColorRgba"/> for the top status-bar safe area.</summary>
    public ColorRgba? TopColorRgba
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>When <see langword="true"/>, removes top root safe-area padding so page banners/headers draw behind the status bar.</summary>
    public bool TopImmersive
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>OS status-bar clock/signal/battery icon contrast policy (defaults to <see cref="MobileSystemBarIconBrightness.Auto"/>).</summary>
    public MobileSystemBarIconBrightness StatusBarIcons
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    } = MobileSystemBarIconBrightness.Auto;

    /// <summary>Explicit bottom navigation/gesture-bar mode override (<c>null</c> infers from <see cref="BottomImmersive"/> and <see cref="BottomColor"/>).</summary>
    public MobileSystemBarColorMode? BottomMode
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional CSS color string (<c>"#FFFFFF"</c>, <c>"rgba(...)"</c>, or <c>"transparent"</c>) for the bottom safe area.</summary>
    public string? BottomColor
    {
        get;
        set { if (!string.Equals(field, value, StringComparison.Ordinal)) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional strongly-typed <see cref="ColorRgba"/> for the bottom safe area.</summary>
    public ColorRgba? BottomColorRgba
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>
    /// When <see langword="true"/>, removes bottom hardware safe-area padding and backdrop so scrolling cards and
    /// floating glassmorphic tab bars flow seamlessly behind the bottom gesture indicator without an opaque strip.
    /// </summary>
    public bool BottomImmersive
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>OS navigation/gesture bar icon contrast policy (defaults to <see cref="MobileSystemBarIconBrightness.Auto"/>).</summary>
    public MobileSystemBarIconBrightness NavigationBarIcons
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    } = MobileSystemBarIconBrightness.Auto;

    /// <summary>Explicit landscape left safe-area mode override (<c>null</c> infers from <see cref="LeftImmersive"/>, <see cref="HorizontalImmersive"/>, and <see cref="LeftColor"/>).</summary>
    public MobileSystemBarColorMode? LeftMode
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional CSS color string for the landscape left safe-area zone.</summary>
    public string? LeftColor
    {
        get;
        set { if (!string.Equals(field, value, StringComparison.Ordinal)) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional strongly-typed <see cref="ColorRgba"/> for the landscape left safe-area zone.</summary>
    public ColorRgba? LeftColorRgba
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>When <see langword="true"/>, removes left root safe-area padding in landscape so content flows edge-to-edge on the left.</summary>
    public bool LeftImmersive
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Explicit landscape right safe-area mode override (<c>null</c> infers from <see cref="RightImmersive"/>, <see cref="HorizontalImmersive"/>, and <see cref="RightColor"/>).</summary>
    public MobileSystemBarColorMode? RightMode
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional CSS color string for the landscape right safe-area zone.</summary>
    public string? RightColor
    {
        get;
        set { if (!string.Equals(field, value, StringComparison.Ordinal)) { field = value; SyncOverride(); } }
    }

    /// <summary>Optional strongly-typed <see cref="ColorRgba"/> for the landscape right safe-area zone.</summary>
    public ColorRgba? RightColorRgba
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>When <see langword="true"/>, removes right root safe-area padding in landscape so content flows edge-to-edge on the right.</summary>
    public bool RightImmersive
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Convenience shorthand enabling full-bleed penetration across both landscape <c>Left</c> and <c>Right</c> safe areas simultaneously.</summary>
    public bool HorizontalImmersive
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>
    /// When <see langword="true"/> (default), automatically overlays a soft top status-bar gradient scrim
    /// (<c>rgba(0,0,0,0.26) -&gt; transparent</c>) and switches to white status-bar icons whenever a horizontal top
    /// gradient straddles light and dark luminance across left (<c>15%</c>) and right (<c>85%</c>) zones.
    /// </summary>
    public bool AutoTopScrim
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    } = true;

    /// <summary>When <see langword="true"/>, unconditionally draws the protective top status-bar scrim and uses white status-bar icons.</summary>
    public bool TopScrim
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>iOS-specific policy requesting <c>UIViewController.PrefersHomeIndicatorAutoHidden</c> (for video players, games, or readers).</summary>
    public bool AutoHideHomeIndicator
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>iOS-specific policy requesting <c>UIViewController.PreferredScreenEdgesDeferringSystemGestures = UIRectEdge.All</c>.</summary>
    public bool DeferSystemEdgeGestures
    {
        get;
        set { if (field != value) { field = value; SyncOverride(); } }
    }

    /// <summary>Computes the effective <see cref="MobileSystemBarsStyle"/> represented by the current component properties.</summary>
    public MobileSystemBarsStyle ResolveStyle()
    {
        ResolveEdge(TopMode, TopImmersive, TopColorRgba, TopColor, out var effTopMode, out var effTopColor);
        ResolveEdge(BottomMode, BottomImmersive, BottomColorRgba, BottomColor, out var effBottomMode, out var effBottomColor);
        ResolveEdge(LeftMode, LeftImmersive || HorizontalImmersive, LeftColorRgba, LeftColor, out var effLeftMode, out var effLeftColor);
        ResolveEdge(RightMode, RightImmersive || HorizontalImmersive, RightColorRgba, RightColor, out var effRightMode, out var effRightColor);

        return new MobileSystemBarsStyle(
            TopMode: effTopMode,
            TopColor: effTopColor,
            StatusBarIcons: StatusBarIcons,
            BottomMode: effBottomMode,
            BottomColor: effBottomColor,
            NavigationBarIcons: NavigationBarIcons,
            LeftMode: effLeftMode,
            LeftColor: effLeftColor,
            RightMode: effRightMode,
            RightColor: effRightColor,
            AutoTopScrim: AutoTopScrim,
            TopScrim: TopScrim,
            AutoHideHomeIndicator: AutoHideHomeIndicator,
            DeferSystemEdgeGestures: DeferSystemEdgeGestures);
    }

    /// <inheritdoc />
    protected override UiNode Render()
        => ConfigureRoot(Ui.Div("adm-system-bars"), defaultRole: SemanticsRole.None, hiddenGetter: static () => true);

    /// <inheritdoc />
    protected override void OnRootMounted(NodeArena arena, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!rootNode.IsNone && arena.IsAlive(rootNode))
        {
            // Zero layout footprint and zero flex-gap contribution inside parent stacks.
            LayoutStyleTable.Edit(arena, rootNode).Display = LayoutDisplayMode.None;
            arena.SetBoundaries(rootNode, NodeBoundaryFlags.IgnoreHitTest);
        }

        _controller = MobileSystemBarsAmbient.TryGet(arena);
        if (_controller is not null)
        {
            var handle = _controller.PushOverride(ResolveStyle());
            _overrideHandle = handle;
            var ctrl = _controller;
            disposables.Add(new ActionDisposable(() =>
            {
                if (_overrideHandle == handle)
                {
                    _overrideHandle = 0;
                    _controller = null;
                }
                ctrl.RemoveOverride(handle);
            }));
        }
    }

    private void SyncOverride()
    {
        if (_controller is { } ctrl && _overrideHandle != 0)
        {
            ctrl.UpdateOverride(_overrideHandle, ResolveStyle());
        }
    }

    private static void ResolveEdge(
        MobileSystemBarColorMode? explicitMode,
        bool immersiveFlag,
        ColorRgba? explicitRgba,
        string? cssColor,
        out MobileSystemBarColorMode mode,
        out ColorRgba color)
    {
        if (explicitMode == MobileSystemBarColorMode.Immersive || (explicitMode is null && immersiveFlag))
        {
            mode = MobileSystemBarColorMode.Immersive;
            color = default;
            return;
        }

        if (explicitRgba is { } rgba)
        {
            mode = explicitMode ?? MobileSystemBarColorMode.Custom;
            color = rgba;
            return;
        }

        if (!string.IsNullOrWhiteSpace(cssColor))
        {
            var trimmed = cssColor.AsSpan().Trim();
            if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                mode = MobileSystemBarColorMode.Auto;
                color = default;
                return;
            }
            if (trimmed.Equals("immersive", StringComparison.OrdinalIgnoreCase))
            {
                mode = MobileSystemBarColorMode.Immersive;
                color = default;
                return;
            }
            if (ColorRgba.TryParse(trimmed, out var parsed))
            {
                mode = explicitMode ?? MobileSystemBarColorMode.Custom;
                color = parsed;
                return;
            }
        }

        mode = explicitMode ?? MobileSystemBarColorMode.Auto;
        color = default;
    }
}
