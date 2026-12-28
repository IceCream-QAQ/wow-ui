using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>
/// Ant Design v5 Affix (<c>AntAffix.wowui</c> + <c>AntAffix.wowui.cs</c>)
/// pinning its children to viewport top (<see cref="OffsetTop"/>) or bottom (<see cref="OffsetBottom"/>)
/// once scroll position passes the element's anchor threshold.
/// </summary>
public partial class AntAffix
{
    private readonly ScopedState<bool> _affixed = new(false);
    private bool _subscribedToScrollView;

    /// <summary>Optional <see cref="ScrollViewController"/> monitored for scroll updates.</summary>
    public ScrollViewController? TargetScrollView
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            DetachScrollView();
            field = value;
            if (IsMountedAlive && field is not null)
            {
                AttachScrollView();
            }
        }
    }

    private void OnTargetScrolled(float _, float offsetY)
    {
        var vpHeight = TargetScrollView?.Bounds.ViewportHeight ?? 0f;
        var elemHeight = MountedArena is { } arena && !ContentNode.IsNone && arena.IsAlive(ContentNode)
            ? arena.GetBoxModel(ContentNode).BorderBox.Height
            : 0f;
        UpdatePosition(offsetY, vpHeight, elemHeight);
    }

    private void AttachScrollView()
    {
        if (_subscribedToScrollView || TargetScrollView is null) return;
        TargetScrollView.Scrolled += OnTargetScrolled;
        _subscribedToScrollView = true;
        OnTargetScrolled(TargetScrollView.ScrollOffsetX, TargetScrollView.ScrollOffsetY);
    }

    private void DetachScrollView()
    {
        if (!_subscribedToScrollView || TargetScrollView is null) return;
        TargetScrollView.Scrolled -= OnTargetScrolled;
        _subscribedToScrollView = false;
    }

    /// <summary>True while the affix content is pinned with <see cref="PositionType.Fixed"/>.</summary>
    public bool IsAffixed => _affixed.Value;

    /// <summary>Inner node whose CSS positioning switches between <c>Static</c> and <c>Fixed</c>.</summary>
    public NodeId ContentNode { get; private set; } = NodeId.None;

    /// <summary>
    /// Evaluates whether the affix should engage or release for the given scroll offset and viewport height,
    /// updating <see cref="LayoutStyleTable"/> positioning and raising <see cref="OnChange"/> on transitions.
    /// </summary>
    public bool UpdatePosition(float scrollOffsetY, float viewportHeight = 0f, float elementHeight = 0f)
    {
        bool shouldAffix;
        if (OffsetBottom.HasValue)
        {
            var bottomLimit = scrollOffsetY + viewportHeight - OffsetBottom.Value;
            shouldAffix = AnchorY + elementHeight > bottomLimit;
        }
        else
        {
            var topThreshold = OffsetTop ?? 0f;
            shouldAffix = scrollOffsetY + topThreshold >= AnchorY;
        }

        var changed = _affixed.Peek() != shouldAffix;
        _affixed.Value = shouldAffix;
        ApplyAffixLayout(shouldAffix);

        if (changed)
        {
            OnChange?.Invoke(shouldAffix);
        }

        return shouldAffix;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _affixed.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (TargetScrollView is not null)
        {
            AttachScrollView();
        }
        else
        {
            ApplyAffixLayout(_affixed.Peek());
        }
        disposables.Add(new ActionDisposable(DetachScrollView));

        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ConfigProvider? config)
    {
        var alias = theme.Alias;
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in alias, cache, 0u);
    }

    private void ApplyAffixLayout(bool affixed)
    {
        if (MountedArena is not { } arena || ContentNode.IsNone || !arena.IsAlive(ContentNode))
        {
            return;
        }

        var table = LayoutStyleTable.For(arena);
        ref var ext = ref table.GetMut(arena, ContentNode);
        if (affixed)
        {
            ext.Position = PositionType.Fixed;
            ext.ZIndex = 10;
            var containerTop = 0f;
            var containerBottomInset = 0f;
            if (TargetScrollView is { } sv && !sv.ScrollNode.IsNone && arena.IsAlive(sv.ScrollNode))
            {
                var scrollRect = OverlayPositioner.ComputeNodeViewportRect(arena, sv.ScrollNode);
                if (scrollRect.Height > 0f)
                {
                    containerTop = MathF.Max(0f, scrollRect.Y);
                    var vp = ResolveViewportRect(default);
                    if (vp.Height > 0f)
                    {
                        containerBottomInset = MathF.Max(0f, vp.Height - (scrollRect.Y + scrollRect.Height));
                    }
                }
            }
            if (OffsetBottom.HasValue)
            {
                ext.InsetTop = LayoutLength.Auto;
                ext.InsetBottom = LayoutLength.Px(containerBottomInset + OffsetBottom.Value);
            }
            else
            {
                ext.InsetTop = LayoutLength.Px(containerTop + (OffsetTop ?? 0f));
                ext.InsetBottom = LayoutLength.Auto;
            }
        }
        else
        {
            ext.Position = PositionType.Static;
            ext.InsetTop = LayoutLength.Auto;
            ext.InsetBottom = LayoutLength.Auto;
        }
        arena.MarkDirty(ContentNode, DirtyFlags.Layout);
    }
}
