using WowUI.AntDesign.Mobile;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.Demo.Mobile.Pages;

/// <summary>
/// Interactive showcase demonstrating cross-platform Android &amp; iOS system-bar adaptation:
/// zero-config <c>Auto</c> top header color/gradient sampling + WCAG luminance status-bar icon contrast,
/// explicit <c>Custom</c> user colors, and full-bleed <c>BottomImmersive</c> floating capsule TabBar without bottom white strips.
/// </summary>
public partial class MobileImmersivePage : IThemeableComponent
{
    private MobileShowcaseApp Host => App ?? throw new InvalidOperationException("MobileImmersivePage requires App host.");

    /// <summary>Active top header preset (<c>"auto"</c>, <c>"gradient"</c>, <c>"custom"</c>, or <c>"light"</c>).</summary>
    public Signal<string> HeaderPreset { get; } = new("auto");

    /// <summary>When true (default), bottom gesture area uses full-bleed immersive penetration behind the floating dock.</summary>
    public Signal<bool> BottomImmersive { get; } = new(true);

    /// <summary>Selected item inside the floating capsule dock.</summary>
    public Signal<string> ActiveDock { get; } = new("home");

    /// <summary>Creates an immersive showcase page pre-configured for a deep-link preset (<c>auto</c>, <c>gradient</c>, <c>custom</c>, <c>light</c>, or <c>tinted</c>).</summary>
    public static MobileImmersivePage CreateForRoutePreset(MobileShowcaseApp app, string? preset)
    {
        var page = new MobileImmersivePage { App = app };
        var normalized = (preset ?? "auto").Trim().ToLowerInvariant();
        if (normalized == "tinted")
        {
            page.HeaderPreset.Value = "auto";
            page.BottomImmersive.Value = false;
        }
        else if (normalized is "auto" or "gradient" or "conflict" or "custom" or "light")
        {
            page.HeaderPreset.Value = normalized;
            page.BottomImmersive.Value = true;
        }
        return page;
    }

    /// <inheritdoc />
    public void ApplyTheme(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cache);

        var alias = theme.Alias;
        var token = AdmThemeToken.FromAlias(in alias);
        ApplyTheme(arena, in theme, in token, cache, 0u);
        var children = MountedChildren;
        for (var i = 0; i < children.Count; i++)
        {
            AdmThemeRegistry.ApplyThemeTree(children[i], arena, in theme, cache);
        }
    }

    private string? ResolvedTopOverrideColor()
        => HeaderPreset.Value == "custom" ? "#5B21B6" : null;

    private string? ResolvedBottomOverrideColor()
        => BottomImmersive.Value ? null : "#DBEAFE";

    private bool IsBottomImmersive() => BottomImmersive.Value;

    private string ActiveModeNoticeText() => HeaderPreset.Value switch
    {
        "gradient" => "当前：零配置 Auto 水平渐变延伸 • 状态栏无缝铺满同款蓝青渐变，图标自动反白",
        "conflict" => "当前：左深右亮大跨度渐变 (#1E3A8A → #E0F2FE) • 双区采样自动叠加顶部微渐晕护眼罩保白字清晰",
        "custom" => "当前：用户自定义状态栏颜色 (#5B21B6 深紫) • 状态栏图标自动切换纯白",
        "light" => "当前：零配置 Auto 浅白头部 (#FFFFFF) • 状态栏自动填充纯白并将图标切回深色",
        _ => "当前：零配置 Auto 智能取色 (#2B7FF7 品牌蓝) • 自动消除顶部黑条并将状态栏图标反白"
    };

    private string StatusSummaryText()
        => BottomImmersive.Value ? "Top: " + HeaderPreset.Value + " • Bottom: Immersive" : "Top: " + HeaderPreset.Value + " • Bottom: Tinted";

    private void SelectPreset(string preset) => HeaderPreset.Value = preset;

    private void HandleBottomModeChange(bool next) => BottomImmersive.Value = next;

    private void SelectDock(string key) => ActiveDock.Value = key;

    private void HandleBack() => _ = Host.NavigateBack();
}
