using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.Hosting;

/// <summary>
/// Decoupled LIFO handler supporting live frame-accurate interactive predictive-back gesture previews
/// (Android 14+ <c>IOnBackAnimationCallback</c> and iOS interactive edge-pan swipe-back).
/// </summary>
public interface IInteractiveBackNavigationHandler
{
    /// <summary>Returns <see langword="true"/> when this handler can currently start an interactive back preview.</summary>
    bool CanHandleInteractiveBack();

    /// <summary>Begins an interactive back gesture preview session. Returns <see langword="true"/> if accepted.</summary>
    bool BeginInteractiveBack(bool fromRightEdge = false);

    /// <summary>Updates the live normalized back-gesture progress in <c>[0..1]</c>.</summary>
    void UpdateInteractiveBack(float progress01);

    /// <summary>Commits the interactive back gesture, executing backward navigation immediately.</summary>
    bool CommitInteractiveBack();

    /// <summary>Cancels the interactive back gesture, smoothly rebounding the active view to its resting state.</summary>
    void CancelInteractiveBack();
}

/// <summary>
/// Per-window UI runtime shared between an application host, its design systems and application services.
/// </summary>
public sealed class WowUIContext
{
    private readonly Action _requestFrame;
    private List<BackNavigationRegistration>? _backHandlers;
    private List<InteractiveBackRegistration>? _interactiveBackHandlers;
    private InteractiveBackRegistration? _activeInteractiveBack;
    private List<DeepLinkRegistration>? _deepLinkHandlers;
    private List<FrameDriverRegistration>? _frameDrivers;
    private int _themeInvalidated;

    public WowUIContext(
        NodeArena arena,
        NodeId root,
        ReactiveScheduler scheduler,
        FlexLayoutEngine layout,
        FocusManager focus,
        PortalOverlayManager overlays,
        AnimationController animations,
        IServiceProvider services,
        Action requestFrame)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(focus);
        ArgumentNullException.ThrowIfNull(overlays);
        ArgumentNullException.ThrowIfNull(animations);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(requestFrame);
        Arena = arena;
        Root = root;
        Scheduler = scheduler;
        Layout = layout;
        Focus = focus;
        Overlays = overlays;
        Animations = animations;
        Services = services;
        _requestFrame = requestFrame;
    }

    public NodeArena Arena { get; }

    /// <summary>Host-owned root node; the application root component is mounted beneath it.</summary>
    public NodeId Root { get; }

    public ReactiveScheduler Scheduler { get; }
    public FlexLayoutEngine Layout { get; }
    public FocusManager Focus { get; }
    public PortalOverlayManager Overlays { get; }
    public AnimationController Animations { get; }
    public IServiceProvider Services { get; }

    /// <summary>Current viewport width in logical pixels.</summary>
    public float ViewportWidth { get; private set; }

    /// <summary>Current viewport height in logical pixels.</summary>
    public float ViewportHeight { get; private set; }

    /// <summary>Current device scale factor.</summary>
    public float ScaleFactor { get; private set; } = 1f;

    /// <summary>Effective accessibility/system typography scale factor applied to this context (defaults to <c>1.0</c>).</summary>
    public float FontScale { get; private set; } = 1f;

    /// <summary>Raised whenever <see cref="FontScale"/> changes via <see cref="SetFontScale"/>.</summary>
    public event Action<float>? FontScaleChanged;

    /// <summary>Latest foldable display posture and hinge crease bounds reported by the platform host.</summary>
    public MobileDisplayPosture DisplayPosture { get; private set; } = MobileDisplayPosture.Default;

    /// <summary>Raised whenever <see cref="DisplayPosture"/> changes via <see cref="SetDisplayPosture"/>.</summary>
    public event Action<MobileDisplayPosture>? DisplayPostureChanged;

    /// <summary>True while an interactive predictive-back gesture preview is in progress.</summary>
    public bool IsInteractiveBackActive => _activeInteractiveBack is { IsDisposed: false };

    /// <summary>True when the active interactive back gesture originated from the right screen edge.</summary>
    public bool IsInteractiveBackFromRightEdge { get; private set; }

    /// <summary>Current normalized progress in <c>[0..1]</c> of an in-flight interactive back gesture (<c>0</c> when idle).</summary>
    public float InteractiveBackProgress { get; private set; }

    /// <summary>Raised whenever an interactive back gesture starts, progresses, commits, or cancels.</summary>
    public event Action<float>? InteractiveBackProgressChanged;

    /// <summary>True once the platform host has reported hardware safe-area or virtual keyboard insets via <see cref="SetSafeArea"/>.</summary>
    public bool HasSafeArea { get; private set; }

    /// <summary>Latest display safe-area and virtual keyboard insets reported by the platform host.</summary>
    public SafeAreaInsets SafeArea { get; private set; }

    /// <summary>Raised whenever the platform host publishes new safe-area or virtual keyboard insets via <see cref="SetSafeArea"/>.</summary>
    public event Action<SafeAreaInsets>? SafeAreaChanged;

    /// <summary>Raised whenever a registered back-navigation handler is added, removed, or reports a state change.</summary>
    public event Action? BackNavigationStateChanged;

    /// <summary>Surface clear color (packed RGBA) presented behind the UI tree; set by the active design system.</summary>
    public uint ClearColorRgba { get; set; } = 0xFFFFFFFFu;

    /// <summary>Optional background applied to <see cref="Root"/>; set by the active design system.</summary>
    public ColorRgba? Background { get; set; }

    /// <summary>Optional inherited text color applied to <see cref="Root"/>; set by the active design system.</summary>
    public ColorRgba? Foreground { get; set; }

    /// <summary>Optional inherited layout direction applied to <see cref="Root"/>; synced by <see cref="LocalizationDesignSystem"/> or an explicit design system.</summary>
    public LayoutDirection? Direction { get; set; }

    /// <summary>Active application localization service attached to this window, if configured via <see cref="WowLocalizationHostingExtensions.UseLocalization{TBuilder}"/>.</summary>
    public IWowLocalizer? Localizer { get; set; }

    /// <summary>Most recently resolved theme applied by a primary design system, allowing companion libraries (e.g. Charts) to stay in sync without hard coupling.</summary>
    public ResolvedTheme? ActiveTheme { get; set; }

    /// <summary>Shared <see cref="StyleSheetCache"/> published by the primary design system, if any.</summary>
    public StyleSheetCache? ActiveStyleCache { get; set; }

    /// <summary>Native or host-provided file/folder dialog service for this window.</summary>
    public IFileDialogService FileDialogs { get; set; } = UnsupportedFileDialogService.Instance;

    /// <summary>
    /// Optional provider returning the active route path (wired automatically by <c>WowUI.Router</c>)
    /// so mobile hosts can persist and restore navigation state across OS process death without coupling to the router package.
    /// </summary>
    public Func<string?>? CurrentRoutePathProvider { get; set; }

    /// <summary>Returns the current active route path reported by <see cref="CurrentRoutePathProvider"/>, or <see langword="null"/>.</summary>
    public string? GetCurrentRoutePath() => CurrentRoutePathProvider?.Invoke();

    /// <summary>True when a theme re-application is pending.</summary>
    public bool IsThemeInvalidated => Volatile.Read(ref _themeInvalidated) != 0;

    /// <summary>True when at least one registered frame driver (such as <c>WowUI.Reactive.R3</c>) has active work requiring frame ticks.</summary>
    public bool HasActiveFrameDrivers
    {
        get
        {
            var drivers = _frameDrivers;
            if (drivers is null || drivers.Count == 0)
            {
                return false;
            }

            if (drivers.Count == 1)
            {
                var only = drivers[0];
                return !only.IsDisposed && (only.HasPendingWork is null || only.HasPendingWork());
            }

            for (var i = 0; i < drivers.Count; i++)
            {
                var driver = drivers[i];
                if (!driver.IsDisposed && (driver.HasPendingWork is null || driver.HasPendingWork()))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>True when at least one registered context back-navigation handler reports that it can currently consume a back gesture.</summary>
    public bool CanHandleContextBack
    {
        get
        {
            var handlers = _backHandlers;
            if (handlers is null || handlers.Count == 0)
            {
                return false;
            }

            if (handlers.Count == 1)
            {
                return handlers[0].CanHandleBack();
            }

            for (var i = handlers.Count - 1; i >= 0; i--)
            {
                if (i < handlers.Count && handlers[i].CanHandleBack())
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Updates viewport metrics. Called by the platform host.</summary>
    public void SetViewport(float width, float height, float scaleFactor)
    {
        ViewportWidth = width;
        ViewportHeight = height;
        ScaleFactor = scaleFactor;
    }

    /// <summary>Updates hardware safe-area and virtual keyboard insets. Called by mobile platform hosts.</summary>
    public void SetSafeArea(SafeAreaInsets safeArea)
    {
        var wasSet = HasSafeArea;
        HasSafeArea = true;
        if (!wasSet || SafeArea != safeArea)
        {
            SafeArea = safeArea;
            SafeAreaChanged?.Invoke(safeArea);
        }
    }

    /// <summary>Updates the effective system/accessibility font scale factor and notifies listeners when changed.</summary>
    public void SetFontScale(float fontScale)
    {
        var normalized = float.IsFinite(fontScale) && fontScale > 0f
            ? Math.Clamp(fontScale, 0.5f, 3f)
            : 1f;
        if (MathF.Abs(FontScale - normalized) > 0.001f)
        {
            FontScale = normalized;
            if (MathF.Abs(DisplayPosture.FontScale - normalized) > 0.001f)
            {
                DisplayPosture = DisplayPosture with { FontScale = normalized };
            }
            FontScaleChanged?.Invoke(normalized);
            _requestFrame();
        }
    }

    /// <summary>Updates foldable display posture metadata and synchronizes <see cref="FontScale"/> if changed.</summary>
    public void SetDisplayPosture(MobileDisplayPosture posture)
    {
        var normalizedScale = float.IsFinite(posture.FontScale) && posture.FontScale > 0f
            ? Math.Clamp(posture.FontScale, 0.5f, 3f)
            : 1f;
        var normalized = posture with { FontScale = normalizedScale };
        var scaleChanged = MathF.Abs(FontScale - normalizedScale) > 0.001f;
        var postureChanged = DisplayPosture != normalized;
        if (!scaleChanged && !postureChanged)
        {
            return;
        }

        FontScale = normalizedScale;
        DisplayPosture = normalized;
        if (scaleChanged)
        {
            FontScaleChanged?.Invoke(normalizedScale);
        }
        if (postureChanged)
        {
            DisplayPostureChanged?.Invoke(normalized);
        }
        _requestFrame();
    }

    /// <summary>Schedules a theme re-application (for example after a design system's theme signal changed) on the next frame.</summary>
    public void InvalidateTheme()
    {
        Volatile.Write(ref _themeInvalidated, 1);
        _requestFrame();
    }

    /// <summary>Returns and clears the pending theme invalidation flag. Called by the platform host.</summary>
    public bool ConsumeThemeInvalidation()
        => Interlocked.Exchange(ref _themeInvalidated, 0) != 0;

    /// <summary>Requests a new frame from the host render loop.</summary>
    public void RequestFrame() => _requestFrame();

    /// <summary>
    /// Registers a decoupled per-frame driver (such as <c>WowUI.Reactive.R3</c>'s <c>WowUiR3FrameProvider</c>) executed
    /// at the start of every host frame before reactive flush and layout. When <paramref name="hasPendingWork"/> returns
    /// <see langword="true"/>, on-demand render loops stay awake at VSync / <c>requestAnimationFrame</c> cadence and return
    /// to idle automatically once all work completes.
    /// </summary>
    public IDisposable RegisterFrameDriver(Action<double> onFrameTick, Func<bool>? hasPendingWork = null)
    {
        ArgumentNullException.ThrowIfNull(onFrameTick);

        var registration = new FrameDriverRegistration(this, onFrameTick, hasPendingWork);
        (_frameDrivers ??= [with(2)]).Add(registration);
        if (hasPendingWork is null || hasPendingWork())
        {
            _requestFrame();
        }
        return registration;
    }

    /// <summary>
    /// Advances all registered frame drivers in registration order. Called by platform hosts at the start of each frame
    /// inside the owning <see cref="ReactiveScheduler"/> scope.
    /// </summary>
    public void AdvanceFrameDrivers(double deltaMs)
    {
        var drivers = _frameDrivers;
        if (drivers is null || drivers.Count == 0)
        {
            return;
        }

        if (drivers.Count == 1)
        {
            var only = drivers[0];
            if (!only.IsDisposed)
            {
                only.OnFrameTick(deltaMs);
            }
            return;
        }

        var snapshot = drivers.ToArray();
        for (var i = 0; i < snapshot.Length; i++)
        {
            var driver = snapshot[i];
            if (!driver.IsDisposed)
            {
                driver.OnFrameTick(deltaMs);
            }
        }
    }

    /// <summary>
    /// Registers a decoupled LIFO back-navigation handler (such as <c>WowUI.Router</c>) without coupling platform hosts
    /// to optional packages. Immediately raises <see cref="BackNavigationStateChanged"/>; disposing the returned handle
    /// removes the handler and raises <see cref="BackNavigationStateChanged"/> again.
    /// </summary>
    public IDisposable RegisterBackNavigationHandler(Func<bool> canHandleBack, Func<bool> handleBack)
    {
        ArgumentNullException.ThrowIfNull(canHandleBack);
        ArgumentNullException.ThrowIfNull(handleBack);

        var registration = new BackNavigationRegistration(this, canHandleBack, handleBack);
        (_backHandlers ??= [with(2)]).Add(registration);
        NotifyBackNavigationStateChanged();
        return registration;
    }

    /// <summary>
    /// Walks registered back-navigation handlers in LIFO order and returns <see langword="true"/> on the first handler
    /// whose callback consumes the back request.
    /// </summary>
    public bool TryHandleContextBack()
    {
        var handlers = _backHandlers;
        if (handlers is null || handlers.Count == 0)
        {
            return false;
        }

        if (handlers.Count == 1)
        {
            return handlers[0].HandleBack();
        }

        var snapshot = handlers.ToArray();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            var entry = snapshot[i];
            if (!entry.IsDisposed && entry.HandleBack())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Notifies listeners (such as mobile platform hosts) that <see cref="CanHandleContextBack"/> may have changed.</summary>
    public void NotifyBackNavigationStateChanged() => BackNavigationStateChanged?.Invoke();

    /// <summary>
    /// Registers a decoupled LIFO interactive predictive-back preview handler (such as <c>WowUI.Router</c>).
    /// Disposing the returned handle unregisters the handler and cancels any in-flight preview owned by it.
    /// </summary>
    public IDisposable RegisterInteractiveBackNavigationHandler(IInteractiveBackNavigationHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var registration = new InteractiveBackRegistration(this, handler);
        (_interactiveBackHandlers ??= [with(2)]).Add(registration);
        return registration;
    }

    /// <summary>
    /// Registers a decoupled LIFO interactive predictive-back preview handler using delegates.
    /// </summary>
    public IDisposable RegisterInteractiveBackNavigationHandler(
        Func<bool> canHandleBack,
        Func<bool, bool> beginBack,
        Action<float> updateProgress,
        Func<bool> commitBack,
        Action cancelBack)
    {
        ArgumentNullException.ThrowIfNull(canHandleBack);
        ArgumentNullException.ThrowIfNull(beginBack);
        ArgumentNullException.ThrowIfNull(updateProgress);
        ArgumentNullException.ThrowIfNull(commitBack);
        ArgumentNullException.ThrowIfNull(cancelBack);

        return RegisterInteractiveBackNavigationHandler(new DelegateInteractiveBackHandler(
            canHandleBack,
            beginBack,
            updateProgress,
            commitBack,
            cancelBack));
    }

    /// <summary>
    /// Begins an interactive predictive-back gesture preview on the topmost eligible handler.
    /// Returns <see langword="true"/> when a registered handler accepted the interactive preview.
    /// </summary>
    public bool BeginInteractiveBack(bool fromRightEdge = false)
    {
        if (_activeInteractiveBack is not null)
        {
            CancelInteractiveBack();
        }

        var handlers = _interactiveBackHandlers;
        if (handlers is null || handlers.Count == 0)
        {
            return false;
        }

        for (var i = handlers.Count - 1; i >= 0; i--)
        {
            var entry = handlers[i];
            if (!entry.IsDisposed
                && entry.Handler.CanHandleInteractiveBack()
                && entry.Handler.BeginInteractiveBack(fromRightEdge))
            {
                _activeInteractiveBack = entry;
                IsInteractiveBackFromRightEdge = fromRightEdge;
                InteractiveBackProgress = 0f;
                InteractiveBackProgressChanged?.Invoke(0f);
                _requestFrame();
                return true;
            }
        }

        return false;
    }

    /// <summary>Updates the live normalized gesture progress (<c>0..1</c>) of the active interactive back preview.</summary>
    public void UpdateInteractiveBack(float progress01)
    {
        if (_activeInteractiveBack is not { IsDisposed: false } active)
        {
            return;
        }

        var clamped = float.IsFinite(progress01) ? Math.Clamp(progress01, 0f, 1f) : 0f;
        InteractiveBackProgress = clamped;
        active.Handler.UpdateInteractiveBack(clamped);
        InteractiveBackProgressChanged?.Invoke(clamped);
        _requestFrame();
    }

    /// <summary>Commits the active interactive back preview, completing backward navigation immediately.</summary>
    public bool CommitInteractiveBack()
    {
        if (_activeInteractiveBack is not { IsDisposed: false } active)
        {
            _activeInteractiveBack = null;
            IsInteractiveBackFromRightEdge = false;
            InteractiveBackProgress = 0f;
            return false;
        }

        _activeInteractiveBack = null;
        IsInteractiveBackFromRightEdge = false;
        InteractiveBackProgress = 0f;
        var committed = active.Handler.CommitInteractiveBack();
        InteractiveBackProgressChanged?.Invoke(0f);
        NotifyBackNavigationStateChanged();
        _requestFrame();
        return committed;
    }

    /// <summary>Cancels the active interactive back preview, smoothly rebounding the current view to rest.</summary>
    public void CancelInteractiveBack()
    {
        if (_activeInteractiveBack is not { } active)
        {
            return;
        }

        _activeInteractiveBack = null;
        IsInteractiveBackFromRightEdge = false;
        InteractiveBackProgress = 0f;
        if (!active.IsDisposed)
        {
            active.Handler.CancelInteractiveBack();
        }
        InteractiveBackProgressChanged?.Invoke(0f);
        _requestFrame();
    }

    /// <summary>
    /// Registers a decoupled LIFO deep-link handler (such as <c>WowUI.Router</c>) invoked when an OS deep link,
    /// App Link, Universal Link, or restored route path arrives.
    /// </summary>
    public IDisposable RegisterDeepLinkHandler(Func<string, bool> handleDeepLink)
    {
        ArgumentNullException.ThrowIfNull(handleDeepLink);
        var registration = new DeepLinkRegistration(this, handleDeepLink);
        (_deepLinkHandlers ??= [with(2)]).Add(registration);
        return registration;
    }

    /// <summary>
    /// Walks registered deep-link handlers in LIFO order and returns <see langword="true"/> on the first handler
    /// that consumes <paramref name="rawUri"/>.
    /// </summary>
    public bool TryHandleDeepLink(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return false;
        }

        var handlers = _deepLinkHandlers;
        if (handlers is null || handlers.Count == 0)
        {
            return false;
        }

        if (handlers.Count == 1)
        {
            return !handlers[0].IsDisposed && handlers[0].HandleDeepLink(rawUri);
        }

        var snapshot = handlers.ToArray();
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            var entry = snapshot[i];
            if (!entry.IsDisposed && entry.HandleDeepLink(rawUri))
            {
                return true;
            }
        }

        return false;
    }

    private void UnregisterDeepLinkHandler(DeepLinkRegistration registration)
    {
        _deepLinkHandlers?.Remove(registration);
    }

    private void UnregisterBackNavigationHandler(BackNavigationRegistration registration)
    {
        if (_backHandlers is not null && _backHandlers.Remove(registration))
        {
            NotifyBackNavigationStateChanged();
        }
    }

    private void UnregisterInteractiveBackHandler(InteractiveBackRegistration registration)
    {
        if (ReferenceEquals(_activeInteractiveBack, registration))
        {
            _activeInteractiveBack = null;
            IsInteractiveBackFromRightEdge = false;
            InteractiveBackProgress = 0f;
            registration.Handler.CancelInteractiveBack();
            InteractiveBackProgressChanged?.Invoke(0f);
        }
        _interactiveBackHandlers?.Remove(registration);
    }

    private void UnregisterFrameDriver(FrameDriverRegistration registration)
    {
        _frameDrivers?.Remove(registration);
    }

    private sealed class FrameDriverRegistration(
        WowUIContext owner,
        Action<double> onFrameTick,
        Func<bool>? hasPendingWork) : IDisposable
    {
        public Action<double> OnFrameTick { get; } = onFrameTick;
        public Func<bool>? HasPendingWork { get; } = hasPendingWork;
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            owner.UnregisterFrameDriver(this);
        }
    }

    private sealed class BackNavigationRegistration(
        WowUIContext owner,
        Func<bool> canHandleBack,
        Func<bool> handleBack) : IDisposable
    {
        public Func<bool> CanHandleBack { get; } = canHandleBack;
        public Func<bool> HandleBack { get; } = handleBack;
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            owner.UnregisterBackNavigationHandler(this);
        }
    }

    private sealed class DeepLinkRegistration(
        WowUIContext owner,
        Func<string, bool> handleDeepLink) : IDisposable
    {
        public Func<string, bool> HandleDeepLink { get; } = handleDeepLink;
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            owner.UnregisterDeepLinkHandler(this);
        }
    }

    private sealed class InteractiveBackRegistration(
        WowUIContext owner,
        IInteractiveBackNavigationHandler handler) : IDisposable
    {
        public IInteractiveBackNavigationHandler Handler { get; } = handler;
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            if (IsDisposed)
            {
                return;
            }

            IsDisposed = true;
            owner.UnregisterInteractiveBackHandler(this);
        }
    }

    private sealed class DelegateInteractiveBackHandler(
        Func<bool> canHandleBack,
        Func<bool, bool> beginBack,
        Action<float> updateProgress,
        Func<bool> commitBack,
        Action cancelBack) : IInteractiveBackNavigationHandler
    {
        public bool CanHandleInteractiveBack() => canHandleBack();
        public bool BeginInteractiveBack(bool fromRightEdge = false) => beginBack(fromRightEdge);
        public void UpdateInteractiveBack(float progress01) => updateProgress(progress01);
        public bool CommitInteractiveBack() => commitBack();
        public void CancelInteractiveBack() => cancelBack();
    }
}
