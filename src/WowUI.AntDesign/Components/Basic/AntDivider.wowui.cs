using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>Orientation of an <see cref="AntDivider"/> rule.</summary>
public enum AntDividerType : byte
{
    /// <summary>Full-width horizontal divider.</summary>
    Horizontal = 0,
    /// <summary>Inline vertical divider.</summary>
    Vertical = 1
}

/// <summary>Horizontal text alignment inside an <see cref="AntDivider"/> with text.</summary>
public enum AntDividerOrientation : byte
{
    /// <summary>Centered text with equal lines on both sides.</summary>
    Center = 0,
    /// <summary>Left-aligned text with a 5% leading line.</summary>
    Left = 1,
    /// <summary>Right-aligned text with a 5% trailing line.</summary>
    Right = 2
}

/// <summary>CSS-in-C# stylesheet factory for <see cref="AntDivider"/>.</summary>
public static class AntDividerStyles
{
    public static readonly ComponentStyleKey StyleKey = ComponentStyleKey.Register("AntDivider");
    public static readonly ushort ClassDivider = CssAtomRegistry.Intern("ant-divider");
    public static readonly ushort ClassHorizontal = CssAtomRegistry.Intern("ant-divider-horizontal");
    public static readonly ushort ClassVertical = CssAtomRegistry.Intern("ant-divider-vertical");
    public static readonly ushort ClassDashed = CssAtomRegistry.Intern("ant-divider-dashed");
    public static readonly ushort ClassWithText = CssAtomRegistry.Intern("ant-divider-with-text");
    public static readonly ushort ClassWithTextLeft = CssAtomRegistry.Intern("ant-divider-with-text-left");
    public static readonly ushort ClassWithTextCenter = CssAtomRegistry.Intern("ant-divider-with-text-center");
    public static readonly ushort ClassWithTextRight = CssAtomRegistry.Intern("ant-divider-with-text-right");
    public static readonly ushort ClassPlain = CssAtomRegistry.Intern("ant-divider-plain");
    public static readonly ushort ClassLine = CssAtomRegistry.Intern("ant-divider-line");
    public static readonly ushort ClassLineGrow = CssAtomRegistry.Intern("ant-divider-line-grow");
    public static readonly ushort ClassInnerText = CssAtomRegistry.Intern("ant-divider-inner-text");
    public static readonly ushort ClassInnerTextPlain = CssAtomRegistry.Intern("ant-divider-inner-text-plain");

    public static ResolvedStyleSheet Generate(in DividerToken token)
    {
        var t = token;
        var a = t.Alias;
        var transparent = new ColorRgba(0, 0, 0, 0);
        var css = new StyleSheetBuilder(StyleKey.ScopeId);

        css.Rule(ClassDivider)
            .Color(t.TextColor)
            .FontSize(a.FontSize)
            .LineHeight(a.LineHeight);

        css.Rule(ClassDivider, ClassHorizontal)
            .Height(t.LineWidth)
            .Background(t.ColorSplit)
            .Margin(t.HorizontalMarginBlock, 0f);

        css.Rule(ClassDivider, ClassVertical)
            .Width(t.LineWidth)
            .Height(MathF.Round(a.FontSize * 0.9f, MidpointRounding.AwayFromZero))
            .Background(t.ColorSplit)
            .Margin(0f, t.VerticalMarginInline);

        // Horizontal with text becomes a transparent FlexRow container with two lines + inner text
        css.Rule(ClassDivider, ClassWithText)
            .FlexRow()
            .AlignCenter()
            .Height(CssLength.Auto)
            .Background(transparent)
            .Margin(t.HorizontalWithTextMarginBlock, 0f);

        css.Rule(ClassLine)
            .Height(t.LineWidth)
            .Background(t.ColorSplit);

        css.Rule(ClassLine, ClassLineGrow)
            .FlexGrow(1f);

        css.Rule(ClassInnerText)
            .Color(t.TextColor)
            .FontSize(t.FontSize)
            .FontWeight(t.FontWeight)
            .Padding(0f, MathF.Round(t.FontSize * t.TextPaddingInlineEm, MidpointRounding.AwayFromZero));

        css.Rule(ClassInnerText, ClassInnerTextPlain)
            .Color(a.ColorText)
            .FontSize(a.FontSize)
            .FontWeight(400)
            .Padding(0f, MathF.Round(a.FontSize * t.TextPaddingInlineEm, MidpointRounding.AwayFromZero));

        return css.Build();
    }
}

/// <summary>
/// Ant Design v5 Divider component supporting horizontal and vertical rules, dashed styling,
/// and optional horizontal inner text with <c>Left</c>/<c>Center</c>/<c>Right</c> orientation.
/// </summary>
public sealed partial class AntDivider
{
    private DividerToken _activeToken;
    private bool _hasToken;

    /// <summary>Horizontal or vertical divider orientation.</summary>
    public AntDividerType Type
    {
        get;
        set { if (field == value) return; field = value; SyncAll(); }
    } = AntDividerType.Horizontal;

    /// <summary>Marks the divider line as dashed.</summary>
    public bool Dashed
    {
        get;
        set { if (field == value) return; field = value; SyncAll(); }
    }

    /// <summary>Optional embedded heading/label text (rendered on horizontal dividers).</summary>
    public string? Text
    {
        get;
        set
        {
            if (string.Equals(field, value, StringComparison.Ordinal)) return;
            field = value;
            SyncAll();
        }
    }

    /// <summary>Text placement (<c>Center</c>, <c>Left</c>, or <c>Right</c>) when <see cref="Text"/> is set.</summary>
    public AntDividerOrientation Orientation
    {
        get;
        set { if (field == value) return; field = value; SyncAll(); }
    } = AntDividerOrientation.Center;

    /// <summary>Uses regular body typography instead of heading style for embedded <see cref="Text"/>.</summary>
    public bool Plain
    {
        get;
        set { if (field == value) return; field = value; SyncAll(); }
    }

    /// <summary>Optional fixed pixel margin for <c>Left</c>/<c>Right</c> text orientation (defaults to 5%).</summary>
    public float? OrientationMargin
    {
        get;
        set { if (field == value) return; field = value; SyncAll(); }
    }

    /// <summary>Leading line node when rendering a horizontal divider with <see cref="Text"/>.</summary>
    public NodeId BeforeLineNode { get; private set; } = NodeId.None;

    /// <summary>Inner label node when rendering a horizontal divider with <see cref="Text"/>.</summary>
    public NodeId TextNode { get; private set; } = NodeId.None;

    /// <summary>Trailing line node when rendering a horizontal divider with <see cref="Text"/>.</summary>
    public NodeId AfterLineNode { get; private set; } = NodeId.None;

    private bool HasHorizontalText => Type == AntDividerType.Horizontal && !string.IsNullOrEmpty(Text);

    /// <summary>Applies an explicit <see cref="DividerToken"/> (e.g. from <see cref="DividerTokenPatch"/>).</summary>
    public void ApplyTheme(
        NodeArena arena,
        in ResolvedTheme theme,
        in DividerToken token,
        StyleSheetCache cache,
        uint componentTokenHash = 0u)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cache);
        if (RootNode.IsNone || !arena.IsAlive(RootNode)) return;

        RecordTheme(in theme);
        _activeToken = token;
        _hasToken = true;

        var handle = cache.GetOrCreate(in theme, AntDividerStyles.StyleKey, in token, componentTokenHash, AntDividerStyles.Generate);
        if (cache.TryGetSheet(handle, out var sheet) && sheet is not null)
        {
            ActiveStyleSheet = sheet;
            StyleResolver.RegisterScopedStyleSheet(arena, sheet);
        }

        SyncStructureAndLayout(arena, RootNode, in token);
        StyleResolver.ResolveTree(arena, RootNode);
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        var node = rootNode;
        var arena = ctx.Arena;
        var token = GetEffectiveToken();
        SyncStructureAndLayout(arena, node, in token);

        BindConfigThemeIfPresent(arena, node, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ConfigProvider? config)
    {
        var patch = config?.ComponentOverrides.Divider ?? default;
        var token = DividerToken.FromAlias(theme.Alias, in patch);
        _activeToken = token;
        _hasToken = true;

        var handle = cache.GetOrCreate(in theme, AntDividerStyles.StyleKey, in token, patch.GetHash(), AntDividerStyles.Generate);
        if (cache.TryGetSheet(handle, out var sheet) && sheet is not null)
        {
            ActiveStyleSheet = sheet;
            StyleResolver.RegisterScopedStyleSheet(arena, sheet);
        }

        if (!RootNode.IsNone && arena.IsAlive(RootNode))
        {
            SyncStructureAndLayout(arena, RootNode, in token);
        }
    }

    protected override void OnUnmounting()
    {
        BeforeLineNode = NodeId.None;
        TextNode = NodeId.None;
        AfterLineNode = NodeId.None;
        base.OnUnmounting();
    }

    private DividerToken GetEffectiveToken()
        => _hasToken ? _activeToken : DividerToken.FromAlias(CurrentTheme.Alias);

    private void SyncAll()
    {
        if (!IsMountedAlive || MountedArena is null) return;
        var token = GetEffectiveToken();
        SyncStructureAndLayout(MountedArena, RootNode, in token);
        StyleResolver.ResolveTree(MountedArena, RootNode);
    }

    private void SyncStructureAndLayout(NodeArena arena, NodeId root, in DividerToken token)
    {
        var withText = HasHorizontalText;
        var borderStyle = Dashed ? "dashed" : "solid";

        arena.ToggleClass(root, AntDividerStyles.ClassHorizontal, Type == AntDividerType.Horizontal);
        arena.ToggleClass(root, AntDividerStyles.ClassVertical, Type == AntDividerType.Vertical);
        arena.ToggleClass(root, AntDividerStyles.ClassDashed, Dashed);
        arena.ToggleClass(root, AntDividerStyles.ClassWithText, withText);
        arena.ToggleClass(root, AntDividerStyles.ClassWithTextLeft, withText && Orientation == AntDividerOrientation.Left);
        arena.ToggleClass(root, AntDividerStyles.ClassWithTextCenter, withText && Orientation == AntDividerOrientation.Center);
        arena.ToggleClass(root, AntDividerStyles.ClassWithTextRight, withText && Orientation == AntDividerOrientation.Right);
        arena.ToggleClass(root, AntDividerStyles.ClassPlain, withText && Plain);

        StyleResolver.SetDataAttribute(arena, root, "data-border-style", borderStyle);
        StyleResolver.SetDataAttribute(arena, root, "data-dashed", Dashed ? "true" : null);

        var table = LayoutStyleTable.For(arena);
        ref var rootExt = ref table.GetMut(arena, root);
        if (Type == AntDividerType.Horizontal)
        {
            rootExt.Width = LayoutLength.Percent(100f);
            rootExt.AlignSelf = AlignSelf.Auto;
            if (withText)
            {
                rootExt.HasFlexDirection = true;
                rootExt.FlexDirection = FlexDirection.Row;
                rootExt.HasAlignItems = true;
                rootExt.AlignItems = AlignItems.Center;
            }
            else
            {
                rootExt.HasFlexDirection = false;
                rootExt.HasAlignItems = false;
            }
        }
        else
        {
            rootExt.Width = LayoutLength.Auto;
            rootExt.AlignSelf = AlignSelf.Center;
            rootExt.HasFlexDirection = false;
            rootExt.HasAlignItems = false;
        }

        if (!withText)
        {
            DestroyTextChildren(arena);
            return;
        }

        EnsureTextChildren(arena, root);
        arena.SetText(TextNode, Text);
        arena.ToggleClass(TextNode, AntDividerStyles.ClassInnerTextPlain, Plain);

        arena.ToggleClass(BeforeLineNode, AntDividerStyles.ClassDashed, Dashed);
        arena.ToggleClass(AfterLineNode, AntDividerStyles.ClassDashed, Dashed);
        StyleResolver.SetDataAttribute(arena, BeforeLineNode, "data-border-style", borderStyle);
        StyleResolver.SetDataAttribute(arena, AfterLineNode, "data-border-style", borderStyle);

        var fixedLength = OrientationMargin.HasValue
            ? LayoutLength.Px(MathF.Max(0f, OrientationMargin.Value))
            : LayoutLength.Percent(token.OrientationMarginPercent * 100f);

        ref var beforeExt = ref table.GetMut(arena, BeforeLineNode);
        ref var afterExt = ref table.GetMut(arena, AfterLineNode);

        switch (Orientation)
        {
            case AntDividerOrientation.Left:
                arena.ToggleClass(BeforeLineNode, AntDividerStyles.ClassLineGrow, false);
                arena.ToggleClass(AfterLineNode, AntDividerStyles.ClassLineGrow, true);
                beforeExt.Width = fixedLength;
                beforeExt.HasFlexShrink = true;
                beforeExt.FlexShrink = 0f;
                afterExt.Width = LayoutLength.Auto;
                afterExt.HasFlexShrink = false;
                break;

            case AntDividerOrientation.Right:
                arena.ToggleClass(BeforeLineNode, AntDividerStyles.ClassLineGrow, true);
                arena.ToggleClass(AfterLineNode, AntDividerStyles.ClassLineGrow, false);
                beforeExt.Width = LayoutLength.Auto;
                beforeExt.HasFlexShrink = false;
                afterExt.Width = fixedLength;
                afterExt.HasFlexShrink = true;
                afterExt.FlexShrink = 0f;
                break;

            default:
                arena.ToggleClass(BeforeLineNode, AntDividerStyles.ClassLineGrow, true);
                arena.ToggleClass(AfterLineNode, AntDividerStyles.ClassLineGrow, true);
                beforeExt.Width = LayoutLength.Auto;
                beforeExt.HasFlexShrink = false;
                afterExt.Width = LayoutLength.Auto;
                afterExt.HasFlexShrink = false;
                break;
        }
    }

    private void EnsureTextChildren(NodeArena arena, NodeId root)
    {
        if (!BeforeLineNode.IsNone && arena.IsAlive(BeforeLineNode)
            && !TextNode.IsNone && arena.IsAlive(TextNode)
            && !AfterLineNode.IsNone && arena.IsAlive(AfterLineNode))
        {
            return;
        }

        DestroyTextChildren(arena);

        BeforeLineNode = arena.CreateNode(ElementTag.Div, "ant-divider-line-before");
        StyleResolver.SetNodeScope(arena, BeforeLineNode, AntDividerStyles.StyleKey.ScopeId);
        arena.ToggleClass(BeforeLineNode, AntDividerStyles.ClassLine, true);
        arena.AppendChild(root, BeforeLineNode);

        TextNode = arena.CreateNode(ElementTag.Text, "ant-divider-inner-text");
        StyleResolver.SetNodeScope(arena, TextNode, AntDividerStyles.StyleKey.ScopeId);
        arena.ToggleClass(TextNode, AntDividerStyles.ClassInnerText, true);
        arena.AppendChild(root, TextNode);

        AfterLineNode = arena.CreateNode(ElementTag.Div, "ant-divider-line-after");
        StyleResolver.SetNodeScope(arena, AfterLineNode, AntDividerStyles.StyleKey.ScopeId);
        arena.ToggleClass(AfterLineNode, AntDividerStyles.ClassLine, true);
        arena.AppendChild(root, AfterLineNode);
    }

    private void DestroyTextChildren(NodeArena arena)
    {
        if (!BeforeLineNode.IsNone && arena.IsAlive(BeforeLineNode)) arena.DestroySubtree(BeforeLineNode);
        if (!TextNode.IsNone && arena.IsAlive(TextNode)) arena.DestroySubtree(TextNode);
        if (!AfterLineNode.IsNone && arena.IsAlive(AfterLineNode)) arena.DestroySubtree(AfterLineNode);
        BeforeLineNode = NodeId.None;
        TextNode = NodeId.None;
        AfterLineNode = NodeId.None;
    }
}
