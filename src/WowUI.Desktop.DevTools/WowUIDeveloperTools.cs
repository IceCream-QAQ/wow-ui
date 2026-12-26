using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WowUI.Compiler.Core;
using WowUI.Core;
using WowUI.DevTools;
using WowUI.Hosting;
using WowUI.HotReload;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace WowUI.Desktop;

/// <summary>
/// Configuration for <see cref="WowUIDeveloperToolsExtensions.UseDeveloperTools(WowUIDesktopApplicationBuilder, Action{WowUIDeveloperToolsOptions})"/>.
/// Automatically pruned from Release build and publish outputs by <c>WowUI.Desktop.DevTools.targets</c>,
/// and statically trimmed to zero bytes under Native AOT when
/// <see cref="DevToolsFeature.IsSupported"/> and <see cref="HotReloadFeature.IsSupported"/> are <see langword="false"/>.
/// </summary>
public sealed class WowUIDeveloperToolsOptions
{
    /// <summary>Enables the native in-app F12 DevTools panel and element picker when <see cref="DevToolsFeature.IsSupported"/> is true. Default <see langword="true"/>.</summary>
    public bool EnableDevTools { get; set; } = true;

    /// <summary>Opens the F12 DevTools panel automatically when a window starts. Default <see langword="false"/>.</summary>
    public bool OpenDevToolsOnStartup { get; set; }

    /// <summary>When <see langword="true"/> (default), toggles layout bounds outlines on when opening F12 DevTools.</summary>
    public bool ShowLayoutBoundsOnOpen { get; set; } = true;

    /// <summary>Initial viewport dock edge for the in-app F12 DevTools panel. Default <see cref="DevToolsDockPosition.Right"/>.</summary>
    public DevToolsDockPosition InitialDockPosition { get; set; } = DevToolsDockPosition.Right;

    /// <summary>
    /// When <see langword="true"/>, reserves right/bottom padding on the inspected root so the app reflows alongside
    /// the docked F12 panel (Chrome split-dock behavior). Default <see langword="false"/> (toggleable live via header <c>Split</c>/<c>Float</c>).
    /// </summary>
    public bool SplitViewportOnOpen { get; set; }

    /// <summary>
    /// When <see langword="true"/>, opens DevTools in its own independent native GPU window (via <see cref="IWowUIWindowManager"/>)
    /// rather than docked inside the inspected host window. Toggleable live via header <c>Win↗</c> / <c>DockIn</c>. Default <see langword="false"/>.
    /// </summary>
    public bool OpenInSeparateWindow { get; set; }

    /// <summary>
    /// Enables OpenDevTools-style <c>Ctrl+Shift</c> modifier-only chord to quick-inspect the hovered element under the pointer.
    /// Default <see langword="true"/>.
    /// </summary>
    public bool EnableHoverQuickInspectShortcut { get; set; } = true;

    /// <summary>
    /// Optional custom source-navigation callback invoked when clicking a <c>.wowui:line</c> Go-to-Source link in DevTools.
    /// Return <see langword="true"/> if handled.
    /// </summary>
    public Func<string, int, bool>? OpenSourceHandler { get; set; }

    /// <summary>Keyboard shortcut toggling the in-app DevTools panel. Default <see cref="VirtualKey.F12"/>.</summary>
    public VirtualKey ToggleKey { get; set; } = VirtualKey.F12;

    /// <summary>Enables Chrome-style <c>Ctrl+Shift+C</c> interactive element picker toggle. Default <see langword="true"/>.</summary>
    public bool EnableElementPickerShortcut { get; set; } = true;

    /// <summary>
    /// Optional loopback HTTP/WebSocket port for <see cref="DevToolsRemoteServer"/> on the primary window
    /// (<c>0</c> = disabled; for example <c>9229</c> to inspect from an external browser). Default <c>0</c>.
    /// </summary>
    public int RemoteServerPort { get; set; }

    /// <summary>Optional callback handling theme preset/color/motion changes triggered from the DevTools Tokens tab.</summary>
    public Action<WowUIContext, DevToolsThemeUpdateRequest>? OnThemeUpdateRequested { get; set; }

    /// <summary>
    /// Enables Debug dual-path Hot Reload (<c>MetadataUpdateHandler</c> full remount + optional <c>.wowui</c>
    /// sub-100ms style/template fast path) when <see cref="HotReloadFeature.IsSupported"/> is true. Default <see langword="true"/>.
    /// </summary>
    public bool EnableHotReload { get; set; } = true;

    /// <summary>Optional explicit <see cref="HotReloadSession"/> override (defaults to <see cref="HotReloadSession.Default"/>).</summary>
    public HotReloadSession? HotReloadSession { get; set; }

    /// <summary>Optional project root directory used to enforce <c>WOW022</c> containment when watching <c>.wowui</c> files.</summary>
    public string? ProjectRoot { get; set; }

    /// <summary>Registered <c>.wowui</c> files monitored by the sub-100ms style &amp; template fast path on mounted root components.</summary>
    public List<WowUiWatchEntry> WatchedWowUiFiles { get; } = [];

    /// <summary>Enables OS <see cref="FileSystemWatcher"/> instances for watched <c>.wowui</c> files (set <see langword="false"/> for deterministic tests).</summary>
    public bool EnableFileSystemWatcher { get; set; } = true;

    /// <summary>Debounce duration coalescing OS file-save notifications for fast-path hot reload. Default 15 ms.</summary>
    public TimeSpan StyleWatchDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(15);

    /// <summary>Optional custom state capture hook invoked before Hot Reload remounts a root component (in addition to <see cref="IHotReloadState"/>).</summary>
    public Action<WowComponent, HotReloadStateBag>? CaptureRootState { get; set; }

    /// <summary>Optional custom state restore hook invoked after Hot Reload remounts a root component (in addition to <see cref="IHotReloadState"/>).</summary>
    public Action<WowComponent, HotReloadStateBag>? RestoreRootState { get; set; }

    /// <summary>Optional callback invoked on the UI thread after each Hot Reload remount, style swap, or template patch.</summary>
    public Action<HotReloadResult>? OnHotReloaded { get; set; }

    /// <summary>Optional callback invoked when fast-path <c>.wowui</c> parsing produces diagnostics.</summary>
    public Action<IReadOnlyList<HotReloadStyleDiagnostic>>? OnHotReloadDiagnostics { get; set; }

    /// <summary>Optional callback invoked when Hot Reload encounters a remount exception (the previous UI stays alive).</summary>
    public Action<Exception>? OnHotReloadError { get; set; }

    /// <summary>Registers a <c>.wowui</c> source file and its <see cref="ComponentStyleKey"/> for sub-100ms style &amp; template fast-path hot reload.</summary>
    public WowUIDeveloperToolsOptions WatchWowUiFile(string filePath, ComponentStyleKey styleKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        WatchedWowUiFiles.Add(new WowUiWatchEntry(filePath, styleKey.ScopeId));
        return this;
    }
}

/// <summary>
/// Auto-invoked bootstrap hook (via generated <c>[ModuleInitializer]</c> from <c>WowUI.Desktop.DevTools.targets</c>)
/// wiring the concrete F12 DevTools &amp; Hot Reload implementation into <see cref="WowUI.Desktop"/> without
/// forcing <c>WowUI.Desktop</c> to take a compile-time or runtime dependency on development assemblies.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WowUIDesktopDeveloperToolsBootstrap
{
    /// <summary>Registers the desktop developer tools runtime with <see cref="WowUIDeveloperToolsHost"/>.</summary>
    public static void EnsureRegistered()
    {
        if (!DevToolsFeature.IsSupported && !HotReloadFeature.IsSupported)
        {
            return;
        }

        WowUIDeveloperToolsHost.RegisterDefault(static (builder, enableDevTools, enableHotReload, remoteServerPort) =>
            builder.UseDeveloperTools(options =>
            {
                options.EnableDevTools = enableDevTools;
                options.EnableHotReload = enableHotReload;
                if (remoteServerPort > 0)
                {
                    options.RemoteServerPort = remoteServerPort;
                }
            }));
    }
}

/// <summary>
/// Extension methods enabling out-of-the-box Debug dual-path Hot Reload and native in-app F12 DevTools on
/// <see cref="WowUIDesktopApplicationBuilder"/>. Automatically stripped from Release outputs and statically trimmed
/// to zero bytes under Native AOT.
/// </summary>
public static class WowUIDeveloperToolsExtensions
{
    /// <summary>
    /// Enables Debug dual-path Hot Reload (<c>MetadataUpdateHandler</c> full remount + sub-100ms <c>.wowui</c>
    /// style/template fast path) and native in-app F12 DevTools (with <c>Ctrl+Shift+C</c> element picker and
    /// optional remote server) with custom <see cref="WowUIDeveloperToolsOptions"/>.
    /// </summary>
    public static WowUIDesktopApplicationBuilder UseDeveloperTools(
        this WowUIDesktopApplicationBuilder builder,
        Action<WowUIDeveloperToolsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        if (!DevToolsFeature.IsSupported && !HotReloadFeature.IsSupported)
        {
            return builder;
        }

        var options = new WowUIDeveloperToolsOptions();
        var section = builder.Configuration.GetSection("WowUI:DevTools");
        if (bool.TryParse(section["OpenOnStartup"], out var openOnStartup))
        {
            options.OpenDevToolsOnStartup = openOnStartup;
        }
        if (bool.TryParse(section["SplitViewport"], out var splitViewport))
        {
            options.SplitViewportOnOpen = splitViewport;
        }
        if (bool.TryParse(section["SeparateWindow"], out var separateWindow))
        {
            options.OpenInSeparateWindow = separateWindow;
        }
        if (int.TryParse(section["RemotePort"], out var remotePort) && remotePort is >= 0 and <= 65535)
        {
            options.RemoteServerPort = remotePort;
        }
        configure(options);
        builder.Services.TryAddSingleton(options);
        builder.Services.TryAddSingleton<IWowUIDeveloperToolsRuntime, WowUIDeveloperToolsRuntime>();
        return builder;
    }

    /// <summary>
    /// Returns the live <see cref="DevToolsAgent"/> attached to <paramref name="session"/> in Debug builds,
    /// or <see langword="null"/> when DevTools are disabled or trimmed.
    /// </summary>
    public static DevToolsAgent? TryGetDevToolsAgent(this WowUIDesktopSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!DevToolsFeature.IsSupported) return null;
        return session.DeveloperToolsAttachment is WowUIDeveloperToolsAttachment impl ? impl.Agent : null;
    }

    /// <summary>
    /// Returns the live <see cref="InAppDevToolsPanel"/> attached to <paramref name="session"/> in Debug builds,
    /// or <see langword="null"/> when DevTools are disabled or trimmed.
    /// </summary>
    public static InAppDevToolsPanel? TryGetDevToolsPanel(this WowUIDesktopSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!DevToolsFeature.IsSupported) return null;
        return session.DeveloperToolsAttachment is WowUIDeveloperToolsAttachment impl ? impl.Panel : null;
    }

    /// <summary>
    /// Deterministically feeds updated <c>.wowui</c> source text into the watched fast-path style/template subscription
    /// for <paramref name="filePath"/> (Debug / test helper; returns <see cref="WowUiChangeClassification.Unchanged"/> when trimmed).
    /// </summary>
    public static WowUiChangeClassification TryProcessHotReloadSourceChange(
        this WowUIDesktopSession session,
        string filePath,
        string nextSource)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(nextSource);
        if (!HotReloadFeature.IsSupported) return WowUiChangeClassification.Unchanged;
        return session.DeveloperToolsAttachment is WowUIDeveloperToolsAttachment impl
            ? impl.ProcessWatchedSourceChange(filePath, nextSource)
            : WowUiChangeClassification.Unchanged;
    }
}

internal sealed class WowUIDeveloperToolsRuntime(WowUIDeveloperToolsOptions options) : IWowUIDeveloperToolsRuntime
{
    private static int s_nextMountId;

    public IWowUIDeveloperToolsAttachment Attach(WowUIDesktopSession session, bool isPrimaryWindow)
        => new WowUIDeveloperToolsAttachment(session, options, isPrimaryWindow, Interlocked.Increment(ref s_nextMountId));
}

internal sealed class WowUIDeveloperToolsAttachment : IWowUIDeveloperToolsAttachment
{
    private const VirtualKey VkShift = (VirtualKey)0x10;
    private const VirtualKey VkControl = (VirtualKey)0x11;
    private const VirtualKey VkAlt = (VirtualKey)0x12;
    private const VirtualKey VkLShift = (VirtualKey)0xA0;
    private const VirtualKey VkRShift = (VirtualKey)0xA1;
    private const VirtualKey VkLControl = (VirtualKey)0xA2;
    private const VirtualKey VkRControl = (VirtualKey)0xA3;
    private const VirtualKey VkLAlt = (VirtualKey)0xA4;
    private const VirtualKey VkRAlt = (VirtualKey)0xA5;

    private readonly WowUIDesktopSession _session;
    private readonly WowUIDeveloperToolsOptions _options;
    private readonly List<(string FilePath, IHotReloadStyleSubscription Subscription)> _styleWatchers = [];
    private DevToolsAgent? _agent;
    private InAppDevToolsPanel? _panel;
    private DevToolsRemoteServer? _remoteServer;
    private WowUIDesktopSession? _undockedWindowSession;
    private bool _preferUndockedWindow;
    private bool _isTransitioningWindowMode;
    private float _lastHostPointerX;
    private float _lastHostPointerY;
    private bool _hasHostPointer;
    private bool _pendingModifierQuickInspect;
    private bool _ctrlHoldPausedPanel;
    private bool _pickerConsumedRightDown;
    private Action? _disposeHotReloadMount;
    private Func<int>? _reloadGenGetter;
    private Func<int>? _styleSwapGenGetter;
    private Func<int>? _templatePatchGenGetter;
    private bool _openOnStartupPending;
    private bool _pickerConsumedDown;
    private bool _reapplyingHotStyles;
    private bool _disposed;

    public WowUIDeveloperToolsAttachment(
        WowUIDesktopSession session,
        WowUIDeveloperToolsOptions options,
        bool isPrimaryWindow,
        int mountId)
    {
        _session = session;
        _options = options;
        MountId = mountId;

        if (DevToolsFeature.IsSupported && options.EnableDevTools)
        {
            InitializeDevTools(isPrimaryWindow);
        }
    }

    internal int MountId { get; }
    internal DevToolsAgent? Agent => _agent;
    internal InAppDevToolsPanel? Panel => _panel;

    public bool OwnsRootComponent => _disposeHotReloadMount is not null;
    public bool IsDevToolsEnabled => _agent is not null && _panel is not null;
    public bool IsDevToolsOpen => _panel is { IsOpen: true };
    public bool IsElementPickerActive => _agent is { Overlay.IsPickerActive: true };
    public bool IsHotReloadEnabled => _disposeHotReloadMount is not null;
    public int HotReloadGeneration => _reloadGenGetter?.Invoke() ?? 0;
    public int StyleSwapGeneration => _styleSwapGenGetter?.Invoke() ?? 0;
    public int TemplatePatchGeneration => _templatePatchGenGetter?.Invoke() ?? 0;
    public string? RemoteEndpointUrl => _remoteServer?.EndpointUrl;

    private void InitializeDevTools(bool isPrimaryWindow)
    {
        var styleCache = _session.Context.ActiveStyleCache ?? _session.DefaultStyleCache;
        _agent = new DevToolsAgent(
            _session.Arena,
            _session.Pipeline,
            _session.Backend,
            _session.Scheduler,
            styleCache,
            _session.ResolveEffectiveTheme)
        {
            OverlayManager = _session.Context.Overlays,
            AnimationClock = _session.Context.Animations
        };
        _agent.OnWakeRequested = _session.Window.PostWakeUp;
        if (_options.OnThemeUpdateRequested is { } onThemeReq)
        {
            _agent.OnThemeUpdateRequested = req => onThemeReq(_session.Context, req);
        }
        else
        {
            _agent.OnThemeUpdateRequested = HandleDefaultThemeUpdate;
        }
        _agent.AttachOverlay(_session.Context.Root);

        _preferUndockedWindow = _options.OpenInSeparateWindow;
        _panel = new InAppDevToolsPanel(_agent, () => _session.Context.Root)
        {
            DockPosition = _options.InitialDockPosition,
            SplitViewport = _options.SplitViewportOnOpen,
            Clipboard = _session.Platform.Clipboard,
            OpenSourceHandler = _options.OpenSourceHandler,
            OnCloseRequested = CloseDevTools,
            OnUndockToggleRequested = CanOpenSeparateDevToolsWindow() ? ToggleUndockedWindow : null
        };
        _openOnStartupPending = _options.OpenDevToolsOnStartup;

        _session.Window.PointerMoved += OnHostWindowPointerMoved;
        _session.Window.PointerButtonDown += OnHostWindowPointerButtonDown;
        _session.Window.PointerButtonUp += OnHostWindowPointerButtonUp;
        _session.Window.VirtualKeyUp += OnHostWindowVirtualKeyUp;

        if (isPrimaryWindow && _options.RemoteServerPort > 0)
        {
            try
            {
                var server = new DevToolsRemoteServer(_agent, () => _session.Context.Root, _options.RemoteServerPort);
                server.Start();
                _remoteServer = server;
                _panel.RemoteEndpointUrl = server.EndpointUrl;
                _panel.OnOpenRemoteRequested = () => TryOpenRemoteBrowser(server.EndpointUrl);
            }
            catch
            {
                _remoteServer?.Dispose();
                _remoteServer = null;
            }
        }
    }

    public bool TryMountHotReloadRoot<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TRoot>(
        IServiceProvider services,
        bool isSingletonService)
        where TRoot : WowComponent
    {
        if (_disposed || !HotReloadFeature.IsSupported || !_options.EnableHotReload || isSingletonService)
        {
            return false;
        }

        var key = $"{typeof(TRoot).Name}#{MountId}";
        var handle = HotReloadHost.Mount(new HotReloadMountOptions<TRoot>
        {
            Key = key,
            Arena = _session.Arena,
            ParentNode = _session.Context.Root,
            Scheduler = _session.Scheduler,
            Session = _options.HotReloadSession,
            InitialStyleCache = _session.Context.ActiveStyleCache,
            Factory = () => services.GetService<TRoot>() ?? ActivatorUtilities.CreateInstance<TRoot>(services),
            BeforeUnmount = ClearTransientDevToolsState,
            WakeUiLoop = _session.Window.PostWakeUp,
            CaptureState = _options.CaptureRootState is { } cap ? (c, bag) => cap(c, bag) : null,
            RestoreState = _options.RestoreRootState is { } rest ? (c, bag) => rest(c, bag) : null,
            ConfigureAndApplyTheme = (component, _, _) =>
            {
                _session.AttachHotReloadedRoot(component);
                _session.ApplyTheme();
                RefreshDevTools();
            },
            OnError = _options.OnHotReloadError
        });

        handle.Reloaded += result =>
        {
            _options.OnHotReloaded?.Invoke(result);
            RefreshDevTools();
            _session.Pipeline.RequestFrame();
        };

        _disposeHotReloadMount = handle.Dispose;
        _reloadGenGetter = () => handle.ReloadGeneration;
        _styleSwapGenGetter = () => handle.StyleSwapGeneration;
        _templatePatchGenGetter = () => handle.TemplatePatchGeneration;

        for (var i = 0; i < _options.WatchedWowUiFiles.Count; i++)
        {
            var entry = _options.WatchedWowUiFiles[i];
            if (_options.EnableFileSystemWatcher && !File.Exists(entry.FilePath))
            {
                continue;
            }

            var sub = HotReloadHost.AttachStyleWatcher(handle, new WowUiStyleWatcherOptions
            {
                FilePath = entry.FilePath,
                ScopeId = entry.ScopeId,
                ProjectRoot = _options.ProjectRoot,
                ThemeProvider = _session.ResolveEffectiveTheme,
                DebounceDelay = _options.StyleWatchDebounceDelay,
                EnableFileSystemWatcher = _options.EnableFileSystemWatcher,
                OnStyleSwapped = (_, _) =>
                {
                    RefreshDevTools();
                    _session.Pipeline.RequestFrame();
                },
                OnTemplatePatched = _ =>
                {
                    RefreshDevTools();
                    _session.Pipeline.RequestFrame();
                },
                OnDiagnostics = _options.OnHotReloadDiagnostics
            });
            if (sub is not null)
            {
                _styleWatchers.Add((entry.FilePath, sub));
            }
        }

        OnRootMounted();
        return true;
    }

    public void OnRootMounted()
    {
        if (_openOnStartupPending && IsDevToolsEnabled)
        {
            _openOnStartupPending = false;
            OpenDevTools();
        }
        else if (IsDevToolsOpen)
        {
            RefreshDevTools();
        }
    }

    public void OnFirstFrameStarting()
    {
        if (_openOnStartupPending && IsDevToolsEnabled)
        {
            _openOnStartupPending = false;
            OpenDevTools();
        }
    }

    public void OnThemeApplied(in ResolvedTheme theme)
    {
        if (_disposed) return;

        if (!_reapplyingHotStyles && _styleWatchers.Count > 0)
        {
            _reapplyingHotStyles = true;
            try
            {
                for (var i = 0; i < _styleWatchers.Count; i++)
                {
                    _ = _styleWatchers[i].Subscription.ReapplyForTheme(in theme);
                }
            }
            finally
            {
                _reapplyingHotStyles = false;
            }
        }

        if (IsDevToolsOpen)
        {
            _panel!.Refresh();
        }
    }

    private bool CanOpenSeparateDevToolsWindow()
        => _session.Context.Services?.GetService<IWowUIWindowManager>() is not null;

    /// <summary>Switches the open F12 DevTools workbench between in-window docked mode and an independent native GPU window.</summary>
    public void ToggleUndockedWindow()
    {
        if (_disposed || _agent is null || _panel is null || _isTransitioningWindowMode) return;
        _preferUndockedWindow = !_panel.IsUndockedWindow;
        if (!IsDevToolsOpen)
        {
            OpenDevTools();
            return;
        }

        _isTransitioningWindowMode = true;
        try
        {
            if (_preferUndockedWindow && TryOpenUndockedDevToolsWindow())
            {
                return;
            }

            // Redock back into the inspected host window
            CloseUndockedWindowOnly();
            using var scope = _session.EnterSchedulerScope();
            _panel.IsUndockedWindow = false;
            _panel.PanelPipeline = _session.Pipeline;
            _panel.Mount(_session.Arena, _session.Context.Root);
            StyleResolver.ResolveDirtyTree(_session.Arena, _session.Context.Root);
            _session.Pipeline.RequestFrame();
        }
        finally
        {
            _isTransitioningWindowMode = false;
        }
    }

    private bool TryOpenUndockedDevToolsWindow()
    {
        if (_panel is null || _agent is null) return false;
        var wm = _session.Context.Services?.GetService<IWowUIWindowManager>();
        if (wm is null) return false;

        if (_panel.IsOpen && _undockedWindowSession is null)
        {
            using (_session.EnterSchedulerScope())
            {
                _panel.Unmount(_session.Arena);
            }
        }

        if (_undockedWindowSession is not null)
        {
            _ = wm.TryActivate(_undockedWindowSession);
            return true;
        }

        var panelRef = _panel;
        var devWin = wm.OpenWindow(
            contentFactory: null,
            options: new WowUIWindowOpenOptions
            {
                Title = "WowUI DevTools",
                Width = 940,
                Height = 620
            });

        _undockedWindowSession = devWin;
        using (devWin.EnterSchedulerScope())
        {
            panelRef.IsUndockedWindow = true;
            panelRef.PanelPipeline = devWin.Pipeline;
            panelRef.Mount(devWin.Arena, devWin.Context.Root);
            StyleResolver.ResolveDirtyTree(devWin.Arena, devWin.Context.Root);
            devWin.Pipeline.RequestFrame();
        }

        devWin.Window.VirtualKeyDown += (vk, mods) =>
        {
            if (vk == _options.ToggleKey && mods == KeyModifiers.None)
            {
                CloseDevTools();
                return;
            }
            UpdateCtrlRefreshHold(vk, mods, isDown: true);
            using (devWin.EnterSchedulerScope())
            {
                _ = panelRef.HandlePanelKeyDown(vk, mods);
            }
        };
        devWin.Window.VirtualKeyUp += (vk, mods) => UpdateCtrlRefreshHold(vk, mods, isDown: false);
        devWin.Window.MouseWheel += wheel =>
        {
            using (devWin.EnterSchedulerScope())
            {
                var hit = devWin.Context.Layout.HitTest(devWin.Arena, devWin.Context.Root, wheel.LogicalX, wheel.LogicalY);
                _ = panelRef.HandleWheelAt(hit, -wheel.DeltaY * 64f);
            }
        };
        devWin.Closing += _ =>
        {
            if (_isTransitioningWindowMode) return;
            _undockedWindowSession = null;
            using (devWin.EnterSchedulerScope())
            {
                if (panelRef.IsOpen)
                {
                    panelRef.Unmount(devWin.Arena);
                }
            }
            ResetHostOverlayOnClose();
        };

        _session.Pipeline.RequestFrame();
        return true;
    }

    private void CloseUndockedWindowOnly()
    {
        var win = _undockedWindowSession;
        if (win is null) return;
        _undockedWindowSession = null;

        if (_panel is { IsOpen: true })
        {
            using (win.EnterSchedulerScope())
            {
                _panel.Unmount(win.Arena);
            }
        }

        var wm = _session.Context.Services?.GetService<IWowUIWindowManager>();
        if (wm is not null)
        {
            _ = wm.TryCloseWindow(win);
        }
        else
        {
            win.Window.RequestClose();
        }
    }

    private void ResetHostOverlayOnClose()
    {
        if (_agent is null) return;
        _pickerConsumedDown = false;
        _pickerConsumedRightDown = false;
        _agent.Overlay.IsPickerActive = false;
        _agent.Overlay.ShowLayoutBounds = false;
        _agent.Overlay.HoveredNode = NodeId.None;
        _agent.Overlay.SelectedNode = NodeId.None;
        _session.Window.SetCursor(CursorKind.Default);
        _session.Pipeline.RequestFrame();
    }

    public void OpenDevTools()
    {
        if (_disposed || _agent is null || _panel is null) return;
        _openOnStartupPending = false;

        if (_options.ShowLayoutBoundsOnOpen)
        {
            _agent.Overlay.ShowLayoutBounds = true;
        }

        if (_preferUndockedWindow && CanOpenSeparateDevToolsWindow())
        {
            if (TryOpenUndockedDevToolsWindow())
            {
                _session.Pipeline.RequestFrame();
                return;
            }
        }

        using var scope = _session.EnterSchedulerScope();
        _panel.IsUndockedWindow = false;
        _panel.PanelPipeline = _session.Pipeline;
        if (!_panel.IsOpen)
        {
            _panel.Mount(_session.Arena, _session.Context.Root);
        }
        else
        {
            _panel.Refresh();
        }

        StyleResolver.ResolveDirtyTree(_session.Arena, _session.Context.Root);
        _session.Pipeline.RequestFrame();
    }

    public void CloseDevTools()
    {
        if (_disposed || _agent is null || _panel is null) return;
        _openOnStartupPending = false;

        if (_undockedWindowSession is not null)
        {
            _isTransitioningWindowMode = true;
            try
            {
                CloseUndockedWindowOnly();
            }
            finally
            {
                _isTransitioningWindowMode = false;
            }
        }
        else
        {
            using var scope = _session.EnterSchedulerScope();
            if (_panel.IsOpen)
            {
                _panel.Unmount(_session.Arena);
            }
        }

        ResetHostOverlayOnClose();
    }

    public void ToggleDevTools()
    {
        if (IsDevToolsOpen)
        {
            CloseDevTools();
        }
        else
        {
            OpenDevTools();
        }
    }

    public void SetElementPickerActive(bool active)
    {
        if (_disposed || _agent is null || _panel is null) return;
        if (active && !_panel.IsOpen)
        {
            OpenDevTools();
        }

        _agent.Overlay.IsPickerActive = active;
        if (!active)
        {
            _agent.Overlay.HoveredNode = NodeId.None;
            _session.Window.SetCursor(CursorKind.Default);
        }
        _session.Pipeline.RequestFrame();
    }

    public void RefreshDevTools()
    {
        if (_disposed || _panel is not { IsOpen: true }) return;
        _panel.Refresh();
    }

    internal WowUiChangeClassification ProcessWatchedSourceChange(string filePath, string nextSource)
    {
        if (_disposed || _styleWatchers.Count == 0) return WowUiChangeClassification.Unchanged;
        var fullTarget = TryNormalizePath(filePath);
        for (var i = 0; i < _styleWatchers.Count; i++)
        {
            var entryPath = TryNormalizePath(_styleWatchers[i].FilePath);
            if (string.Equals(entryPath, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                return _styleWatchers[i].Subscription.ProcessSourceChange(nextSource);
            }
        }
        return WowUiChangeClassification.Unchanged;
    }

    private void OnHostWindowPointerMoved(float x, float y)
    {
        _lastHostPointerX = x;
        _lastHostPointerY = y;
        _hasHostPointer = true;

        if (_disposed || _agent is null || !_agent.Overlay.IsPickerActive) return;
        var altHeld = (_session.Window.CurrentModifiers & KeyModifiers.Alt) != 0;
        var rawHit = _session.Context.Layout.HitTest(_session.Arena, _session.Context.Root, x, y);
        if (!rawHit.IsNone && _agent.IsNodeExcluded(rawHit))
        {
            return;
        }
        _ = _agent.UpdatePickerHoverAt(_session.Context.Root, x, y, includeHitTestInvisible: altHeld);
    }

    private void OnHostWindowPointerButtonDown(DesktopPointerEvent evt)
    {
        _pendingModifierQuickInspect = false;
        if (_disposed || _agent is null || !_agent.Overlay.IsPickerActive) return;
        if (evt.Button != 0)
        {
            // Right / Middle click cancels Pick Mode cleanly (OpenDevTools behavior)
            _pickerConsumedRightDown = true;
            SetElementPickerActive(false);
        }
    }

    private void OnHostWindowPointerButtonUp(DesktopPointerEvent evt)
    {
        if (evt.Button != 0 && _pickerConsumedRightDown)
        {
            _pickerConsumedRightDown = false;
        }
    }

    private void OnHostWindowVirtualKeyUp(VirtualKey key, KeyModifiers modifiers)
    {
        if (_disposed || _agent is null || _panel is null) return;
        UpdateCtrlRefreshHold(key, modifiers, isDown: false);

        if (_pendingModifierQuickInspect && IsModifierOnlyKey(key))
        {
            _pendingModifierQuickInspect = false;
            if (_hasHostPointer)
            {
                var hit = _session.Context.Layout.HitTest(_session.Arena, _session.Context.Root, _lastHostPointerX, _lastHostPointerY);
                if (!hit.IsNone && !_agent.IsNodeExcluded(hit))
                {
                    if (!_panel.IsOpen) OpenDevTools();
                    _agent.Overlay.HoveredNode = NodeId.None;
                    _agent.Overlay.SelectedNode = hit;
                    _panel.SelectTab(DevToolsTab.Elements);
                    _session.Pipeline.RequestFrame();
                }
            }
        }

        if (_agent.Overlay.IsPickerActive && IsAltKey(key) && _hasHostPointer)
        {
            _ = _agent.UpdatePickerHoverAt(_session.Context.Root, _lastHostPointerX, _lastHostPointerY, includeHitTestInvisible: false);
        }
    }

    private void UpdateCtrlRefreshHold(VirtualKey key, KeyModifiers modifiers, bool isDown)
    {
        if (_panel is not { IsOpen: true }) return;
        if (isDown && IsControlKey(key) && modifiers is KeyModifiers.Control or KeyModifiers.None)
        {
            if (!_panel.IsRefreshPaused)
            {
                _ctrlHoldPausedPanel = true;
                _panel.IsRefreshPaused = true;
            }
        }
        else if (!isDown && _ctrlHoldPausedPanel && (IsControlKey(key) || (modifiers & KeyModifiers.Control) == 0))
        {
            _ctrlHoldPausedPanel = false;
            _panel.IsRefreshPaused = false;
        }
    }

    private static bool IsControlKey(VirtualKey key) => key is VkControl or VkLControl or VkRControl;
    private static bool IsShiftKey(VirtualKey key) => key is VkShift or VkLShift or VkRShift;
    private static bool IsAltKey(VirtualKey key) => key is VkAlt or VkLAlt or VkRAlt;
    private static bool IsModifierOnlyKey(VirtualKey key) => IsControlKey(key) || IsShiftKey(key) || IsAltKey(key);

    public bool HandleKeyDown(VirtualKey key, KeyModifiers modifiers)
    {
        if (_disposed || _agent is null || _panel is null) return false;

        // OpenDevTools Ctrl+Shift modifier-only hover quick-inspect tracking
        if (_options.EnableHoverQuickInspectShortcut)
        {
            if (IsModifierOnlyKey(key))
            {
                var bothHeld = ((modifiers & KeyModifiers.Control) != 0 || IsControlKey(key))
                    && ((modifiers & KeyModifiers.Shift) != 0 || IsShiftKey(key))
                    && (modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) == 0;
                if (bothHeld)
                {
                    _pendingModifierQuickInspect = true;
                }
            }
            else
            {
                _pendingModifierQuickInspect = false;
            }
        }

        UpdateCtrlRefreshHold(key, modifiers, isDown: true);

        if (key == _options.ToggleKey && modifiers == KeyModifiers.None)
        {
            ToggleDevTools();
            return true;
        }

        // Ctrl+Alt+F -> Toggle Popup Freeze
        if (key == VirtualKey.F
            && (modifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt))
        {
            _ = _agent.ExecuteCommand(new WowUI.DevTools.Protocol.DevToolsCommandDto("setPopupFreeze"));
            _panel.Refresh();
            return true;
        }

        // Ctrl+Alt+Space -> Toggle Animation Clock Freeze
        if (key == VirtualKey.Space
            && (modifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt))
        {
            _ = _agent.ExecuteCommand(new WowUI.DevTools.Protocol.DevToolsCommandDto("setAnimationClock", Enabled: !_agent.IsClockFrozen));
            _panel.Refresh();
            return true;
        }

        if (_options.EnableElementPickerShortcut
            && key == VirtualKey.C
            && (modifiers & (KeyModifiers.Control | KeyModifiers.Shift)) == (KeyModifiers.Control | KeyModifiers.Shift)
            && (modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) == 0)
        {
            SetElementPickerActive(!_agent.Overlay.IsPickerActive);
            return true;
        }

        if (_agent.Overlay.IsPickerActive)
        {
            if (key == VirtualKey.Escape)
            {
                SetElementPickerActive(false);
                return true;
            }
            if (IsAltKey(key) && _hasHostPointer)
            {
                _ = _agent.UpdatePickerHoverAt(_session.Context.Root, _lastHostPointerX, _lastHostPointerY, includeHitTestInvisible: true);
                return true;
            }
        }

        if (_panel.IsOpen && !_panel.IsUndockedWindow && _panel.HandlePanelKeyDown(key, modifiers))
        {
            return true;
        }

        return false;
    }

    public bool HandlePointerMoved(NodeId hit)
    {
        if (_disposed || _agent is null || _panel is null) return false;
        if (!_panel.IsOpen && !_agent.Overlay.IsPickerActive) return false;

        if (!hit.IsNone && _agent.IsNodeExcluded(hit))
        {
            _agent.Overlay.HoveredNode = _panel.TryGetTreeRowTarget(hit, out var rowTarget)
                ? rowTarget
                : NodeId.None;
            return false;
        }

        if (_agent.Overlay.IsPickerActive)
        {
            if (_hasHostPointer)
            {
                var altHeld = (_session.Window.CurrentModifiers & KeyModifiers.Alt) != 0;
                hit = _agent.UpdatePickerHoverAt(_session.Context.Root, _lastHostPointerX, _lastHostPointerY, includeHitTestInvisible: altHeld);
            }
            else
            {
                _agent.Overlay.HoveredNode = hit;
            }

            if (!hit.IsNone)
            {
                _session.Window.SetCursor(CursorKind.Crosshair);
                return true;
            }
            return false;
        }

        _agent.Overlay.HoveredNode = hit;
        return false;
    }

    public bool HandlePointerDown(NodeId hit)
    {
        _pendingModifierQuickInspect = false;
        if (_disposed || _agent is null || _panel is null) return false;

        if (_agent.Overlay.IsPickerActive)
        {
            var chosen = !_agent.Overlay.HoveredNode.IsNone && _session.Arena.IsAlive(_agent.Overlay.HoveredNode) && !_agent.IsNodeExcluded(_agent.Overlay.HoveredNode)
                ? _agent.Overlay.HoveredNode
                : hit;
            if (!chosen.IsNone && _session.Arena.IsAlive(chosen) && !_agent.IsNodeExcluded(chosen))
            {
                _pickerConsumedDown = true;
                _agent.Overlay.HoveredNode = NodeId.None;
                _agent.Overlay.SelectedNode = chosen;
                _agent.Overlay.IsPickerActive = false;
                if (_panel.IsOpen)
                {
                    _panel.SelectTab(DevToolsTab.Elements);
                }
                _session.Window.SetCursor(CursorKind.Default);
                _session.Pipeline.RequestFrame();
                return true;
            }
        }

        _pickerConsumedDown = false;
        return false;
    }

    public bool HandlePointerUp()
    {
        if (_pickerConsumedDown)
        {
            _pickerConsumedDown = false;
            return true;
        }
        return false;
    }

    public bool HandleMouseWheel(MouseWheelEvent wheel, NodeId hit)
    {
        if (_disposed || _agent is null || _panel is null) return false;

        // OpenDevTools Pick Mode wheel layer cycling through overlapping elements!
        if (_agent.Overlay.IsPickerActive && (hit.IsNone || !_agent.IsNodeExcluded(hit)))
        {
            var altHeld = (_session.Window.CurrentModifiers & KeyModifiers.Alt) != 0;
            if (_agent.Overlay.HoveredNode.IsNone)
            {
                _ = _agent.UpdatePickerHoverAt(_session.Context.Root, wheel.LogicalX, wheel.LogicalY, includeHitTestInvisible: altHeld);
            }
            if (MathF.Abs(wheel.DeltaY) > 0.001f)
            {
                _ = _agent.CyclePickerHitLayer(wheel.DeltaY < 0f ? +1 : -1);
                _panel.Refresh();
            }
            return true;
        }

        if (_panel is not { IsOpen: true } || _panel.IsUndockedWindow) return false;
        if (hit.IsNone || !_agent.IsNodeExcluded(hit)) return false;

        _ = _panel.HandleWheelAt(hit, -wheel.DeltaY * 64f);
        return true;
    }

    public CursorKind? ResolveCursor(NodeId hit)
    {
        if (_disposed || _panel is not { IsOpen: true } || _agent is null) return null;
        if (hit.IsNone || !_agent.IsNodeExcluded(hit)) return null;
        return _panel.ResolveCursorForNode(hit);
    }

    private static void TryOpenRemoteBrowser(string url)
    {
        try
        {
            _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors on headless/restricted environments.
        }
    }

    private void ClearTransientDevToolsState()
    {
        _session.Input.CancelActiveInteraction();
        if (_agent is not null)
        {
            _agent.Overlay.HoveredNode = NodeId.None;
            _agent.Overlay.SelectedNode = NodeId.None;
        }
    }

    private void HandleDefaultThemeUpdate(DevToolsThemeUpdateRequest request)
    {
        if (request.Motion.HasValue)
        {
            _session.Context.Animations.MotionEnabled = request.Motion.Value;
        }
        _session.Context.InvalidateTheme();
    }

    private static string TryNormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _session.Window.PointerMoved -= OnHostWindowPointerMoved;
        _session.Window.PointerButtonDown -= OnHostWindowPointerButtonDown;
        _session.Window.PointerButtonUp -= OnHostWindowPointerButtonUp;
        _session.Window.VirtualKeyUp -= OnHostWindowVirtualKeyUp;

        _isTransitioningWindowMode = true;
        try
        {
            CloseUndockedWindowOnly();
        }
        finally
        {
            _isTransitioningWindowMode = false;
        }

        _remoteServer?.Dispose();
        _remoteServer = null;

        if (_panel is not null)
        {
            _panel.Dispose();
            _panel = null;
        }

        _agent?.DetachOverlay();
        _agent = null;

        for (var i = 0; i < _styleWatchers.Count; i++)
        {
            _styleWatchers[i].Subscription.Dispose();
        }
        _styleWatchers.Clear();

        _disposeHotReloadMount?.Invoke();
        _disposeHotReloadMount = null;
        _reloadGenGetter = null;
        _styleSwapGenGetter = null;
        _templatePatchGenGetter = null;
    }
}
