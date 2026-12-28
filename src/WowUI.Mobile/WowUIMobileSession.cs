using Microsoft.Extensions.DependencyInjection;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Hosting;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Mobile;
using WowUI.Platform.Mobile.Android;
using WowUI.Platform.Mobile.Ios;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.Mobile;

/// <summary>
/// One running WowUI mobile UI session (Android or iOS): node arena, reactive scheduler, pluggable GPU render backend,
/// Flexbox layout engine, on-demand frame pipeline, multi-touch gesture router, safe-area/keyboard padding,
/// registered design systems, and mounted root component.
/// </summary>
public sealed class WowUIMobileSession : IMobileSystemBarsController, IDisposable
{
    private const float MaxInitialFlingSpeedPxPerSec = 4500f;
    private const float MinStartFlingSpeedPxPerSec = 60f;
    private const float MinContinueFlingSpeedPxPerSec = 18f;
    private const float FlingDecayRatePerSec = 3.2f;
    private const float MaxOverscrollPx = 72f;
    private const float OverscrollSpringDecayPerSec = 14.0f;

    private readonly record struct SystemBarsOverrideEntry(int Handle, MobileSystemBarsStyle Style);
    private readonly record struct CachedEdgeGradient(string Css, LinearGradientBrush? HorizontalBrush, uint TopPacked, uint BottomPacked);

    private readonly WowUIMobileOptions _options;
    private readonly IWowUIDesignSystem[] _designSystems;
    private readonly List<IDisposable> _designSystemHandles = [];
    private readonly List<SystemBarsOverrideEntry> _systemBarsOverrides = [];
    private readonly List<CachedEdgeGradient> _edgeGradientCache = [];
    private readonly IDisposable _fileDialogAmbientHandle;
    private readonly IDisposable _inputServicesAmbientHandle;
    private readonly IDisposable _hapticsAmbientHandle;
    private readonly IDisposable _systemBarsAmbientHandle;
    private readonly StyleSheetCache _defaultStyleCache = new();
    private readonly ResolvedTheme _defaultTheme = ThemeEngine.Resolve();
    private readonly bool _ownsPlatformHost;
    private readonly AndroidImeBridge? _androidIme;
    private readonly IosImeBridge? _iosIme;
    private MobileSystemBarsStyle _baseSystemBarsStyle;
    private bool _hasResolvedSystemBars;
    private int _nextSystemBarsOverrideHandle;
    private NodeId _lastScrolledNode = NodeId.None;
    private NodeId _flingNode = NodeId.None;
    private float _flingVelocityX;
    private float _flingVelocityY;
    private NodeId _overscrollNode = NodeId.None;
    private float _lastContentWidth;
    private float _lastContentHeight;
    private bool _lastIsDarkTheme;
    private bool _lastCanHandleBack;
    private bool _ownsRootComponent;
    private bool _disposed;

    internal WowUIMobileSession(
        MobilePlatformHost platform,
        bool ownsPlatformHost,
        IServiceProvider services,
        WowUIMobileOptions options,
        IEnumerable<IWowUIDesignSystem> designSystems)
    {
        Platform = platform;
        _ownsPlatformHost = ownsPlatformHost;
        _options = options;
        _baseSystemBarsStyle = options.SystemBars;
        _designSystems = designSystems.ToArray();

        var backendFactory = services.GetService<IWowUIRenderBackendFactory>();
        Backend = platform.CreateRenderBackend(backendFactory);
        Arena = new NodeArena();
        var fileDialogs = ((IPlatformHost)platform).FileDialogs;
        _fileDialogAmbientHandle = FileDialogAmbient.Register(Arena, fileDialogs);
        Scheduler = ReactiveScheduler.Current;
        Scheduler.FrameWorkEnqueued += RequestRender;
        Dispatcher = platform.Dispatcher;

        Layout = new FlexLayoutEngine(Backend.TextMeasurer);
        Pipeline = new RenderFramePipeline(Arena, Scheduler, Layout, Backend)
        {
            EnableAutoFadingScrollbars = options.EnableAutoFadingScrollbars
        };
        NodeImageBinding.AttachPipeline(Arena, Pipeline);
        _inputServicesAmbientHandle = InputServicesAmbient.Register(
            Arena,
            clipboard: platform.Clipboard,
            imeBridge: platform.ImeBridge,
            textMeasurer: Layout.TextMeasurer);
        _hapticsAmbientHandle = MobileHapticsAmbient.Register(Arena, platform.Haptics);
        _systemBarsAmbientHandle = MobileSystemBarsAmbient.Register(Arena, this);
        var animations = new AnimationController();
        animations.AttachToArena(Arena);
        Pipeline.Animations = animations;
        Pipeline.UnderlayPaintHook = OnUnderlayPaint;

        var root = Arena.CreateNode(ElementTag.Root, "WowUIMobileRoot");
        Pipeline.StyleRecalcHook = () => StyleResolver.ResolveDirtyTree(Arena, root);
        var focus = new FocusManager(Arena);
        var overlays = PortalOverlayManager.Create(Arena, root, focus);

        Context = new WowUIContext(Arena, root, Scheduler, Layout, focus, overlays, animations, services, RequestRender)
        {
            FileDialogs = fileDialogs
        };
        Pipeline.AfterReactiveFlushHook = () =>
        {
            if (Context.IsThemeInvalidated)
            {
                ApplyTheme();
            }
        };
        Context.BackNavigationStateChanged += NotifyBackStateChanged;
        Pipeline.AnimationActivePredicate = () => IsFlingActive || IsOverscrollRebounding;
        Pipeline.FrameActivePredicate = () => Context.HasActiveFrameDrivers;

        var metrics = platform.CurrentMetrics;
        SafeAreaSignal = new Signal<SafeAreaInsets>(metrics.SafeArea);
        IsKeyboardVisibleSignal = new Signal<bool>(metrics.SafeArea.KeyboardHeight > 0.5f);
        var initialW = metrics.LogicalWidth > 0f ? metrics.LogicalWidth : 393f;
        var initialH = metrics.LogicalHeight > 0f ? metrics.LogicalHeight : 852f;
        Context.SetViewport(initialW, initialH, metrics.ScaleFactor);
        Context.SetSafeArea(metrics.SafeArea);
        SyncSafeAreaViewport(metrics, resolveSubtree: false);

        foreach (var designSystem in _designSystems)
        {
            if (designSystem.Attach(Context) is { } handle)
            {
                _designSystemHandles.Add(handle);
            }
        }

        TouchRouter = new TouchInputRouter(
            Arena,
            root,
            options.TimeProvider,
            hitTester: (x, y) => Layout.HitTest(Arena, root, x, y));
        TouchRouter.ScrollImpulseGenerated += OnTouchScrollImpulse;
        Arena.AddEventListener(root, EventKind.PointerDown, OnRootPointerDown, useCapture: true);
        Arena.AddEventListener(root, EventKind.Scroll, OnRootTouchScroll);
        platform.AttachTouchRouter(TouchRouter);

        platform.ImeBridge.CompositionUpdated += OnImeCompositionUpdated;
        platform.ImeBridge.CompositionCommitted += OnImeCompositionCommitted;
        platform.ImeBridge.CompositionEnded += OnImeCompositionEnded;
        if (platform.ImeBridge is AndroidImeBridge androidIme)
        {
            _androidIme = androidIme;
            androidIme.SurroundingTextDeleteRequested += OnAndroidSurroundingTextDelete;
            androidIme.SpecialKeyPressed += OnPlatformSpecialKeyPressed;
        }
        else if (platform.ImeBridge is IosImeBridge iosIme)
        {
            _iosIme = iosIme;
            iosIme.BackwardDeleteRequested += OnIosBackwardDelete;
            iosIme.SpecialKeyPressed += OnPlatformSpecialKeyPressed;
        }
        if (options.AttachAccessibility)
        {
            platform.AccessibilityBridge.Attach(Arena, root);
        }

        platform.SafeAreaChanged += OnSafeAreaChanged;
        platform.SurfaceStateChanged += OnSurfaceStateChanged;

        DeveloperTools = services.GetService(typeof(IWowUIMobileDeveloperToolsRuntime)) is IWowUIMobileDeveloperToolsRuntime devToolsRuntime
            ? devToolsRuntime.Attach(this)
            : NullMobileDeveloperTools.Instance;

        ApplySafeAreaPadding(metrics.SafeArea);
        if (_designSystems.Length > 0)
        {
            ApplyTheme();
        }
        else
        {
            Context.ActiveTheme = _defaultTheme;
            Context.ActiveStyleCache = _defaultStyleCache;
            _lastIsDarkTheme = IsDarkTheme;
            ThemeAmbient.Publish(Arena, in _defaultTheme, _defaultStyleCache);
            RefreshInitialSystemBarsGuess();
        }
    }

    /// <summary>Raised right before <see cref="RenderFrame"/> ticks the pipeline.</summary>
    public event Action<double>? FrameStarting;

    /// <summary>Raised after every non-skipped frame.</summary>
    public event Action<FrameMetrics>? FrameRendered;

    /// <summary>Raised whenever hardware safe-area or virtual-keyboard insets change.</summary>
    public event Action<SafeAreaInsets>? SafeAreaUpdated;

    /// <summary>Raised whenever the active IME composing (preedit) string changes (empty when composition ends).</summary>
    public event Action<string>? ImeCompositionChanged;

    /// <summary>Raised whenever <see cref="IsDarkTheme"/> flips between light and dark palettes during <see cref="ApplyTheme"/>.</summary>
    public event Action<bool>? DarkThemeChanged;

    /// <summary>
    /// Raised whenever the effective resolved top status-bar or bottom navigation-bar color or OS icon contrast
    /// changes (whether via theme switch, route navigation, <see cref="SystemBars"/>, or <c>AdmSystemBars</c>).
    /// </summary>
    public event Action<ResolvedMobileSystemBars>? SystemBarsAppearanceChanged;

    /// <summary>Raised whenever <see cref="CanHandleBack"/> changes (used by Android predictive back and iOS swipe-back hosts).</summary>
    public event Action<bool>? BackStateChanged;

    /// <summary>Raised whenever <see cref="RequestRender"/> marks the pipeline dirty so native hosts can schedule a frame.</summary>
    public event Action? RenderRequested;

    /// <summary>Raised whenever an incoming Deep Link, App Link, or Universal Link URI is handled.</summary>
    public event Action<string>? DeepLinkHandled;

    /// <summary>Optional application-level deep-link handler invoked before decoupled context handlers (such as <c>WowUI.Router</c>).</summary>
    public Func<string, bool>? OnDeepLinkRequested { get; set; }

    /// <summary>Optional application-level back navigation handler invoked when no overlay consumes system back.</summary>
    public Func<bool>? OnBackRequested { get; set; }

    /// <summary>Optional predicate reporting whether <see cref="OnBackRequested"/> currently has state to pop (used for Android 14+ predictive back).</summary>
    public Func<bool>? CanHandleAppBack { get; set; }

    /// <summary>True when an overlay, a registered context back handler (e.g. <c>WowUI.Router</c>), or the application can consume a system back gesture instead of exiting.</summary>
    public bool CanHandleBack => !_disposed
        && (Context.Overlays.HasOpenOverlays
            || Context.CanHandleContextBack
            || (CanHandleAppBack?.Invoke() ?? false));

    /// <summary>True while touch fling momentum scrolling is actively decaying across frames.</summary>
    public bool IsFlingActive { get; private set; }

    /// <summary>Active visual rubber-band overscroll offset in logical pixels (positive = pulled past top, negative = pulled past bottom).</summary>
    public float ActiveOverscrollOffsetY { get; private set; }

    /// <summary>True while an edge overscroll rubber-band offset is springing back toward zero.</summary>
    public bool IsOverscrollRebounding { get; private set; }

    /// <summary>True while fling momentum, overscroll spring-back, animations/transitions, auto-fading scrollbars, or frame drivers require continuous VSync frames.</summary>
    public bool NeedsContinuousFrames => !_disposed
        && (IsFlingActive
            || IsOverscrollRebounding
            || Pipeline.HasActiveAnimations
            || Pipeline.HasActiveScrollIndicator
            || Context.HasActiveFrameDrivers);

    /// <summary>
    /// Remaining delay in milliseconds until the active text insertion caret should toggle its blink phase,
    /// or <see langword="null"/> when no blinking caret is active.
    /// </summary>
    public double? NextCaretBlinkDelayMs => _disposed ? null : Pipeline.GetNextCaretBlinkDelayMs();

    /// <summary>Reactive signal carrying the latest hardware safe-area and virtual-keyboard insets.</summary>
    public Signal<SafeAreaInsets> SafeAreaSignal { get; }

    /// <summary>Latest hardware safe-area and virtual-keyboard insets.</summary>
    public SafeAreaInsets SafeArea => ReadSignalSafe(SafeAreaSignal);

    /// <summary>Reactive signal reporting whether the virtual soft keyboard is currently visible.</summary>
    public Signal<bool> IsKeyboardVisibleSignal { get; }

    /// <summary>True while the virtual soft keyboard is visible.</summary>
    public bool IsKeyboardVisible => ReadSignalSafe(IsKeyboardVisibleSignal);

    /// <summary>True when the active design-system theme uses a dark palette.</summary>
    public bool IsDarkTheme => Context.ActiveTheme?.Alias.Map.IsDark ?? false;

    /// <summary>Current active IME preedit (composing) text, or empty string when idle.</summary>
    public string ActiveCompositionText { get; private set; } = string.Empty;

    /// <summary>Underlying mobile platform host (Android or iOS).</summary>
    public MobilePlatformHost Platform { get; }

    /// <summary>Active GPU/headless render backend preserved across surface destroy/recreate cycles.</summary>
    public IRenderBackend Backend { get; }

    public WowUIContext Context { get; }
    public NodeArena Arena { get; }
    public ReactiveScheduler Scheduler { get; }
    public FlexLayoutEngine Layout { get; }
    public RenderFramePipeline Pipeline { get; }
    public TouchInputRouter TouchRouter { get; }
    public IUiDispatcher Dispatcher { get; }

    /// <summary>Debug remote F12 DevTools controller (no-op singleton in Release builds).</summary>
    public IWowUIMobileDeveloperTools DeveloperTools { get; }

    /// <summary>Mounted root component, if any.</summary>
    public WowComponent? RootComponent { get; private set; }

    /// <summary>Number of non-skipped frames rendered by this session.</summary>
    public int RenderedFrames { get; private set; }

    /// <summary>Effective safe-area + keyboard padding currently applied to <see cref="WowUIContext.Root"/>.</summary>
    public EdgeInsets RootPadding => Arena.GetLayoutSpec(Context.Root).Padding;

    /// <summary>
    /// Session-wide base top status-bar and bottom gesture-bar appearance policy (used when no route-scoped
    /// <c>AdmSystemBars</c> override is active). Defaults to <see cref="WowUIMobileOptions.SystemBars"/>.
    /// </summary>
    public MobileSystemBarsStyle SystemBars
    {
        get => _baseSystemBarsStyle;
        set
        {
            if (_baseSystemBarsStyle == value)
            {
                return;
            }

            _baseSystemBarsStyle = value;
            if (_systemBarsOverrides.Count == 0)
            {
                OnEffectiveSystemBarsStyleChanged();
            }
        }
    }

    /// <summary>Currently active system-bar policy (topmost pushed <c>AdmSystemBars</c> override, or <see cref="SystemBars"/>).</summary>
    public MobileSystemBarsStyle EffectiveSystemBars
        => _systemBarsOverrides.Count > 0 ? _systemBarsOverrides[^1].Style : _baseSystemBarsStyle;

    /// <summary>Most recently resolved top/bottom safe-area colors and OS status/navigation bar icon contrast flags.</summary>
    public ResolvedMobileSystemBars ResolvedSystemBars { get; private set; }

    MobileSystemBarsStyle IMobileSystemBarsController.BaseStyle
    {
        get => SystemBars;
        set => SystemBars = value;
    }

    MobileSystemBarsStyle IMobileSystemBarsController.EffectiveStyle => EffectiveSystemBars;

    ResolvedMobileSystemBars IMobileSystemBarsController.ResolvedBars => ResolvedSystemBars;

    /// <inheritdoc />
    public int PushOverride(in MobileSystemBarsStyle style)
    {
        if (_disposed) return 0;
        var prevEffective = EffectiveSystemBars;
        var handle = ++_nextSystemBarsOverrideHandle;
        _systemBarsOverrides.Add(new SystemBarsOverrideEntry(handle, style));
        if (EffectiveSystemBars != prevEffective)
        {
            OnEffectiveSystemBarsStyleChanged();
        }
        return handle;
    }

    /// <inheritdoc />
    public void UpdateOverride(int handle, in MobileSystemBarsStyle style)
    {
        if (_disposed || handle <= 0) return;
        var prevEffective = EffectiveSystemBars;
        for (var i = _systemBarsOverrides.Count - 1; i >= 0; i--)
        {
            if (_systemBarsOverrides[i].Handle == handle)
            {
                _systemBarsOverrides[i] = new SystemBarsOverrideEntry(handle, style);
                break;
            }
        }
        if (EffectiveSystemBars != prevEffective)
        {
            OnEffectiveSystemBarsStyleChanged();
        }
    }

    /// <inheritdoc />
    public void RemoveOverride(int handle)
    {
        if (_disposed || handle <= 0) return;
        var prevEffective = EffectiveSystemBars;
        for (var i = _systemBarsOverrides.Count - 1; i >= 0; i--)
        {
            if (_systemBarsOverrides[i].Handle == handle)
            {
                _systemBarsOverrides.RemoveAt(i);
                break;
            }
        }
        if (EffectiveSystemBars != prevEffective)
        {
            OnEffectiveSystemBarsStyleChanged();
        }
    }

    /// <summary>Mounts <paramref name="component"/> under <see cref="WowUIContext.Root"/> and applies all registered design systems.</summary>
    public void Mount(WowComponent component, bool ownsComponent = true)
    {
        ArgumentNullException.ThrowIfNull(component);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (RootComponent is not null)
        {
            throw new InvalidOperationException("A root component is already mounted.");
        }

        RootComponent = component;
        _ownsRootComponent = ownsComponent;
        component.Mount(Arena, Context.Root);
        ApplyTheme();
        NotifyBackStateChanged();
    }

    /// <summary>Stops any active touch fling momentum scrolling immediately.</summary>
    public void CancelFlingMomentum()
    {
        IsFlingActive = false;
        _flingNode = NodeId.None;
        _flingVelocityX = 0f;
        _flingVelocityY = 0f;
    }

    /// <summary>Evaluates <see cref="CanHandleBack"/> and raises <see cref="BackStateChanged"/> when its value changes.</summary>
    public void NotifyBackStateChanged()
    {
        var canHandle = CanHandleBack;
        if (canHandle != _lastCanHandleBack)
        {
            _lastCanHandleBack = canHandle;
            BackStateChanged?.Invoke(canHandle);
        }
    }

    /// <summary>Marks the render pipeline dirty and notifies the host platform via <see cref="RenderRequested"/>.</summary>
    public void RequestRender()
    {
        if (_disposed)
        {
            return;
        }

        Pipeline.RequestFrame();
        RenderRequested?.Invoke();
    }

    /// <summary>Re-applies all registered design systems (or the default theme) while preserving safe-area root padding.</summary>
    public void ApplyTheme()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = Context.ConsumeThemeInvalidation();
        if (_designSystems.Length == 0)
        {
            Context.ActiveTheme = _defaultTheme;
            Context.ActiveStyleCache = _defaultStyleCache;
            Context.ClearColorRgba = _defaultTheme.Alias.ColorBgContainer.Packed;
            Context.Foreground = _defaultTheme.Alias.ColorText;
            ThemeAmbient.Publish(Arena, in _defaultTheme, _defaultStyleCache);
        }
        else
        {
            foreach (var designSystem in _designSystems)
            {
                designSystem.ApplyTheme(Context, RootComponent);
            }

            if (Context.ActiveTheme is { } activeTheme && Context.ActiveStyleCache is { } activeCache)
            {
                ThemeAmbient.Publish(Arena, in activeTheme, activeCache);
            }
            else
            {
                Context.ActiveTheme = _defaultTheme;
                Context.ActiveStyleCache = _defaultStyleCache;
                Context.ClearColorRgba = _defaultTheme.Alias.ColorBgContainer.Packed;
                Context.Foreground = _defaultTheme.Alias.ColorText;
                ThemeAmbient.Publish(Arena, in _defaultTheme, _defaultStyleCache);
            }
        }

        Pipeline.ClearColorRgba = Context.ClearColorRgba;
        if (Context.Direction is { } dir)
        {
            var rootStyle = StyleResolver.GetInlineStyle(Arena, Context.Root) ?? new StyleDeclaration();
            rootStyle.Direction = dir;
            StyleResolver.SetInlineStyle(Arena, Context.Root, rootStyle);
        }
        ApplySafeAreaPadding(Platform.CurrentMetrics.SafeArea);
        StyleResolver.ResolveTree(Arena, Context.Root);
        if (Arena.IsAlive(Context.Overlays.OverlayLayerRoot))
        {
            StyleResolver.ResolveTree(Arena, Context.Overlays.OverlayLayerRoot);
        }
        Arena.MarkDirty(Context.Root, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
        Pipeline.RequestFrame();

        var isDark = IsDarkTheme;
        if (isDark != _lastIsDarkTheme)
        {
            _lastIsDarkTheme = isDark;
            DarkThemeChanged?.Invoke(isDark);
        }

        if (!_hasResolvedSystemBars)
        {
            RefreshInitialSystemBarsGuess();
        }
    }

    /// <summary>Forwards a single touch sample to <see cref="TouchRouter"/>.</summary>
    public void DispatchTouch(in TouchPoint touch, double? timestampMs = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TouchRouter.ProcessTouch(in touch, timestampMs);
        StartOverscrollReboundIfReleased();
        NotifyBackStateChanged();
        RequestRender();
    }

    /// <summary>Forwards a multi-touch batch to <see cref="TouchRouter"/>.</summary>
    public void DispatchTouches(ReadOnlySpan<TouchPoint> touches, double? timestampMs = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TouchRouter.ProcessTouches(touches, timestampMs);
        StartOverscrollReboundIfReleased();
        NotifyBackStateChanged();
        RequestRender();
    }

    /// <summary>Dispatches committed text input to the currently focused node (typically an <c>&lt;input&gt;</c>).</summary>
    public void DispatchTextInput(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        using var scope = Scheduler.EnterScope();
        var focused = Context.Focus.FocusedNode;
        if (focused.IsNone || !Arena.IsAlive(focused))
        {
            return;
        }

        Arena.DispatchEvent(new RoutedEvent(EventKind.TextInput, focused)
        {
            Text = text,
            IsIncrementalTextInput = true
        });
        Platform.ImeBridge.UpdateCaretRect(Arena.GetBoxModel(focused).BorderBox);
        StyleResolver.ResolveDirtyTree(Arena, Context.Root);
        RequestRender();
    }

    /// <summary>Dispatches a virtual key press (such as Backspace or Enter from IME/hardware keyboard) to the currently focused node.</summary>
    public void DispatchKeyDown(VirtualKey key, KeyModifiers modifiers = KeyModifiers.None)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var scope = Scheduler.EnterScope();
        var focused = Context.Focus.FocusedNode;
        if (focused.IsNone || !Arena.IsAlive(focused))
        {
            return;
        }

        Arena.DispatchEvent(new RoutedEvent(EventKind.KeyDown, focused)
        {
            KeyCode = (ushort)key,
            Modifiers = modifiers
        });
        StyleResolver.ResolveDirtyTree(Arena, Context.Root);
        RequestRender();
    }

    /// <summary>
    /// Handles a mobile system back gesture/button press: dismisses the topmost open overlay first,
    /// then delegates to <see cref="OnBackRequested"/>, then to decoupled context back handlers (such as <c>WowUI.Router</c>).
    /// Returns <see langword="false"/> when the OS should exit/minimize.
    /// </summary>
    public bool HandleBackNavigation()
    {
        if (_disposed)
        {
            return false;
        }

        var handled = false;
        using (Scheduler.EnterScope())
        {
            if (Context.Overlays.HandleKeyDown(VirtualKey.Escape, KeyModifiers.None))
            {
                StyleResolver.ResolveDirtyTree(Arena, Context.Root);
                handled = true;
            }
            else if (OnBackRequested?.Invoke() == true)
            {
                StyleResolver.ResolveDirtyTree(Arena, Context.Root);
                handled = true;
            }
            else if (Context.TryHandleContextBack())
            {
                StyleResolver.ResolveDirtyTree(Arena, Context.Root);
                handled = true;
            }
        }

        NotifyBackStateChanged();
        if (handled)
        {
            RequestRender();
        }
        return handled;
    }

    /// <summary>
    /// Routes an incoming Deep Link, App Link, Universal Link, or restored route path into <see cref="OnDeepLinkRequested"/>
    /// or decoupled <see cref="WowUIContext"/> deep-link handlers (such as <c>WowUI.Router</c>).
    /// </summary>
    public bool HandleDeepLink(string? rawUri)
    {
        if (_disposed || string.IsNullOrWhiteSpace(rawUri))
        {
            return false;
        }

        var handled = false;
        using (Scheduler.EnterScope())
        {
            if (OnDeepLinkRequested?.Invoke(rawUri) == true)
            {
                StyleResolver.ResolveDirtyTree(Arena, Context.Root);
                handled = true;
            }
            else if (Context.TryHandleDeepLink(rawUri))
            {
                StyleResolver.ResolveDirtyTree(Arena, Context.Root);
                handled = true;
            }
        }

        NotifyBackStateChanged();
        if (handled)
        {
            DeepLinkHandled?.Invoke(rawUri);
            RequestRender();
        }

        return handled;
    }

    /// <summary>Captures the active route path (when a router is attached) for OS process-death state restoration.</summary>
    public string? CaptureRestorationRoutePath()
        => _disposed ? null : Context.GetCurrentRoutePath();

    /// <summary>
    /// Executes one frame of the WowUI pipeline using <see cref="MobilePlatformHost.CurrentMetrics"/>.
    /// Skips cleanly while <see cref="SurfaceState.Lost"/> is active, while the app is backgrounded
    /// (<see cref="MobileAppLifecycleState.Paused"/>, <see cref="MobileAppLifecycleState.Stopped"/>,
    /// or <see cref="MobileAppLifecycleState.Destroyed"/>), or when viewport dimensions are zero.
    /// </summary>
    public FrameMetrics RenderFrame(bool forceRender = false, double deltaMs = 16.0)
        => RenderFrameCore(forceRender, explicitDeltaMs: deltaMs);

    /// <summary>
    /// Executes one on-demand caret-blink frame using the pipeline's live clock (or controllable
    /// <see cref="RenderFramePipeline.AnimationClock"/>) so scheduled mobile caret-blink wakeups toggle
    /// caret visibility accurately without running continuous VSync frames.
    /// </summary>
    public FrameMetrics RenderCaretBlinkFrame()
        => RenderFrameCore(forceRender: false, explicitDeltaMs: -1.0);

    private FrameMetrics RenderFrameCore(bool forceRender, double explicitDeltaMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Platform.SurfaceState == SurfaceState.Lost
            || Platform.AppLifecycleState is MobileAppLifecycleState.Paused
                or MobileAppLifecycleState.Stopped
                or MobileAppLifecycleState.Destroyed)
        {
            return default;
        }

        var metrics = Platform.CurrentMetrics;
        if (metrics.LogicalWidth <= 0f || metrics.LogicalHeight <= 0f)
        {
            return default;
        }

        var driverDeltaMs = explicitDeltaMs >= 0.0 ? explicitDeltaMs : 0.0;
        using var frameScope = Scheduler.EnterScope();
        FrameStarting?.Invoke(driverDeltaMs);
        Context.AdvanceFrameDrivers(driverDeltaMs);

        Context.SetViewport(metrics.LogicalWidth, metrics.LogicalHeight, metrics.ScaleFactor);
        SyncSafeAreaViewport(metrics, resolveSubtree: true);
        if (driverDeltaMs > 0.0)
        {
            AdvanceFlingMomentum(driverDeltaMs);
            AdvanceOverscrollRebound(driverDeltaMs);
        }

        if (forceRender)
        {
            Pipeline.RequestFrame();
        }

        var frame = explicitDeltaMs >= 0.0
            ? Pipeline.TickFrame(Context.Root, metrics.LogicalWidth, metrics.LogicalHeight, metrics.ScaleFactor, explicitDeltaMs)
            : Pipeline.TickFrame(Context.Root, metrics.LogicalWidth, metrics.LogicalHeight, metrics.ScaleFactor);
        if (Context.IsThemeInvalidated)
        {
            ApplyTheme();
            Pipeline.RequestFrame();
        }
        if (!frame.Skipped)
        {
            RenderedFrames++;
            FrameRendered?.Invoke(frame);
        }
        NotifyBackStateChanged();
        return frame;
    }

    internal Action? Disposed { get; set; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelFlingMomentum();
        ClearOverscrollImmediate();
        _lastScrolledNode = NodeId.None;

        DeveloperTools.Dispose();
        Scheduler.FrameWorkEnqueued -= RequestRender;
        Context.BackNavigationStateChanged -= NotifyBackStateChanged;
        TouchRouter.ScrollImpulseGenerated -= OnTouchScrollImpulse;
        Platform.SafeAreaChanged -= OnSafeAreaChanged;
        Platform.SurfaceStateChanged -= OnSurfaceStateChanged;
        Platform.ImeBridge.CompositionUpdated -= OnImeCompositionUpdated;
        Platform.ImeBridge.CompositionCommitted -= OnImeCompositionCommitted;
        Platform.ImeBridge.CompositionEnded -= OnImeCompositionEnded;
        if (_androidIme is not null)
        {
            _androidIme.SurroundingTextDeleteRequested -= OnAndroidSurroundingTextDelete;
            _androidIme.SpecialKeyPressed -= OnPlatformSpecialKeyPressed;
        }
        if (_iosIme is not null)
        {
            _iosIme.BackwardDeleteRequested -= OnIosBackwardDelete;
            _iosIme.SpecialKeyPressed -= OnPlatformSpecialKeyPressed;
        }
        if (Arena.IsAlive(Context.Root))
        {
            Arena.RemoveEventListener(Context.Root, EventKind.PointerDown, OnRootPointerDown, useCapture: true);
            Arena.RemoveEventListener(Context.Root, EventKind.Scroll, OnRootTouchScroll);
        }
        Platform.AttachTouchRouter(null);
        if (_options.AttachAccessibility)
        {
            Platform.AccessibilityBridge.Detach();
        }

        if (RootComponent is { } component)
        {
            component.Unmount(Arena);
            if (_ownsRootComponent) component.Dispose();
        }

        foreach (var handle in _designSystemHandles)
        {
            handle.Dispose();
        }
        _designSystemHandles.Clear();
        Context.Overlays.Dispose();
        _systemBarsOverrides.Clear();
        _edgeGradientCache.Clear();
        _systemBarsAmbientHandle.Dispose();
        _hapticsAmbientHandle.Dispose();
        _inputServicesAmbientHandle.Dispose();
        _fileDialogAmbientHandle.Dispose();
        Backend.Dispose();
        if (_ownsPlatformHost)
        {
            Platform.Dispose();
        }
        Disposed?.Invoke();
        Disposed = null;
    }

    private void OnRootPointerDown(RoutedEvent evt)
    {
        if (_disposed)
        {
            return;
        }

        CancelFlingMomentum();
        IsOverscrollRebounding = false;
        _lastScrolledNode = NodeId.None;

        var hit = evt.Target;
        if (hit.IsNone || !Arena.IsAlive(hit))
        {
            return;
        }

        var focusTarget = FindNearestFocusable(hit);
        if (focusTarget.IsNone)
        {
            focusTarget = FindContainedFocusableInput(hit);
        }

        if (!focusTarget.IsNone && Arena.GetTag(focusTarget) == ElementTag.Input)
        {
            _ = Context.Focus.Focus(focusTarget, FocusOrigin.PointerInput);
            Platform.ImeBridge.BeginTextInput(Arena.GetBoxModel(focusTarget).BorderBox);
            Pipeline.RequestFrame();
            return;
        }

        // Preserve active text input focus when tapping an auxiliary button inside the same input wrapper (e.g. AdmInput clear button).
        var currentFocused = Context.Focus.FocusedNode;
        if (!currentFocused.IsNone
            && Arena.IsAlive(currentFocused)
            && Arena.GetTag(currentFocused) == ElementTag.Input
            && IsSiblingWithinSameInputWrapper(currentFocused, hit))
        {
            return;
        }

        if (!focusTarget.IsNone)
        {
            _ = Context.Focus.Focus(focusTarget, FocusOrigin.PointerInput);
        }
        else
        {
            Context.Focus.ClearFocus();
        }

        if (Platform.ImeBridge.IsTextInputActive)
        {
            Platform.ImeBridge.EndTextInput();
            Pipeline.RequestFrame();
        }
    }

    private void OnImeCompositionUpdated(ImeCompositionUpdate update)
    {
        if (_disposed)
        {
            return;
        }

        ActiveCompositionText = update.Text ?? string.Empty;
        ImeCompositionChanged?.Invoke(ActiveCompositionText);
        RequestRender();
    }

    private void OnImeCompositionCommitted(string text)
    {
        if (_disposed)
        {
            return;
        }

        if (ActiveCompositionText.Length > 0)
        {
            ActiveCompositionText = string.Empty;
            ImeCompositionChanged?.Invoke(string.Empty);
        }

        DispatchTextInput(text);
    }

    private void OnImeCompositionEnded()
    {
        if (_disposed || ActiveCompositionText.Length == 0)
        {
            return;
        }

        ActiveCompositionText = string.Empty;
        ImeCompositionChanged?.Invoke(string.Empty);
        RequestRender();
    }

    private void OnAndroidSurroundingTextDelete(int beforeLength, int afterLength)
    {
        if (_disposed || beforeLength <= 0)
        {
            return;
        }

        var count = Math.Min(beforeLength, 64);
        for (var i = 0; i < count; i++)
        {
            DispatchKeyDown(VirtualKey.Backspace);
        }
    }

    private void OnIosBackwardDelete()
    {
        if (_disposed)
        {
            return;
        }

        DispatchKeyDown(VirtualKey.Backspace);
    }

    private void OnPlatformSpecialKeyPressed(VirtualKey key, KeyModifiers modifiers)
    {
        if (_disposed)
        {
            return;
        }

        DispatchKeyDown(key, modifiers);
    }

    private static T ReadSignalSafe<T>(Signal<T> signal)
        => ReferenceEquals(signal.Scheduler, ReactiveScheduler.Current) ? signal.Value : signal.Peek();

    private NodeId FindNearestFocusable(NodeId node)
    {
        var cur = node;
        while (!cur.IsNone && Arena.IsAlive(cur))
        {
            if (Arena.IsFocusable(cur))
            {
                return cur;
            }
            cur = Arena.GetTopology(cur).Parent;
        }
        return NodeId.None;
    }

    private NodeId FindContainedFocusableInput(NodeId node)
    {
        var cur = node;
        for (var depth = 0; depth < 3 && !cur.IsNone && Arena.IsAlive(cur); depth++)
        {
            var child = Arena.GetTopology(cur).FirstChild;
            while (!child.IsNone)
            {
                if (Arena.IsAlive(child) && Arena.GetTag(child) == ElementTag.Input && Arena.IsFocusable(child))
                {
                    return child;
                }
                child = Arena.GetTopology(child).NextSibling;
            }
            cur = Arena.GetTopology(cur).Parent;
        }
        return NodeId.None;
    }

    private bool IsSiblingWithinSameInputWrapper(NodeId focusedInput, NodeId hit)
    {
        var inputParent = Arena.GetTopology(focusedInput).Parent;
        if (inputParent.IsNone || !Arena.IsAlive(inputParent))
        {
            return false;
        }

        var cur = hit;
        for (var depth = 0; depth < 4 && !cur.IsNone && Arena.IsAlive(cur); depth++)
        {
            if (cur == inputParent)
            {
                return true;
            }
            cur = Arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private void OnRootTouchScroll(RoutedEvent evt)
    {
        if (_disposed || evt.IsDefaultPrevented)
        {
            return;
        }

        // Touch pan deltas use screen-space pointer movement (dragging finger upward yields DeltaY < 0,
        // which should advance scrollOffset downward by -DeltaY).
        var scrollDeltaX = -evt.DeltaX;
        var scrollDeltaY = -evt.DeltaY;
        if (MathF.Abs(scrollDeltaX) <= 0.0001f && MathF.Abs(scrollDeltaY) <= 0.0001f)
        {
            return;
        }

        var cur = evt.Target;
        while (!cur.IsNone && Arena.IsAlive(cur))
        {
            var ext = LayoutStyleTable.GetStyle(Arena, cur);
            if (ext.IsScrollContainer)
            {
                var applyDx = ext.IsScrollableX ? scrollDeltaX : 0f;
                var applyDy = ext.IsScrollableY ? scrollDeltaY : 0f;

                // Unwind active rubber-band stretch back toward zero before scrolling content.
                if (_options.EnableOverscrollBounce
                    && _overscrollNode == cur
                    && MathF.Abs(ActiveOverscrollOffsetY) > 0.01f
                    && MathF.Abs(applyDy) > 0.0001f)
                {
                    var pullsBackTowardZero = (ActiveOverscrollOffsetY > 0f && applyDy > 0f)
                        || (ActiveOverscrollOffsetY < 0f && applyDy < 0f);
                    if (pullsBackTowardZero)
                    {
                        var remaining = ActiveOverscrollOffsetY - applyDy;
                        var crossedZero = (ActiveOverscrollOffsetY > 0f && remaining <= 0f)
                            || (ActiveOverscrollOffsetY < 0f && remaining >= 0f);
                        if (!crossedZero)
                        {
                            ActiveOverscrollOffsetY = remaining;
                            IsOverscrollRebounding = false;
                            Pipeline.SetScrollOverscrollOffset(cur, 0f, ActiveOverscrollOffsetY);
                            evt.PreventDefault();
                            return;
                        }

                        applyDy = -remaining;
                        ClearOverscrollImmediate();
                    }
                }

                if ((applyDx != 0f || applyDy != 0f)
                    && LayoutStyleTable.ScrollBy(Arena, cur, applyDx, applyDy))
                {
                    _lastScrolledNode = cur;
                    if (Pipeline.EnableAutoFadingScrollbars)
                    {
                        Pipeline.NotifyScrollActivity(cur);
                    }
                    evt.PreventDefault();
                    Pipeline.RequestFrame();
                    return;
                }

                // Rubber-band edge overscroll when clamped at top or bottom of a scrollable container.
                if (_options.EnableOverscrollBounce && ext.IsScrollableY && MathF.Abs(applyDy) > 0.0001f)
                {
                    var state = LayoutStyleTable.GetScrollState(Arena, cur);
                    if (state.MaxScrollY > 1f)
                    {
                        var atTopPullDown = state.ScrollOffsetY <= 0.5f && applyDy < 0f;
                        var atBottomPullUp = state.ScrollOffsetY >= state.MaxScrollY - 0.5f && applyDy > 0f;
                        if (atTopPullDown || atBottomPullUp)
                        {
                            var normalized = MathF.Min(1f, MathF.Abs(ActiveOverscrollOffsetY) / MaxOverscrollPx);
                            var resistance = 0.38f * (1f - (normalized * 0.72f));
                            _overscrollNode = cur;
                            ActiveOverscrollOffsetY = Math.Clamp(ActiveOverscrollOffsetY - (applyDy * resistance), -MaxOverscrollPx, MaxOverscrollPx);
                            IsOverscrollRebounding = false;
                            Pipeline.SetScrollOverscrollOffset(cur, 0f, ActiveOverscrollOffsetY);
                            if (Pipeline.EnableAutoFadingScrollbars)
                            {
                                Pipeline.NotifyScrollActivity(cur);
                            }
                            evt.PreventDefault();
                            return;
                        }
                    }
                }
            }

            cur = Arena.GetTopology(cur).Parent;
        }
    }

    private void OnTouchScrollImpulse(TouchScrollImpulse impulse)
    {
        if (_disposed || !_options.EnableFlingMomentum || !impulse.IsFling)
        {
            return;
        }

        var rawVelX = float.IsFinite(impulse.VelocityX) ? impulse.VelocityX : 0f;
        var rawVelY = float.IsFinite(impulse.VelocityY) ? impulse.VelocityY : 0f;
        var target = ResolveFlingScrollContainer(impulse.LogicalX, impulse.LogicalY, rawVelX, rawVelY);
        if (target.IsNone)
        {
            return;
        }

        // Match OnRootTouchScroll sign convention: finger swiping upward yields VelocityY < 0,
        // which advances ScrollOffsetY downward (positive).
        var ext = LayoutStyleTable.GetStyle(Arena, target);
        var vx = ext.IsScrollableX ? -rawVelX : 0f;
        var vy = ext.IsScrollableY ? -rawVelY : 0f;
        var speed = float.Hypot(vx, vy);
        if (speed < MinStartFlingSpeedPxPerSec)
        {
            return;
        }

        if (speed > MaxInitialFlingSpeedPxPerSec)
        {
            var scale = MaxInitialFlingSpeedPxPerSec / speed;
            vx *= scale;
            vy *= scale;
        }

        _flingNode = target;
        _flingVelocityX = vx;
        _flingVelocityY = vy;
        IsFlingActive = true;
        if (Pipeline.EnableAutoFadingScrollbars)
        {
            Pipeline.NotifyScrollActivity(target);
        }
        RequestRender();
    }

    private NodeId ResolveFlingScrollContainer(float logicalX, float logicalY, float rawVelX, float rawVelY)
    {
        if (!_lastScrolledNode.IsNone && Arena.IsAlive(_lastScrolledNode))
        {
            var lastExt = LayoutStyleTable.GetStyle(Arena, _lastScrolledNode);
            if (lastExt.IsScrollContainer && CanScrollAlong(in lastExt, rawVelX, rawVelY))
            {
                return _lastScrolledNode;
            }
        }

        var cur = Layout.HitTest(Arena, Context.Root, logicalX, logicalY);
        while (!cur.IsNone && Arena.IsAlive(cur))
        {
            var ext = LayoutStyleTable.GetStyle(Arena, cur);
            if (ext.IsScrollContainer && CanScrollAlong(in ext, rawVelX, rawVelY))
            {
                return cur;
            }

            cur = Arena.GetTopology(cur).Parent;
        }

        return NodeId.None;
    }

    private static bool CanScrollAlong(in ExtendedLayoutStyle ext, float rawVelX, float rawVelY)
        => (ext.IsScrollableX && MathF.Abs(rawVelX) > 0.0001f)
            || (ext.IsScrollableY && MathF.Abs(rawVelY) > 0.0001f);

    private void AdvanceFlingMomentum(double deltaMs)
    {
        if (!IsFlingActive)
        {
            return;
        }

        if (_flingNode.IsNone || !Arena.IsAlive(_flingNode))
        {
            CancelFlingMomentum();
            return;
        }

        var dt = double.IsFinite(deltaMs)
            ? Math.Clamp((float)(deltaMs / 1000.0), 0.001f, 0.05f)
            : 0.016f;
        var decay = MathF.Exp(-FlingDecayRatePerSec * dt);
        var dx = _flingVelocityX * dt;
        var dy = _flingVelocityY * dt;
        _flingVelocityX *= decay;
        _flingVelocityY *= decay;

        var moved = LayoutStyleTable.ScrollBy(Arena, _flingNode, dx, dy);
        if (moved)
        {
            if (Pipeline.EnableAutoFadingScrollbars)
            {
                Pipeline.NotifyScrollActivity(_flingNode);
            }
            Pipeline.RequestFrame();
        }

        if (!moved || float.Hypot(_flingVelocityX, _flingVelocityY) < MinContinueFlingSpeedPxPerSec)
        {
            CancelFlingMomentum();
        }
    }

    private void StartOverscrollReboundIfReleased()
    {
        if (TouchRouter.ActiveTouchCount == 0
            && !_overscrollNode.IsNone
            && MathF.Abs(ActiveOverscrollOffsetY) > 0.1f)
        {
            CancelFlingMomentum();
            IsOverscrollRebounding = true;
            Pipeline.RequestFrame();
        }
    }

    private void ClearOverscrollImmediate()
    {
        _overscrollNode = NodeId.None;
        ActiveOverscrollOffsetY = 0f;
        IsOverscrollRebounding = false;
        Pipeline.ClearScrollOverscrollOffset();
    }

    private void AdvanceOverscrollRebound(double deltaMs)
    {
        if (!IsOverscrollRebounding)
        {
            return;
        }

        if (_overscrollNode.IsNone || !Arena.IsAlive(_overscrollNode))
        {
            ClearOverscrollImmediate();
            return;
        }

        var dt = double.IsFinite(deltaMs)
            ? Math.Clamp((float)(deltaMs / 1000.0), 0.001f, 0.05f)
            : 0.016f;
        ActiveOverscrollOffsetY *= MathF.Exp(-OverscrollSpringDecayPerSec * dt);
        if (MathF.Abs(ActiveOverscrollOffsetY) < 0.25f)
        {
            ClearOverscrollImmediate();
            return;
        }

        Pipeline.SetScrollOverscrollOffset(_overscrollNode, 0f, ActiveOverscrollOffsetY);
    }

    private void OnSafeAreaChanged(SafeAreaInsets safeArea)
    {
        if (_disposed) return;
        using (Scheduler.EnterScope())
        {
            SafeAreaSignal.Value = safeArea;
            IsKeyboardVisibleSignal.Value = safeArea.KeyboardHeight > 0.5f;
            Context.SetSafeArea(safeArea);
        }
        ApplySafeAreaPadding(safeArea);
        SyncSafeAreaViewport(Platform.CurrentMetrics, resolveSubtree: true);
        SafeAreaUpdated?.Invoke(safeArea);
        RequestRender();
    }

    private void OnSurfaceStateChanged(SurfaceState state)
    {
        if (_disposed)
        {
            return;
        }

        if (state == SurfaceState.Lost)
        {
            CancelFlingMomentum();
            ClearOverscrollImmediate();
        }
        else if (state == SurfaceState.Active)
        {
            Arena.MarkDirty(Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
            RequestRender();
        }
    }

    private void SyncSafeAreaViewport(WindowMetrics metrics, bool resolveSubtree)
    {
        var sa = metrics.SafeArea;
        var logicalW = metrics.LogicalWidth > 0f ? metrics.LogicalWidth : 393f;
        var logicalH = metrics.LogicalHeight > 0f ? metrics.LogicalHeight : 852f;
        ResolveEffectiveRootSafeAreaInsets(sa, out var padTop, out var padRight, out var padBottom, out var padLeft);
        var contentW = MathF.Max(1f, logicalW - padLeft - padRight);
        var contentH = MathF.Max(1f, logicalH - padTop - padBottom);

        if (MathF.Abs(contentW - _lastContentWidth) > 0.5f || MathF.Abs(contentH - _lastContentHeight) > 0.5f)
        {
            _lastContentWidth = contentW;
            _lastContentHeight = contentH;
            StyleResolver.SetViewportSize(Arena, contentW, contentH);
            if (resolveSubtree && RootComponent is { RootNode: var rootNode } && !rootNode.IsNone && Arena.IsAlive(rootNode))
            {
                StyleResolver.ResolveTree(Arena, rootNode);
            }
            Arena.MarkDirty(Context.Root, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
            Pipeline.RequestFrame();
        }
    }

    private void ApplySafeAreaPadding(SafeAreaInsets safeArea)
    {
        if (!_options.ApplySafeAreaPaddingToRoot) return;

        ResolveEffectiveRootSafeAreaInsets(safeArea, out var top, out var right, out var bottom, out var left);
        var padding = new EdgeInsets(Top: top, Right: right, Bottom: bottom, Left: left);
        if (StyleResolver.GetInlineStyle(Arena, Context.Root) is { } rootStyle)
        {
            rootStyle.Padding = padding;
            StyleResolver.SetInlineStyle(Arena, Context.Root, rootStyle);
        }
        else
        {
            ref var spec = ref Arena.GetLayoutSpec(Context.Root);
            spec.Padding = padding;
        }
        Arena.MarkDirty(Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
    }

    private void ResolveEffectiveRootSafeAreaInsets(
        SafeAreaInsets safeArea,
        out float top,
        out float right,
        out float bottom,
        out float left)
    {
        if (!_options.ApplySafeAreaPaddingToRoot)
        {
            top = 0f;
            right = 0f;
            bottom = 0f;
            left = 0f;
            return;
        }

        var style = EffectiveSystemBars;
        top = style.TopMode == MobileSystemBarColorMode.Immersive
            ? 0f
            : MathF.Max(0f, safeArea.Top);
        right = MathF.Max(0f, safeArea.Right);
        // Even in bottom Immersive mode, lift root above an open soft keyboard while letting content flow behind the hardware gesture bar.
        bottom = style.BottomMode == MobileSystemBarColorMode.Immersive
            ? MathF.Max(0f, safeArea.KeyboardHeight)
            : MathF.Max(0f, safeArea.Bottom + safeArea.KeyboardHeight);
        left = MathF.Max(0f, safeArea.Left);
    }

    private void OnEffectiveSystemBarsStyleChanged()
    {
        if (_disposed) return;
        var metrics = Platform.CurrentMetrics;
        ApplySafeAreaPadding(metrics.SafeArea);
        SyncSafeAreaViewport(metrics, resolveSubtree: true);
        Arena.MarkDirty(Context.Root, DirtyFlags.Layout | DirtyFlags.Paint);
        RequestRender();
    }

    private void RefreshInitialSystemBarsGuess()
    {
        var baseBg = ColorRgba.FromPacked(Context.ClearColorRgba != 0u ? Context.ClearColorRgba : (IsDarkTheme ? 0xFF141414u : 0xFFF5F5F5u));
        var style = EffectiveSystemBars;
        var topOpaque = style.TopMode == MobileSystemBarColorMode.Custom && style.TopColor.A > 0
            ? ColorRgba.FromPacked(MobileSystemBarLuminance.CompositeOver(style.TopColor.Packed, baseBg.Packed))
            : baseBg;
        var botOpaque = style.BottomMode == MobileSystemBarColorMode.Custom && style.BottomColor.A > 0
            ? ColorRgba.FromPacked(MobileSystemBarLuminance.CompositeOver(style.BottomColor.Packed, baseBg.Packed))
            : baseBg;

        var initial = new ResolvedMobileSystemBars(
            EffectiveTopColor: topOpaque,
            DrawTopBackdrop: false,
            UseLightStatusBarIcons: ResolveIconBrightness(style.StatusBarIcons, topOpaque),
            EffectiveBottomColor: botOpaque,
            DrawBottomBackdrop: false,
            UseLightNavigationBarIcons: ResolveIconBrightness(style.NavigationBarIcons, botOpaque));
        UpdateResolvedSystemBars(in initial);
    }

    private static bool ResolveIconBrightness(MobileSystemBarIconBrightness policy, ColorRgba effectiveOpaqueBg)
        => policy switch
        {
            MobileSystemBarIconBrightness.Light => true,
            MobileSystemBarIconBrightness.Dark => false,
            _ => MobileSystemBarLuminance.ShouldUseLightIcons(effectiveOpaqueBg)
        };

    private void UpdateResolvedSystemBars(in ResolvedMobileSystemBars next)
    {
        if (_hasResolvedSystemBars && ResolvedSystemBars == next)
        {
            return;
        }

        _hasResolvedSystemBars = true;
        ResolvedSystemBars = next;
        SystemBarsAppearanceChanged?.Invoke(next);
    }

    private void OnUnderlayPaint(DisplayList displayList)
    {
        if (_disposed) return;

        var metrics = Platform.CurrentMetrics;
        var logicalW = metrics.LogicalWidth;
        var logicalH = metrics.LogicalHeight;
        if (logicalW <= 0f || logicalH <= 0f)
        {
            return;
        }

        var sa = metrics.SafeArea;
        var safeTop = MathF.Max(0f, sa.Top);
        var safeBottom = MathF.Max(0f, sa.Bottom);
        var keyboardOpen = sa.KeyboardHeight > 0.5f;
        var clearPacked = Context.ClearColorRgba != 0u
            ? Context.ClearColorRgba
            : (IsDarkTheme ? 0xFF141414u : 0xFFFFFFFFu);

        var style = EffectiveSystemBars;
        LayoutStyleTable.TryGetTable(Arena, out var layoutExtTable);
        var minFullWidth = MathF.Max(1f, (logicalW - MathF.Max(0f, sa.Left) - MathF.Max(0f, sa.Right)) * 0.78f);

        // 1. Resolve Top Status Bar / Cutout SafeArea Zone
        uint topEffectivePacked;
        LinearGradientBrush? topHorizontalGrad = null;
        var drawTop = false;

        switch (style.TopMode)
        {
            case MobileSystemBarColorMode.Custom:
                topEffectivePacked = MobileSystemBarLuminance.CompositeOver(style.TopColor.Packed, clearPacked);
                drawTop = _options.ApplySafeAreaPaddingToRoot && safeTop > 0.5f && style.TopColor.A > 0;
                if (drawTop)
                {
                    displayList.DrawRect(new LayoutRect(0f, 0f, logicalW, safeTop), style.TopColor.Packed);
                }
                break;

            case MobileSystemBarColorMode.Immersive:
                // Content flows from Y=0; sample the live backdrop right behind the status bar for automatic icon contrast.
                topEffectivePacked = SampleEdgeColor(
                    layoutExtTable,
                    probeY: MathF.Max(2f, safeTop * 0.5f),
                    isTopEdge: true,
                    edgeBoundaryY: 0f,
                    minFullWidth: minFullWidth,
                    basePacked: clearPacked,
                    out _);
                break;

            default:
                var topBoundary = _options.ApplySafeAreaPaddingToRoot ? safeTop : 0f;
                topEffectivePacked = SampleEdgeColor(
                    layoutExtTable,
                    probeY: topBoundary + 2f,
                    isTopEdge: true,
                    edgeBoundaryY: topBoundary,
                    minFullWidth: minFullWidth,
                    basePacked: clearPacked,
                    out topHorizontalGrad);
                drawTop = _options.ApplySafeAreaPaddingToRoot
                    && safeTop > 0.5f
                    && (topHorizontalGrad is not null || topEffectivePacked != clearPacked);
                if (drawTop)
                {
                    var topRect = new LayoutRect(0f, 0f, logicalW, safeTop);
                    if (topHorizontalGrad is not null)
                    {
                        displayList.DrawGradientRRect(topRect, 0f, topHorizontalGrad);
                    }
                    else
                    {
                        displayList.DrawRect(topRect, topEffectivePacked);
                    }
                }
                break;
        }

        // 2. Resolve Bottom Navigation / Gesture Indicator SafeArea Zone
        uint bottomEffectivePacked;
        LinearGradientBrush? bottomHorizontalGrad = null;
        var drawBottom = false;

        switch (style.BottomMode)
        {
            case MobileSystemBarColorMode.Custom:
                bottomEffectivePacked = MobileSystemBarLuminance.CompositeOver(style.BottomColor.Packed, clearPacked);
                drawBottom = _options.ApplySafeAreaPaddingToRoot && !keyboardOpen && safeBottom > 0.5f && style.BottomColor.A > 0;
                if (drawBottom)
                {
                    displayList.DrawRect(new LayoutRect(0f, logicalH - safeBottom, logicalW, safeBottom), style.BottomColor.Packed);
                }
                break;

            case MobileSystemBarColorMode.Immersive:
                bottomEffectivePacked = SampleEdgeColor(
                    layoutExtTable,
                    probeY: MathF.Max(0f, logicalH - MathF.Max(2f, safeBottom * 0.5f)),
                    isTopEdge: false,
                    edgeBoundaryY: logicalH,
                    minFullWidth: minFullWidth,
                    basePacked: clearPacked,
                    out _);
                break;

            default:
                var bottomBoundary = _options.ApplySafeAreaPaddingToRoot
                    ? MathF.Max(0f, logicalH - safeBottom - sa.KeyboardHeight)
                    : logicalH;
                bottomEffectivePacked = SampleEdgeColor(
                    layoutExtTable,
                    probeY: MathF.Max(0f, bottomBoundary - 2f),
                    isTopEdge: false,
                    edgeBoundaryY: bottomBoundary,
                    minFullWidth: minFullWidth,
                    basePacked: clearPacked,
                    out bottomHorizontalGrad);
                drawBottom = _options.ApplySafeAreaPaddingToRoot
                    && !keyboardOpen
                    && safeBottom > 0.5f
                    && (bottomHorizontalGrad is not null || bottomEffectivePacked != clearPacked);
                if (drawBottom)
                {
                    var bottomRect = new LayoutRect(0f, logicalH - safeBottom, logicalW, safeBottom);
                    if (bottomHorizontalGrad is not null)
                    {
                        displayList.DrawGradientRRect(bottomRect, 0f, bottomHorizontalGrad);
                    }
                    else
                    {
                        displayList.DrawRect(bottomRect, bottomEffectivePacked);
                    }
                }
                break;
        }

        var topRgba = ColorRgba.FromPacked(topEffectivePacked);
        var bottomRgba = ColorRgba.FromPacked(bottomEffectivePacked);
        var resolved = new ResolvedMobileSystemBars(
            EffectiveTopColor: topRgba,
            DrawTopBackdrop: drawTop,
            UseLightStatusBarIcons: ResolveIconBrightness(style.StatusBarIcons, topRgba),
            EffectiveBottomColor: bottomRgba,
            DrawBottomBackdrop: drawBottom,
            UseLightNavigationBarIcons: ResolveIconBrightness(style.NavigationBarIcons, bottomRgba));

        UpdateResolvedSystemBars(in resolved);
    }

    private uint SampleEdgeColor(
        LayoutStyleTable? layoutExtTable,
        float probeY,
        bool isTopEdge,
        float edgeBoundaryY,
        float minFullWidth,
        uint basePacked,
        out LinearGradientBrush? horizontalGradient)
    {
        var accumPacked = basePacked;
        LinearGradientBrush? matchedGrad = null;
        var root = Context.Root;
        var overlayRoot = Context.Overlays.OverlayLayerRoot;

        if (!root.IsNone && Arena.IsAlive(root))
        {
            var child = Arena.GetTopology(root).FirstChild;
            while (!child.IsNone)
            {
                if (child != overlayRoot)
                {
                    SampleSubtreeEdgeColor(
                        child,
                        layoutExtTable,
                        probeY,
                        isTopEdge,
                        edgeBoundaryY,
                        minFullWidth,
                        accumScrollX: 0f,
                        accumScrollY: 0f,
                        clipTop: 0f,
                        clipBottom: 1_000_000f,
                        parentOpacity: 1f,
                        ref accumPacked,
                        ref matchedGrad,
                        depth: 0);
                }
                child = Arena.GetTopology(child).NextSibling;
            }
        }

        horizontalGradient = matchedGrad;
        return accumPacked;
    }

    private void SampleSubtreeEdgeColor(
        NodeId node,
        LayoutStyleTable? layoutExtTable,
        float probeY,
        bool isTopEdge,
        float edgeBoundaryY,
        float minFullWidth,
        float accumScrollX,
        float accumScrollY,
        float clipTop,
        float clipBottom,
        float parentOpacity,
        ref uint accumPacked,
        ref LinearGradientBrush? matchedHorizontalGrad,
        int depth)
    {
        if (depth > 24 || node.IsNone || !Arena.IsAlive(node))
        {
            return;
        }

        if (layoutExtTable is not null && layoutExtTable.IsDisplayNone(node))
        {
            return;
        }

        if (StyleResolver.IsVisibilityHidden(Arena, node))
        {
            return;
        }

        ref var visual = ref Arena.GetVisualStyle(node);
        if (visual.Opacity <= 0.02f)
        {
            return;
        }

        // During a RouterOutlet / enter fade-in transition (e.g. visual.Opacity animating 0.25 -> 1.0),
        // honor the node's target ComputedStyle.Opacity so status/navigation bars adopt the incoming page's
        // true chrome color and icon contrast on Frame #1 without flashing an intermediate washed-out tint.
        var nodeTargetOpacity = MathF.Max(visual.Opacity, Math.Clamp(StyleResolver.GetComputedStyle(Arena, node).Opacity, 0f, 1f));
        var effectiveOpacity = parentOpacity * nodeTargetOpacity;
        if (effectiveOpacity <= 0.02f)
        {
            return;
        }

        ref var box = ref Arena.GetBoxModel(node);
        var isFixed = layoutExtTable is not null && layoutExtTable.Get(Arena, node).Position == PositionType.Fixed;
        var scrollX = isFixed ? 0f : accumScrollX;
        var scrollY = isFixed ? 0f : accumScrollY;

        var screenY = box.BorderBox.Y - scrollY + visual.TranslateY;
        var screenH = box.BorderBox.Height;
        var screenW = box.BorderBox.Width;
        var screenBottom = screenY + screenH;
        if (screenW <= 0f || screenH <= 0f)
        {
            return;
        }

        var visibleTop = MathF.Max(clipTop, screenY);
        var visibleBottom = MathF.Min(clipBottom, screenBottom);

        // Check whether this node spans horizontally as a full-width bar/container and touches the target edge probe.
        var touchesEdge = isTopEdge
            ? (visibleTop <= MathF.Max(probeY, edgeBoundaryY + 3f) && visibleBottom >= probeY)
            : (visibleBottom >= MathF.Min(probeY, edgeBoundaryY - 3f) && visibleTop <= probeY);

        if (touchesEdge && screenW >= minFullWidth)
        {
            if (StyleResolver.TryGetComputedBackgroundGradient(Arena, node, out var cssGrad)
                && !string.IsNullOrEmpty(cssGrad)
                && TryResolveEdgeGradient(cssGrad, out var horizBrush, out var gradTopPacked, out var gradBottomPacked))
            {
                var samplePacked = ScalePackedAlpha(isTopEdge ? gradTopPacked : gradBottomPacked, effectiveOpacity);
                accumPacked = MobileSystemBarLuminance.CompositeOver(samplePacked, accumPacked);
                matchedHorizontalGrad = effectiveOpacity >= 0.98f ? horizBrush : null;
            }
            else if ((visual.BackgroundRgba >> 24) != 0u)
            {
                var bgPacked = ScalePackedAlpha(visual.BackgroundRgba, effectiveOpacity);
                accumPacked = MobileSystemBarLuminance.CompositeOver(bgPacked, accumPacked);
                if ((bgPacked >> 24) >= 240u)
                {
                    matchedHorizontalGrad = null;
                }
            }
        }

        var nextClipTop = clipTop;
        var nextClipBottom = clipBottom;
        var nextScrollX = scrollX;
        var nextScrollY = scrollY;

        if (layoutExtTable is not null
            && layoutExtTable.TryGetOverflowAndScroll(node, out var ovX, out var ovY, out var nodeScrollX, out var nodeScrollY, out _)
            && (ovX != OverflowMode.Visible || ovY != OverflowMode.Visible))
        {
            nextClipTop = MathF.Max(clipTop, screenY + box.Border.Top);
            nextClipBottom = MathF.Min(clipBottom, screenBottom - box.Border.Bottom);
            if (probeY < nextClipTop - 2f || probeY > nextClipBottom + 2f)
            {
                return;
            }

            nextScrollX += nodeScrollX;
            nextScrollY += nodeScrollY;
        }

        var child = Arena.GetTopology(node).FirstChild;
        while (!child.IsNone)
        {
            SampleSubtreeEdgeColor(
                child,
                layoutExtTable,
                probeY,
                isTopEdge,
                edgeBoundaryY,
                minFullWidth,
                nextScrollX,
                nextScrollY,
                nextClipTop,
                nextClipBottom,
                effectiveOpacity,
                ref accumPacked,
                ref matchedHorizontalGrad,
                depth + 1);
            child = Arena.GetTopology(child).NextSibling;
        }
    }

    private bool TryResolveEdgeGradient(
        string cssGradient,
        out LinearGradientBrush? horizontalBrush,
        out uint topPacked,
        out uint bottomPacked)
    {
        for (var i = 0; i < _edgeGradientCache.Count; i++)
        {
            var entry = _edgeGradientCache[i];
            if (string.Equals(entry.Css, cssGradient, StringComparison.Ordinal))
            {
                horizontalBrush = entry.HorizontalBrush;
                topPacked = entry.TopPacked;
                bottomPacked = entry.BottomPacked;
                return topPacked != 0u || bottomPacked != 0u;
            }
        }

        horizontalBrush = null;
        topPacked = 0u;
        bottomPacked = 0u;

        if (CssGradientParser.TryParse(cssGradient, out var parsed) && parsed is not null)
        {
            var stops = parsed.StopsSpan;
            if (stops.Length > 0)
            {
                if (parsed is LinearGradientBrush lg)
                {
                    if (MathF.Abs(lg.StartY - lg.EndY) <= 0.05f)
                    {
                        horizontalBrush = (LinearGradientBrush)lg.CreateImmutableSnapshot();
                        var midStop = stops[stops.Length / 2].ColorRgba;
                        topPacked = midStop;
                        bottomPacked = midStop;
                    }
                    else if (lg.StartY <= lg.EndY)
                    {
                        topPacked = stops[0].ColorRgba;
                        bottomPacked = stops[^1].ColorRgba;
                    }
                    else
                    {
                        topPacked = stops[^1].ColorRgba;
                        bottomPacked = stops[0].ColorRgba;
                    }
                }
                else
                {
                    topPacked = stops[^1].ColorRgba;
                    bottomPacked = stops[^1].ColorRgba;
                }
            }
        }

        if (_edgeGradientCache.Count >= 32)
        {
            _edgeGradientCache.Clear();
        }
        _edgeGradientCache.Add(new CachedEdgeGradient(cssGradient, horizontalBrush, topPacked, bottomPacked));
        return topPacked != 0u || bottomPacked != 0u;
    }

    private static uint ScalePackedAlpha(uint packed, float opacity)
    {
        if (opacity >= 0.999f) return packed;
        var a = (uint)Math.Clamp((int)MathF.Round(((packed >> 24) & 0xFFu) * opacity), 0, 255);
        return (a << 24) | (packed & 0x00FF_FFFFu);
    }
}
