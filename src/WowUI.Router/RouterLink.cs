using WowUI.Controls;
using WowUI.Core;
using WowUI.Style;

namespace WowUI.Router;

/// <summary>
/// Declarative navigation link component (<c>&lt;RouterLink To="/users/42" Text="Profile" /&gt;</c>) that tracks
/// active route matching reactively and triggers <see cref="WowRouter.NavigateAsync"/> on click.
/// </summary>
public sealed class RouterLink : DeclarativeComponent
{
    private static readonly ComponentStyleKey LinkStyleKey = ComponentStyleKey.Register("WowRouterLink");
    private static readonly ushort ClsRoot = CssAtomRegistry.Intern("wow-router-link");
    private static readonly ushort ClsActive = CssAtomRegistry.Intern("wow-router-link-active");

    private NodeArena? _arena;
    private WowRouter? _resolvedRouter;

    /// <inheritdoc />
    public override ComponentStyleKey StyleKey => LinkStyleKey;

    /// <summary>Optional explicit <see cref="WowRouter"/> overriding ambient router resolution.</summary>
    public WowRouter? Router { get; set; }

    /// <summary>Target route URL navigated to when clicked (default <c>"/"</c>).</summary>
    public string To
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) ? "/" : value;
    } = "/";

    /// <summary>Optional display label rendered when <see cref="WowComponent.DefaultSlot"/> is not supplied.</summary>
    public string Text
    {
        get;
        set => field = value ?? string.Empty;
    } = string.Empty;

    /// <summary>When <see langword="true"/>, marks this link active only on exact path match instead of prefix match.</summary>
    public bool Exact { get; set; }

    /// <summary>When <see langword="true"/>, replaces the current history entry on click instead of pushing.</summary>
    public bool Replace { get; set; }

    /// <summary>When <see langword="true"/>, disables click navigation.</summary>
    public bool Disabled { get; set; }

    /// <summary>CSS class added when this link matches the active route (default <c>"wow-router-link-active"</c>).</summary>
    public string ActiveClassName { get; set => field = string.IsNullOrWhiteSpace(value) ? "wow-router-link-active" : value.Trim(); } = "wow-router-link-active";

    /// <summary>True when this link currently matches the active router location.</summary>
    public bool IsActive => EvaluateIsActive();

    /// <inheritdoc />
    protected override UiNode Render()
    {
        var button = Ui.Button(b =>
        {
            if (DefaultSlot is not null)
            {
                b.Add(Ui.Slot());
            }
            else if (!string.IsNullOrEmpty(Text))
            {
                b.Text(Text);
            }
        })
        .Class("wow-router-link")
        .ClassWhen(ActiveClassName, EvaluateIsActive)
        .Data("to", To)
        .Data("active", () => EvaluateIsActive() ? "true" : "false")
        .State(ElementStateFlags.Disabled, Disabled)
        .OnClick(HandleClick);

        // Mount zero-node ArenaProbe BEFORE the button so ambient router resolution is ready
        // when ClassWhen / Data reactive effects perform their initial evaluation.
        return Ui.Fragment(Ui.Component(() => new ArenaProbe(this)), button);
    }

    /// <inheritdoc />
    protected override void BuildStyles(StyleSheetBuilder css, in AliasToken token)
    {
        ArgumentNullException.ThrowIfNull(css);
        var linkHover = token.ColorLinkHover;
        var disabledOpacity = token.OpacityLoading;
        css.Rule(ClsRoot)
            .FlexRow()
            .AlignCenter()
            .Padding(4f, 8f)
            .BorderRadius(token.BorderRadiusSM)
            .Color(token.ColorLink)
            .FontSize(token.FontSize)
            .When(ElementStateFlags.Hover, r => r.Color(linkHover))
            .When(ElementStateFlags.Disabled, r => r.Opacity(disabledOpacity));

        css.Rule(ClsRoot, ClsActive)
            .Color(token.ColorPrimary)
            .FontWeight(token.FontWeightStrong);
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        _resolvedRouter = null;
        _arena = null;
        base.OnUnmounting();
    }

    private bool EvaluateIsActive()
    {
        var router = ResolveRouter();
        if (router is null)
        {
            return false;
        }

        var currentPath = router.CurrentLocation.Value.Path;
        var targetPath = RouteLocation.Parse(To).Path;

        if (Exact || targetPath == "/")
        {
            return string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return currentPath.Length > targetPath.Length
            && currentPath.StartsWith(targetPath, StringComparison.OrdinalIgnoreCase)
            && currentPath[targetPath.Length] == '/';
    }

    private void HandleClick()
    {
        if (Disabled)
        {
            return;
        }

        var router = ResolveRouter();
        if (router is null)
        {
            return;
        }

        var navTask = router.NavigateAsync(To, new NavigationOptions { Replace = Replace });
        if (!navTask.IsCompleted)
        {
            _ = navTask.AsTask();
        }
        else
        {
            _ = navTask.GetAwaiter().GetResult();
        }
    }

    private WowRouter? ResolveRouter()
    {
        if (Router is not null)
        {
            return Router;
        }
        if (_resolvedRouter is not null)
        {
            return _resolvedRouter;
        }
        if (_arena is not null)
        {
            _resolvedRouter = WowRouter.TryGetForNode(_arena, RootNode);
        }
        return _resolvedRouter;
    }

    private sealed class ArenaProbe(RouterLink owner) : WowComponent
    {
        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            owner._arena = ctx.Arena;
            owner._resolvedRouter = owner.Router ?? WowRouter.TryGetCurrent(ctx.Arena);
            return NodeId.None;
        }
    }
}
