using System.Runtime.CompilerServices;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.Router;

/// <summary>
/// Declarative route outlet component (<c>&lt;RouterOutlet /&gt;</c>) that renders the matched route component for
/// its automatic nesting depth (depth 0 for root, depth 1 inside a layout route, depth 2 inside a nested sub-layout,
/// and so on). Preserves mounted parent layouts across sibling child navigations and tears down outgoing pages with
/// zero node or reactive subscription leaks.
/// </summary>
public sealed class RouterOutlet : WowComponent, IThemeableComponent
{
    private const float DefaultInteractiveCancelReboundMs = 160f;
    private const float MaxInteractiveOpacityAttenuation = 0.18f;

    private static readonly ConditionalWeakTable<NodeArena, Stack<int>> ActiveOutletDepths = [];
    private static readonly ConditionalWeakTable<WowRouter, Dictionary<int, RouterOutlet>> MountedRouterOutlets = [];

    private WowRouter? _resolvedRouter;
    private NodeArena? _arena;
    private NodeId _hostNode = NodeId.None;
    private RouteDefinition? _mountedRoute;
    private RouteParameters? _mountedSegmentParams;
    private long _mountedReloadVersion = -1;
    private DisposableBag _fallbackDisposables;
    private bool _hasExplicitTheme;
    private ResolvedTheme _lastTheme;
    private StyleSheetCache? _lastStyleCache;
    private bool _hasMountedInitialRoute;
    private int _lastHistoryIndex;
    private NodeId _interactiveTargetNode = NodeId.None;
    private float _interactiveBaseTranslateX;
    private float _interactiveBaseOpacity = 1f;
    private float _interactiveProgress;
    private bool _interactiveFromRightEdge;
    private bool _isInteractiveBackActive;
    private bool _suppressNextEnterTransition;

    /// <summary>Optional explicit <see cref="WowRouter"/> overriding ambient host or parent router lookup.</summary>
    public WowRouter? Router { get; set; }

    /// <summary>Optional fallback slot rendered when no route matches at this outlet depth and no fallback route exists.</summary>
    public WowSlot? FallbackSlot { get; set; }

    /// <summary>Optional CSS class names applied to the outlet container <c>&lt;div&gt;</c>.</summary>
    public string? ClassName { get; set; }

    /// <summary>
    /// Optional compositor-only enter transition duration in milliseconds when switching routes after the initial mount.
    /// Defaults to <c>0</c> (instant switch with zero animation overhead).
    /// </summary>
    public float TransitionDurationMs { get; set; }

    /// <summary>Currently mounted child component rendered by this outlet, or <see langword="null"/>.</summary>
    public WowComponent? ActiveChild { get; private set; }

    /// <summary>Zero-based nesting depth resolved for this outlet when mounted.</summary>
    public int Depth { get; private set; }

    /// <summary>True while an interactive predictive-back swipe preview is actively translating this outlet's view.</summary>
    public bool IsInteractiveBackActive => _isInteractiveBackActive;

    /// <summary>Current normalized progress (<c>0..1</c>) of an active interactive back preview on this outlet.</summary>
    public float InteractiveBackProgress => _interactiveProgress;

    /// <inheritdoc />
    public void ApplyTheme(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cache);
        _hasExplicitTheme = true;
        _lastTheme = theme;
        _lastStyleCache = cache;

        if (ActiveChild is IThemeableComponent themeable && !ActiveChild.RootNode.IsNone && arena.IsAlive(ActiveChild.RootNode))
        {
            themeable.ApplyTheme(arena, in theme, cache);
        }
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        var arena = ctx.Arena;
        var scheduler = ReactiveScheduler.Current;
        _arena = arena;

        var host = ctx.CreateElement(ElementTag.Div, "router-outlet");
        _hostNode = host;
        if (!string.IsNullOrWhiteSpace(ClassName))
        {
            var parts = ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                arena.ToggleClass(host, CssAtomRegistry.Intern(parts[i]), true);
            }
        }

        var depthStack = ActiveOutletDepths.GetValue(arena, static _ => new Stack<int>(4));
        Depth = depthStack.Count > 0 ? depthStack.Peek() + 1 : 0;

        var router = Router ?? WowRouter.TryGetForNode(arena, host);
        _resolvedRouter = router;
        if (router is not null)
        {
            RegisterMountedOutlet(router, Depth, this);
        }

        // Register teardown BEFORE the ReactiveEffect so LIFO disposal stops the effect first, then cleanly unmounts
        // the active child component and removes any outlet registration.
        disposables.Add(new ActionDisposable(() =>
        {
            _isInteractiveBackActive = false;
            _interactiveProgress = 0f;
            _interactiveTargetNode = NodeId.None;
            _suppressNextEnterTransition = false;
            TeardownCurrentChild(arena);
            if (!_hostNode.IsNone && arena.IsAlive(_hostNode))
            {
                ResolveAnimationController(arena)?.CancelAll(_hostNode);
            }
            if (_resolvedRouter is { } activeRouter)
            {
                UnregisterMountedOutlet(activeRouter, Depth, this);
                activeRouter.RegisterActiveOutletComponent(Depth, null);
            }
            _resolvedRouter = null;
            _arena = null;
            _hostNode = NodeId.None;
            _hasMountedInitialRoute = false;
            _lastHistoryIndex = 0;
        }));

        if (router is null)
        {
            MountFallbackSlot(arena, host);
            return host;
        }

        disposables.Add(new ReactiveEffect(() =>
        {
            var match = router.CurrentMatch.Value;
            var reloadVer = router.ReloadVersion.Value;
            if (!arena.IsAlive(host))
            {
                return;
            }

            _ = ReactiveScheduler.RunUntracked(() =>
            {
                ReconcileOutlet(arena, host, router, match, reloadVer);
                return (byte)0;
            });
        }, scheduler));

        return host;
    }

    private void ReconcileOutlet(NodeArena arena, NodeId host, WowRouter router, RouteMatch match, long reloadVer)
    {
        var isSubsequentNavigation = _hasMountedInitialRoute;
        var currentHistoryIndex = router.History.Index;
        var isBackNavigation = isSubsequentNavigation && currentHistoryIndex < _lastHistoryIndex;

        if (Depth >= match.MatchedChain.Count)
        {
            _hasMountedInitialRoute = true;
            _lastHistoryIndex = currentHistoryIndex;
            if (_mountedRoute is not null || ActiveChild is not null)
            {
                TeardownCurrentChild(arena);
                router.RegisterActiveOutletComponent(Depth, null);
                MountFallbackSlot(arena, host);
                NotifyHostFrame(arena, host);
            }
            return;
        }

        var segment = match.MatchedChain[Depth];
        var route = segment.Route;
        var sameRoute = ReferenceEquals(_mountedRoute, route)
            && _mountedSegmentParams is not null
            && _mountedSegmentParams.ValuesEqual(segment.Params)
            && _mountedReloadVersion == reloadVer;

        if (sameRoute)
        {
            _hasMountedInitialRoute = true;
            _lastHistoryIndex = currentHistoryIndex;
            return;
        }

        TeardownCurrentChild(arena);
        router.RegisterActiveOutletComponent(Depth, null);

        if (route.ComponentFactory is null)
        {
            _mountedRoute = route;
            _mountedSegmentParams = segment.Params;
            _mountedReloadVersion = reloadVer;
            _hasMountedInitialRoute = true;
            _lastHistoryIndex = currentHistoryIndex;
            NotifyHostFrame(arena, host);
            return;
        }

        var activation = new RouteActivationContext(
            match.Location,
            match.Params,
            route,
            router,
            router.Services,
            Depth);

        var nextComponent = route.ComponentFactory(activation);
        var depthStack = ActiveOutletDepths.GetValue(arena, static _ => new Stack<int>(4));
        depthStack.Push(Depth);
        try
        {
            using var routerScope = WowRouter.Push(arena, router);
            _ = nextComponent.Mount(arena, host);
        }
        finally
        {
            if (depthStack.Count > 0 && depthStack.Peek() == Depth)
            {
                depthStack.Pop();
            }
        }

        ActiveChild = nextComponent;
        _mountedRoute = route;
        _mountedSegmentParams = segment.Params;
        _mountedReloadVersion = reloadVer;
        _hasMountedInitialRoute = true;
        _lastHistoryIndex = currentHistoryIndex;
        router.RegisterActiveOutletComponent(Depth, nextComponent);

        ApplyActiveThemeToChild(arena, nextComponent);
        NotifyHostFrame(arena, host);

        var suppressEnter = _suppressNextEnterTransition;
        _suppressNextEnterTransition = false;
        if (isSubsequentNavigation && !suppressEnter)
        {
            StartEnterTransition(arena, host, nextComponent, isBackNavigation);
        }
    }

    internal static RouterOutlet? ResolveInteractiveBackOutlet(WowRouter router)
    {
        if (!MountedRouterOutlets.TryGetValue(router, out var map) || map.Count == 0)
        {
            return null;
        }

        if (router.History.TryPeekGo(-1, out var targetUrl))
        {
            var fromChain = ReactiveScheduler.RunUntracked(() => router.CurrentMatch.Value).MatchedChain;
            var targetMatch = router.RouteTable.Match(targetUrl);
            var redirects = 0;
            while (!string.IsNullOrEmpty(targetMatch.RedirectTo) && ++redirects <= 8)
            {
                targetMatch = router.RouteTable.Match(targetMatch.RedirectTo);
            }

            var toChain = targetMatch.MatchedChain;
            var maxCommon = Math.Min(fromChain.Count, toChain.Count);
            var commonPrefix = 0;
            while (commonPrefix < maxCommon
                   && ReferenceEquals(fromChain[commonPrefix].Route, toChain[commonPrefix].Route)
                   && fromChain[commonPrefix].Params.ValuesEqual(toChain[commonPrefix].Params))
            {
                commonPrefix++;
            }

            if (map.TryGetValue(commonPrefix, out var exactOutlet) && exactOutlet.CanAnimateInteractiveBack())
            {
                return exactOutlet;
            }
        }

        RouterOutlet? deepest = null;
        var deepestDepth = -1;
        foreach (var kv in map)
        {
            if (kv.Key > deepestDepth && kv.Value.CanAnimateInteractiveBack())
            {
                deepestDepth = kv.Key;
                deepest = kv.Value;
            }
        }

        return deepest;
    }

    internal bool BeginInteractiveBackPreview(bool fromRightEdge)
    {
        if (_arena is not { } arena || _hostNode.IsNone || !arena.IsAlive(_hostNode))
        {
            return false;
        }

        var targetNode = ResolveInteractiveTargetNode(arena);
        if (targetNode.IsNone || !arena.IsAlive(targetNode))
        {
            return false;
        }

        ResolveAnimationController(arena)?.CancelTransitions(targetNode, AnimatableProperty.Opacity | AnimatableProperty.TranslateX);

        var computed = StyleResolver.GetComputedStyle(arena, targetNode);
        _interactiveTargetNode = targetNode;
        _interactiveBaseTranslateX = computed.TranslateX;
        _interactiveBaseOpacity = Math.Clamp(computed.Opacity, 0f, 1f);
        _interactiveFromRightEdge = fromRightEdge;
        _interactiveProgress = 0f;
        _isInteractiveBackActive = true;
        return true;
    }

    internal void UpdateInteractiveBackPreview(float progress01)
    {
        if (!_isInteractiveBackActive || _arena is not { } arena)
        {
            return;
        }

        var targetNode = !_interactiveTargetNode.IsNone && arena.IsAlive(_interactiveTargetNode)
            ? _interactiveTargetNode
            : ResolveInteractiveTargetNode(arena);
        if (targetNode.IsNone || !arena.IsAlive(targetNode))
        {
            return;
        }

        var p = float.IsFinite(progress01) ? Math.Clamp(progress01, 0f, 1f) : 0f;
        _interactiveProgress = p;
        var viewportWidth = ResolveInteractiveViewportWidth(arena);
        _ = _interactiveFromRightEdge;

        ref var visual = ref arena.GetVisualStyle(targetNode);
        visual.TranslateX = _interactiveBaseTranslateX + (p * viewportWidth);
        visual.Opacity = Math.Clamp(_interactiveBaseOpacity * (1f - (MaxInteractiveOpacityAttenuation * p)), 0f, 1f);
        arena.MarkDirty(targetNode, DirtyFlags.Compositor | DirtyFlags.Paint);
        WowRouter.TryGetHostContext(arena)?.RequestFrame();
    }

    internal void CancelInteractiveBackPreview()
    {
        if (!_isInteractiveBackActive)
        {
            return;
        }

        _isInteractiveBackActive = false;
        _interactiveProgress = 0f;
        _suppressNextEnterTransition = false;

        if (_arena is not { } arena)
        {
            _interactiveTargetNode = NodeId.None;
            return;
        }

        var targetNode = !_interactiveTargetNode.IsNone && arena.IsAlive(_interactiveTargetNode)
            ? _interactiveTargetNode
            : ResolveInteractiveTargetNode(arena);
        _interactiveTargetNode = NodeId.None;
        if (targetNode.IsNone || !arena.IsAlive(targetNode))
        {
            return;
        }

        ref var visual = ref arena.GetVisualStyle(targetNode);
        var currentTranslateX = visual.TranslateX;
        var currentOpacity = visual.Opacity;
        var animations = ResolveAnimationController(arena);
        var reboundMs = float.IsFinite(TransitionDurationMs) && TransitionDurationMs > 0f
            ? MathF.Min(TransitionDurationMs, 180f)
            : DefaultInteractiveCancelReboundMs;

        var startedTranslate = false;
        var startedOpacity = false;
        if (animations is not null)
        {
            animations.CancelTransitions(targetNode, AnimatableProperty.Opacity | AnimatableProperty.TranslateX);
            if (MathF.Abs(currentTranslateX - _interactiveBaseTranslateX) > 0.25f)
            {
                startedTranslate = animations.StartTransition(
                    arena,
                    targetNode,
                    AnimatableProperty.TranslateX,
                    from: currentTranslateX,
                    to: _interactiveBaseTranslateX,
                    durationMs: reboundMs,
                    easing: CssEasing.MotionEaseOut);
            }

            if (MathF.Abs(currentOpacity - _interactiveBaseOpacity) > 0.005f)
            {
                startedOpacity = animations.StartTransition(
                    arena,
                    targetNode,
                    AnimatableProperty.Opacity,
                    from: currentOpacity,
                    to: _interactiveBaseOpacity,
                    durationMs: reboundMs,
                    easing: CssEasing.MotionEaseOut);
            }
        }

        if (!startedTranslate)
        {
            arena.GetVisualStyle(targetNode).TranslateX = _interactiveBaseTranslateX;
        }
        if (!startedOpacity)
        {
            arena.GetVisualStyle(targetNode).Opacity = _interactiveBaseOpacity;
        }

        arena.MarkDirty(targetNode, DirtyFlags.Compositor | DirtyFlags.Paint);
        WowRouter.TryGetHostContext(arena)?.RequestFrame();
    }

    internal void PrepareInteractiveBackCommit()
    {
        _isInteractiveBackActive = false;
        _interactiveProgress = 0f;
        _interactiveTargetNode = NodeId.None;
        _suppressNextEnterTransition = true;
    }

    internal void RevertInteractiveBackCommitOnGuardCancel()
    {
        _suppressNextEnterTransition = false;
        _isInteractiveBackActive = true;
        CancelInteractiveBackPreview();
    }

    private bool CanAnimateInteractiveBack()
        => _arena is { } arena && !_hostNode.IsNone && arena.IsAlive(_hostNode);

    private NodeId ResolveInteractiveTargetNode(NodeArena arena)
        => ActiveChild is not null && !ActiveChild.RootNode.IsNone && arena.IsAlive(ActiveChild.RootNode)
            ? ActiveChild.RootNode
            : _hostNode;

    private float ResolveInteractiveViewportWidth(NodeArena arena)
    {
        if (WowRouter.TryGetHostContext(arena) is { ViewportWidth: > 0f } hostCtx)
        {
            return hostCtx.ViewportWidth;
        }

        if (!_hostNode.IsNone && arena.IsAlive(_hostNode))
        {
            var boxW = arena.GetBoxModel(_hostNode).BorderBox.Width;
            if (boxW > 0f)
            {
                return boxW;
            }
        }

        return 393f;
    }

    private static void RegisterMountedOutlet(WowRouter router, int depth, RouterOutlet outlet)
    {
        var map = MountedRouterOutlets.GetValue(router, static _ => []);
        map[depth] = outlet;
    }

    private static void UnregisterMountedOutlet(WowRouter router, int depth, RouterOutlet outlet)
    {
        if (MountedRouterOutlets.TryGetValue(router, out var map)
            && map.TryGetValue(depth, out var current)
            && ReferenceEquals(current, outlet))
        {
            map.Remove(depth);
        }
    }

    private void ApplyActiveThemeToChild(NodeArena arena, WowComponent child)
    {
        if (child is not IThemeableComponent themeable)
        {
            return;
        }

        if (_hasExplicitTheme && _lastStyleCache is not null)
        {
            if (!ThemeAmbient.IsApplied(arena, themeable, in _lastTheme, _lastStyleCache))
            {
                themeable.ApplyTheme(arena, in _lastTheme, _lastStyleCache);
            }
            return;
        }

        var hostCtx = WowRouter.TryGetHostContext(arena);
        if (hostCtx is { ActiveTheme: { } activeTheme, ActiveStyleCache: { } activeCache })
        {
            if (!ThemeAmbient.IsApplied(arena, themeable, in activeTheme, activeCache))
            {
                themeable.ApplyTheme(arena, in activeTheme, activeCache);
            }
            return;
        }

        if (ThemeAmbient.TryGet(arena, out var ambientTheme, out var ambientCache) && ambientCache is not null)
        {
            if (!ThemeAmbient.IsApplied(arena, themeable, in ambientTheme, ambientCache))
            {
                themeable.ApplyTheme(arena, in ambientTheme, ambientCache);
            }
        }
    }

    private void StartEnterTransition(NodeArena arena, NodeId host, WowComponent nextComponent, bool isBackNavigation)
    {
        var durationMs = TransitionDurationMs;
        if (!float.IsFinite(durationMs) || durationMs <= 0f)
        {
            return;
        }

        var targetNode = !nextComponent.RootNode.IsNone && arena.IsAlive(nextComponent.RootNode)
            ? nextComponent.RootNode
            : host;
        if (targetNode.IsNone || !arena.IsAlive(targetNode))
        {
            return;
        }

        var animations = ResolveAnimationController(arena);
        if (animations is null)
        {
            return;
        }

        var computed = StyleResolver.GetComputedStyle(arena, targetNode);
        var targetOpacity = Math.Clamp(computed.Opacity, 0f, 1f);
        var startOpacity = MathF.Min(targetOpacity, 0.25f);
        var targetTranslateX = computed.TranslateX;
        var startTranslateX = targetTranslateX + (isBackNavigation ? -18f : 18f);

        animations.CancelTransitions(targetNode, AnimatableProperty.Opacity | AnimatableProperty.TranslateX);

        var startedOpacity = animations.StartTransition(
            arena,
            targetNode,
            AnimatableProperty.Opacity,
            from: startOpacity,
            to: targetOpacity,
            durationMs: durationMs,
            easing: CssEasing.MotionEaseOut);

        var startedTranslate = animations.StartTransition(
            arena,
            targetNode,
            AnimatableProperty.TranslateX,
            from: startTranslateX,
            to: targetTranslateX,
            durationMs: durationMs,
            easing: CssEasing.MotionEaseOut);

        if (startedOpacity || startedTranslate)
        {
            WowRouter.TryGetHostContext(arena)?.RequestFrame();
        }
    }

    private static AnimationController? ResolveAnimationController(NodeArena arena)
        => WowRouter.TryGetHostContext(arena)?.Animations ?? StyleResolver.GetAnimationController(arena);

    private static void NotifyHostFrame(NodeArena arena, NodeId host)
    {
        if (arena.IsAlive(host))
        {
            StyleResolver.ResolveTree(arena, host);
            arena.MarkDirty(host, DirtyFlags.Layout | DirtyFlags.Paint);
        }
        WowRouter.TryGetHostContext(arena)?.RequestFrame();
    }

    private void MountFallbackSlot(NodeArena arena, NodeId host)
    {
        if (FallbackSlot is null || !arena.IsAlive(host))
        {
            return;
        }

        var slotCtx = new ComponentMountContext(arena);
        FallbackSlot(ref slotCtx, host, NodeId.None, ref _fallbackDisposables);
    }

    private void TeardownCurrentChild(NodeArena arena)
    {
        _fallbackDisposables.Dispose();
        if (ActiveChild is not null)
        {
            var prev = ActiveChild;
            ActiveChild = null;
            if (!prev.RootNode.IsNone && arena.IsAlive(prev.RootNode))
            {
                ResolveAnimationController(arena)?.CancelAll(prev.RootNode);
                prev.Unmount(arena);
            }
            prev.Dispose();
        }

        // Remove any residual fallback nodes mounted directly under host
        if (!_hostNode.IsNone && arena.IsAlive(_hostNode))
        {
            var child = arena.GetTopology(_hostNode).FirstChild;
            while (!child.IsNone)
            {
                var next = arena.GetTopology(child).NextSibling;
                arena.DestroySubtree(child);
                child = next;
            }
        }

        _mountedRoute = null;
        _mountedSegmentParams = null;
        _mountedReloadVersion = -1;
    }
}
