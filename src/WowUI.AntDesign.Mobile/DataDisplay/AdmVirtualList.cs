using System.Collections.Specialized;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.AntDesign.Mobile;

internal static class AdmVirtualListStyle
{
    public static readonly ComponentStyleKey Key = ComponentStyleKey.Register("WowUI.AntDesign.Mobile.AdmVirtualList");

    public static ResolvedStyleSheet GenerateStyles(in AdmThemeToken token)
    {
        var css = new StyleSheetBuilder(Key.ScopeId);

        css.Rule(".adm-virtual-list")
           .FlexColumn()
           .Width(CssLength.Percent(100f))
           .Background(token.ColorBackground)
           .Color(token.ColorText);

        css.Rule(".adm-virtual-list-pull-head")
           .FlexRow()
           .JustifyCenter()
           .AlignCenter()
           .Width(CssLength.Percent(100f))
           .Color(token.ColorWeak)
           .FontSize(token.FontSizeMD);

        css.Rule(".adm-virtual-list-viewport")
           .FlexColumn()
           .Width(CssLength.Percent(100f));

        css.Rule(".adm-virtual-list-content")
           .FlexColumn()
           .Width(CssLength.Percent(100f));

        css.Rule(".adm-virtual-list-items")
           .FlexColumn()
           .Width(CssLength.Percent(100f));

        css.Rule(".adm-virtual-list-slot")
           .FlexColumn()
           .Width(CssLength.Percent(100f));

        css.Rule(".adm-virtual-list-footer")
           .FlexRow()
           .JustifyCenter()
           .AlignCenter()
           .Width(CssLength.Percent(100f))
           .Color(token.ColorWeak)
           .FontSize(token.FontSizeMD);

        return css.Build();
    }
}

/// <summary>
/// Non-generic style metadata for <see cref="AdmVirtualList{TItem}"/>.
/// </summary>
public static class AdmVirtualList
{
    /// <summary>Scoped style key shared across all <see cref="AdmVirtualList{TItem}"/> instances.</summary>
    public static ComponentStyleKey ComponentKey => AdmVirtualListStyle.Key;
}

/// <summary>
/// High-performance virtualized mobile feed list (<c>&lt;AdmVirtualList&lt;TItem&gt;&gt;</c>) keeping active
/// <see cref="NodeArena"/> occupancy <c>O(visible + overscan)</c> across 10,000+ items with slot container recycling,
/// fixed or variable item heights (prefix-sum array + binary search), built-in pull-to-refresh, and near-bottom
/// infinite pagination with re-entrancy protection.
/// </summary>
public sealed class AdmVirtualList<TItem> : WowComponent, IThemeableComponent, IAdmComponent
{
    private const float HeightEpsilon = 0.001f;
    private const float DefaultFooterHeightPx = 44f;

    private sealed class VirtualSlot
    {
        public int Index = -1;
        public float Height;
        public NodeId SlotNode = NodeId.None;
        public NodeId FallbackTextNode = NodeId.None;
        public WowComponent? Component;
    }

    private readonly Action<RoutedEvent> _scrollListener;
    private readonly Action<RoutedEvent> _rootBubbleScrollListener;
    private readonly ScrollBoundsChangedCallback _boundsChangedCallback;
    private readonly Action<RoutedEvent> _pointerDownListener;
    private readonly Action<RoutedEvent> _pointerMoveListener;
    private readonly Action<RoutedEvent> _pointerUpListener;
    private readonly Action<RoutedEvent> _pointerCancelListener;
    private readonly Action<RoutedEvent> _lostPointerCaptureListener;

    private readonly List<VirtualSlot> _activeSlots = new(24);
    private readonly List<VirtualSlot> _nextSlots = new(24);
    private readonly Stack<VirtualSlot> _recycleSlotsWithNodes = new(16);
    private readonly Stack<VirtualSlot> _emptySlotPool = new(16);

    private float[] _itemHeights = [];
    private double[] _prefixSums = [0.0];
    private int _indexedCount;
    private bool _heightsDirty = true;

    private IReadOnlyList<TItem>? _items;
    private INotifyCollectionChanged? _notifySource;
    private NotifyCollectionChangedEventHandler? _collectionChangedHandler;

    private float _itemHeight = 64f;
    private Func<int, TItem, float>? _itemHeightSelector;
    private int _overscanCount = 2;
    private Func<int, TItem, WowComponent>? _itemTemplate;
    private Action<NodeArena, NodeId, int, TItem>? _itemNodeTemplate;
    private float? _width;
    private float? _height;
    private float _fallbackViewportHeight = 640f;

    private bool _enablePullToRefresh;
    private float _pullRefreshThresholdPx = 60f;
    private AdmPullStatus _pullStatus = AdmPullStatus.Pulling;
    private float _pullDistance;
    private int _isRefreshing;
    private Task? _activeRefreshTask;
    private int _trackingPointerId = -1;
    private float _dragStartY;
    private bool _isPulling;
    private bool _hasPointerCapture;

    private bool _hasMore = true;
    private float _loadMoreThresholdPx = 160f;
    private int _isLoadingMore;
    private Task? _activeLoadMoreTask;
    private string? _loadingMoreText;
    private string? _noMoreText;
    private string? _emptyText;

    private NodeArena? _arena;
    private ReactiveScheduler? _scheduler;
    private AdmConfigContext? _resolvedConfig;
    private ResolvedTheme? _lastAppliedTheme;
    private StyleSheetCache? _lastStyleCache;

    private NodeId _pullHeadNode = NodeId.None;
    private NodeId _pullHeadTextNode = NodeId.None;
    private NodeId _scrollNode = NodeId.None;
    private NodeId _contentNode = NodeId.None;
    private NodeId _topSpacerNode = NodeId.None;
    private NodeId _itemsHostNode = NodeId.None;
    private NodeId _bottomSpacerNode = NodeId.None;
    private NodeId _footerNode = NodeId.None;
    private NodeId _footerTextNode = NodeId.None;
    private NodeId _topmostRootListenerNode = NodeId.None;

    private float _logicalScrollOffsetY;
    private bool _hasPendingProgrammaticScroll;
    private bool _hasMaterializedWindow;

    /// <summary>Creates a new <see cref="AdmVirtualList{TItem}"/>.</summary>
    public AdmVirtualList()
    {
        _scrollListener = HandleViewportScrollEvent;
        _rootBubbleScrollListener = HandleRootBubbleScrollEvent;
        _boundsChangedCallback = HandleScrollBoundsChanged;
        _pointerDownListener = HandlePointerDown;
        _pointerMoveListener = HandlePointerMove;
        _pointerUpListener = HandlePointerUp;
        _pointerCancelListener = HandlePointerCancel;
        _lostPointerCaptureListener = HandleLostPointerCapture;
    }

    /// <inheritdoc />
    public AdmConfigContext? Config { get; set; }

    /// <inheritdoc />
    public string? AriaLabel { get; set; }

    /// <inheritdoc />
    public string? AriaHelpText { get; set; }

    /// <inheritdoc />
    public SemanticsRole? AriaRole { get; set; }

    /// <inheritdoc />
    public bool AriaHidden { get; set; }

    /// <inheritdoc />
    public string? ClassName { get; set; }

    /// <inheritdoc />
    public AdmThemeTokenPatch TokenPatch { get; set; }

    /// <inheritdoc />
    public ComponentStyleKey EffectiveStyleKey => AdmVirtualListStyle.Key;

    /// <summary>Bound item collection (supports 10,000+ items with <c>O(visible)</c> live nodes).</summary>
    public IReadOnlyList<TItem>? Items
    {
        get => _items;
        set
        {
            if (ReferenceEquals(_items, value))
            {
                return;
            }

            DetachCollectionChanged();
            _items = value;
            AttachCollectionChangedIfSupported(value);
            _heightsDirty = true;

            if (IsMountedLive)
            {
                RefreshWindow(forceRebindAll: true, checkLoadMore: false);
            }
        }
    }

    /// <summary>Fixed logical pixel height per row when <see cref="ItemHeightSelector"/> is <see langword="null"/> (default <c>64</c>).</summary>
    public float ItemHeight
    {
        get => _itemHeight;
        set
        {
            var sanitized = float.IsFinite(value) && value > 0f ? value : 64f;
            if (MathF.Abs(_itemHeight - sanitized) <= HeightEpsilon)
            {
                return;
            }

            _itemHeight = sanitized;
            _heightsDirty = true;
            if (IsMountedLive)
            {
                RefreshWindow(forceRebindAll: false, checkLoadMore: false);
            }
        }
    }

    /// <summary>
    /// Optional variable row-height callback <c>(index, item) =&gt; heightPx</c>.
    /// When set, <see cref="AdmVirtualList{TItem}"/> maintains an internal prefix-sum array and locates visible start/end indices via <c>O(log N)</c> binary search.
    /// </summary>
    public Func<int, TItem, float>? ItemHeightSelector
    {
        get => _itemHeightSelector;
        set
        {
            if (ReferenceEquals(_itemHeightSelector, value))
            {
                return;
            }

            _itemHeightSelector = value;
            _heightsDirty = true;
            if (IsMountedLive)
            {
                RefreshWindow(forceRebindAll: false, checkLoadMore: false);
            }
        }
    }

    /// <summary>Extra buffer slots realized above and below the visible viewport to prevent blank flashes during fast flings (default <c>2</c>).</summary>
    public int OverscanCount
    {
        get => _overscanCount;
        set
        {
            var clamped = Math.Max(0, value);
            if (_overscanCount == clamped)
            {
                return;
            }

            _overscanCount = clamped;
            if (IsMountedLive)
            {
                RefreshWindow(forceRebindAll: false, checkLoadMore: false);
            }
        }
    }

    /// <summary>Component factory <c>(index, item) =&gt; WowComponent</c> mounted only for slots inside the active virtual window.</summary>
    public Func<int, TItem, WowComponent>? ItemTemplate
    {
        get => _itemTemplate;
        set
        {
            _itemTemplate = value;
            if (IsMountedLive)
            {
                RefreshWindow(forceRebindAll: true, checkLoadMore: false);
            }
        }
    }

    /// <summary>
    /// Lightweight zero-component-overhead slot renderer <c>(arena, slotNode, index, item)</c> populating a pooled
    /// <paramref name="value"/> slot container directly when <see cref="ItemTemplate"/> is not used.
    /// </summary>
    public Action<NodeArena, NodeId, int, TItem>? ItemRenderer
    {
        get => _itemNodeTemplate;
        set
        {
            _itemNodeTemplate = value;
            if (IsMountedLive)
            {
                RefreshWindow(forceRebindAll: true, checkLoadMore: false);
            }
        }
    }

    /// <summary>Optional explicit width in logical pixels (defaults to <c>100%</c>).</summary>
    public float? Width
    {
        get => _width;
        set
        {
            _width = value;
            if (IsMountedLive)
            {
                ApplyRootDimensions();
            }
        }
    }

    /// <summary>Optional explicit viewport height in logical pixels (when unset, grows via Flexbox <c>flex-grow: 1</c>).</summary>
    public float? Height
    {
        get => _height;
        set
        {
            _height = value;
            if (IsMountedLive)
            {
                ApplyRootDimensions();
                RefreshWindow(forceRebindAll: false, checkLoadMore: false);
            }
        }
    }

    /// <summary>Fallback viewport height used prior to the first layout pass when <see cref="Height"/> is not explicitly specified (default <c>640</c>).</summary>
    public float FallbackViewportHeight
    {
        get => _fallbackViewportHeight;
        set => _fallbackViewportHeight = float.IsFinite(value) && value > 0f ? value : 640f;
    }

    /// <summary>Enables top pull-to-refresh gesture handling and refresh header presentation.</summary>
    public bool EnablePullToRefresh
    {
        get => _enablePullToRefresh;
        set
        {
            _enablePullToRefresh = value;
            if (!value && IsMountedLive)
            {
                ResetPullTracking(releaseCapture: true, snapBack: true);
            }
        }
    }

    /// <summary>Downward pull threshold in logical pixels required to trigger <see cref="OnRefreshAsync"/> on release (default <c>60</c>).</summary>
    public float PullRefreshThresholdPx
    {
        get => _pullRefreshThresholdPx;
        set => _pullRefreshThresholdPx = float.IsFinite(value) && value > 0f ? value : 60f;
    }

    /// <summary>Async callback invoked when pull-to-refresh triggers.</summary>
    public Func<CancellationToken, Task>? OnRefreshAsync { get; set; }

    /// <summary>Current pull-to-refresh state.</summary>
    public AdmPullStatus PullStatus => _pullStatus;

    /// <summary>Current downward pull distance in logical pixels.</summary>
    public float PullDistance => _pullDistance;

    /// <summary>True while <see cref="OnRefreshAsync"/> is executing.</summary>
    public bool IsRefreshing => Volatile.Read(ref _isRefreshing) != 0;

    /// <summary>Currently active refresh task, if any.</summary>
    public Task? ActiveRefreshTask => _activeRefreshTask;

    /// <summary>Optional custom pull header text while pulling below threshold.</summary>
    public string? PullingText { get; set; }

    /// <summary>Optional custom pull header text once pulled past threshold.</summary>
    public string? CanReleaseText { get; set; }

    /// <summary>Optional custom pull header text while refreshing.</summary>
    public string? RefreshingText { get; set; }

    /// <summary>Optional custom pull header text after refresh completes.</summary>
    public string? RefreshCompleteText { get; set; }

    /// <summary>True when additional pages remain available for bottom infinite loading (default <see langword="true"/>).</summary>
    public bool HasMore
    {
        get => _hasMore;
        set
        {
            if (_hasMore == value)
            {
                return;
            }

            _hasMore = value;
            if (IsMountedLive)
            {
                UpdateFooterVisual();
            }
        }
    }

    /// <summary>Distance in logical pixels from the bottom edge within which <see cref="OnLoadMoreAsync"/> automatically triggers (default <c>160</c>).</summary>
    public float LoadMoreThresholdPx
    {
        get => _loadMoreThresholdPx;
        set => _loadMoreThresholdPx = float.IsFinite(value) && value >= 0f ? value : 160f;
    }

    /// <summary>Async pagination callback invoked once when scrolling within <see cref="LoadMoreThresholdPx"/> of the bottom.</summary>
    public Func<CancellationToken, Task>? OnLoadMoreAsync { get; set; }

    /// <summary>True while <see cref="OnLoadMoreAsync"/> is actively executing (re-entrancy guard active).</summary>
    public bool IsLoadingMore => Volatile.Read(ref _isLoadingMore) != 0;

    /// <summary>Currently active load-more task, if any.</summary>
    public Task? ActiveLoadMoreTask => _activeLoadMoreTask;

    /// <summary>Custom footer status text shown while loading more items.</summary>
    public string? LoadingMoreText
    {
        get => _loadingMoreText;
        set
        {
            _loadingMoreText = value;
            if (IsMountedLive)
            {
                UpdateFooterVisual();
            }
        }
    }

    /// <summary>Custom footer status text shown when <see cref="HasMore"/> is <see langword="false"/> and items exist.</summary>
    public string? NoMoreText
    {
        get => _noMoreText;
        set
        {
            _noMoreText = value;
            if (IsMountedLive)
            {
                UpdateFooterVisual();
            }
        }
    }

    /// <summary>Custom empty-state status text shown when <see cref="Items"/> is empty.</summary>
    public string? EmptyText
    {
        get => _emptyText;
        set
        {
            _emptyText = value;
            if (IsMountedLive)
            {
                UpdateFooterVisual();
            }
        }
    }

    /// <summary>Zero-based index of the first item intersecting the visible viewport (<c>-1</c> when empty).</summary>
    public int FirstVisibleIndex { get; private set; } = -1;

    /// <summary>Zero-based index of the last item intersecting the visible viewport (<c>-1</c> when empty).</summary>
    public int LastVisibleIndex { get; private set; } = -1;

    /// <summary>Zero-based index of the first realized slot including <see cref="OverscanCount"/> (<c>-1</c> when empty).</summary>
    public int FirstRealizedIndex { get; private set; } = -1;

    /// <summary>Zero-based index of the last realized slot including <see cref="OverscanCount"/> (<c>-1</c> when empty).</summary>
    public int LastRealizedIndex { get; private set; } = -1;

    /// <summary>Number of item slots currently realized in <see cref="NodeArena"/> (<c>O(visible + overscan)</c>).</summary>
    public int RealizedSlotCount => _activeSlots.Count;

    /// <summary>Cumulative number of slot wrapper nodes recycled from outgoing indices into incoming indices during scrolling.</summary>
    public long RecycledSlotCount { get; private set; }

    /// <summary>Total number of items currently in <see cref="Items"/>.</summary>
    public int ItemCount => _items?.Count ?? 0;

    /// <summary>Total logical pixel height across all items in <see cref="Items"/>.</summary>
    public float TotalContentHeight
    {
        get
        {
            var count = ItemCount;
            if (count <= 0)
            {
                return 0f;
            }

            EnsureHeightsIndexed(count);
            return _itemHeightSelector is not null
                ? (float)_prefixSums[count]
                : count * _itemHeight;
        }
    }

    /// <summary>Current vertical scroll offset in logical pixels.</summary>
    public float ScrollOffsetY => _logicalScrollOffsetY;

    /// <summary>Inner scrollable <see cref="ElementTag.ScrollView"/> node.</summary>
    public NodeId ScrollContainerNode => _scrollNode;

    /// <summary>Footer status bar text currently displayed (<see cref="EmptyText"/>, <see cref="LoadingMoreText"/>, or <see cref="NoMoreText"/>).</summary>
    public string CurrentFooterText => ResolveFooterText(out _);

    /// <summary>Pull-to-refresh header text for the current <see cref="PullStatus"/>.</summary>
    public string CurrentPullStatusText => ResolvePullStatusText();

    private bool IsMountedLive => _arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode);

    /// <summary>Assigns a component-based item template <c>(index, item) =&gt; WowComponent</c>.</summary>
    public AdmVirtualList<TItem> SetItemTemplate(Func<int, TItem, WowComponent> itemTemplate)
    {
        ArgumentNullException.ThrowIfNull(itemTemplate);
        ItemTemplate = itemTemplate;
        return this;
    }

    /// <summary>Assigns a direct arena-node slot template <c>(arena, slotNode, index, item)</c>.</summary>
    public AdmVirtualList<TItem> SetItemTemplate(Action<NodeArena, NodeId, int, TItem> itemNodeBinder)
    {
        ArgumentNullException.ThrowIfNull(itemNodeBinder);
        ItemRenderer = itemNodeBinder;
        return this;
    }

    /// <summary>Returns the top Y offset (in scroll-content logical pixels) of the item at <paramref name="index"/>.</summary>
    public float GetItemOffset(int index)
    {
        var count = ItemCount;
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);

        EnsureHeightsIndexed(count);
        return _itemHeightSelector is not null
            ? (float)_prefixSums[index]
            : index * _itemHeight;
    }

    /// <summary>Returns the logical pixel height of the item at <paramref name="index"/>.</summary>
    public float GetItemHeight(int index)
    {
        var count = ItemCount;
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);

        EnsureHeightsIndexed(count);
        return _itemHeightSelector is not null
            ? _itemHeights[index]
            : _itemHeight;
    }

    /// <summary>Looks up the live slot wrapper <see cref="NodeId"/> for <paramref name="index"/> when it is currently realized.</summary>
    public bool TryGetRealizedSlotNode(int index, out NodeId slotNode)
    {
        if (index < FirstRealizedIndex || index > LastRealizedIndex)
        {
            slotNode = NodeId.None;
            return false;
        }

        var local = index - FirstRealizedIndex;
        if ((uint)local < (uint)_activeSlots.Count)
        {
            slotNode = _activeSlots[local].SlotNode;
            return !slotNode.IsNone;
        }

        slotNode = NodeId.None;
        return false;
    }

    /// <summary>
    /// Programmatically scrolls the viewport to position <paramref name="index"/> according to <paramref name="alignment"/>
    /// (default <see cref="ScrollAlignment.Start"/>), immediately sliding the realized virtual window and checking bottom pagination.
    /// </summary>
    public void ScrollToIndex(int index, ScrollAlignment alignment = ScrollAlignment.Start)
    {
        var count = ItemCount;
        if (count <= 0)
        {
            ScrollToOffset(0f);
            return;
        }

        var clampedIndex = Math.Clamp(index, 0, count - 1);
        var itemTop = GetItemOffset(clampedIndex);
        var itemH = GetItemHeight(clampedIndex);
        var viewportH = ResolveViewportHeight();

        float desiredY;
        switch (alignment)
        {
            case ScrollAlignment.Center:
                desiredY = itemTop + ((itemH - viewportH) * 0.5f);
                break;
            case ScrollAlignment.End:
                desiredY = itemTop + itemH - viewportH;
                break;
            case ScrollAlignment.Nearest:
                if (itemTop >= _logicalScrollOffsetY && itemTop + itemH <= _logicalScrollOffsetY + viewportH)
                {
                    desiredY = _logicalScrollOffsetY;
                }
                else if (itemTop < _logicalScrollOffsetY)
                {
                    desiredY = itemTop;
                }
                else
                {
                    desiredY = itemTop + itemH - viewportH;
                }
                break;
            default:
                desiredY = itemTop;
                break;
        }

        ScrollToOffset(desiredY);
    }

    /// <summary>Programmatically scrolls to <paramref name="scrollOffsetY"/> (clamped to valid content bounds) and updates the virtual window.</summary>
    public void ScrollToOffset(float scrollOffsetY)
    {
        var sanitized = float.IsFinite(scrollOffsetY) ? MathF.Max(0f, scrollOffsetY) : 0f;
        var maxScrollY = ComputeLogicalMaxScrollY();
        var targetY = Math.Clamp(sanitized, 0f, maxScrollY);
        _logicalScrollOffsetY = targetY;

        if (_arena is { } arena && !_scrollNode.IsNone && arena.IsAlive(_scrollNode))
        {
            _ = LayoutStyleTable.SetScrollOffset(arena, _scrollNode, 0f, targetY);
            var actual = LayoutStyleTable.GetScrollState(arena, _scrollNode);
            _hasPendingProgrammaticScroll = !actual.HasComputedBounds || MathF.Abs(actual.ScrollOffsetY - targetY) > 0.5f;
        }
        else
        {
            _hasPendingProgrammaticScroll = true;
        }

        if (IsMountedLive)
        {
            RefreshWindow(forceRebindAll: false, checkLoadMore: true);
        }
    }

    /// <summary>Programmatically advances the vertical scroll offset by <paramref name="deltaY"/> logical pixels.</summary>
    public void ScrollBy(float deltaY)
    {
        if (!float.IsFinite(deltaY) || MathF.Abs(deltaY) <= HeightEpsilon)
        {
            return;
        }

        ScrollToOffset(_logicalScrollOffsetY + deltaY);
    }

    /// <summary>
    /// Re-indexes item heights (for in-place list mutations or dynamic height changes) and reconciles the visible virtual window.
    /// </summary>
    public void RefreshItems()
    {
        _heightsDirty = true;
        if (IsMountedLive)
        {
            RefreshWindow(forceRebindAll: true, checkLoadMore: false);
        }
    }

    /// <summary>Synchronizes <see cref="ScrollOffsetY"/> and the visible window with <see cref="LayoutStyleTable"/>'s live scroll state.</summary>
    public void SyncViewport()
    {
        if (_arena is not { } arena || _scrollNode.IsNone || !arena.IsAlive(_scrollNode))
        {
            return;
        }

        var state = LayoutStyleTable.GetScrollState(arena, _scrollNode);
        if (_hasPendingProgrammaticScroll && state.HasComputedBounds)
        {
            var maxScroll = ComputeLogicalMaxScrollY();
            var target = Math.Clamp(_logicalScrollOffsetY, 0f, maxScroll);
            _ = LayoutStyleTable.SetScrollOffset(arena, _scrollNode, 0f, target);
            state = LayoutStyleTable.GetScrollState(arena, _scrollNode);
            if (MathF.Abs(state.ScrollOffsetY - target) <= 0.5f)
            {
                _hasPendingProgrammaticScroll = false;
            }
        }
        else if (!_hasPendingProgrammaticScroll && state.HasComputedBounds)
        {
            _logicalScrollOffsetY = state.ScrollOffsetY;
        }

        RefreshWindow(forceRebindAll: false, checkLoadMore: false);
    }

    /// <summary>Simulates or updates a top pull-to-refresh drag offset in logical pixels when <see cref="EnablePullToRefresh"/> is enabled.</summary>
    public void PullBy(float distance)
    {
        if (!_enablePullToRefresh || IsRefreshing || _logicalScrollOffsetY > 0.5f)
        {
            return;
        }

        var clamped = float.IsFinite(distance) ? MathF.Max(0f, distance) : 0f;
        var prevStatus = _pullStatus;
        _pullDistance = clamped;
        _pullStatus = clamped >= MathF.Max(1f, _pullRefreshThresholdPx)
            ? AdmPullStatus.CanRelease
            : AdmPullStatus.Pulling;

        if (prevStatus != AdmPullStatus.CanRelease && _pullStatus == AdmPullStatus.CanRelease && _arena is not null)
        {
            _ = MobileHapticsAmbient.Trigger(_arena, MobileHapticFeedbackKind.MediumImpact);
        }

        UpdatePullHeaderVisual();
    }

    /// <summary>Releases an active pull-to-refresh gesture, executing <see cref="TriggerRefreshAsync"/> if pulled past <see cref="PullRefreshThresholdPx"/>.</summary>
    public Task ReleasePullAsync()
    {
        if (!_enablePullToRefresh || IsRefreshing)
        {
            return _activeRefreshTask ?? Task.CompletedTask;
        }

        if (_pullStatus == AdmPullStatus.CanRelease)
        {
            return TriggerRefreshAsync();
        }

        _pullDistance = 0f;
        _pullStatus = AdmPullStatus.Pulling;
        UpdatePullHeaderVisual();
        return Task.CompletedTask;
    }

    /// <summary>Executes <see cref="OnRefreshAsync"/> with re-entrancy protection and unmount cancellation safety.</summary>
    public Task TriggerRefreshAsync()
    {
        if (!_enablePullToRefresh)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _isRefreshing, 1, 0) != 0)
        {
            return _activeRefreshTask ?? Task.CompletedTask;
        }

        var task = RunRefreshCoreAsync();
        _activeRefreshTask = task;
        return task;
    }

    /// <summary>Executes <see cref="OnLoadMoreAsync"/> once with atomic re-entrancy protection (<c>_isLoadingMore</c>) and unmount cancellation safety.</summary>
    public Task TriggerLoadMoreAsync()
    {
        if (!_hasMore || OnLoadMoreAsync is null)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _isLoadingMore, 1, 0) != 0)
        {
            return _activeLoadMoreTask ?? Task.CompletedTask;
        }

        var task = RunLoadMoreCoreAsync();
        _activeLoadMoreTask = task;
        return task;
    }

    /// <inheritdoc />
    public void ApplyTheme(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cache);

        _lastAppliedTheme = theme;
        _lastStyleCache = cache;

        var cfg = ResolveConfig(arena);
        var patch = TokenPatch.HasAnyOverride ? TokenPatch : cfg.TokenPatch;
        var alias = theme.Alias;
        var token = AdmThemeToken.FromAlias(in alias, in patch);
        var patchHash = patch.HasAnyOverride ? patch.GetHash() : 0u;

        var handle = cache.GetOrCreate(in theme, AdmVirtualListStyle.Key, in token, patchHash, AdmVirtualListStyle.GenerateStyles);
        if (cache.TryGetSheet(handle, out var sheet) && sheet is not null)
        {
            StyleResolver.RegisterScopedStyleSheet(arena, sheet);
        }

        for (var i = 0; i < _activeSlots.Count; i++)
        {
            if (_activeSlots[i].Component is { } child)
            {
                ApplyThemeToChildComponent(child, arena, in theme, cache);
            }
        }

        if (!RootNode.IsNone && arena.IsAlive(RootNode))
        {
            StyleResolver.ResolveTree(arena, RootNode);
        }
    }

    /// <inheritdoc />
    public override void OnParametersUpdated()
    {
        base.OnParametersUpdated();
        if (IsMountedLive)
        {
            ApplyRootDimensions();
            _heightsDirty = true;
            RefreshWindow(forceRebindAll: true, checkLoadMore: false);
        }
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        var arena = ctx.Arena;
        _arena = arena;
        _scheduler = ReactiveScheduler.Current;
        _resolvedConfig = AdmConfigContext.Resolve(Config, arena);
        var scopeId = AdmVirtualListStyle.Key.ScopeId;

        var root = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list", scopeId, "adm-virtual-list");
        if (!string.IsNullOrWhiteSpace(ClassName))
        {
            AddSpaceSeparatedClasses(arena, root, ClassName!);
        }

        _pullHeadNode = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list-pull-head", scopeId, "adm-virtual-list-pull-head");
        ref var pullSpec = ref arena.GetLayoutSpec(_pullHeadNode);
        pullSpec.IsFlexRow = true;
        pullSpec.JustifyContent = (byte)JustifyContent.Center;
        pullSpec.AlignItems = (byte)AlignItems.Center;
        pullSpec.HasExplicitHeight = true;
        pullSpec.Height = 0f;
        pullSpec.FlexShrink = 0f;
        LayoutStyleTable.Edit(arena, _pullHeadNode).SetOverflow(OverflowMode.Hidden);
        ctx.AttachChild(root, _pullHeadNode);

        _pullHeadTextNode = ctx.CreateText(_pullHeadNode, string.Empty, "adm-virtual-list-pull-text");
        StyleResolver.SetNodeScope(arena, _pullHeadTextNode, scopeId);

        _scrollNode = CreateScopedElement(ref ctx, ElementTag.ScrollView, "adm-virtual-list-viewport", scopeId, "adm-virtual-list-viewport");
        ref var scrollSpec = ref arena.GetLayoutSpec(_scrollNode);
        scrollSpec.IsFlexRow = false;
        scrollSpec.FlexGrow = 1f;
        scrollSpec.FlexShrink = 1f;
        scrollSpec.MinHeight = 0f;
        scrollSpec.AlignItems = (byte)AlignItems.Stretch;
        ref var scrollExt = ref LayoutStyleTable.Edit(arena, _scrollNode);
        scrollExt.SetOverflow(OverflowMode.Hidden, OverflowMode.Scroll);
        scrollExt.Width = LayoutLength.Percent(100f);
        ctx.AttachChild(root, _scrollNode);

        _contentNode = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list-content", scopeId, "adm-virtual-list-content");
        ref var contentSpec = ref arena.GetLayoutSpec(_contentNode);
        contentSpec.IsFlexRow = false;
        contentSpec.FlexShrink = 0f;
        contentSpec.AlignItems = (byte)AlignItems.Stretch;
        LayoutStyleTable.Edit(arena, _contentNode).Width = LayoutLength.Percent(100f);
        ctx.AttachChild(_scrollNode, _contentNode);

        _topSpacerNode = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list-top-spacer", scopeId, null);
        ref var topSpec = ref arena.GetLayoutSpec(_topSpacerNode);
        topSpec.HasExplicitHeight = true;
        topSpec.Height = 0f;
        topSpec.FlexShrink = 0f;
        ctx.AttachChild(_contentNode, _topSpacerNode);

        _itemsHostNode = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list-items", scopeId, "adm-virtual-list-items");
        ref var itemsSpec = ref arena.GetLayoutSpec(_itemsHostNode);
        itemsSpec.IsFlexRow = false;
        itemsSpec.FlexShrink = 0f;
        itemsSpec.AlignItems = (byte)AlignItems.Stretch;
        LayoutStyleTable.Edit(arena, _itemsHostNode).Width = LayoutLength.Percent(100f);
        ctx.AttachChild(_contentNode, _itemsHostNode);

        _bottomSpacerNode = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list-bottom-spacer", scopeId, null);
        ref var bottomSpec = ref arena.GetLayoutSpec(_bottomSpacerNode);
        bottomSpec.HasExplicitHeight = true;
        bottomSpec.Height = 0f;
        bottomSpec.FlexShrink = 0f;
        ctx.AttachChild(_contentNode, _bottomSpacerNode);

        _footerNode = CreateScopedElement(ref ctx, ElementTag.Div, "adm-virtual-list-footer", scopeId, "adm-virtual-list-footer");
        ref var footerSpec = ref arena.GetLayoutSpec(_footerNode);
        footerSpec.IsFlexRow = true;
        footerSpec.JustifyContent = (byte)JustifyContent.Center;
        footerSpec.AlignItems = (byte)AlignItems.Center;
        footerSpec.HasExplicitHeight = true;
        footerSpec.Height = 0f;
        footerSpec.FlexShrink = 0f;
        LayoutStyleTable.Edit(arena, _footerNode).SetOverflow(OverflowMode.Hidden);
        ctx.AttachChild(_contentNode, _footerNode);

        _footerTextNode = ctx.CreateText(_footerNode, string.Empty, "adm-virtual-list-footer-text");
        StyleResolver.SetNodeScope(arena, _footerTextNode, scopeId);

        arena.AddEventListener(_scrollNode, EventKind.Scroll, _scrollListener);
        arena.AddEventListener(root, EventKind.PointerDown, _pointerDownListener);
        arena.AddEventListener(root, EventKind.PointerMove, _pointerMoveListener);
        arena.AddEventListener(root, EventKind.PointerUp, _pointerUpListener);
        arena.AddEventListener(root, EventKind.PointerCancel, _pointerCancelListener);
        arena.AddEventListener(root, EventKind.LostPointerCapture, _lostPointerCaptureListener);
        LayoutStyleTable.AddScrollBoundsListener(arena, _scrollNode, _boundsChangedCallback);

        return root;
    }

    /// <inheritdoc />
    protected override void OnMounted()
    {
        base.OnMounted();
        if (_arena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }

        ApplyRootDimensions();
        ApplyAccessibilityMetadata(arena);

        // Attach a bubble-phase listener at the topmost tree root so touch scroll updates executed by
        // WowUIMobileSession.OnRootTouchScroll (registered earlier on Context.Root) immediately slide the window.
        var topRoot = FindTopmostRoot(arena, RootNode);
        if (!topRoot.IsNone && topRoot != _scrollNode)
        {
            _topmostRootListenerNode = topRoot;
            arena.AddEventListener(topRoot, EventKind.Scroll, _rootBubbleScrollListener);
        }

        var cfg = ResolveConfig(arena);
        var theme = cfg.ThemeSignal.Peek();
        ApplyTheme(arena, in theme, cfg.StyleCache);

        if (_logicalScrollOffsetY > 0f && arena.IsAlive(_scrollNode))
        {
            _ = LayoutStyleTable.SetScrollOffset(arena, _scrollNode, 0f, _logicalScrollOffsetY);
        }

        RefreshWindow(forceRebindAll: true, checkLoadMore: false);
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        ResetPullTracking(releaseCapture: true, snapBack: false);
        DetachCollectionChanged();

        var arena = _arena;
        if (arena is not null)
        {
            if (!_scrollNode.IsNone)
            {
                LayoutStyleTable.RemoveScrollBoundsListener(arena, _scrollNode, _boundsChangedCallback);
                if (arena.IsAlive(_scrollNode))
                {
                    arena.RemoveEventListener(_scrollNode, EventKind.Scroll, _scrollListener);
                }
            }

            if (!_topmostRootListenerNode.IsNone && arena.IsAlive(_topmostRootListenerNode))
            {
                arena.RemoveEventListener(_topmostRootListenerNode, EventKind.Scroll, _rootBubbleScrollListener);
            }

            if (!RootNode.IsNone && arena.IsAlive(RootNode))
            {
                arena.RemoveEventListener(RootNode, EventKind.PointerDown, _pointerDownListener);
                arena.RemoveEventListener(RootNode, EventKind.PointerMove, _pointerMoveListener);
                arena.RemoveEventListener(RootNode, EventKind.PointerUp, _pointerUpListener);
                arena.RemoveEventListener(RootNode, EventKind.PointerCancel, _pointerCancelListener);
                arena.RemoveEventListener(RootNode, EventKind.LostPointerCapture, _lostPointerCaptureListener);
            }

            ReleaseAllSlots(arena, destroyNodes: true);
        }

        _topmostRootListenerNode = NodeId.None;
        _pullHeadNode = NodeId.None;
        _pullHeadTextNode = NodeId.None;
        _scrollNode = NodeId.None;
        _contentNode = NodeId.None;
        _topSpacerNode = NodeId.None;
        _itemsHostNode = NodeId.None;
        _bottomSpacerNode = NodeId.None;
        _footerNode = NodeId.None;
        _footerTextNode = NodeId.None;
        _arena = null;
        _scheduler = null;
        _resolvedConfig = null;
        _lastAppliedTheme = null;
        _lastStyleCache = null;
        _hasMaterializedWindow = false;
        FirstVisibleIndex = -1;
        LastVisibleIndex = -1;
        FirstRealizedIndex = -1;
        LastRealizedIndex = -1;
        Volatile.Write(ref _isLoadingMore, 0);
        Volatile.Write(ref _isRefreshing, 0);

        base.OnUnmounting();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DetachCollectionChanged();
            _activeSlots.Clear();
            _nextSlots.Clear();
            _recycleSlotsWithNodes.Clear();
            _emptySlotPool.Clear();
        }
        base.Dispose(disposing);
    }

    private async Task RunRefreshCoreAsync()
    {
        var ct = UnmountToken;
        _pullStatus = AdmPullStatus.Refreshing;
        _pullDistance = MathF.Max(44f, _pullRefreshThresholdPx * 0.75f);
        MarshalUiUpdate(UpdatePullHeaderVisual);

        try
        {
            if (OnRefreshAsync is not null)
            {
                await OnRefreshAsync(ct);
            }

            if (!ct.IsCancellationRequested)
            {
                _pullStatus = AdmPullStatus.Complete;
                if (_arena is not null)
                {
                    _ = MobileHapticsAmbient.Trigger(_arena, MobileHapticFeedbackKind.Success);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
            if (!ct.IsCancellationRequested)
            {
                _pullStatus = AdmPullStatus.Pulling;
            }
            throw;
        }
        finally
        {
            Volatile.Write(ref _isRefreshing, 0);
            if (!ct.IsCancellationRequested)
            {
                _pullDistance = 0f;
                _heightsDirty = true;
                MarshalUiUpdate(() =>
                {
                    UpdatePullHeaderVisual();
                    RefreshWindow(forceRebindAll: true, checkLoadMore: false);
                });
            }
        }
    }

    private async Task RunLoadMoreCoreAsync()
    {
        var ct = UnmountToken;
        MarshalUiUpdate(UpdateFooterVisual);

        try
        {
            var handler = OnLoadMoreAsync;
            if (handler is not null)
            {
                await handler(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _isLoadingMore, 0);
            if (!ct.IsCancellationRequested)
            {
                _heightsDirty = true;
                MarshalUiUpdate(() => RefreshWindow(forceRebindAll: false, checkLoadMore: false));
            }
        }
    }

    private void MarshalUiUpdate(Action update)
    {
        var scheduler = _scheduler;
        if (scheduler is null || scheduler.CheckAccess())
        {
            if (IsMountedLive)
            {
                update();
            }
            return;
        }

        scheduler.PostToFrame(() =>
        {
            if (IsMountedLive)
            {
                update();
            }
        });
    }

    private void RefreshWindow(bool forceRebindAll, bool checkLoadMore)
    {
        if (_arena is not { } arena || _scrollNode.IsNone || !arena.IsAlive(_scrollNode) || !arena.IsAlive(_itemsHostNode))
        {
            return;
        }

        var items = _items;
        var count = items?.Count ?? 0;
        EnsureHeightsIndexed(count);

        UpdateFooterVisual();

        var viewportH = ResolveViewportHeight();
        var totalH = count <= 0
            ? 0f
            : (_itemHeightSelector is not null ? (float)_prefixSums[count] : count * _itemHeight);
        var footerH = arena.GetLayoutSpec(_footerNode).Height;
        var maxScrollY = MathF.Max(0f, totalH + footerH - viewportH);

        var effectiveScrollY = Math.Clamp(_logicalScrollOffsetY, 0f, maxScrollY);
        _logicalScrollOffsetY = effectiveScrollY;

        if (!_hasPendingProgrammaticScroll)
        {
            var state = LayoutStyleTable.GetScrollState(arena, _scrollNode);
            if (state.HasComputedBounds && state.ScrollOffsetY > maxScrollY + HeightEpsilon)
            {
                _ = LayoutStyleTable.SetScrollOffset(arena, _scrollNode, 0f, effectiveScrollY);
            }
        }

        if (count <= 0)
        {
            FirstVisibleIndex = -1;
            LastVisibleIndex = -1;
            FirstRealizedIndex = -1;
            LastRealizedIndex = -1;
            SetSpacerHeight(arena, _topSpacerNode, 0f);
            SetSpacerHeight(arena, _bottomSpacerNode, 0f);
            if (_activeSlots.Count > 0)
            {
                ReleaseAllSlots(arena, destroyNodes: true);
            }
            _hasMaterializedWindow = true;
            return;
        }

        int firstVis;
        int lastVis;
        if (_itemHeightSelector is not null)
        {
            firstVis = FindFirstIndexPastOffset(effectiveScrollY, count);
            lastVis = FindLastIndexBeforeOffset(effectiveScrollY + Math.Max(1.0, viewportH), firstVis, count);
        }
        else
        {
            var itemH = _itemHeight;
            firstVis = Math.Clamp((int)MathF.Floor(effectiveScrollY / itemH), 0, count - 1);
            var bottomEdge = effectiveScrollY + MathF.Max(1f, viewportH);
            lastVis = Math.Clamp((int)MathF.Ceiling(bottomEdge / itemH) - 1, firstVis, count - 1);
        }

        var nextRealizedStart = Math.Max(0, firstVis - _overscanCount);
        var nextRealizedEnd = Math.Min(count - 1, lastVis + _overscanCount);

        FirstVisibleIndex = firstVis;
        LastVisibleIndex = lastVis;

        var topSpacerH = _itemHeightSelector is not null
            ? (float)_prefixSums[nextRealizedStart]
            : nextRealizedStart * _itemHeight;
        var bottomSpacerH = _itemHeightSelector is not null
            ? MathF.Max(0f, (float)(_prefixSums[count] - _prefixSums[nextRealizedEnd + 1]))
            : MathF.Max(0f, (count - 1 - nextRealizedEnd) * _itemHeight);

        SetSpacerHeight(arena, _topSpacerNode, topSpacerH);
        SetSpacerHeight(arena, _bottomSpacerNode, bottomSpacerH);

        if (_hasMaterializedWindow
            && !forceRebindAll
            && nextRealizedStart == FirstRealizedIndex
            && nextRealizedEnd == LastRealizedIndex
            && _activeSlots.Count == (nextRealizedEnd - nextRealizedStart + 1))
        {
            // Fast path: visible indices updated, realized slot window unchanged -> zero node allocations or mutations.
            for (var i = 0; i < _activeSlots.Count; i++)
            {
                var slot = _activeSlots[i];
                var expectedH = _itemHeightSelector is not null ? _itemHeights[slot.Index] : _itemHeight;
                if (MathF.Abs(slot.Height - expectedH) > HeightEpsilon)
                {
                    slot.Height = expectedH;
                    SetSpacerHeight(arena, slot.SlotNode, expectedH);
                }
            }

            if (checkLoadMore)
            {
                TryTriggerLoadMoreIfNearBottom(effectiveScrollY, viewportH, totalH);
            }
            return;
        }

        ReconcileRealizedSlots(arena, items!, nextRealizedStart, nextRealizedEnd, forceRebindAll);
        FirstRealizedIndex = nextRealizedStart;
        LastRealizedIndex = nextRealizedEnd;
        _hasMaterializedWindow = true;

        if (checkLoadMore)
        {
            TryTriggerLoadMoreIfNearBottom(effectiveScrollY, viewportH, totalH);
        }
    }

    private void ReconcileRealizedSlots(
        NodeArena arena,
        IReadOnlyList<TItem> items,
        int nextStart,
        int nextEnd,
        bool forceRebindAll)
    {
        var prevStart = FirstRealizedIndex;
        var prevCount = _activeSlots.Count;

        // 1. Move outgoing (or force-rebound) active slots into _recycleSlotsWithNodes so their SlotNode can be reused in O(1).
        for (var i = 0; i < prevCount; i++)
        {
            var slot = _activeSlots[i];
            if (forceRebindAll || slot.Index < nextStart || slot.Index > nextEnd)
            {
                ClearSlotContentForReuse(arena, slot);
                _recycleSlotsWithNodes.Push(slot);
            }
        }

        // 2. Build _nextSlots in exact [nextStart .. nextEnd] index order, preserving surviving slots and recycling pooled nodes.
        _nextSlots.Clear();
        var realizedLen = nextEnd - nextStart + 1;
        for (var offset = 0; offset < realizedLen; offset++)
        {
            var idx = nextStart + offset;
            var itemH = _itemHeightSelector is not null ? _itemHeights[idx] : _itemHeight;

            if (!forceRebindAll && prevCount > 0 && idx >= prevStart && idx < prevStart + prevCount)
            {
                var surviving = _activeSlots[idx - prevStart];
                if (surviving.Index == idx && !surviving.SlotNode.IsNone && arena.IsAlive(surviving.SlotNode))
                {
                    if (MathF.Abs(surviving.Height - itemH) > HeightEpsilon)
                    {
                        surviving.Height = itemH;
                        SetSpacerHeight(arena, surviving.SlotNode, itemH);
                    }
                    _nextSlots.Add(surviving);
                    continue;
                }
            }

            var acquired = AcquireSlotForIndex(arena, idx, itemH);
            BindSlotContent(arena, acquired, idx, items[idx]);
            _nextSlots.Add(acquired);
        }

        // 3. Destroy any excess recycled SlotNodes (e.g. when realized count shrinks near list end) so zero unused nodes stay in Arena.
        while (_recycleSlotsWithNodes.Count > 0)
        {
            var excess = _recycleSlotsWithNodes.Pop();
            if (!excess.SlotNode.IsNone && arena.IsAlive(excess.SlotNode))
            {
                arena.DestroySubtree(excess.SlotNode);
            }
            excess.SlotNode = NodeId.None;
            excess.FallbackTextNode = NodeId.None;
            excess.Component = null;
            excess.Index = -1;
            _emptySlotPool.Push(excess);
        }

        // 4. Sync exact DOM sibling order under _itemsHostNode (O(1) no-op for already-ordered surviving neighbors).
        var nextSibling = NodeId.None;
        for (var i = _nextSlots.Count - 1; i >= 0; i--)
        {
            var slotNode = _nextSlots[i].SlotNode;
            arena.MoveBefore(_itemsHostNode, slotNode, nextSibling);
            nextSibling = slotNode;
        }

        _activeSlots.Clear();
        for (var i = 0; i < _nextSlots.Count; i++)
        {
            _activeSlots.Add(_nextSlots[i]);
        }
        _nextSlots.Clear();
    }

    private VirtualSlot AcquireSlotForIndex(NodeArena arena, int index, float height)
    {
        if (_recycleSlotsWithNodes.Count > 0)
        {
            var recycled = _recycleSlotsWithNodes.Pop();
            if (!recycled.SlotNode.IsNone && arena.IsAlive(recycled.SlotNode))
            {
                recycled.Index = index;
                recycled.Height = height;
                SetSpacerHeight(arena, recycled.SlotNode, height);
                RecycledSlotCount++;
                return recycled;
            }
        }

        var slot = _emptySlotPool.Count > 0 ? _emptySlotPool.Pop() : new VirtualSlot();
        var slotNode = arena.CreateNode(ElementTag.Div, "adm-virtual-list-slot");
        StyleResolver.SetNodeScope(arena, slotNode, AdmVirtualListStyle.Key.ScopeId);
        arena.ToggleClass(slotNode, CssAtomRegistry.Intern("adm-virtual-list-slot"), true);
        ref var spec = ref arena.GetLayoutSpec(slotNode);
        spec.IsFlexRow = false;
        spec.HasExplicitHeight = true;
        spec.Height = height;
        spec.FlexShrink = 0f;
        spec.AlignItems = (byte)AlignItems.Stretch;
        ref var ext = ref LayoutStyleTable.Edit(arena, slotNode);
        ext.SetOverflow(OverflowMode.Hidden);
        ext.Width = LayoutLength.Percent(100f);
        arena.AppendChild(_itemsHostNode, slotNode);

        slot.Index = index;
        slot.Height = height;
        slot.SlotNode = slotNode;
        slot.FallbackTextNode = NodeId.None;
        slot.Component = null;
        return slot;
    }

    private void BindSlotContent(NodeArena arena, VirtualSlot slot, int index, TItem item)
    {
        if (_itemTemplate is not null)
        {
            if (!slot.FallbackTextNode.IsNone && arena.IsAlive(slot.FallbackTextNode))
            {
                arena.DestroySubtree(slot.FallbackTextNode);
                slot.FallbackTextNode = NodeId.None;
            }

            var childComp = _itemTemplate(index, item);
            if (childComp is not null)
            {
                MountChild(childComp, arena, slot.SlotNode);
                slot.Component = childComp;

                if (_lastAppliedTheme is { } theme && _lastStyleCache is { } cache)
                {
                    ApplyThemeToChildComponent(childComp, arena, in theme, cache);
                }
                else
                {
                    var cfg = ResolveConfig(arena);
                    var fallbackTheme = cfg.ThemeSignal.Peek();
                    ApplyThemeToChildComponent(childComp, arena, in fallbackTheme, cfg.StyleCache);
                }
            }
            return;
        }

        if (_itemNodeTemplate is not null)
        {
            if (!slot.FallbackTextNode.IsNone && arena.IsAlive(slot.FallbackTextNode))
            {
                arena.DestroySubtree(slot.FallbackTextNode);
                slot.FallbackTextNode = NodeId.None;
            }

            _itemNodeTemplate(arena, slot.SlotNode, index, item);
            return;
        }

        // Default lightweight pooled single-text-node rendering when neither ItemTemplate nor ItemRenderer was provided.
        var label = item?.ToString() ?? string.Empty;
        if (slot.FallbackTextNode.IsNone || !arena.IsAlive(slot.FallbackTextNode))
        {
            var textNode = arena.CreateNode(ElementTag.Text, "adm-virtual-list-item-text");
            arena.SetText(textNode, label);
            arena.AppendChild(slot.SlotNode, textNode);
            slot.FallbackTextNode = textNode;
        }
        else
        {
            arena.SetText(slot.FallbackTextNode, label);
        }
    }

    private void ClearSlotContentForReuse(NodeArena arena, VirtualSlot slot)
    {
        if (slot.Component is { } comp)
        {
            slot.Component = null;
            _ = UnmountChild(comp, arena);
        }

        if (!slot.SlotNode.IsNone && arena.IsAlive(slot.SlotNode))
        {
            if (_itemTemplate is null && _itemNodeTemplate is null && !slot.FallbackTextNode.IsNone && arena.IsAlive(slot.FallbackTextNode))
            {
                // Keep single FallbackTextNode alive in the pooled SlotNode for zero-allocation text updates!
                arena.SetText(slot.FallbackTextNode, string.Empty);
            }
            else
            {
                slot.FallbackTextNode = NodeId.None;
                DestroyDirectChildren(arena, slot.SlotNode);
                arena.SetText(slot.SlotNode, null);
            }
        }
        else
        {
            slot.FallbackTextNode = NodeId.None;
        }

        slot.Index = -1;
    }

    private void ReleaseAllSlots(NodeArena arena, bool destroyNodes)
    {
        for (var i = _activeSlots.Count - 1; i >= 0; i--)
        {
            var slot = _activeSlots[i];
            if (slot.Component is { } comp)
            {
                slot.Component = null;
                _ = UnmountChild(comp, arena);
            }
            if (destroyNodes && !slot.SlotNode.IsNone && arena.IsAlive(slot.SlotNode))
            {
                arena.DestroySubtree(slot.SlotNode);
            }
            slot.SlotNode = NodeId.None;
            slot.FallbackTextNode = NodeId.None;
            slot.Index = -1;
        }
        _activeSlots.Clear();

        while (_recycleSlotsWithNodes.Count > 0)
        {
            var slot = _recycleSlotsWithNodes.Pop();
            if (slot.Component is { } comp)
            {
                slot.Component = null;
                _ = UnmountChild(comp, arena);
            }
            if (destroyNodes && !slot.SlotNode.IsNone && arena.IsAlive(slot.SlotNode))
            {
                arena.DestroySubtree(slot.SlotNode);
            }
            slot.SlotNode = NodeId.None;
            slot.FallbackTextNode = NodeId.None;
            slot.Index = -1;
        }

        _nextSlots.Clear();
    }

    private void TryTriggerLoadMoreIfNearBottom(float scrollOffsetY, float viewportHeight, float totalItemsHeight)
    {
        if (!_hasMore || OnLoadMoreAsync is null || IsLoadingMore || ItemCount <= 0)
        {
            return;
        }

        var remainingPx = totalItemsHeight - (scrollOffsetY + viewportHeight);
        if (remainingPx <= _loadMoreThresholdPx)
        {
            _ = TriggerLoadMoreAsync();
        }
    }

    private void EnsureHeightsIndexed(int count)
    {
        if (count <= 0)
        {
            _indexedCount = 0;
            _heightsDirty = false;
            return;
        }

        if (_itemHeightSelector is null)
        {
            _indexedCount = count;
            _heightsDirty = false;
            return;
        }

        if (!_heightsDirty && _indexedCount == count)
        {
            return;
        }

        if (_itemHeights.Length < count)
        {
            var nextCap = Math.Max(count, Math.Max(64, _itemHeights.Length * 2));
            Array.Resize(ref _itemHeights, nextCap);
        }

        if (_prefixSums.Length < count + 1)
        {
            var nextCap = Math.Max(count + 1, Math.Max(65, _prefixSums.Length * 2));
            Array.Resize(ref _prefixSums, nextCap);
        }

        var items = _items!;
        var selector = _itemHeightSelector;
        var fallback = _itemHeight;
        _prefixSums[0] = 0.0;

        for (var i = 0; i < count; i++)
        {
            var rawH = selector(i, items[i]);
            var h = float.IsFinite(rawH) && rawH > 0f ? rawH : fallback;
            _itemHeights[i] = h;
            _prefixSums[i + 1] = _prefixSums[i] + h;
        }

        _indexedCount = count;
        _heightsDirty = false;
    }

    private int FindFirstIndexPastOffset(double offset, int count)
    {
        if (count <= 0 || offset <= 0.0)
        {
            return 0;
        }

        if (offset >= _prefixSums[count])
        {
            return count - 1;
        }

        var lo = 0;
        var hi = count - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_prefixSums[mid + 1] <= offset)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    private int FindLastIndexBeforeOffset(double bottomOffset, int minIndex, int count)
    {
        if (count <= 0)
        {
            return -1;
        }

        var lo = minIndex;
        var hi = count - 1;
        var best = minIndex;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_prefixSums[mid] < bottomOffset)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    private float ResolveViewportHeight()
    {
        if (_arena is { } arena && !_scrollNode.IsNone && arena.IsAlive(_scrollNode))
        {
            var scrollState = LayoutStyleTable.GetScrollState(arena, _scrollNode);
            if (scrollState.HasComputedBounds && scrollState.ViewportHeight > 0f)
            {
                return scrollState.ViewportHeight;
            }

            var boxH = arena.GetBoxModel(_scrollNode).ContentBox.Height;
            if (boxH > 0f)
            {
                return boxH;
            }
        }

        if (_height is { } explicitH && float.IsFinite(explicitH) && explicitH > 0f)
        {
            return explicitH;
        }

        return _fallbackViewportHeight;
    }

    private float ComputeLogicalMaxScrollY()
    {
        var totalH = TotalContentHeight;
        var footerH = (_arena is { } arena && !_footerNode.IsNone && arena.IsAlive(_footerNode))
            ? arena.GetLayoutSpec(_footerNode).Height
            : 0f;
        var viewportH = ResolveViewportHeight();
        return MathF.Max(0f, totalH + footerH - viewportH);
    }

    private void HandleScrollBoundsChanged(ScrollBounds bounds, bool scrollOffsetClamped)
    {
        if (_arena is not { } arena || _scrollNode.IsNone || !arena.IsAlive(_scrollNode))
        {
            return;
        }

        if (_hasPendingProgrammaticScroll)
        {
            var maxScroll = MathF.Max(bounds.MaxScrollY, ComputeLogicalMaxScrollY());
            var target = Math.Clamp(_logicalScrollOffsetY, 0f, maxScroll);
            _ = LayoutStyleTable.SetScrollOffset(arena, _scrollNode, 0f, target);
            var updated = LayoutStyleTable.GetScrollState(arena, _scrollNode);
            if (MathF.Abs(updated.ScrollOffsetY - target) <= 0.5f)
            {
                _hasPendingProgrammaticScroll = false;
            }
        }
        else if (scrollOffsetClamped)
        {
            _logicalScrollOffsetY = bounds.ScrollOffsetY;
        }

        RefreshWindow(forceRebindAll: false, checkLoadMore: false);
    }

    private void HandleViewportScrollEvent(RoutedEvent evt)
    {
        if (_enablePullToRefresh && (_isPulling || _pullDistance > 0.5f || IsRefreshing))
        {
            evt.PreventDefault();
            return;
        }

        if (_enablePullToRefresh
            && _trackingPointerId >= 0
            && evt.PointerId == _trackingPointerId
            && evt.DeltaY > 0f
            && _logicalScrollOffsetY <= 0.5f)
        {
            evt.PreventDefault();
        }
    }

    private void HandleRootBubbleScrollEvent(RoutedEvent evt)
    {
        if (_arena is not { } arena || _scrollNode.IsNone || !arena.IsAlive(_scrollNode))
        {
            return;
        }

        if (!IsDescendantOrSelf(arena, _scrollNode, evt.Target))
        {
            return;
        }

        var state = LayoutStyleTable.GetScrollState(arena, _scrollNode);
        if (evt.IsDefaultPrevented)
        {
            // WowUIMobileSession.OnRootTouchScroll already applied ScrollBy onto _scrollNode; sync window immediately!
            if (MathF.Abs(state.ScrollOffsetY - _logicalScrollOffsetY) > HeightEpsilon)
            {
                _logicalScrollOffsetY = state.ScrollOffsetY;
                _hasPendingProgrammaticScroll = false;
                RefreshWindow(forceRebindAll: false, checkLoadMore: true);
            }
            return;
        }

        // Standalone arena (without WowUIMobileSession): apply touch/wheel scroll delta directly.
        if (MathF.Abs(evt.DeltaY) > HeightEpsilon)
        {
            ScrollBy(-evt.DeltaY);
            evt.PreventDefault();
        }
    }

    private void HandlePointerDown(RoutedEvent evt)
    {
        if (!_enablePullToRefresh || IsRefreshing || _trackingPointerId >= 0 || _logicalScrollOffsetY > 0.5f)
        {
            return;
        }

        _trackingPointerId = evt.PointerId;
        _dragStartY = evt.PointerY;
        _isPulling = false;
    }

    private void HandlePointerMove(RoutedEvent evt)
    {
        if (_trackingPointerId < 0 || evt.PointerId != _trackingPointerId)
        {
            return;
        }

        if (!_enablePullToRefresh || IsRefreshing)
        {
            ResetPullTracking(releaseCapture: true, snapBack: false);
            return;
        }

        if (_arena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            ResetPullTracking(releaseCapture: false, snapBack: false);
            return;
        }

        var rawDy = evt.PointerY - _dragStartY;
        if (!_isPulling && rawDy < -4f)
        {
            ResetPullTracking(releaseCapture: false, snapBack: false);
            return;
        }

        if (rawDy > 4f)
        {
            if (!_isPulling && _logicalScrollOffsetY > 0.5f)
            {
                ResetPullTracking(releaseCapture: true, snapBack: false);
                return;
            }

            if (!_isPulling)
            {
                _isPulling = true;
                if (!_hasPointerCapture)
                {
                    arena.SetPointerCapture(RootNode, _trackingPointerId);
                    _hasPointerCapture = true;
                }
            }

            var damped = MathF.Min(MathF.Max(1f, _pullRefreshThresholdPx) * 1.8f, rawDy * 0.5f);
            PullBy(damped);
            evt.PreventDefault();
        }
        else if (rawDy <= 0f && (_isPulling || _pullDistance > 0f))
        {
            PullBy(0f);
            _isPulling = false;
            ReleasePointerCaptureIfHeld(arena);
        }
    }

    private void HandlePointerUp(RoutedEvent evt)
    {
        if (_trackingPointerId < 0 || evt.PointerId != _trackingPointerId)
        {
            return;
        }

        var hadPull = _pullDistance > 0f;
        var shouldTrigger = hadPull && _pullStatus == AdmPullStatus.CanRelease && _enablePullToRefresh && !IsRefreshing;
        ResetPullTracking(releaseCapture: true, snapBack: false);

        if (!hadPull)
        {
            return;
        }

        if (shouldTrigger)
        {
            _ = TriggerRefreshAsync();
        }
        else if (!IsRefreshing)
        {
            _pullDistance = 0f;
            _pullStatus = AdmPullStatus.Pulling;
            UpdatePullHeaderVisual();
        }
    }

    private void HandlePointerCancel(RoutedEvent evt)
    {
        if (_trackingPointerId >= 0 && evt.PointerId == _trackingPointerId)
        {
            ResetPullTracking(releaseCapture: true, snapBack: true);
        }
    }

    private void HandleLostPointerCapture(RoutedEvent evt)
    {
        if (_hasPointerCapture && evt.PointerId == _trackingPointerId)
        {
            _hasPointerCapture = false;
            ResetPullTracking(releaseCapture: false, snapBack: true);
        }
    }

    private void ResetPullTracking(bool releaseCapture, bool snapBack)
    {
        if (releaseCapture)
        {
            ReleasePointerCaptureIfHeld(_arena);
        }

        _trackingPointerId = -1;
        _dragStartY = 0f;
        _isPulling = false;
        _hasPointerCapture = false;

        if (snapBack && !IsRefreshing && _pullDistance > 0f)
        {
            _pullDistance = 0f;
            _pullStatus = AdmPullStatus.Pulling;
            UpdatePullHeaderVisual();
        }
    }

    private void ReleasePointerCaptureIfHeld(NodeArena? arena)
    {
        if (!_hasPointerCapture)
        {
            return;
        }

        var pointerId = _trackingPointerId;
        _hasPointerCapture = false;
        if (pointerId >= 0 && arena is not null && !RootNode.IsNone && arena.IsAlive(RootNode))
        {
            _ = arena.ReleasePointerCapture(RootNode, pointerId);
        }
    }

    private void UpdatePullHeaderVisual()
    {
        if (_arena is not { } arena || _pullHeadNode.IsNone || !arena.IsAlive(_pullHeadNode))
        {
            return;
        }

        var isVisible = _enablePullToRefresh && (_pullDistance > 0.5f || IsRefreshing);
        var headHeight = isVisible
            ? MathF.Max(_pullDistance, IsRefreshing ? DefaultFooterHeightPx : 0f)
            : 0f;

        SetSpacerHeight(arena, _pullHeadNode, headHeight);
        if (!_pullHeadTextNode.IsNone && arena.IsAlive(_pullHeadTextNode))
        {
            arena.SetText(_pullHeadTextNode, isVisible ? ResolvePullStatusText() : string.Empty);
        }
    }

    private void UpdateFooterVisual()
    {
        if (_arena is not { } arena || _footerNode.IsNone || !arena.IsAlive(_footerNode))
        {
            return;
        }

        var text = ResolveFooterText(out var footerHeight);
        SetSpacerHeight(arena, _footerNode, footerHeight);
        if (!_footerTextNode.IsNone && arena.IsAlive(_footerTextNode))
        {
            arena.SetText(_footerTextNode, text);
        }
    }

    private string ResolvePullStatusText()
    {
        var strings = ResolveConfig(_arena).Strings;
        return _pullStatus switch
        {
            AdmPullStatus.CanRelease => CanReleaseText ?? strings.ReleaseToRefresh,
            AdmPullStatus.Refreshing => RefreshingText ?? strings.Refreshing,
            AdmPullStatus.Complete => RefreshCompleteText ?? strings.RefreshComplete,
            _ => PullingText ?? strings.PullToRefresh
        };
    }

    private string ResolveFooterText(out float footerHeight)
    {
        var strings = ResolveConfig(_arena).Strings;
        var count = ItemCount;

        if (count == 0 && !IsLoadingMore)
        {
            footerHeight = 96f;
            return _emptyText ?? strings.EmptyDescription;
        }

        if (IsLoadingMore)
        {
            footerHeight = DefaultFooterHeightPx;
            return _loadingMoreText ?? strings.Loading;
        }

        if (!_hasMore)
        {
            footerHeight = DefaultFooterHeightPx;
            return _noMoreText ?? strings.NoMore;
        }

        if (OnLoadMoreAsync is not null || !string.IsNullOrEmpty(_loadingMoreText))
        {
            footerHeight = DefaultFooterHeightPx;
            return _loadingMoreText ?? strings.Loading;
        }

        footerHeight = 0f;
        return string.Empty;
    }

    private void ApplyRootDimensions()
    {
        if (_arena is not { } arena || RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }

        ref var rootSpec = ref arena.GetLayoutSpec(RootNode);
        rootSpec.IsFlexRow = false;
        rootSpec.AlignItems = (byte)AlignItems.Stretch;
        ref var rootExt = ref LayoutStyleTable.Edit(arena, RootNode);

        if (_width is { } w && float.IsFinite(w) && w > 0f)
        {
            rootSpec.HasExplicitWidth = true;
            rootSpec.Width = w;
            rootExt.Width = LayoutLength.Px(w);
        }
        else
        {
            rootSpec.HasExplicitWidth = false;
            rootExt.Width = LayoutLength.Percent(100f);
        }

        if (_height is { } h && float.IsFinite(h) && h > 0f)
        {
            rootSpec.HasExplicitHeight = true;
            rootSpec.Height = h;
            rootSpec.FlexGrow = 0f;
            rootExt.Height = LayoutLength.Px(h);
        }
        else
        {
            rootSpec.HasExplicitHeight = false;
            rootSpec.FlexGrow = 1f;
            rootSpec.MinHeight = 0f;
            rootExt.Height = LayoutLength.Auto;
        }
    }

    private void ApplyAccessibilityMetadata(NodeArena arena)
    {
        if (RootNode.IsNone || !arena.IsAlive(RootNode))
        {
            return;
        }

        var role = AriaRole ?? SemanticsRole.List;
        bool? hidden = AriaHidden ? true : null;
        SemanticsTree.SetSemantics(
            arena,
            RootNode,
            role: role,
            name: AriaLabel,
            helpText: AriaHelpText,
            isHidden: hidden);
    }

    private AdmConfigContext ResolveConfig(NodeArena? arena)
        => _resolvedConfig = AdmConfigContext.Resolve(Config, arena, RootNode);

    private void AttachCollectionChangedIfSupported(IReadOnlyList<TItem>? source)
    {
        if (source is INotifyCollectionChanged notify)
        {
            _notifySource = notify;
            _collectionChangedHandler = OnSourceCollectionChanged;
            notify.CollectionChanged += _collectionChangedHandler;
        }
    }

    private void DetachCollectionChanged()
    {
        if (_notifySource is not null && _collectionChangedHandler is not null)
        {
            _notifySource.CollectionChanged -= _collectionChangedHandler;
        }
        _notifySource = null;
        _collectionChangedHandler = null;
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _heightsDirty = true;
        MarshalUiUpdate(() => RefreshWindow(forceRebindAll: true, checkLoadMore: false));
    }

    private static NodeId CreateScopedElement(
        ref ComponentMountContext ctx,
        ElementTag tag,
        string debugName,
        ushort scopeId,
        string? className)
    {
        var node = ctx.CreateElement(tag, debugName);
        StyleResolver.SetNodeScope(ctx.Arena, node, scopeId);
        if (!string.IsNullOrEmpty(className))
        {
            ctx.Arena.ToggleClass(node, CssAtomRegistry.Intern(className), true);
        }
        return node;
    }

    private static void AddSpaceSeparatedClasses(NodeArena arena, NodeId node, string classNames)
    {
        var span = classNames.AsSpan();
        var idx = 0;
        while (idx < span.Length)
        {
            while (idx < span.Length && span[idx] == ' ')
            {
                idx++;
            }

            var start = idx;
            while (idx < span.Length && span[idx] != ' ')
            {
                idx++;
            }

            if (idx > start)
            {
                arena.ToggleClass(node, CssAtomRegistry.Intern(span[start..idx].ToString()), true);
            }
        }
    }

    private static void SetSpacerHeight(NodeArena arena, NodeId node, float height)
    {
        var safeH = float.IsFinite(height) ? MathF.Max(0f, height) : 0f;
        ref var spec = ref arena.GetLayoutSpec(node);
        if (!spec.HasExplicitHeight || MathF.Abs(spec.Height - safeH) > HeightEpsilon || spec.FlexShrink != 0f)
        {
            spec.HasExplicitHeight = true;
            spec.Height = safeH;
            spec.FlexShrink = 0f;
            arena.MarkDirty(node, DirtyFlags.Layout);
        }
    }

    private static void DestroyDirectChildren(NodeArena arena, NodeId parent)
    {
        var child = arena.GetTopology(parent).FirstChild;
        while (!child.IsNone)
        {
            var next = arena.GetTopology(child).NextSibling;
            arena.DestroySubtree(child);
            child = next;
        }
    }

    private static void ApplyThemeToChildComponent(WowComponent child, NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache)
    {
        if (child is IAdmComponent adm)
        {
            adm.ApplyTheme(arena, in theme, cache);
        }
        else if (child is IThemeableComponent themeable)
        {
            themeable.ApplyTheme(arena, in theme, cache);
        }
    }

    private static NodeId FindTopmostRoot(NodeArena arena, NodeId start)
    {
        var cur = start;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            var parent = arena.GetTopology(cur).Parent;
            if (parent.IsNone || !arena.IsAlive(parent))
            {
                return cur;
            }
            cur = parent;
        }
        return start;
    }

    private static bool IsDescendantOrSelf(NodeArena arena, NodeId ancestor, NodeId candidate)
    {
        var cur = candidate;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (cur == ancestor)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }
}
