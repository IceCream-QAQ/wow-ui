using WowUI.Core;
using WowUI.Style;

namespace WowUI.Platform.Abstractions;

/// <summary>
/// Coloring and layout strategy for a mobile hardware system-bar safe-area zone
/// (top status bar / camera cutout / Dynamic Island, or bottom gesture pill / Home Indicator).
/// </summary>
public enum MobileSystemBarColorMode : byte
{
    /// <summary>
    /// Zero-configuration smart mode (default): preserves safe-area content insets and automatically
    /// samples the live background color (or horizontal/edge gradient) of the topmost/bottommost full-width
    /// chrome element touching that safe-area boundary so headers and tab bars extend seamlessly to the bezel.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Preserves safe-area content insets and paints the safe-area zone with an explicit developer-supplied
    /// <see cref="ColorRgba"/> (solid or translucent).
    /// </summary>
    Custom = 1,

    /// <summary>
    /// Full-bleed edge-to-edge penetration: removes root safe-area padding on that edge and draws no
    /// backdrop band so page content (hero banners, maps, or scrolling cards beneath a floating glass TabBar)
    /// flows directly behind the transparent OS status bar or gesture indicator.
    /// </summary>
    Immersive = 2
}

/// <summary>
/// Foreground icon/text contrast policy for OS status bar (clock, cellular, battery) and navigation bar controls.
/// </summary>
public enum MobileSystemBarIconBrightness : byte
{
    /// <summary>
    /// Automatically selects <see cref="Light"/> (white) icons over dark/saturated backgrounds and
    /// <see cref="Dark"/> (black) icons over light backgrounds using WCAG relative luminance (default).
    /// </summary>
    Auto = 0,

    /// <summary>Forces light (white) system bar icons and text (<c>UIStatusBarStyle.LightContent</c> on iOS).</summary>
    Light = 1,

    /// <summary>Forces dark (black) system bar icons and text (<c>UIStatusBarStyle.DarkContent</c> on iOS).</summary>
    Dark = 2
}

/// <summary>
/// Declarative cross-platform appearance policy for Android and iOS top status-bar, bottom navigation/home-indicator,
/// and landscape left/right cutout safe-area zones.
/// </summary>
public readonly record struct MobileSystemBarsStyle(
    MobileSystemBarColorMode TopMode = MobileSystemBarColorMode.Auto,
    ColorRgba TopColor = default,
    MobileSystemBarIconBrightness StatusBarIcons = MobileSystemBarIconBrightness.Auto,
    MobileSystemBarColorMode BottomMode = MobileSystemBarColorMode.Auto,
    ColorRgba BottomColor = default,
    MobileSystemBarIconBrightness NavigationBarIcons = MobileSystemBarIconBrightness.Auto,
    MobileSystemBarColorMode LeftMode = MobileSystemBarColorMode.Auto,
    ColorRgba LeftColor = default,
    MobileSystemBarColorMode RightMode = MobileSystemBarColorMode.Auto,
    ColorRgba RightColor = default,
    bool AutoTopScrim = true,
    bool TopScrim = false,
    bool AutoHideHomeIndicator = false,
    bool DeferSystemEdgeGestures = false)
{
    /// <summary>Initializes the default zero-configuration smart system-bar policy (<c>AutoTopScrim = true</c>).</summary>
    public MobileSystemBarsStyle()
        : this(MobileSystemBarColorMode.Auto)
    {
    }

    /// <summary>Zero-configuration smart automatic edge-sampling and luminance-contrast policy (default).</summary>
    public static MobileSystemBarsStyle Auto => new();

    /// <summary>Full-bleed immersive edge-to-edge policy on both top and bottom edges.</summary>
    public static MobileSystemBarsStyle Immersive(
        MobileSystemBarIconBrightness statusBarIcons = MobileSystemBarIconBrightness.Auto,
        MobileSystemBarIconBrightness navigationBarIcons = MobileSystemBarIconBrightness.Auto) => new(
        TopMode: MobileSystemBarColorMode.Immersive,
        TopColor: default,
        StatusBarIcons: statusBarIcons,
        BottomMode: MobileSystemBarColorMode.Immersive,
        BottomColor: default,
        NavigationBarIcons: navigationBarIcons);

    /// <summary>Explicit custom top and bottom safe-area colors with optional icon brightness overrides.</summary>
    public static MobileSystemBarsStyle Custom(
        ColorRgba topColor,
        ColorRgba bottomColor,
        MobileSystemBarIconBrightness statusBarIcons = MobileSystemBarIconBrightness.Auto,
        MobileSystemBarIconBrightness navigationBarIcons = MobileSystemBarIconBrightness.Auto) => new(
        TopMode: MobileSystemBarColorMode.Custom,
        TopColor: topColor,
        StatusBarIcons: statusBarIcons,
        BottomMode: MobileSystemBarColorMode.Custom,
        BottomColor: bottomColor,
        NavigationBarIcons: navigationBarIcons);

    /// <summary>Returns a copy with an explicit custom top status-bar color.</summary>
    public MobileSystemBarsStyle WithTopColor(
        ColorRgba color,
        MobileSystemBarIconBrightness icons = MobileSystemBarIconBrightness.Auto)
        => this with { TopMode = MobileSystemBarColorMode.Custom, TopColor = color, StatusBarIcons = icons };

    /// <summary>Returns a copy with an explicit custom bottom navigation/gesture-bar color.</summary>
    public MobileSystemBarsStyle WithBottomColor(
        ColorRgba color,
        MobileSystemBarIconBrightness icons = MobileSystemBarIconBrightness.Auto)
        => this with { BottomMode = MobileSystemBarColorMode.Custom, BottomColor = color, NavigationBarIcons = icons };

    /// <summary>Returns a copy with full-bleed immersive content penetration behind the top status bar.</summary>
    public MobileSystemBarsStyle WithImmersiveTop(
        MobileSystemBarIconBrightness icons = MobileSystemBarIconBrightness.Auto)
        => this with { TopMode = MobileSystemBarColorMode.Immersive, TopColor = default, StatusBarIcons = icons };

    /// <summary>Returns a copy with full-bleed immersive content penetration behind the bottom gesture indicator.</summary>
    public MobileSystemBarsStyle WithImmersiveBottom(
        MobileSystemBarIconBrightness icons = MobileSystemBarIconBrightness.Auto)
        => this with { BottomMode = MobileSystemBarColorMode.Immersive, BottomColor = default, NavigationBarIcons = icons };

    /// <summary>Returns a copy with an explicit custom landscape left safe-area color.</summary>
    public MobileSystemBarsStyle WithLeftColor(ColorRgba color)
        => this with { LeftMode = MobileSystemBarColorMode.Custom, LeftColor = color };

    /// <summary>Returns a copy with an explicit custom landscape right safe-area color.</summary>
    public MobileSystemBarsStyle WithRightColor(ColorRgba color)
        => this with { RightMode = MobileSystemBarColorMode.Custom, RightColor = color };

    /// <summary>Returns a copy with full-bleed immersive content penetration into the landscape left safe-area zone.</summary>
    public MobileSystemBarsStyle WithImmersiveLeft()
        => this with { LeftMode = MobileSystemBarColorMode.Immersive, LeftColor = default };

    /// <summary>Returns a copy with full-bleed immersive content penetration into the landscape right safe-area zone.</summary>
    public MobileSystemBarsStyle WithImmersiveRight()
        => this with { RightMode = MobileSystemBarColorMode.Immersive, RightColor = default };

    /// <summary>Returns a copy with full-bleed immersive content penetration across both landscape left and right safe-area zones.</summary>
    public MobileSystemBarsStyle WithImmersiveHorizontal()
        => this with
        {
            LeftMode = MobileSystemBarColorMode.Immersive,
            LeftColor = default,
            RightMode = MobileSystemBarColorMode.Immersive,
            RightColor = default
        };

    /// <summary>Returns a copy configuring top status-bar protective scrim behavior.</summary>
    public MobileSystemBarsStyle WithTopScrim(bool topScrim = true, bool autoTopScrim = true)
        => this with { TopScrim = topScrim, AutoTopScrim = autoTopScrim };

    /// <summary>Returns a copy configuring iOS Home Indicator auto-hiding and deferred system edge gestures.</summary>
    public MobileSystemBarsStyle WithIosHomeIndicatorPolicy(
        bool autoHideHomeIndicator,
        bool deferSystemEdgeGestures = false)
        => this with
        {
            AutoHideHomeIndicator = autoHideHomeIndicator,
            DeferSystemEdgeGestures = deferSystemEdgeGestures
        };
}

/// <summary>
/// Effective per-frame resolved system-bar backdrop colors, scrim flags, and OS icon/gesture contrast policies produced by <c>WowUIMobileSession</c>.
/// </summary>
public readonly record struct ResolvedMobileSystemBars(
    ColorRgba EffectiveTopColor,
    bool DrawTopBackdrop,
    bool UseLightStatusBarIcons,
    ColorRgba EffectiveBottomColor,
    bool DrawBottomBackdrop,
    bool UseLightNavigationBarIcons,
    ColorRgba EffectiveLeftColor = default,
    bool DrawLeftBackdrop = false,
    ColorRgba EffectiveRightColor = default,
    bool DrawRightBackdrop = false,
    bool DrawTopScrim = false,
    bool AutoHideHomeIndicator = false,
    bool DeferSystemEdgeGestures = false);

/// <summary>
/// Pure allocation-free sRGB compositing and WCAG 2.1 relative luminance helpers driving automatic system-bar icon contrast.
/// </summary>
public static class MobileSystemBarLuminance
{
    /// <summary>
    /// WCAG relative luminance threshold below which white (<see cref="MobileSystemBarIconBrightness.Light"/>)
    /// status/navigation bar icons provide superior contrast against dark or saturated brand headers (e.g. <c>#1677FF</c>).
    /// </summary>
    public const float LightIconsLuminanceThreshold = 0.42f;

    /// <summary>Computes WCAG 2.1 linearized sRGB relative luminance in <c>[0..1]</c> for an opaque <paramref name="color"/>.</summary>
    public static float ComputeRelativeLuminance(ColorRgba color)
    {
        var r = LinearizeSrgbChannel(color.R / 255f);
        var g = LinearizeSrgbChannel(color.G / 255f);
        var b = LinearizeSrgbChannel(color.B / 255f);
        return (0.2126f * r) + (0.7152f * g) + (0.0722f * b);
    }

    /// <summary>Returns <see langword="true"/> when white/light system-bar icons should be used over <paramref name="backgroundColor"/>.</summary>
    public static bool ShouldUseLightIcons(ColorRgba backgroundColor)
        => ComputeRelativeLuminance(backgroundColor) < LightIconsLuminanceThreshold;

    /// <summary>
    /// Returns <see langword="true"/> when left and right status-bar zones straddle <see cref="LightIconsLuminanceThreshold"/>
    /// (one zone requiring white icons and the other requiring dark icons), warranting a top protective scrim.
    /// </summary>
    public static bool HasDualZoneContrastConflict(ColorRgba leftZoneOpaque, ColorRgba rightZoneOpaque)
        => ShouldUseLightIcons(leftZoneOpaque) != ShouldUseLightIcons(rightZoneOpaque);

    /// <summary>Linearly interpolates two ARGB-packed colors (<c>0xAARRGGBB</c>) at normalized <paramref name="t"/> in <c>[0..1]</c>.</summary>
    public static uint LerpPacked(uint startPacked, uint endPacked, float t)
    {
        if (t <= 0f) return startPacked;
        if (t >= 1f) return endPacked;

        var a0 = (startPacked >> 24) & 0xFFu;
        var r0 = (startPacked >> 16) & 0xFFu;
        var g0 = (startPacked >> 8) & 0xFFu;
        var b0 = startPacked & 0xFFu;

        var a1 = (endPacked >> 24) & 0xFFu;
        var r1 = (endPacked >> 16) & 0xFFu;
        var g1 = (endPacked >> 8) & 0xFFu;
        var b1 = endPacked & 0xFFu;

        var outA = (uint)Math.Clamp((int)MathF.Round(a0 + ((a1 - (float)a0) * t)), 0, 255);
        var outR = (uint)Math.Clamp((int)MathF.Round(r0 + ((r1 - (float)r0) * t)), 0, 255);
        var outG = (uint)Math.Clamp((int)MathF.Round(g0 + ((g1 - (float)g0) * t)), 0, 255);
        var outB = (uint)Math.Clamp((int)MathF.Round(b0 + ((b1 - (float)b0) * t)), 0, 255);
        return (outA << 24) | (outR << 16) | (outG << 8) | outB;
    }

    /// <summary>Alpha-composites ARGB-packed <paramref name="srcPacked"/> (<c>0xAARRGGBB</c>) over <paramref name="dstPacked"/>.</summary>
    public static uint CompositeOver(uint srcPacked, uint dstPacked)
    {
        var sa = (srcPacked >> 24) & 0xFFu;
        if (sa == 0u) return dstPacked;
        if (sa >= 255u) return srcPacked;

        var invSa = 255u - sa;
        var sr = (srcPacked >> 16) & 0xFFu;
        var sg = (srcPacked >> 8) & 0xFFu;
        var sb = srcPacked & 0xFFu;

        var da = (dstPacked >> 24) & 0xFFu;
        var dr = (dstPacked >> 16) & 0xFFu;
        var dg = (dstPacked >> 8) & 0xFFu;
        var db = dstPacked & 0xFFu;

        var outA = sa + (((da * invSa) + 127u) / 255u);
        var outR = ((sr * sa) + (dr * invSa) + 127u) / 255u;
        var outG = ((sg * sa) + (dg * invSa) + 127u) / 255u;
        var outB = ((sb * sa) + (db * invSa) + 127u) / 255u;

        return (Math.Min(255u, outA) << 24)
            | (Math.Min(255u, outR) << 16)
            | (Math.Min(255u, outG) << 8)
            | Math.Min(255u, outB);
    }

    private static float LinearizeSrgbChannel(float c)
        => c <= 0.04045f ? (c / 12.92f) : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}

/// <summary>
/// Runtime controller exposed by a mobile session allowing both application code and route-scoped declarative
/// components (such as <c>AdmSystemBars</c>) to customize or stack system-bar appearance overrides.
/// </summary>
public interface IMobileSystemBarsController
{
    /// <summary>Session-wide base system-bar style used whenever no component-level override is active.</summary>
    MobileSystemBarsStyle BaseStyle { get; set; }

    /// <summary>Currently active system-bar style (topmost pushed override, or <see cref="BaseStyle"/>).</summary>
    MobileSystemBarsStyle EffectiveStyle { get; }

    /// <summary>Most recently resolved system-bar colors and OS icon contrast flags.</summary>
    ResolvedMobileSystemBars ResolvedBars { get; }

    /// <summary>Pushes a route/component-scoped system-bar style override and returns its non-zero handle.</summary>
    int PushOverride(in MobileSystemBarsStyle style);

    /// <summary>Updates an existing component-scoped override handle in place.</summary>
    void UpdateOverride(int handle, in MobileSystemBarsStyle style);

    /// <summary>Removes a previously pushed override handle, restoring the next active override or <see cref="BaseStyle"/>.</summary>
    void RemoveOverride(int handle);
}

/// <summary>
/// Arena-scoped ambient registry exposing <see cref="IMobileSystemBarsController"/> to declarative UI components.
/// </summary>
public static class MobileSystemBarsAmbient
{
    /// <summary>Associates <paramref name="controller"/> with <paramref name="arena"/> until the returned handle is disposed.</summary>
    public static IDisposable Register(NodeArena arena, IMobileSystemBarsController controller)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(controller);

        var slot = ArenaPlatformAmbientTable.GetOrCreate(arena);
        slot.SystemBars = controller;
        return new ActionDisposable(() =>
        {
            if (ReferenceEquals(slot.SystemBars, controller))
            {
                slot.SystemBars = null;
            }
        });
    }

    /// <summary>Returns the ambient <see cref="IMobileSystemBarsController"/> registered for <paramref name="arena"/>, or <see langword="null"/>.</summary>
    public static IMobileSystemBarsController? TryGet(NodeArena? arena)
        => ArenaPlatformAmbientTable.TryGet(arena)?.SystemBars;
}
