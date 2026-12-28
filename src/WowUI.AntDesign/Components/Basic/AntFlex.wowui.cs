using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>CSS-in-C# stylesheet factory for <see cref="AntFlex"/> backed by <c>AntFlex.wowui</c>.</summary>
public static class AntFlexStyles
{
    public static readonly ComponentStyleKey StyleKey = AntFlex.StyleKey;
    public static readonly ushort ClassFlex = CssAtomRegistry.Intern("ant-flex");
    public static readonly ushort ClassVertical = CssAtomRegistry.Intern("ant-flex-vertical");
    public static readonly ushort ClassWrap = CssAtomRegistry.Intern("ant-flex-wrap");

    public static ResolvedStyleSheet Generate(in SpaceToken token) => AntFlex.GenerateStyles(in token);
}

/// <summary>
/// Ant Design v5 Flex layout container (<c>AntFlex.wowui</c> + <c>AntFlex.wowui.cs</c>) supporting
/// <see cref="Vertical"/>, <see cref="Wrap"/>, <see cref="Justify"/>, <see cref="Align"/>, and preset or pixel <see cref="Gap"/>.
/// </summary>
public sealed partial class AntFlex
{
    private SpaceToken _activeToken;
    private bool _hasToken;

    public bool Vertical
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    }

    public FlexWrap Wrap
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    } = FlexWrap.NoWrap;

    public JustifyContent Justify
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    } = JustifyContent.Start;

    public AlignItems Align
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    } = AlignItems.Stretch;

    public AntSpaceSize Gap
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    } = AntSpaceSize.FromPixels(0f);

    public AntSpaceSize? RowGap
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    }

    public AntSpaceSize? ColumnGap
    {
        get;
        set { if (field == value) return; field = value; SyncLayoutAndClasses(); }
    }

    public float FlexGrow
    {
        get;
        set { if (field == value) return; field = MathF.Max(0f, value); SyncLayoutAndClasses(); }
    }

    public IReadOnlyList<WowComponent>? Children { get; set; }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        var arena = ctx.Arena;
        var token = GetEffectiveToken();
        ApplyClasses(arena, rootNode);
        ApplyLayout(arena, rootNode, in token);

        var childCtx = ctx.ForChildContainer();
        MountDeclarativeChildren(Children, ref childCtx, rootNode, ref disposables);
        MountSlot(ref childCtx, rootNode, ref disposables);

        BindConfigThemeIfPresent(arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ConfigProvider? config)
    {
        var patch = config?.ComponentOverrides.Space ?? default;
        var token = SpaceToken.FromAlias(theme.Alias, in patch);
        _activeToken = token;
        _hasToken = true;

        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patch.GetHash());

        if (!RootNode.IsNone && arena.IsAlive(RootNode))
        {
            ApplyLayout(arena, RootNode, in token);
        }
    }

    private SpaceToken GetEffectiveToken()
        => _hasToken ? _activeToken : SpaceToken.FromAlias(CurrentTheme.Alias);

    private void SyncLayoutAndClasses()
    {
        if (!IsMountedAlive || MountedArena is null) return;
        var token = GetEffectiveToken();
        ApplyClasses(MountedArena, RootNode);
        ApplyLayout(MountedArena, RootNode, in token);
        StyleResolver.ResolveNode(MountedArena, RootNode);
    }

    private void ApplyClasses(NodeArena arena, NodeId node)
    {
        arena.ToggleClass(node, AntFlexStyles.ClassVertical, Vertical);
        arena.ToggleClass(node, AntFlexStyles.ClassWrap, Wrap != FlexWrap.NoWrap);
    }

    private void ApplyLayout(NodeArena arena, NodeId node, in SpaceToken token)
    {
        var table = LayoutStyleTable.For(arena);
        ref var ext = ref table.GetMut(arena, node);
        ext.HasFlexDirection = true;
        ext.FlexDirection = Vertical ? FlexDirection.Column : FlexDirection.Row;
        ext.FlexWrap = Wrap;
        ext.HasJustifyContent = true;
        ext.JustifyContent = Justify;
        ext.HasAlignItems = true;
        ext.AlignItems = Align;

        var rowGap = (RowGap ?? Gap).Resolve(in token);
        var colGap = (ColumnGap ?? Gap).Resolve(in token);
        ext.SetGap(rowGap, colGap);

        if (FlexGrow > 0f)
        {
            StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration { FlexGrow = FlexGrow });
        }
        else
        {
            StyleResolver.ClearInlineStyle(arena, node);
        }
    }
}
