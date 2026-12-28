using System.Globalization;
using WowUI.DevTools.Protocol;

namespace WowUI.DevTools;

/// <summary>Logical grouping inside the OpenDevTools-style <c>Properties</c> inspector tab.</summary>
internal enum DevToolsPropertyGroupKind : byte
{
    Pinned = 0,
    Component = 1,
    Layout = 2,
    Spacing = 3,
    Appearance = 4,
    Typography = 5,
    Transform = 6
}

/// <summary>Type-specific inline control kind rendered for a CSS / layout property row.</summary>
internal enum DevToolsCssControlKind : byte
{
    Segmented = 0,
    Dropdown = 1,
    NumberUnit = 2,
    Color = 3,
    Text = 4
}

/// <summary>Provenance origin of an inspected CSS / layout property's effective value.</summary>
internal enum DevToolsValueSourceKind : byte
{
    Default = 0,
    Inherited = 1,
    GlobalRule = 2,
    ScopedRule = 3,
    Inline = 4,
    ComponentParam = 5,
    ComponentSignal = 6
}

/// <summary>Resolved effective value and provenance metadata for a single CSS/layout property on an element.</summary>
internal readonly record struct ResolvedPropertyValueInfo(
    string DisplayValue,
    DevToolsValueSourceKind SourceKind,
    bool IsInlineModified,
    StyleRuleMatchDto? WinningRule = null);

/// <summary>Static descriptor defining a structured property row inside the <c>Properties</c> explorer.</summary>
internal sealed record DevToolsCssPropertySpec(
    string CanonicalName,
    string DisplayName,
    DevToolsPropertyGroupKind Group,
    DevToolsCssControlKind ControlKind,
    string[]? Options = null,
    string[]? ShortOptionLabels = null,
    string? DefaultUnit = null,
    bool AllowAuto = false,
    bool IsInheritedByDefault = false);

/// <summary>
/// Zero-reflection structured property catalog, value-provenance resolver, and CSS/Token autocomplete engine
/// backing the OpenDevTools-style <c>Properties</c> and <c>Styles</c> panes.
/// </summary>
internal static class DevToolsCssCatalog
{
    public static readonly DevToolsCssPropertySpec[] Properties =
    [
        // Layout & Flex
        new("display", "display", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Segmented,
            Options: ["flex", "grid", "none"], ShortOptionLabels: ["flex", "grid", "none"]),
        new("flex-direction", "flex-direction", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Segmented,
            Options: ["row", "column", "row-reverse", "column-reverse"], ShortOptionLabels: ["row", "col", "row-r", "col-r"]),
        new("justify-content", "justify-content", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Dropdown,
            Options: ["flex-start", "center", "flex-end", "space-between", "space-around"]),
        new("align-items", "align-items", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Dropdown,
            Options: ["stretch", "flex-start", "center", "flex-end"]),
        new("flex-wrap", "flex-wrap", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Segmented,
            Options: ["nowrap", "wrap"], ShortOptionLabels: ["nowrap", "wrap"]),
        new("gap", "gap", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("flex-grow", "flex-grow", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.NumberUnit),
        new("flex-shrink", "flex-shrink", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.NumberUnit),
        new("overflow-x", "overflow-x", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Segmented,
            Options: ["visible", "hidden", "scroll"], ShortOptionLabels: ["vis", "clip", "scroll"]),
        new("overflow-y", "overflow-y", DevToolsPropertyGroupKind.Layout, DevToolsCssControlKind.Segmented,
            Options: ["visible", "hidden", "scroll"], ShortOptionLabels: ["vis", "clip", "scroll"]),

        // Spacing & Size
        new("width", "width", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px", AllowAuto: true),
        new("height", "height", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px", AllowAuto: true),
        new("min-width", "min-width", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("max-width", "max-width", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px", AllowAuto: true),
        new("min-height", "min-height", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("max-height", "max-height", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px", AllowAuto: true),
        new("padding", "padding", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("margin", "margin", DevToolsPropertyGroupKind.Spacing, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px", AllowAuto: true),

        // Appearance
        new("background", "background", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.Color),
        new("color", "color", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.Color, IsInheritedByDefault: true),
        new("border-color", "border-color", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.Color),
        new("border-width", "border-width", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("border-style", "border-style", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.Dropdown,
            Options: ["none", "solid", "dashed", "dotted", "double"]),
        new("border-radius", "border-radius", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("opacity", "opacity", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.NumberUnit),
        new("box-shadow", "box-shadow", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.Text),
        new("backdrop-filter", "backdrop-filter", DevToolsPropertyGroupKind.Appearance, DevToolsCssControlKind.Text),

        // Typography
        new("font-size", "font-size", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px", IsInheritedByDefault: true),
        new("font-weight", "font-weight", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.Dropdown,
            Options: ["300", "400", "500", "600", "700"], IsInheritedByDefault: true),
        new("line-height", "line-height", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.NumberUnit, IsInheritedByDefault: true),
        new("text-align", "text-align", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.Segmented,
            Options: ["left", "center", "right"], ShortOptionLabels: ["left", "center", "right"], IsInheritedByDefault: true),
        new("white-space", "white-space", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.Dropdown,
            Options: ["normal", "nowrap", "pre-wrap", "pre"], IsInheritedByDefault: true),
        new("text-overflow", "text-overflow", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.Segmented,
            Options: ["clip", "ellipsis"], ShortOptionLabels: ["clip", "ellipsis"]),
        new("font-family", "font-family", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.Text, IsInheritedByDefault: true),
        new("direction", "direction", DevToolsPropertyGroupKind.Typography, DevToolsCssControlKind.Segmented,
            Options: ["ltr", "rtl"], ShortOptionLabels: ["ltr", "rtl"], IsInheritedByDefault: true),

        // Positioning & Transform
        new("position", "position", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.Dropdown,
            Options: ["static", "relative", "absolute", "fixed"]),
        new("z-index", "z-index", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.NumberUnit),
        new("translate-x", "translate-x", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("translate-y", "translate-y", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.NumberUnit, DefaultUnit: "px"),
        new("scale-x", "scale-x", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.NumberUnit),
        new("scale-y", "scale-y", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.NumberUnit),
        new("rotate", "rotate", DevToolsPropertyGroupKind.Transform, DevToolsCssControlKind.NumberUnit, DefaultUnit: "deg")
    ];

    public static string GetGroupTitle(DevToolsPropertyGroupKind group) => group switch
    {
        DevToolsPropertyGroupKind.Pinned => "Pinned",
        DevToolsPropertyGroupKind.Component => "Component (@param & Signal)",
        DevToolsPropertyGroupKind.Layout => "Layout & Flex",
        DevToolsPropertyGroupKind.Spacing => "Spacing & Size",
        DevToolsPropertyGroupKind.Appearance => "Appearance",
        DevToolsPropertyGroupKind.Typography => "Typography",
        DevToolsPropertyGroupKind.Transform => "Position & Transform",
        _ => "Properties"
    };

    public static string GetSourceBadgeLabel(DevToolsValueSourceKind kind) => kind switch
    {
        DevToolsValueSourceKind.Inline => "Inline",
        DevToolsValueSourceKind.ScopedRule => "Scoped",
        DevToolsValueSourceKind.GlobalRule => "Rule",
        DevToolsValueSourceKind.Inherited => "Inherit",
        DevToolsValueSourceKind.ComponentParam => "@param",
        DevToolsValueSourceKind.ComponentSignal => "Signal",
        _ => "Default"
    };

    public static ResolvedPropertyValueInfo ResolveProperty(ElementNodeDto node, DevToolsCssPropertySpec spec)
    {
        var canonical = spec.CanonicalName;

        // 1. Check active inline override first
        if (node.InlineOverrides is { Length: > 0 } overrides)
        {
            for (var i = 0; i < overrides.Length; i++)
            {
                var ov = overrides[i];
                if (!ov.Enabled) continue;
                if (string.Equals(DevToolsCssEngine.NormalizePropertyName(ov.Property), canonical, StringComparison.OrdinalIgnoreCase))
                {
                    return new ResolvedPropertyValueInfo(ov.Value, DevToolsValueSourceKind.Inline, IsInlineModified: true);
                }
            }
        }

        // 2. Check matched stylesheet rules (highest specificity is at the end of node.MatchedRules)
        StyleRuleMatchDto? winningRule = null;
        string? ruleValue = null;
        if (node.MatchedRules is { Length: > 0 } rules)
        {
            for (var r = rules.Length - 1; r >= 0; r--)
            {
                var rule = rules[r];
                for (var d = 0; d < rule.Declarations.Length; d++)
                {
                    var decl = rule.Declarations[d];
                    var colon = decl.IndexOf(':');
                    if (colon <= 0) continue;
                    var propKey = DevToolsCssEngine.NormalizePropertyName(decl[..colon]);
                    if (string.Equals(propKey, canonical, StringComparison.OrdinalIgnoreCase))
                    {
                        winningRule = rule;
                        ruleValue = decl[(colon + 1)..].Trim();
                        break;
                    }
                }
                if (winningRule is not null) break;
            }
        }

        var computedDisplay = ReadComputedDisplayValue(node, canonical, ruleValue);
        if (winningRule is not null)
        {
            var srcKind = winningRule.IsScoped ? DevToolsValueSourceKind.ScopedRule : DevToolsValueSourceKind.GlobalRule;
            return new ResolvedPropertyValueInfo(computedDisplay, srcKind, IsInlineModified: winningRule.IsModified, WinningRule: winningRule);
        }

        var fallbackKind = spec.IsInheritedByDefault ? DevToolsValueSourceKind.Inherited : DevToolsValueSourceKind.Default;
        return new ResolvedPropertyValueInfo(computedDisplay, fallbackKind, IsInlineModified: false);
    }

    public static string ReadComputedDisplayValue(ElementNodeDto node, string canonical, string? ruleFallback = null)
    {
        var cs = node.ComputedStyle;
        var bm = node.BoxModel;

        return canonical switch
        {
            "display" => cs.Display,
            "position" => cs.Position,
            "z-index" => cs.ZIndex.HasValue ? cs.ZIndex.Value.ToString(CultureInfo.InvariantCulture) : "auto",
            "flex-direction" => cs.FlexDirection,
            "flex-wrap" => cs.FlexWrap,
            "justify-content" => cs.JustifyContent,
            "align-items" => cs.AlignItems,
            "gap" => FormatPx(cs.Gap),
            "flex-grow" => cs.FlexGrow.ToString("0.##", CultureInfo.InvariantCulture),
            "flex-shrink" => cs.FlexShrink.ToString("0.##", CultureInfo.InvariantCulture),
            "overflow-x" => cs.OverflowX,
            "overflow-y" => cs.OverflowY,
            "width" => ruleFallback ?? FormatPx(bm.BorderBox.Width),
            "height" => ruleFallback ?? FormatPx(bm.BorderBox.Height),
            "min-width" => ruleFallback ?? "0px",
            "max-width" => ruleFallback ?? "none",
            "min-height" => ruleFallback ?? "0px",
            "max-height" => ruleFallback ?? "none",
            "padding" => FormatInsets(bm.Padding),
            "margin" => FormatInsets(bm.Margin),
            "background" => cs.BackgroundHex,
            "color" => cs.TextColorHex,
            "border-color" => cs.BorderColorHex,
            "border-width" => FormatInsets(bm.Border),
            "border-style" => ruleFallback ?? (bm.Border.Top > 0f || bm.Border.Right > 0f || bm.Border.Bottom > 0f || bm.Border.Left > 0f ? "solid" : "none"),
            "border-radius" => FormatPx(cs.BorderRadius),
            "opacity" => cs.Opacity.ToString("0.##", CultureInfo.InvariantCulture),
            "box-shadow" => cs.BoxShadow ?? "none",
            "backdrop-filter" => ruleFallback ?? "none",
            "font-size" => FormatPx(cs.FontSize),
            "font-weight" => cs.FontWeight.ToString(CultureInfo.InvariantCulture),
            "line-height" => cs.LineHeight.ToString("0.##", CultureInfo.InvariantCulture),
            "text-align" => ruleFallback ?? "left",
            "white-space" => ruleFallback ?? "normal",
            "text-overflow" => ruleFallback ?? "clip",
            "font-family" => cs.FontFamily ?? "default",
            "direction" => ruleFallback ?? "ltr",
            "translate-x" => FormatPx(cs.TranslateX),
            "translate-y" => FormatPx(cs.TranslateY),
            "scale-x" => cs.ScaleX.ToString("0.##", CultureInfo.InvariantCulture),
            "scale-y" => cs.ScaleY.ToString("0.##", CultureInfo.InvariantCulture),
            "rotate" => FormattableString.Invariant($"{cs.RotationDeg:0.##}deg"),
            _ => ruleFallback ?? string.Empty
        };
    }

    public static void GetPropertySuggestions(string rawPrefix, List<string> results, int maxResults = 8)
    {
        results.Clear();
        var q = (rawPrefix ?? string.Empty).Trim();
        var all = DevToolsCssEngine.SupportedProperties;

        // Prefix matches first
        for (var i = 0; i < all.Length && results.Count < maxResults; i++)
        {
            if (q.Length == 0 || all[i].StartsWith(q, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(all[i]);
            }
        }

        // Substring matches next
        if (q.Length > 0 && results.Count < maxResults)
        {
            for (var i = 0; i < all.Length && results.Count < maxResults; i++)
            {
                if (!all[i].StartsWith(q, StringComparison.OrdinalIgnoreCase)
                    && all[i].Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(all[i]);
                }
            }
        }
    }

    public static void GetValueSuggestions(
        string rawProperty,
        string rawPrefix,
        ThemeTokenSnapshotDto? theme,
        List<(string Value, string? Label, string? SwatchHex)> results,
        int maxResults = 8)
    {
        results.Clear();
        var canonical = DevToolsCssEngine.NormalizePropertyName(rawProperty);
        var q = (rawPrefix ?? string.Empty).Trim();

        void TryAdd(string val, string? label = null, string? swatch = null)
        {
            if (results.Count >= maxResults) return;
            if (q.Length > 0
                && !val.Contains(q, StringComparison.OrdinalIgnoreCase)
                && (label is null || !label.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            for (var i = 0; i < results.Count; i++)
            {
                if (string.Equals(results[i].Value, val, StringComparison.OrdinalIgnoreCase)) return;
            }
            results.Add((val, label, swatch));
        }

        // Check catalog options first
        for (var i = 0; i < Properties.Length; i++)
        {
            var spec = Properties[i];
            if (!string.Equals(spec.CanonicalName, canonical, StringComparison.OrdinalIgnoreCase)) continue;

            if (spec.Options is { Length: > 0 } opts)
            {
                for (var o = 0; o < opts.Length; o++)
                {
                    TryAdd(opts[o]);
                }
                return;
            }

            if (spec.ControlKind == DevToolsCssControlKind.Color)
            {
                if (theme is not null)
                {
                    TryAdd(theme.ColorPrimary, "token.ColorPrimary", theme.ColorPrimary);
                    TryAdd(theme.ColorBgContainer, "token.ColorBgContainer", theme.ColorBgContainer);
                    TryAdd(theme.ColorBgLayout, "token.ColorBgLayout", theme.ColorBgLayout);
                    TryAdd(theme.ColorText, "token.ColorText", theme.ColorText);
                    TryAdd(theme.ColorBorder, "token.ColorBorder", theme.ColorBorder);
                }
                TryAdd("transparent", "rgba(0,0,0,0)", "#00000000");
                TryAdd("#1677FF", "Blue", "#1677FF");
                TryAdd("#722ED1", "Purple", "#722ED1");
                TryAdd("#13C2C2", "Cyan", "#13C2C2");
                TryAdd("#52C41A", "Green", "#52C41A");
                TryAdd("#FAAD14", "Amber", "#FAAD14");
                TryAdd("#FF4D4F", "Red", "#FF4D4F");
                TryAdd("#FFFFFF", "White", "#FFFFFF");
                TryAdd("#000000", "Black", "#000000");
                return;
            }
            break;
        }

        if (canonical.Contains("color", StringComparison.Ordinal) || canonical == "background")
        {
            if (theme is not null)
            {
                TryAdd(theme.ColorPrimary, "token.ColorPrimary", theme.ColorPrimary);
                TryAdd(theme.ColorBorder, "token.ColorBorder", theme.ColorBorder);
            }
            TryAdd("transparent");
            TryAdd("currentColor");
            return;
        }

        if (canonical is "padding" or "margin" or "gap" or "row-gap" or "column-gap" or "border-radius"
            || canonical.StartsWith("padding-", StringComparison.Ordinal)
            || canonical.StartsWith("margin-", StringComparison.Ordinal))
        {
            if (theme is not null)
            {
                if (canonical == "border-radius") TryAdd(FormatPx(theme.BorderRadius), "token.BorderRadius");
                if (canonical.StartsWith("padding", StringComparison.Ordinal) || canonical == "gap")
                    TryAdd(FormatPx(theme.PaddingMD), "token.PaddingMD");
            }
            if (canonical.StartsWith("margin", StringComparison.Ordinal)) TryAdd("auto");
            TryAdd("0px");
            TryAdd("4px");
            TryAdd("8px");
            TryAdd("12px");
            TryAdd("16px");
            TryAdd("24px");
            return;
        }

        if (canonical == "backdrop-filter")
        {
            TryAdd("none");
            TryAdd("blur(8px)");
            TryAdd("blur(16px)");
            TryAdd("blur(24px)");
            return;
        }

        if (canonical is "width" or "height" or "min-width" or "max-width" or "min-height" or "max-height" or "flex-basis")
        {
            if (theme is not null && canonical == "height")
            {
                TryAdd(FormatPx(theme.ControlHeight), "token.ControlHeight");
            }
            TryAdd("auto");
            TryAdd("100%");
            TryAdd("50%");
            TryAdd("0px");
            TryAdd("120px");
            TryAdd("240px");
        }
    }

    public static string FormatPx(float px)
        => FormattableString.Invariant($"{px:0.##}px");

    public static string FormatInsets(InsetsDto insets)
    {
        if (MathF.Abs(insets.Top - insets.Right) < 0.01f
            && MathF.Abs(insets.Top - insets.Bottom) < 0.01f
            && MathF.Abs(insets.Top - insets.Left) < 0.01f)
        {
            return FormatPx(insets.Top);
        }
        if (MathF.Abs(insets.Top - insets.Bottom) < 0.01f && MathF.Abs(insets.Left - insets.Right) < 0.01f)
        {
            return FormattableString.Invariant($"{insets.Top:0.##}px {insets.Right:0.##}px");
        }
        return FormattableString.Invariant($"{insets.Top:0.##}px {insets.Right:0.##}px {insets.Bottom:0.##}px {insets.Left:0.##}px");
    }
}
