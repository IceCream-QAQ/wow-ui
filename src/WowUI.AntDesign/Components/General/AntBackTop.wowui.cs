using WowUI.Controls;
using WowUI.Core;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>
/// Ant Design v5 FloatButton.BackTop (<c>AntBackTop.wowui</c> + <c>AntBackTop.wowui.cs</c>)
/// appearing when scroll offset reaches <see cref="VisibilityHeight"/> and scrolling back to top on click.
/// </summary>
public partial class AntBackTop
{
    private readonly ScopedState<float> _scrollOffsetY = new(0f);
    private bool _subscribedToScrollView;

    /// <summary>Optional bound <see cref="ScrollViewController"/> monitored and reset on click.</summary>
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

    /// <summary>Reactive visibility flag (<c>true</c> when scroll Y >= <see cref="VisibilityHeight"/>).</summary>
    public bool IsVisible => _scrollOffsetY.Value >= VisibilityHeight;

    /// <summary>Updates the observed vertical scroll offset (automatically invoked when bound to a scroll view).</summary>
    public void NotifyScrollOffset(float scrollOffsetY)
    {
        _scrollOffsetY.Value = MathF.Max(0f, scrollOffsetY);
    }

    private void OnTargetScrolled(float _, float offsetY) => NotifyScrollOffset(offsetY);

    private void AttachScrollView()
    {
        if (_subscribedToScrollView || TargetScrollView is null) return;
        TargetScrollView.Scrolled += OnTargetScrolled;
        _subscribedToScrollView = true;
        _scrollOffsetY.Value = MathF.Max(0f, TargetScrollView.ScrollOffsetY);
    }

    private void DetachScrollView()
    {
        if (!_subscribedToScrollView || TargetScrollView is null) return;
        TargetScrollView.Scrolled -= OnTargetScrolled;
        _subscribedToScrollView = false;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _scrollOffsetY.Attach(ref disposables);
        if (TargetScrollView is not null)
        {
            _scrollOffsetY.Value = MathF.Max(0f, TargetScrollView.ScrollOffsetY);
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        AttachScrollView();
        disposables.Add(new ActionDisposable(DetachScrollView));
        ApplyRootSemantics(ctx.Arena, rootNode, role: SemanticsRole.Button, name: !string.IsNullOrEmpty(Description) ? Description : "Back to top", isFocusable: true);
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ConfigProvider? config)
    {
        var token = FloatButtonToken.FromAlias(theme.Alias);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, 0u);
    }

    private void HandleBackTopClick()
    {
        if (TargetScrollView is not null)
        {
            TargetScrollView.ScrollTo(TargetScrollView.ScrollOffsetX, 0f, animated: CurrentTheme.Alias.Map.Seed.Motion);
        }
        _scrollOffsetY.Value = 0f;
        OnClick?.Invoke();
    }
}
