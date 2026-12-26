using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using WowUI.Compiler.Core;
using WowUI.Controls;
using WowUI.Core;
using WowUI.HotReload;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Rendering.Web;
using WowUI.Style;

namespace WowUI.PreviewHost;

/// <summary>
/// Manages a single preview session on the owning single-threaded preview dispatcher (honoring
/// <see cref="ReactiveScheduler"/> thread affinity). Implements the Scheme C hybrid architecture:
/// live runtime rendering via cached shadow-copied collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>,
/// sub-15ms <c>HotReload</c> style/template patching, persistent <see cref="SkiaWasmRenderBackend"/> &amp; paragraph caches,
/// pixel-hash frame deduplication, zero-PNG vector inspect highlights, and automatic Static AST fallback.
/// </summary>
internal sealed class PreviewSession : IDisposable
{
    private readonly string _sessionId;
    private readonly SkiaFontManager _sharedFontManager;
    private readonly ReactiveScheduler _scheduler;
    private readonly OverlayExternalFileResolver _resolver;
    private readonly Action<PreviewFrameNotification> _onFrame;
    private readonly Action<PreviewInspectHighlightNotification> _onInspectHighlight;
    private readonly Action<PreviewStatusNotification> _onStatus;
    private readonly Action<PreviewRevealSourceNotification> _onRevealSource;
    private readonly Action<Action> _postToSessionThread;

    private readonly PreviewSourceMapper _sourceMapper = new();
    private readonly Dictionary<string, (string FilePath, WowUiDocument Document)> _childDocCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<NodeId> _nodeCountStack = new(64);
    private readonly StyleSheetCache _fallbackStyleCache = new();
    private readonly InMemoryClipboard _clipboard = new();
    private readonly InMemoryFileDialogService _fileDialogs = new();
    private readonly List<IDisposable> _ambientHandles = new(4);

    private string _filePath = string.Empty;
    private string _currentSource = string.Empty;
    private string? _workspaceRoot;
    private PreviewOptions _options = new();
    private ResolvedTheme _theme;
    private PreviewAssemblyLoader.ProjectInfo? _projectInfo;

    // Persistent Skia backend across remounts & keystrokes (preserves SKSurface + shaped paragraph/measure caches)
    private SkiaWasmRenderBackend? _backend;

    // Active per-mount runtime state (owned exclusively by the session dispatcher thread)
    private NodeArena? _arena;
    private FlexLayoutEngine? _layout;
    private RenderFramePipeline? _pipeline;
    private FocusManager? _focus;
    private PortalOverlayManager? _overlays;
    private PreviewInputRouter? _input;

    private NodeId _hostRoot = NodeId.None;
    private NodeId _mountedRoot = NodeId.None;
    private PreviewAssemblyLoader.LoadedPreviewBundle? _loadedBundle;
    private WowComponent? _liveComponent;
    private readonly List<WowComponent> _mountedHybridComponents = new();
    private readonly List<PreviewExtendedLayoutEvaluator.CompiledSheet> _activeExtendedLayoutSheets = new();
    private readonly Dictionary<string, string> _userPropOverrides = new(StringComparer.Ordinal);
    private Dictionary<string, string>? _liveInitialSignalDefaults;
    private List<PreviewAssemblyLoader.DiscoveredScenario> _scenarios = new();
    private string _activeScenarioId = "default";
    private WowUiDocument? _lastDocument;
    private ResolvedStyleSheet? _lastGlobalHotSheet;

    private string _activeMode = "static-ast";
    private string _statusMessage = "Ready";
    private IReadOnlyList<PreviewDiagnostic> _diagnostics = Array.Empty<PreviewDiagnostic>();
    private PreviewSourceLocation? _inspectHighlight;
    private uint _lastInspectNodeId;
    private string _lastEmittedCursor = "default";
    private PreviewScenarioInfo[]? _cachedScenarioInfos;
    private long _frameSequence;

    // Pixel-hash memoization so unchanged pixels never re-run zlib PNG compression or Base64 encoding
    private bool _hasLastEncodedFrame;
    private ulong _lastEncodedPixelHash;
    private int _lastEncodedPhysW;
    private int _lastEncodedPhysH;
    private string _lastEncodedPngBase64 = string.Empty;

    private int _asyncFrameWakePending;
    private CancellationTokenSource? _buildCts;
    private bool _disposed;

    public PreviewSession(
        string sessionId,
        SkiaFontManager sharedFontManager,
        ReactiveScheduler sharedScheduler,
        OverlayExternalFileResolver resolver,
        Action<PreviewFrameNotification> onFrame,
        Action<PreviewInspectHighlightNotification> onInspectHighlight,
        Action<PreviewStatusNotification> onStatus,
        Action<PreviewRevealSourceNotification> onRevealSource,
        Action<Action> postToSessionThread)
    {
        _sessionId = sessionId;
        _sharedFontManager = sharedFontManager;
        _scheduler = sharedScheduler;
        _scheduler.FrameWorkEnqueued += OnAsyncFrameWorkEnqueued;
        _resolver = resolver;
        _onFrame = onFrame;
        _onInspectHighlight = onInspectHighlight;
        _onStatus = onStatus;
        _onRevealSource = onRevealSource;
        _postToSessionThread = postToSessionThread;
        _theme = PreviewThemeHelper.ResolveTheme(_options.Theme, _options.PrimaryColor);
    }

    public string SessionId => _sessionId;
    public string FilePath => _filePath;
    public PreviewFrameNotification? LastFrame { get; private set; }

    private StyleSheetCache ActiveStyleCache => _loadedBundle?.StyleCache ?? _fallbackStyleCache;

    public PreviewFrameNotification Open(
        string filePath,
        string? source,
        string? workspaceRoot,
        PreviewOptions? options,
        bool allowBackgroundBuild = true)
    {
        var nextFullPath = Path.GetFullPath(filePath);
        if (!string.Equals(_filePath, nextFullPath, StringComparison.OrdinalIgnoreCase))
        {
            _userPropOverrides.Clear();
        }
        _filePath = nextFullPath;
        _workspaceRoot = workspaceRoot;
        _options = SanitizeOptions(options ?? _options);
        _theme = PreviewThemeHelper.ResolveTheme(_options.Theme, _options.PrimaryColor);
        _childDocCache.Clear();

        _currentSource = source ?? (File.Exists(_filePath) ? File.ReadAllText(_filePath) : string.Empty);
        _projectInfo = PreviewAssemblyLoader.TryFindOwningProject(_filePath);
        _resolver.ProjectRoot = _projectInfo?.ProjectDirectory ?? _workspaceRoot ?? Path.GetDirectoryName(_filePath);
        _resolver.SetBuffer(_filePath, _currentSource);

        var parsedDoc = WowUiParser.Parse(_filePath, _currentSource, _resolver);
        _lastDocument = parsedDoc;

        if (string.Equals(_options.Mode, "static", StringComparison.OrdinalIgnoreCase))
        {
            MountStaticAst(parsedDoc, extraDiagnostics: null, statusMessage: "Static AST mode");
            return RenderAndEmitFrame(emitNotification: false);
        }

        // Explicit Mode="live" on standalone zero-.csproj files compiles directly via in-process Roslyn!
        if (_projectInfo is null && string.Equals(_options.Mode, "live", StringComparison.OrdinalIgnoreCase))
        {
            if (TryMountRoslynInMemory(parsedDoc, preservedSignals: null, out var standaloneDiags))
            {
                return RenderAndEmitFrame(emitNotification: false);
            }
            MountStaticAst(parsedDoc, standaloneDiags, statusMessage: "Static AST fallback (in-memory compile failed)");
            return RenderAndEmitFrame(emitNotification: false);
        }

        // Scheme C: Try immediate Live mount if a compiled assembly already exists on disk;
        // otherwise render instant Static AST first and kick off background incremental build.
        if (_projectInfo is not null && File.Exists(_projectInfo.OutputAssemblyPath))
        {
            var dllWriteUtc = File.GetLastWriteTimeUtc(_projectInfo.OutputAssemblyPath);
            var fileWriteUtc = File.Exists(_filePath) ? File.GetLastWriteTimeUtc(_filePath) : DateTime.MinValue;
            var mountedLive = TryMountLiveFromAssembly(_projectInfo.OutputAssemblyPath, parsedDoc, out var liveError);
            if (mountedLive)
            {
                if (source is not null && File.Exists(_filePath))
                {
                    TryApplyUnsavedDiffOnOpen(parsedDoc);
                }

                var frame = RenderAndEmitFrame(emitNotification: false);
                if (allowBackgroundBuild && fileWriteUtc > dllWriteUtc.AddSeconds(1))
                {
                    StartBackgroundBuild(parsedDoc);
                }
                return frame;
            }

            var diag = string.IsNullOrEmpty(liveError)
                ? Array.Empty<PreviewDiagnostic>()
                : [new PreviewDiagnostic("PRV001", liveError, "info", _filePath, 1, 1)];
            MountStaticAst(parsedDoc, diag, statusMessage: "Static AST fallback (building live assembly...)");
            var fallbackFrame = RenderAndEmitFrame(emitNotification: false);
            if (allowBackgroundBuild)
            {
                StartBackgroundBuild(parsedDoc);
            }
            return fallbackFrame;
        }

        // No output DLL exists yet for an unbuilt .csproj: try instant in-process Roslyn hot-compile first!
        if (_projectInfo is not null &&
            !HasFatalParseDiagnostics(parsedDoc) &&
            parsedDoc.TemplateRoot is not null &&
            TryMountRoslynInMemory(parsedDoc, preservedSignals: null, out _))
        {
            return RenderAndEmitFrame(emitNotification: false);
        }

        MountStaticAst(
            parsedDoc,
            extraDiagnostics: null,
            statusMessage: _projectInfo is not null
                ? "Instant Static AST preview (building project...)"
                : "Static AST preview (no owning .csproj found)");
        var initialFrame = RenderAndEmitFrame(emitNotification: false);
        if (allowBackgroundBuild && _projectInfo is not null)
        {
            StartBackgroundBuild(parsedDoc);
        }
        return initialFrame;
    }

    public PreviewFrameNotification UpdateDocument(string filePath, string source, bool triggerRebuild)
    {
        var fullPath = Path.GetFullPath(filePath);
        _resolver.SetBuffer(fullPath, source);
        _childDocCache.Clear();

        var isMainFile = string.Equals(
            OverlayExternalFileResolver.NormalizeKey(fullPath),
            OverlayExternalFileResolver.NormalizeKey(_filePath),
            StringComparison.OrdinalIgnoreCase);

        if (isMainFile)
        {
            if (!triggerRebuild && LastFrame is not null && string.Equals(_currentSource, source, StringComparison.Ordinal))
            {
                return LastFrame;
            }
            _currentSource = source;
        }

        var nextDoc = WowUiParser.Parse(_filePath, _currentSource, _resolver);

        if (string.Equals(_options.Mode, "static", StringComparison.OrdinalIgnoreCase))
        {
            _lastDocument = nextDoc;
            MountStaticAst(nextDoc, extraDiagnostics: null, statusMessage: "Static AST mode");
            return RenderAndEmitFrame(emitNotification: false);
        }

        // Fast-path hot patching when currently in live/hot-patched mode
        if (_liveComponent is not null &&
            _arena is not null &&
            !_mountedRoot.IsNone &&
            _arena.IsAlive(_mountedRoot) &&
            _lastDocument is not null)
        {
            var classification = HotReloadStyleEvaluator.ClassifyChange(_lastDocument, nextDoc);

            if (classification == WowUiChangeClassification.ParseError)
            {
                _diagnostics = ExtractParseDiagnostics(nextDoc);
                _statusMessage = "Syntax error — keeping last valid live frame";
                return RenderAndEmitFrame(emitNotification: false);
            }

            if (classification == WowUiChangeClassification.StyleOnly)
            {
                if (TryHotPatchStyles(nextDoc))
                {
                    _lastDocument = nextDoc;
                    return RenderAndEmitFrame(emitNotification: false);
                }
            }
            else if (classification == WowUiChangeClassification.Structural &&
                     TryHotPatchStaticTemplate(_lastDocument, nextDoc))
            {
                _lastDocument = nextDoc;
                if (triggerRebuild && _projectInfo is not null)
                {
                    StartBackgroundBuild(nextDoc);
                }
                return RenderAndEmitFrame(emitNotification: false);
            }
            else if (classification == WowUiChangeClassification.Unchanged)
            {
                if (triggerRebuild && _projectInfo is not null)
                {
                    StartBackgroundBuild(nextDoc);
                }
                return LastFrame ?? RenderAndEmitFrame(emitNotification: false);
            }
        }

        var prevSignalSnapshot = PreviewPropsInspector.CaptureMutatedSignals(_liveComponent, _liveInitialSignalDefaults);
        _lastDocument = nextDoc;

        // Sub-100ms In-Process Roslyn Incremental Hot Compilation:
        // Compiles structural template, @if/@for, @param, <script>, and .wowui.cs edits directly in memory
        // without requiring disk save, preserving live Signal & Props state!
        IReadOnlyList<PreviewDiagnostic>? roslynDiagnostics = null;
        if ((_projectInfo is not null || string.Equals(_options.Mode, "live", StringComparison.OrdinalIgnoreCase)) &&
            !HasFatalParseDiagnostics(nextDoc) &&
            nextDoc.TemplateRoot is not null)
        {
            if (TryMountRoslynInMemory(nextDoc, prevSignalSnapshot, out roslynDiagnostics))
            {
                return RenderAndEmitFrame(emitNotification: false);
            }
        }

        MountStaticAst(
            nextDoc,
            extraDiagnostics: roslynDiagnostics,
            statusMessage: triggerRebuild
                ? "Rebuilding live component..."
                : (roslynDiagnostics is { Count: > 0 }
                    ? "Static AST fallback (C# compile error in unsaved buffer)"
                    : "Static AST preview (save or Rebuild for live runtime)"));
        var frame = RenderAndEmitFrame(emitNotification: false);

        if (triggerRebuild && _projectInfo is not null && (roslynDiagnostics is null || roslynDiagnostics.Count == 0))
        {
            StartBackgroundBuild(nextDoc);
        }

        return frame;
    }

    public PreviewFrameNotification SetOptions(PreviewOptions newOptions)
    {
        var prev = _options;
        var sanitized = SanitizeOptions(newOptions);
        var modeChanged = !string.Equals(prev.Mode, sanitized.Mode, StringComparison.OrdinalIgnoreCase);
        var scenarioChanged = !string.Equals(prev.ScenarioId, sanitized.ScenarioId, StringComparison.Ordinal);
        var themeChanged = !string.Equals(prev.Theme, sanitized.Theme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prev.PrimaryColor, sanitized.PrimaryColor, StringComparison.OrdinalIgnoreCase);
        var viewportChanged = prev.Width != sanitized.Width
            || prev.Height != sanitized.Height
            || MathF.Abs(prev.Scale - sanitized.Scale) > 0.001f;
        var inspectChanged = prev.InspectEnabled != sanitized.InspectEnabled
            || prev.VectorInspectOverlay != sanitized.VectorInspectOverlay;

        if (!modeChanged && !scenarioChanged && !themeChanged && !viewportChanged && !inspectChanged && LastFrame is not null)
        {
            return LastFrame;
        }

        _options = sanitized;
        if (!sanitized.InspectEnabled)
        {
            _inspectHighlight = null;
            _lastInspectNodeId = 0;
        }

        // Fast path: toggling vector inspect mode on/off requires zero Skia rasterization or PNG re-encode!
        if (inspectChanged &&
            sanitized.VectorInspectOverlay &&
            prev.VectorInspectOverlay &&
            !modeChanged && !scenarioChanged && !themeChanged && !viewportChanged &&
            LastFrame is not null)
        {
            var nextCursor = sanitized.InspectEnabled ? "crosshair" : (_input?.Cursor ?? "default");
            _lastEmittedCursor = nextCursor;
            _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, nextCursor, _inspectHighlight));
            LastFrame = LastFrame with { Cursor = nextCursor, InspectHighlight = _inspectHighlight };
            return LastFrame;
        }

        _theme = PreviewThemeHelper.ResolveTheme(_options.Theme, _options.PrimaryColor);

        if (modeChanged && !string.IsNullOrEmpty(_filePath))
        {
            return Open(_filePath, _currentSource, _workspaceRoot, _options, allowBackgroundBuild: true);
        }

        if (scenarioChanged && _loadedBundle is not null && _lastDocument is not null && _scenarios.Count > 0)
        {
            var chosen = _scenarios.FirstOrDefault(s => string.Equals(s.Info.Id, _options.ScenarioId, StringComparison.Ordinal));
            if (chosen is not null)
            {
                if (!string.IsNullOrWhiteSpace(chosen.Info.Theme))
                {
                    _options = _options with { Theme = PreviewThemeHelper.NormalizeThemeName(chosen.Info.Theme) };
                }
                if (!string.IsNullOrWhiteSpace(chosen.Info.PrimaryColor))
                {
                    _options = _options with { PrimaryColor = chosen.Info.PrimaryColor };
                }
                if (chosen.Info.Width > 0 && chosen.Info.Height > 0)
                {
                    _options = _options with { Width = chosen.Info.Width, Height = chosen.Info.Height };
                }
                _theme = PreviewThemeHelper.ResolveTheme(_options.Theme, _options.PrimaryColor);
                if (TryMountScenarioInstance(_loadedBundle, chosen, _lastDocument, out var err))
                {
                    return RenderAndEmitFrame(emitNotification: false);
                }
                MountStaticAst(
                    _lastDocument,
                    string.IsNullOrEmpty(err) ? null : [new PreviewDiagnostic("PRV002", err, "warning", _filePath, 1, 1)],
                    "Static AST fallback");
                return RenderAndEmitFrame(emitNotification: false);
            }
        }

        if (themeChanged)
        {
            ReapplyTheme();
        }

        return RenderAndEmitFrame(emitNotification: false);
    }

    public PreviewFrameNotification? HandlePointerEvent(PreviewPointerEventParams p)
    {
        if (_arena is null || _layout is null || _input is null)
        {
            return null;
        }

        using var scope = _scheduler.EnterScope();

        if (_options.InspectEnabled)
        {
            if (string.Equals(p.Kind, "leave", StringComparison.OrdinalIgnoreCase))
            {
                if (_inspectHighlight is null && _lastInspectNodeId == 0)
                {
                    return null;
                }
                _inspectHighlight = null;
                _lastInspectNodeId = 0;
                if (_options.VectorInspectOverlay)
                {
                    _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, "crosshair", null));
                    return null;
                }
                return RenderAndEmitFrame(emitNotification: true);
            }

            if (string.Equals(p.Kind, "move", StringComparison.OrdinalIgnoreCase))
            {
                var hit = _layout.HitTest(_arena, _hostRoot, p.X, p.Y);
                var nextNodeId = !hit.IsNone && hit != _hostRoot ? hit.RawValue : 0u;
                if (nextNodeId == _lastInspectNodeId)
                {
                    return null;
                }
                _lastInspectNodeId = nextNodeId;
                _inspectHighlight = nextNodeId != 0
                    ? _sourceMapper.ResolveNodeSource(_arena, hit, _filePath)
                    : null;
                if (_options.VectorInspectOverlay)
                {
                    _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, "crosshair", _inspectHighlight));
                    return null;
                }
                return RenderAndEmitFrame(emitNotification: true);
            }

            if (string.Equals(p.Kind, "down", StringComparison.OrdinalIgnoreCase))
            {
                var hit = _layout.HitTest(_arena, _hostRoot, p.X, p.Y);
                var nextNodeId = !hit.IsNone && hit != _hostRoot ? hit.RawValue : 0u;
                var changed = nextNodeId != _lastInspectNodeId;
                _lastInspectNodeId = nextNodeId;
                if (nextNodeId != 0)
                {
                    _inspectHighlight = _sourceMapper.ResolveNodeSource(_arena, hit, _filePath);
                    if (_inspectHighlight is not null)
                    {
                        _onRevealSource(new PreviewRevealSourceNotification(_sessionId, _inspectHighlight));
                    }
                }
                if (_options.VectorInspectOverlay)
                {
                    if (changed)
                    {
                        _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, "crosshair", _inspectHighlight));
                    }
                    return null;
                }
                return changed ? RenderAndEmitFrame(emitNotification: true) : null;
            }

            return null;
        }

        var kindLower = p.Kind.ToLowerInvariant();
        bool dirty;
        switch (kindLower)
        {
            case "move":
                dirty = _input.OnPointerMove(p.X, p.Y);
                break;
            case "down":
                dirty = _input.OnPointerDown(p.X, p.Y);
                break;
            case "up":
                dirty = _input.OnPointerUp(p.X, p.Y);
                break;
            case "wheel":
                dirty = _input.OnWheel(p.X, p.Y, p.DeltaX, p.DeltaY);
                if (!dirty)
                {
                    // Fallback: scroll the preview host root stage itself when a tall page exceeds viewport height
                    dirty = LayoutStyleTable.ScrollBy(_arena, _hostRoot, p.DeltaX, p.DeltaY);
                    if (dirty) _pipeline?.RequestFrame();
                }
                break;
            case "leave":
                dirty = _input.OnPointerLeave();
                break;
            default:
                return null;
        }

        var cursorUnchanged = string.Equals(_input.Cursor, _lastEmittedCursor, StringComparison.Ordinal);
        if (!dirty && cursorUnchanged && (_pipeline is null || !_pipeline.HasActiveAnimations))
        {
            return null;
        }

        // Fast cursor-only notification in vector-inspect capable clients when only pointer cursor changed on hover
        if (kindLower is "move" or "leave" &&
            !cursorUnchanged &&
            _options.VectorInspectOverlay &&
            (_pipeline is null || !_pipeline.HasActiveAnimations))
        {
            var prevHash = _lastEncodedPixelHash;
            var hadPrev = _hasLastEncodedFrame;
            var frame = RenderAndEmitFrame(emitNotification: false);
            if (hadPrev && _lastEncodedPixelHash == prevHash)
            {
                _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, frame.Cursor, _inspectHighlight));
                return null;
            }
            _onFrame(frame);
            return frame;
        }

        return RenderAndEmitFrame(emitNotification: true, skipEmitIfPixelsAndCursorUnchanged: kindLower is "move" or "leave");
    }

    public PreviewFrameNotification? HandleKeyEvent(PreviewKeyEventParams p)
    {
        if (_input is null)
        {
            return null;
        }

        using var scope = _scheduler.EnterScope();
        var handled = string.Equals(p.Kind, "text", StringComparison.OrdinalIgnoreCase)
            ? _input.OnTextInput(p.Text)
            : _input.OnKeyDown(p.Key, p.Ctrl, p.Shift, p.Alt, p.Meta);

        return handled ? RenderAndEmitFrame(emitNotification: true) : null;
    }

    public PreviewInspectResult InspectAt(float x, float y, bool reveal)
    {
        if (_arena is null || _layout is null || _hostRoot.IsNone || !_arena.IsAlive(_hostRoot))
        {
            return new PreviewInspectResult(Hit: false);
        }

        var hit = _layout.HitTest(_arena, _hostRoot, x, y);
        if (hit.IsNone || hit == _hostRoot || !_arena.IsAlive(hit))
        {
            _inspectHighlight = null;
            return new PreviewInspectResult(Hit: false);
        }

        var loc = _sourceMapper.ResolveNodeSource(_arena, hit, _filePath);
        _inspectHighlight = loc;
        if (reveal && loc is not null)
        {
            _onRevealSource(new PreviewRevealSourceNotification(_sessionId, loc));
        }

        if (_options.VectorInspectOverlay)
        {
            _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, "crosshair", _inspectHighlight));
        }
        else
        {
            RenderAndEmitFrame();
        }
        return new PreviewInspectResult(Hit: true, Box: loc?.Box, Source: loc);
    }

    public PreviewFrameNotification HighlightSourceLine(string filePath, int line)
    {
        if (_arena is null || _hostRoot.IsNone || !_arena.IsAlive(_hostRoot))
        {
            return RenderAndEmitFrame();
        }

        _inspectHighlight = _sourceMapper.FindNodeForSourceLine(_arena, _hostRoot, filePath, line);
        if (_options.VectorInspectOverlay && LastFrame is not null)
        {
            _onInspectHighlight(new PreviewInspectHighlightNotification(_sessionId, _filePath, LastFrame.Cursor, _inspectHighlight));
            LastFrame = LastFrame with { InspectHighlight = _inspectHighlight };
            return LastFrame;
        }
        return RenderAndEmitFrame();
    }

    public PreviewFrameNotification SetProp(string name, string rawValue)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return LastFrame ?? RenderAndEmitFrame(emitNotification: false);
        }

        var trimmedName = name.Trim();
        _userPropOverrides[trimmedName] = rawValue ?? string.Empty;

        using var scope = _scheduler.EnterScope();

        if (_liveComponent is not null &&
            _arena is not null &&
            !_mountedRoot.IsNone &&
            _arena.IsAlive(_mountedRoot))
        {
            var (succeeded, requiresRemount, _) = PreviewPropsInspector.TryMutateLiveMember(
                _liveComponent,
                _scheduler,
                trimmedName,
                rawValue ?? string.Empty);

            if (succeeded && !requiresRemount)
            {
                StyleResolver.ResolveDirtyTree(_arena, _hostRoot);
                if (_overlays is { HasOpenOverlays: true } && !_overlays.OverlayLayerRoot.IsNone && _arena.IsAlive(_overlays.OverlayLayerRoot))
                {
                    StyleResolver.ResolveDirtyTree(_arena, _overlays.OverlayLayerRoot);
                }
                _pipeline?.RequestFrame();
                return RenderAndEmitFrame(emitNotification: false);
            }

            // Mount-time @param or init-only property: fast remount (< 3ms) preserving all live Signal values!
            if (_loadedBundle is not null && _lastDocument is not null && _scenarios.Count > 0)
            {
                var sigSnapshot = PreviewPropsInspector.CaptureMutatedSignals(_liveComponent, _liveInitialSignalDefaults);
                var chosen = _scenarios.FirstOrDefault(s => string.Equals(s.Info.Id, _activeScenarioId, StringComparison.Ordinal))
                    ?? _scenarios[0];
                if (TryMountScenarioInstance(_loadedBundle, chosen, _lastDocument, out _, sigSnapshot))
                {
                    return RenderAndEmitFrame(emitNotification: false);
                }
            }
        }

        if (_lastDocument is not null)
        {
            MountStaticAst(_lastDocument, extraDiagnostics: null, statusMessage: _statusMessage);
        }
        return RenderAndEmitFrame(emitNotification: false);
    }

    public PreviewFrameNotification ResetProps(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            _userPropOverrides.Clear();
        }
        else
        {
            _userPropOverrides.Remove(name.Trim());
        }

        using var scope = _scheduler.EnterScope();
        if (_liveComponent is not null && _loadedBundle is not null && _lastDocument is not null && _scenarios.Count > 0)
        {
            var chosen = _scenarios.FirstOrDefault(s => string.Equals(s.Info.Id, _activeScenarioId, StringComparison.Ordinal))
                ?? _scenarios[0];
            if (TryMountScenarioInstance(_loadedBundle, chosen, _lastDocument, out _))
            {
                return RenderAndEmitFrame(emitNotification: false);
            }
        }

        if (_lastDocument is not null)
        {
            MountStaticAst(_lastDocument, extraDiagnostics: null, statusMessage: _statusMessage);
        }
        return RenderAndEmitFrame(emitNotification: false);
    }

    public async Task<PreviewFrameNotification> RebuildAndRenderAsync(CancellationToken ct)
    {
        _onStatus(new PreviewStatusNotification(
            _sessionId,
            _filePath,
            "building",
            _projectInfo is not null ? $"Hot-compiling {_projectInfo.AssemblyName}..." : "Hot-compiling standalone component..."));

        // 1. Try fast sub-100ms in-process Roslyn incremental compilation first (works for both .csproj and standalone files!)
        var hotResult = await Task.Run(() => PreviewRoslynHotCompiler.Compile(_filePath, _projectInfo, _resolver, ct), ct).ConfigureAwait(false);
        if (hotResult.Succeeded && hotResult.PeBytes is { Length: > 0 })
        {
            var hotTcs = new TaskCompletionSource<PreviewFrameNotification?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _postToSessionThread(() =>
            {
                try
                {
                    var doc = _lastDocument ?? WowUiParser.Parse(_filePath, _currentSource, _resolver);
                    var sigSnapshot = PreviewPropsInspector.CaptureMutatedSignals(_liveComponent, _liveInitialSignalDefaults);
                    var bundle = PreviewAssemblyLoader.LoadInMemoryBundle(
                        hotResult.PeBytes,
                        hotResult.BaseDirectory,
                        hotResult.ReferenceAssemblyPath,
                        ActiveStyleCache);
                    if (TryMountLoadedBundle(bundle, doc, sigSnapshot, out _))
                    {
                        _diagnostics = hotResult.Diagnostics;
                        _statusMessage = $"Live (Roslyn hot-compile {hotResult.ElapsedMs:0} ms)";
                        _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "ready", _statusMessage));
                        hotTcs.TrySetResult(RenderAndEmitFrame(emitNotification: false));
                        return;
                    }
                    bundle.Dispose();
                    hotTcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    hotTcs.TrySetException(ex);
                }
            });

            var hotFrame = await hotTcs.Task.ConfigureAwait(false);
            if (hotFrame is not null)
            {
                return hotFrame;
            }
        }

        if (_projectInfo is null)
        {
            var tcsStandalone = new TaskCompletionSource<PreviewFrameNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
            _postToSessionThread(() =>
            {
                var doc = _lastDocument ?? WowUiParser.Parse(_filePath, _currentSource, _resolver);
                MountStaticAst(doc, extraDiagnostics: hotResult.Diagnostics, statusMessage: "Static AST fallback");
                tcsStandalone.TrySetResult(RenderAndEmitFrame(emitNotification: false));
            });
            return await tcsStandalone.Task.ConfigureAwait(false);
        }

        // 2. Fallback to external `dotnet build` if project relies on custom MSBuild targets/generators
        _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "building", $"Building {_projectInfo.AssemblyName}..."));
        var build = await PreviewAssemblyLoader.BuildProjectAsync(_projectInfo, ct).ConfigureAwait(false);

        var tcs = new TaskCompletionSource<PreviewFrameNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        _postToSessionThread(() =>
        {
            try
            {
                tcs.TrySetResult(ApplyBuildResult(build, emitNotification: false));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private void StartBackgroundBuild(WowUiDocument doc)
    {
        if (_projectInfo is null || _disposed) return;

        CancelPendingBuild();
        var cts = new CancellationTokenSource();
        _buildCts = cts;
        var project = _projectInfo;

        _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "building", $"Building {project.AssemblyName}..."));

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await PreviewAssemblyLoader.BuildProjectAsync(project, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || _disposed) return;

                _postToSessionThread(() =>
                {
                    if (cts.IsCancellationRequested || _disposed) return;
                    ApplyBuildResult(result, emitNotification: true);
                });
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer edit/rebuild.
            }
            catch (Exception ex)
            {
                if (_disposed) return;
                _postToSessionThread(() =>
                {
                    if (_disposed) return;
                    _diagnostics = [new PreviewDiagnostic("BUILD", ex.Message, "error", _filePath, 1, 1)];
                    _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "fallback", $"Build error: {ex.Message}"));
                    RenderAndEmitFrame(emitNotification: true);
                });
            }
        });
    }

    private PreviewFrameNotification ApplyBuildResult(PreviewAssemblyLoader.BuildResult build, bool emitNotification)
    {
        var doc = _lastDocument ?? WowUiParser.Parse(_filePath, _currentSource, _resolver);
        if (build.Succeeded && !string.IsNullOrEmpty(build.OutputAssemblyPath))
        {
            if (TryMountLiveFromAssembly(build.OutputAssemblyPath!, doc, out var err))
            {
                _diagnostics = build.Diagnostics;
                _statusMessage = $"Live ({build.Summary})";
                _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "ready", _statusMessage));
                return RenderAndEmitFrame(emitNotification);
            }

            var combined = new List<PreviewDiagnostic>(build.Diagnostics);
            if (!string.IsNullOrEmpty(err))
            {
                combined.Add(new PreviewDiagnostic("PRV001", err, "warning", _filePath, 1, 1));
            }
            MountStaticAst(doc, combined, "Static AST fallback (live instantiation unavailable)");
            _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "fallback", _statusMessage));
            return RenderAndEmitFrame(emitNotification);
        }

        MountStaticAst(doc, build.Diagnostics, $"Static AST fallback — {build.Summary}");
        _onStatus(new PreviewStatusNotification(_sessionId, _filePath, "fallback", _statusMessage));
        return RenderAndEmitFrame(emitNotification);
    }

    private bool TryMountRoslynInMemory(
        WowUiDocument doc,
        IReadOnlyDictionary<string, (string CurrentValue, string? PreviousInitialDefault)>? preservedSignals,
        out IReadOnlyList<PreviewDiagnostic>? diagnostics)
    {
        var hot = PreviewRoslynHotCompiler.Compile(_filePath, _projectInfo, _resolver);
        diagnostics = hot.Diagnostics;
        if (!hot.Succeeded || hot.PeBytes is not { Length: > 0 })
        {
            return false;
        }

        var bundle = PreviewAssemblyLoader.LoadInMemoryBundle(
            hot.PeBytes,
            hot.BaseDirectory,
            hot.ReferenceAssemblyPath,
            ActiveStyleCache);
        if (!TryMountLoadedBundle(bundle, doc, preservedSignals, out var mountErr))
        {
            bundle.Dispose();
            if (!string.IsNullOrEmpty(mountErr))
            {
                diagnostics = [.. hot.Diagnostics, new PreviewDiagnostic("PRV001", mountErr, "warning", _filePath, 1, 1)];
            }
            return false;
        }

        var kindNote = hot.WasIncrementalHit ? "incremental" : "in-memory";
        _statusMessage = $"Live — Roslyn {kindNote} ({hot.ElapsedMs:0.0} ms)";
        _diagnostics = hot.Diagnostics;
        return true;
    }

    private bool TryMountLiveFromAssembly(string assemblyPath, WowUiDocument doc, out string? error)
    {
        error = null;
        PreviewAssemblyLoader.LoadedPreviewBundle? nextBundle = null;
        try
        {
            nextBundle = PreviewAssemblyLoader.LoadBundle(assemblyPath);
            return TryMountLoadedBundle(nextBundle, doc, preservedSignals: null, out error);
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            if (nextBundle is not null && !ReferenceEquals(_loadedBundle, nextBundle))
            {
                nextBundle.Dispose();
            }
            return false;
        }
    }

    private bool TryMountLoadedBundle(
        PreviewAssemblyLoader.LoadedPreviewBundle nextBundle,
        WowUiDocument doc,
        IReadOnlyDictionary<string, (string CurrentValue, string? PreviousInitialDefault)>? preservedSignals,
        out string? error)
    {
        error = null;
        try
        {
            var componentType = PreviewAssemblyLoader.ResolveComponentType(nextBundle, doc, _filePath);
            if (componentType is null)
            {
                error = $"Type '{doc.Namespace}.{doc.ComponentName}' not found in '{Path.GetFileName(nextBundle.AssemblyPath)}'.";
                nextBundle.Dispose();
                return false;
            }

            var scenarios = PreviewAssemblyLoader.DiscoverScenarios(nextBundle, componentType);
            if (scenarios.Count == 0)
            {
                error = $"Component '{componentType.Name}' requires constructor parameters. Add a static [WowPreview] factory method.";
                nextBundle.Dispose();
                return false;
            }

            var chosen = scenarios.FirstOrDefault(s => string.Equals(s.Info.Id, _options.ScenarioId, StringComparison.Ordinal))
                ?? scenarios[0];

            _scenarios = scenarios;
            _cachedScenarioInfos = new PreviewScenarioInfo[scenarios.Count];
            for (var i = 0; i < scenarios.Count; i++)
            {
                _cachedScenarioInfos[i] = scenarios[i].Info;
            }
            if (!TryMountScenarioInstance(nextBundle, chosen, doc, out error, preservedSignals))
            {
                if (!ReferenceEquals(_loadedBundle, nextBundle))
                {
                    nextBundle.Dispose();
                }
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            if (!ReferenceEquals(_loadedBundle, nextBundle))
            {
                nextBundle.Dispose();
            }
            return false;
        }
    }

    private bool TryMountScenarioInstance(
        PreviewAssemblyLoader.LoadedPreviewBundle bundle,
        PreviewAssemblyLoader.DiscoveredScenario scenario,
        WowUiDocument doc,
        out string? error,
        IReadOnlyDictionary<string, (string CurrentValue, string? PreviousInitialDefault)>? preservedSignals = null)
    {
        error = null;
        ResetRuntimePipeline(disposeBundle: !ReferenceEquals(_loadedBundle, bundle));
        _loadedBundle = bundle;
        _activeScenarioId = scenario.Info.Id;

        using var scope = _scheduler.EnterScope();
        var ambient = new PreviewAssemblyLoader.DesignTimeAmbientServices(
            Overlays: _overlays,
            Focus: _focus,
            Pipeline: _pipeline,
            Bundle: bundle,
            IsTopLevelTarget: true);

        // Merge scenario preset overrides with interactive user Props panel overrides (user overrides take highest priority)
        var effectiveScenario = scenario;
        if (_userPropOverrides.Count > 0)
        {
            var mergedOverrides = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (scenario.PropertyOverrides is not null)
            {
                foreach (var kv in scenario.PropertyOverrides) mergedOverrides[kv.Key] = kv.Value;
            }
            foreach (var kv in _userPropOverrides)
            {
                mergedOverrides[kv.Key] = kv.Value;
            }
            effectiveScenario = scenario with { PropertyOverrides = mergedOverrides };
        }

        var instance = PreviewAssemblyLoader.InstantiateScenario(effectiveScenario, out error, ambient);
        if (instance is null)
        {
            return false;
        }

        try
        {
            _liveComponent = instance;
            _mountedRoot = instance.Mount(_arena!, _hostRoot);
            if (_mountedRoot.IsNone || !_arena!.IsAlive(_mountedRoot))
            {
                error = $"Component '{instance.GetType().Name}' returned an empty root node.";
                return false;
            }

            // Record baseline construction defaults BEFORE applying runtime signal migrations / user overrides
            var freshSignalDefaults = PreviewPropsInspector.ReadAllSignalValues(instance);
            _liveInitialSignalDefaults = freshSignalDefaults;

            // Restore live Signal<T> states (both captured pre-recompile states and user Props panel Signal edits)
            if (preservedSignals is { Count: > 0 })
            {
                PreviewPropsInspector.RestoreMutatedSignals(instance, freshSignalDefaults, preservedSignals);
            }
            if (_userPropOverrides.Count > 0)
            {
                PreviewPropsInspector.ApplyExplicitOverridesToSignals(instance, _userPropOverrides);
            }

            var styleCache = ActiveStyleCache;
            PreviewAssemblyLoader.ApplyThemesToMountedTree(
                bundle,
                _arena,
                _hostRoot,
                instance,
                in _theme,
                styleCache);

            // Smart empty-shell rescue for standalone slot/toast/scroll-threshold/0px-collapsed components
            if (scenario.ApplyDesignTimeSampleContent &&
                (_overlays is null || !_overlays.HasOpenOverlays))
            {
                ConfigureHostRootFraming(Math.Clamp(_options.Width, 160, 3840), Math.Clamp(_options.Height, 120, 2160));
                _layout!.ComputeLayout(_arena, _hostRoot, Math.Clamp(_options.Width, 160, 3840), Math.Clamp(_options.Height, 120, 2160));
                ref readonly var mountedBox = ref _arena.GetBoxModel(_mountedRoot);
                var collapsedToZero = mountedBox.BorderBox.Width <= 2f || mountedBox.BorderBox.Height <= 2f;
                if (collapsedToZero || !HasMeaningfulVisualSubtree(_arena, _mountedRoot, _theme.Alias.ColorBgLayout.Packed))
                {
                    TryRescueVisuallyEmptyStandaloneComponent(bundle, instance, styleCache);
                }
            }

            _sourceMapper.Clear();
            _sourceMapper.IndexLiveComponentTree(instance, _filePath, doc, ResolveChildComponentSource);

            _activeMode = "live";
            _statusMessage = $"Live — {StripArity(instance.GetType().Name)}";
            _lastGlobalHotSheet = null;
            _diagnostics = ExtractParseDiagnostics(doc);
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            try { instance.Dispose(); } catch { }
            _liveComponent = null;
            return false;
        }
    }

    private void TryRescueVisuallyEmptyStandaloneComponent(
        PreviewAssemblyLoader.LoadedPreviewBundle bundle,
        WowComponent instance,
        StyleSheetCache styleCache)
    {
        var type = instance.GetType();
        var simpleName = StripArity(type.Name);

        // 1. Imperative toast / message / notification host components (e.g. AntMessageHost, AntNotificationHost, AdmToast)
        if (TryTriggerImperativeSamplePreviewMethod(instance))
        {
            StyleResolver.ResolveTree(_arena!, _hostRoot);
            if ((_overlays is not null && _overlays.HasOpenOverlays) ||
                HasMeaningfulVisualSubtree(_arena!, _mountedRoot, _theme.Alias.ColorBgLayout.Packed))
            {
                return;
            }
        }

        // 2. Scroll-threshold / hidden-by-default floating controls (e.g. AntBackTop)
        if (TryForceVisibleThresholdProperties(instance))
        {
            try
            {
                instance.Unmount(_arena!);
            }
            catch { }

            _mountedRoot = instance.Mount(_arena!, _hostRoot);
            PreviewAssemblyLoader.ApplyThemesToMountedTree(bundle, _arena!, _hostRoot, instance, in _theme, styleCache);
            if (HasMeaningfulVisualSubtree(_arena!, _mountedRoot, _theme.Alias.ColorBgLayout.Packed))
            {
                return;
            }
        }

        // 3. Slot-based layout / container / provider / badge / spin / watermark / splitter / scroll-area wrappers
        if (instance.DefaultSlot is null)
        {
            try
            {
                instance.Unmount(_arena!);
            }
            catch { }

            instance.DefaultSlot = CreateDesignTimeContainerSlot(simpleName, in _theme);
            _mountedRoot = instance.Mount(_arena!, _hostRoot);
            PreviewAssemblyLoader.ApplyThemesToMountedTree(bundle, _arena!, _hostRoot, instance, in _theme, styleCache);
        }

        // 4. If a container (e.g. AntSplitter, ArcScrollArea) still has 0px height because it expects an explicit parent height,
        //    give its root `flex-grow: 1` so it fills the preview stage cleanly.
        ConfigureHostRootFraming(Math.Clamp(_options.Width, 160, 3840), Math.Clamp(_options.Height, 120, 2160));
        _layout!.ComputeLayout(_arena!, _hostRoot, Math.Clamp(_options.Width, 160, 3840), Math.Clamp(_options.Height, 120, 2160));
        ref readonly var boxAfter = ref _arena!.GetBoxModel(_mountedRoot);
        if (boxAfter.BorderBox.Height <= 2f && (_overlays is null || !_overlays.HasOpenOverlays))
        {
            ref var rootChildSpec = ref _arena.GetLayoutSpec(_mountedRoot);
            rootChildSpec.FlexGrow = 1f;
            _arena.MarkDirty(_mountedRoot, DirtyFlags.Layout | DirtyFlags.Paint);
        }
    }

    private static bool TryTriggerImperativeSamplePreviewMethod(WowComponent instance)
    {
        var type = instance.GetType();
        string[] methodCandidates = ["Info", "Show", "Open", "Enqueue", "Publish"];
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance);
        for (var c = 0; c < methodCandidates.Length; c++)
        {
            for (var m = 0; m < methods.Length; m++)
            {
                var method = methods[m];
                if (!string.Equals(method.Name, methodCandidates[c], StringComparison.Ordinal)) continue;
                var ps = method.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(string)) continue;

                var allTailOptional = true;
                for (var k = 1; k < ps.Length; k++)
                {
                    if (!ps[k].HasDefaultValue && !ps[k].IsOptional && !ps[k].ParameterType.IsValueType && Nullable.GetUnderlyingType(ps[k].ParameterType) is null)
                    {
                        // Allow 2-string overloads like NotificationHost.Info(title, description, ...)
                        if (k == 1 && ps[1].ParameterType == typeof(string)) continue;
                        allTailOptional = false;
                        break;
                    }
                }
                if (!allTailOptional) continue;

                var args = new object?[ps.Length];
                args[0] = $"{StripArity(type.Name)} Preview";
                for (var k = 1; k < ps.Length; k++)
                {
                    if (ps[k].HasDefaultValue) args[k] = ps[k].DefaultValue;
                    else if (ps[k].ParameterType == typeof(string)) args[k] = "Sample notification message.";
                    else if (ps[k].ParameterType.IsValueType) args[k] = Activator.CreateInstance(ps[k].ParameterType);
                    else args[k] = null;
                }

                try
                {
                    method.Invoke(instance, args);
                    return true;
                }
                catch
                {
                    // Ignore incompatible imperative helper overloads.
                }
            }
        }
        return false;
    }

    private static bool TryForceVisibleThresholdProperties(WowComponent instance)
    {
        var changed = false;
        var props = instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        for (var i = 0; i < props.Length; i++)
        {
            var p = props[i];
            if (!p.CanWrite || p.GetIndexParameters().Length != 0) continue;

            if (p.PropertyType == typeof(bool) &&
                (string.Equals(p.Name, "Visible", StringComparison.Ordinal) ||
                 string.Equals(p.Name, "AlwaysVisible", StringComparison.Ordinal) ||
                 string.Equals(p.Name, "Spinning", StringComparison.Ordinal)))
            {
                try { p.SetValue(instance, true); changed = true; } catch { }
            }
            else if ((p.PropertyType == typeof(float) || p.PropertyType == typeof(double) || p.PropertyType == typeof(int)) &&
                     p.Name.Contains("VisibilityHeight", StringComparison.OrdinalIgnoreCase))
            {
                try { p.SetValue(instance, Convert.ChangeType(0, p.PropertyType, System.Globalization.CultureInfo.InvariantCulture)); changed = true; } catch { }
            }
        }
        return changed;
    }

    private static WowSlot CreateDesignTimeContainerSlot(string componentName, in ResolvedTheme theme)
    {
        var fg = theme.Alias.ColorText;
        var fgMuted = theme.Alias.ColorTextSecondary;
        var surfaceBg = theme.Alias.ColorBgContainer;
        var borderCol = theme.Alias.ColorBorder;
        var primary = theme.Alias.ColorPrimary;
        var primaryBg = theme.Alias.ColorPrimaryBg;
        var radius = theme.Alias.BorderRadius;

        return (ref ComponentMountContext ctx, NodeId parent, NodeId _, ref DisposableBag _) =>
        {
            var card = ctx.Arena.CreateNode(ElementTag.Div, "<design-time-slot-card>");
            ctx.Arena.AppendChild(parent, card);
            StyleResolver.SetInlineStyle(ctx.Arena, card, new StyleDeclaration
            {
                IsFlexRow = false,
                Gap = 8f,
                Padding = new EdgeInsets(12f, 16f, 12f, 16f),
                Background = surfaceBg,
                Border = EdgeInsets.All(1f),
                BorderColor = borderCol,
                BorderRadius = radius
            });

            var badgeRow = ctx.Arena.CreateNode(ElementTag.Div, "<design-time-slot-row>");
            ctx.Arena.AppendChild(card, badgeRow);
            StyleResolver.SetInlineStyle(ctx.Arena, badgeRow, new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = 2,
                Gap = 8f
            });

            var pill = ctx.Arena.CreateNode(ElementTag.Span, "<design-time-slot-pill>");
            ctx.Arena.AppendChild(badgeRow, pill);
            StyleResolver.SetInlineStyle(ctx.Arena, pill, new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = 2,
                Padding = EdgeInsets.Symmetric(2f, 8f),
                Background = primaryBg,
                BorderRadius = 4f
            });

            var pillText = ctx.Arena.CreateNode(ElementTag.Text, "<design-time-slot-pill-text>");
            ctx.Arena.AppendChild(pill, pillText);
            ctx.Arena.SetText(pillText, componentName);
            StyleResolver.SetInlineStyle(ctx.Arena, pillText, new StyleDeclaration
            {
                FontSize = 12f,
                Color = primary
            });

            var title = ctx.Arena.CreateNode(ElementTag.Text, "<design-time-slot-title>");
            ctx.Arena.AppendChild(badgeRow, title);
            ctx.Arena.SetText(title, "Slot Container Preview");
            StyleResolver.SetInlineStyle(ctx.Arena, title, new StyleDeclaration
            {
                FontSize = 13f,
                Color = fg
            });

            var desc = ctx.Arena.CreateNode(ElementTag.Text, "<design-time-slot-desc>");
            ctx.Arena.AppendChild(card, desc);
            ctx.Arena.SetText(desc, "Projected <slot /> content renders inside this container.");
            StyleResolver.SetInlineStyle(ctx.Arena, desc, new StyleDeclaration
            {
                FontSize = 12f,
                Color = fgMuted
            });
        };
    }

    internal static bool HasMeaningfulVisualSubtree(NodeArena arena, NodeId root, uint stageBgPacked)
    {
        if (root.IsNone || !arena.IsAlive(root)) return false;

        var stack = new Stack<NodeId>(16);
        stack.Push(root);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!arena.IsAlive(cur)) continue;

            if (!string.IsNullOrWhiteSpace(arena.GetText(cur)))
            {
                return true;
            }

            if (VectorPathTable.For(arena).TryGet(arena, cur, out var vecSpec) && vecSpec is { Layers.Length: > 0 })
            {
                return true;
            }

            if (arena.GetTag(cur) is ElementTag.Image or ElementTag.Input)
            {
                ref readonly var sp = ref arena.GetLayoutSpec(cur);
                if ((sp.HasExplicitWidth && sp.Width > 0f) || (sp.HasExplicitHeight && sp.Height > 0f))
                {
                    return true;
                }
            }

            ref readonly var vis = ref arena.GetVisualStyle(cur);
            ref readonly var spec = ref arena.GetLayoutSpec(cur);
            var hasPositiveSize = (spec.HasExplicitWidth && spec.Width > 1f && spec.HasExplicitHeight && spec.Height > 1f)
                || (spec.HasExplicitHeight && spec.Height > 1f && (spec.FlexGrow > 0f || cur != root));

            if (hasPositiveSize)
            {
                var bgAlpha = (byte)(vis.BackgroundRgba & 0xFF);
                if (bgAlpha > 8 && vis.BackgroundRgba != stageBgPacked)
                {
                    return true;
                }

                var hasBorder = (spec.Border.Top > 0f || spec.Border.Right > 0f || spec.Border.Bottom > 0f || spec.Border.Left > 0f)
                    && ((vis.BorderColorRgba & 0xFF) > 8);
                if (hasBorder)
                {
                    return true;
                }
            }

            var child = arena.GetTopology(cur).FirstChild;
            while (!child.IsNone)
            {
                stack.Push(child);
                child = arena.GetTopology(child).NextSibling;
            }
        }

        return false;
    }

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private void MountStaticAst(
        WowUiDocument doc,
        IReadOnlyList<PreviewDiagnostic>? extraDiagnostics,
        string statusMessage)
    {
        EnsurePreviewBundleLoadedForHybrid();
        ResetRuntimePipeline(disposeBundle: false);

        using var scope = _scheduler.EnterScope();
        _sourceMapper.Clear();
        var ambient = new PreviewAssemblyLoader.DesignTimeAmbientServices(
            Overlays: _overlays,
            Focus: _focus,
            Pipeline: _pipeline,
            Bundle: _loadedBundle,
            IsTopLevelTarget: false);

        var rootOverrides = PreviewPropsInspector.ConvertStringOverridesForScope(_userPropOverrides);
        var staticResult = StaticAstPreviewRenderer.Render(
            _arena!,
            _hostRoot,
            _filePath,
            _currentSource,
            in _theme,
            _resolver,
            _sourceMapper,
            _loadedBundle,
            ActiveStyleCache,
            ambient,
            rootOverrides);

        _mountedRoot = staticResult.RootNode;
        _activeExtendedLayoutSheets.Clear();
        for (var i = 0; i < staticResult.ExtendedLayoutSheets.Count; i++)
        {
            _activeExtendedLayoutSheets.Add(staticResult.ExtendedLayoutSheets[i]);
        }
        _mountedHybridComponents.Clear();
        for (var i = 0; i < staticResult.MountedHybridComponents.Count; i++)
        {
            _mountedHybridComponents.Add(staticResult.MountedHybridComponents[i]);
        }

        _activeMode = "static-ast";
        _statusMessage = statusMessage;

        var combined = new List<PreviewDiagnostic>(staticResult.Diagnostics.Count + (extraDiagnostics?.Count ?? 0));
        if (extraDiagnostics is not null) combined.AddRange(extraDiagnostics);
        combined.AddRange(staticResult.Diagnostics);
        _diagnostics = combined;
    }

    private void EnsurePreviewBundleLoadedForHybrid()
    {
        if (_projectInfo is null || !File.Exists(_projectInfo.OutputAssemblyPath))
        {
            if (_loadedBundle is not null)
            {
                _loadedBundle.Dispose();
                _loadedBundle = null;
            }
            return;
        }

        var expectedFullPath = Path.GetFullPath(_projectInfo.OutputAssemblyPath);
        if (_loadedBundle is not null)
        {
            var writeUtc = File.GetLastWriteTimeUtc(expectedFullPath);
            if (string.Equals(_loadedBundle.AssemblyPath, expectedFullPath, StringComparison.OrdinalIgnoreCase) &&
                _loadedBundle.AssemblyWriteUtc == writeUtc)
            {
                return;
            }

            _loadedBundle.Dispose();
            _loadedBundle = null;
        }

        try
        {
            _loadedBundle = PreviewAssemblyLoader.LoadBundle(expectedFullPath);
        }
        catch
        {
            // Pure zero-build static fallback remains fully functional without a compiled DLL.
        }
    }

    private void TryApplyUnsavedDiffOnOpen(WowUiDocument liveBufferDoc)
    {
        try
        {
            var diskSource = File.ReadAllText(_filePath);
            if (string.Equals(diskSource, _currentSource, StringComparison.Ordinal)) return;

            var diskDoc = WowUiParser.Parse(_filePath, diskSource, _resolver);
            var cls = HotReloadStyleEvaluator.ClassifyChange(diskDoc, liveBufferDoc);
            if (cls == WowUiChangeClassification.StyleOnly)
            {
                TryHotPatchStyles(liveBufferDoc);
            }
            else if (cls == WowUiChangeClassification.Structural)
            {
                TryHotPatchStaticTemplate(diskDoc, liveBufferDoc);
            }
        }
        catch
        {
            // Ignore best-effort diff on open.
        }
    }

    private bool TryHotPatchStyles(WowUiDocument nextDoc)
    {
        if (_arena is null || _mountedRoot.IsNone || !_arena.IsAlive(_mountedRoot))
        {
            return false;
        }

        using var scope = _scheduler.EnterScope();
        var scopeId = StyleResolver.GetNodeScope(_arena, _mountedRoot);
        var tokenResolver = new PreviewTokenResolver(nextDoc, in _theme, _loadedBundle, _resolver);
        var eval = HotReloadStyleEvaluator.EvaluateDocument(nextDoc, scopeId, in _theme, tokenResolver);
        if (!eval.Succeeded || eval.StyleSheet is null)
        {
            _diagnostics = eval.Diagnostics
                .Select(d => new PreviewDiagnostic(d.Code, d.Message, "error", d.FilePath ?? _filePath, Math.Max(1, d.Line), Math.Max(1, d.Column)))
                .ToArray();
            _statusMessage = "Style error — keeping last valid styles";
            return true;
        }

        HotReloadStyleApplier.ApplySubtree(_arena, _mountedRoot, eval.StyleSheet, _lastGlobalHotSheet);
        if (_overlays is { HasOpenOverlays: true } && !_overlays.OverlayLayerRoot.IsNone && _arena.IsAlive(_overlays.OverlayLayerRoot))
        {
            HotReloadStyleApplier.ApplySubtree(_arena, _overlays.OverlayLayerRoot, eval.StyleSheet, _lastGlobalHotSheet);
        }
        if (!eval.StyleSheet.IsScoped)
        {
            _lastGlobalHotSheet = eval.StyleSheet;
        }

        var extSheet = PreviewExtendedLayoutEvaluator.Compile(nextDoc, scopeId, in _theme, tokenResolver);
        _activeExtendedLayoutSheets.RemoveAll(s => s.ScopeId == (nextDoc.StyleScoped ? scopeId : (ushort)0));
        if (extSheet is not null)
        {
            _activeExtendedLayoutSheets.Add(extSheet);
            PreviewExtendedLayoutEvaluator.ApplyTree(_arena, _hostRoot, _activeExtendedLayoutSheets);
        }

        _activeMode = "hot-patched";
        _statusMessage = $"Hot-patched styles ({eval.ElapsedMs:0.0} ms, state preserved)";
        _diagnostics = Array.Empty<PreviewDiagnostic>();
        _pipeline?.RequestFrame();
        return true;
    }

    private sealed record TemplateNodePatch(
        int[]? ExactPath,
        WowTemplateElement PrevElement,
        string? NewText,
        string[]? OldClasses,
        string[]? NewClasses,
        string? NewId,
        List<(string Name, string Value)>? DataAttributes);

    private bool TryHotPatchStaticTemplate(WowUiDocument prevDoc, WowUiDocument nextDoc)
    {
        if (_arena is null || _mountedRoot.IsNone || !_arena.IsAlive(_mountedRoot))
        {
            return false;
        }

        if (prevDoc.TemplateRoot is null || nextDoc.TemplateRoot is null) return false;
        if (!string.Equals(prevDoc.ScriptCode, nextDoc.ScriptCode, StringComparison.Ordinal)) return false;
        if (prevDoc.Params.Count != nextDoc.Params.Count || prevDoc.Imports.Count != nextDoc.Imports.Count) return false;

        var patches = new List<TemplateNodePatch>();
        var stack = new List<int>(8);
        if (!DiffStaticElements(prevDoc.TemplateRoot, nextDoc.TemplateRoot, stack, pathExact: true, patches))
        {
            return false;
        }

        if (patches.Count == 0)
        {
            return false;
        }

        var sw = Stopwatch.StartNew();
        using var scope = _scheduler.EnterScope();
        var appliedCount = 0;

        for (var i = 0; i < patches.Count; i++)
        {
            var patch = patches[i];
            var target = patch.ExactPath is not null
                ? ResolveNodeByPath(_arena, _mountedRoot, patch.ExactPath)
                : PreviewSourceMapper.FindLiveNodeForAstElement(_arena, _mountedRoot, patch.PrevElement);
            if (target.IsNone || !_arena.IsAlive(target)) continue;

            appliedCount++;
            if (patch.NewText is not null)
            {
                _arena.SetText(target, patch.NewText);
            }

            if (patch.NewId is not null)
            {
                StyleResolver.SetElementId(_arena, target, patch.NewId);
            }

            if (patch.DataAttributes is not null)
            {
                for (var d = 0; d < patch.DataAttributes.Count; d++)
                {
                    StyleResolver.SetDataAttribute(_arena, target, patch.DataAttributes[d].Name, patch.DataAttributes[d].Value);
                }
            }

            if (patch.OldClasses is not null || patch.NewClasses is not null)
            {
                if (patch.OldClasses is not null)
                {
                    for (var r = 0; r < patch.OldClasses.Length; r++)
                    {
                        _arena.ToggleClass(target, CssAtomRegistry.Intern(patch.OldClasses[r]), false);
                    }
                }
                if (patch.NewClasses is not null)
                {
                    for (var a = 0; a < patch.NewClasses.Length; a++)
                    {
                        _arena.ToggleClass(target, CssAtomRegistry.Intern(patch.NewClasses[a]), true);
                    }
                }
            }

            if (patch.OldClasses is not null || patch.NewClasses is not null || patch.NewId is not null || patch.DataAttributes is not null)
            {
                StyleResolver.ResolveNode(_arena, target);
                _arena.MarkDirty(target, DirtyFlags.Layout | DirtyFlags.Paint);
            }
        }

        if (appliedCount == 0)
        {
            return false;
        }

        var styleChanged = !string.Equals(prevDoc.StyleRaw, nextDoc.StyleRaw, StringComparison.Ordinal);
        if (styleChanged)
        {
            TryHotPatchStyles(nextDoc);
        }

        sw.Stop();
        _activeMode = "hot-patched";
        _statusMessage = $"Hot-patched template ({appliedCount} node(s), {sw.Elapsed.TotalMilliseconds:0.0} ms, state preserved)";
        _diagnostics = ExtractParseDiagnostics(nextDoc);
        if (_liveComponent is not null)
        {
            _sourceMapper.IndexLiveComponentTree(_liveComponent, _filePath, nextDoc, ResolveChildComponentSource);
        }
        _pipeline?.RequestFrame();
        return true;
    }

    private static bool DiffStaticElements(
        WowTemplateElement prev,
        WowTemplateElement next,
        List<int> path,
        bool pathExact,
        List<TemplateNodePatch> patches)
    {
        if (!string.Equals(prev.Tag, next.Tag, StringComparison.Ordinal) ||
            prev.IsCustomComponent != next.IsCustomComponent)
        {
            return false;
        }

        // Allow unchanged custom components (e.g. <AntButton />, <ArcCard />) inside live-patched templates!
        if (prev.IsCustomComponent)
        {
            return AreTemplateElementsEquivalent(prev, next);
        }

        if (prev.ChildNodes.Count != next.ChildNodes.Count)
        {
            return false;
        }

        if (prev.AttributeNodes.Count != next.AttributeNodes.Count) return false;
        string[]? oldClasses = null;
        string[]? newClasses = null;
        string? newId = null;
        List<(string Name, string Value)>? changedDataAttrs = null;

        for (var i = 0; i < prev.AttributeNodes.Count; i++)
        {
            var pa = prev.AttributeNodes[i];
            var na = next.AttributeNodes[i];
            if (!string.Equals(pa.Name, na.Name, StringComparison.Ordinal) || pa.Kind != na.Kind || pa.IsExpression != na.IsExpression)
            {
                return false;
            }
            if (!string.Equals(pa.Value, na.Value, StringComparison.Ordinal))
            {
                if (pa.Kind != WowAttributeKind.Static || pa.IsExpression)
                {
                    return false;
                }

                if (string.Equals(pa.Name, "class", StringComparison.Ordinal))
                {
                    oldClasses = pa.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    newClasses = na.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
                else if (string.Equals(pa.Name, "id", StringComparison.OrdinalIgnoreCase))
                {
                    newId = na.Value;
                }
                else if (pa.Name.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
                {
                    (changedDataAttrs ??= new List<(string, string)>()).Add((na.Name, na.Value));
                }
                else
                {
                    return false;
                }
            }
        }

        string? newText = null;
        if (prev.Children.Count == 0 && !string.Equals(prev.TextContent, next.TextContent, StringComparison.Ordinal))
        {
            if ((prev.TextContent?.Contains('{', StringComparison.Ordinal) ?? false) ||
                (next.TextContent?.Contains('{', StringComparison.Ordinal) ?? false))
            {
                return false;
            }
            newText = next.TextContent ?? string.Empty;
        }

        if (newText is not null || oldClasses is not null || newClasses is not null || newId is not null || changedDataAttrs is not null)
        {
            patches.Add(new TemplateNodePatch(
                pathExact ? [.. path] : null,
                prev,
                newText,
                oldClasses,
                newClasses,
                newId,
                changedDataAttrs));
        }

        var childArenaIndex = 0;
        var childrenPathExact = pathExact;
        for (var i = 0; i < prev.ChildNodes.Count; i++)
        {
            var pChild = prev.ChildNodes[i];
            var nChild = next.ChildNodes[i];
            if (pChild.Kind != nChild.Kind) return false;

            if (pChild is WowTemplateElement pEl && nChild is WowTemplateElement nEl)
            {
                if (pEl.IsCustomComponent)
                {
                    if (!AreTemplateElementsEquivalent(pEl, nEl)) return false;
                    childArenaIndex++;
                    continue;
                }

                path.Add(childArenaIndex);
                if (!DiffStaticElements(pEl, nEl, path, childrenPathExact, patches))
                {
                    return false;
                }
                path.RemoveAt(path.Count - 1);
                childArenaIndex++;
            }
            else if (pChild is WowTemplateTextNode pt && nChild is WowTemplateTextNode nt)
            {
                if (!string.Equals(pt.Text, nt.Text, StringComparison.Ordinal))
                {
                    // Mixed inline text sibling changed when parent has child elements: require full update
                    if (prev.Children.Count > 0) return false;
                }
            }
            else
            {
                // Dynamic control flow (@if / @for / @switch / <slot> / {interp}): allow when completely unchanged!
                if (!AreTemplateNodesEquivalent(pChild, nChild))
                {
                    return false;
                }
                // Dynamic blocks may materialize 0..N arena nodes, so subsequent siblings in this parent use AST->live matching
                childrenPathExact = false;
            }
        }

        return true;
    }

    private static bool AreTemplateNodesEquivalent(WowTemplateNode a, WowTemplateNode b)
    {
        if (a.Kind != b.Kind) return false;
        return (a, b) switch
        {
            (WowTemplateTextNode ta, WowTemplateTextNode tb) => string.Equals(ta.Text, tb.Text, StringComparison.Ordinal),
            (WowTemplateInterpolationNode ia, WowTemplateInterpolationNode ib) => string.Equals(ia.Expression, ib.Expression, StringComparison.Ordinal),
            (WowTemplateElement ea, WowTemplateElement eb) => AreTemplateElementsEquivalent(ea, eb),
            (WowIfNode ifa, WowIfNode ifb) => AreIfNodesEquivalent(ifa, ifb),
            (WowForNode fa, WowForNode fb) => string.Equals(fa.ItemVariable, fb.ItemVariable, StringComparison.Ordinal)
                && string.Equals(fa.IndexVariable, fb.IndexVariable, StringComparison.Ordinal)
                && string.Equals(fa.SourceExpression, fb.SourceExpression, StringComparison.Ordinal)
                && string.Equals(fa.KeyExpression, fb.KeyExpression, StringComparison.Ordinal)
                && AreNodeListsEquivalent(fa.Body, fb.Body),
            (WowSwitchNode sa, WowSwitchNode sb) => AreSwitchNodesEquivalent(sa, sb),
            (WowSlotNode sla, WowSlotNode slb) => string.Equals(sla.Name, slb.Name, StringComparison.Ordinal)
                && AreNodeListsEquivalent(sla.FallbackChildren, slb.FallbackChildren),
            _ => false
        };
    }

    private static bool AreTemplateElementsEquivalent(WowTemplateElement a, WowTemplateElement b)
    {
        if (!string.Equals(a.Tag, b.Tag, StringComparison.Ordinal) ||
            a.IsCustomComponent != b.IsCustomComponent ||
            !string.Equals(a.TextContent, b.TextContent, StringComparison.Ordinal) ||
            a.AttributeNodes.Count != b.AttributeNodes.Count ||
            a.ChildNodes.Count != b.ChildNodes.Count)
        {
            return false;
        }

        for (var i = 0; i < a.AttributeNodes.Count; i++)
        {
            var aa = a.AttributeNodes[i];
            var ab = b.AttributeNodes[i];
            if (!string.Equals(aa.Name, ab.Name, StringComparison.Ordinal) ||
                aa.Kind != ab.Kind ||
                aa.IsExpression != ab.IsExpression ||
                aa.IsBooleanShorthand != ab.IsBooleanShorthand ||
                !string.Equals(aa.Value, ab.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return AreNodeListsEquivalent(a.ChildNodes, b.ChildNodes);
    }

    private static bool AreIfNodesEquivalent(WowIfNode a, WowIfNode b)
    {
        if (a.Branches.Count != b.Branches.Count) return false;
        for (var i = 0; i < a.Branches.Count; i++)
        {
            if (a.Branches[i].IsElse != b.Branches[i].IsElse ||
                !string.Equals(a.Branches[i].Condition, b.Branches[i].Condition, StringComparison.Ordinal) ||
                !AreNodeListsEquivalent(a.Branches[i].Body, b.Branches[i].Body))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreSwitchNodesEquivalent(WowSwitchNode a, WowSwitchNode b)
    {
        if (!string.Equals(a.Expression, b.Expression, StringComparison.Ordinal) ||
            a.Cases.Count != b.Cases.Count)
        {
            return false;
        }
        for (var i = 0; i < a.Cases.Count; i++)
        {
            if (a.Cases[i].IsDefault != b.Cases[i].IsDefault ||
                !string.Equals(a.Cases[i].CaseExpression, b.Cases[i].CaseExpression, StringComparison.Ordinal) ||
                !AreNodeListsEquivalent(a.Cases[i].Body, b.Cases[i].Body))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AreNodeListsEquivalent(List<WowTemplateNode> a, List<WowTemplateNode> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!AreTemplateNodesEquivalent(a[i], b[i])) return false;
        }
        return true;
    }

    private static NodeId ResolveNodeByPath(NodeArena arena, NodeId root, int[] path)
    {
        var cur = root;
        for (var i = 0; i < path.Length; i++)
        {
            var idx = path[i];
            var child = arena.GetTopology(cur).FirstChild;
            for (var step = 0; step < idx && !child.IsNone; step++)
            {
                child = arena.GetTopology(child).NextSibling;
            }
            if (child.IsNone) return NodeId.None;
            cur = child;
        }
        return cur;
    }

    private void ReapplyTheme()
    {
        if (_arena is null || _hostRoot.IsNone) return;

        using var scope = _scheduler.EnterScope();
        var styleCache = ActiveStyleCache;
        ThemeAmbient.Publish(_arena, in _theme, styleCache);

        if (_liveComponent is not null && _loadedBundle is not null)
        {
            PreviewAssemblyLoader.ApplyThemesToMountedTree(
                _loadedBundle,
                _arena,
                _hostRoot,
                _liveComponent,
                in _theme,
                styleCache);

            if (string.Equals(_activeMode, "hot-patched", StringComparison.Ordinal) && _lastDocument is not null)
            {
                TryHotPatchStyles(_lastDocument);
            }
        }
        else if (_lastDocument is not null)
        {
            MountStaticAst(_lastDocument, _diagnostics, _statusMessage);
        }
    }

    private PreviewFrameNotification RenderAndEmitFrame(
        bool emitNotification = true,
        bool skipEmitIfPixelsAndCursorUnchanged = false)
    {
        EnsurePipelineInitialized();

        var sw = Stopwatch.StartNew();
        using var scope = _scheduler.EnterScope();

        var logicalW = Math.Clamp(_options.Width, 160, 3840);
        var logicalH = Math.Clamp(_options.Height, 120, 2160);
        var scale = Math.Clamp(_options.Scale, 0.5f, 3f);
        var physW = Math.Max(1, (int)MathF.Round(logicalW * scale));
        var physH = Math.Max(1, (int)MathF.Round(logicalH * scale));

        if (_backend!.SurfacePhysicalWidth != physW ||
            _backend.SurfacePhysicalHeight != physH ||
            MathF.Abs(_backend.SurfaceScaleFactor - scale) > 0.001f)
        {
            _backend.OnSurfaceChanged(physW, physH, scale);
        }

        ConfigureHostRootFraming(logicalW, logicalH);

        ref var rootVis = ref _arena!.GetVisualStyle(_hostRoot);
        rootVis.BackgroundRgba = _theme.Alias.ColorBgLayout.Packed;

        _pipeline!.ClearColorRgba = _theme.Alias.ColorBgLayout.Packed;
        _pipeline.OverlayPaintHook = (!_options.VectorInspectOverlay && _inspectHighlight?.Box is { } box)
            ? dl => PaintInspectOverlay(dl, box)
            : null;
        _pipeline.RequestFrame();
        _pipeline.TickFrame(_hostRoot, logicalW, logicalH, scale, deltaMs: 16.0);

        // Settle finite entrance animations/transitions (e.g., Modal/Dialog/Drawer/InViewTitle `0% { opacity: 0 } -> 100% { opacity: 1 }`)
        // so design-time preview snapshots display the resting visible UI rather than t=0ms transparent frames.
        if (!skipEmitIfPixelsAndCursorUnchanged && _pipeline.HasActiveAnimations)
        {
            _pipeline.RequestFrame();
            _pipeline.TickFrame(_hostRoot, logicalW, logicalH, scale, deltaMs: 600.0);
        }

        // Settle anchored portal overlays (Tooltip, Popover, Popconfirm, Dropdown, Select) on first frame
        if (_overlays is { HasOpenOverlays: true } &&
            _overlays.SyncActiveAnchors(new LayoutRect(0f, 0f, logicalW, logicalH)) > 0)
        {
            StyleResolver.ResolveDirtyTree(_arena, _hostRoot);
            _pipeline.RequestFrame();
            _pipeline.TickFrame(_hostRoot, logicalW, logicalH, scale, deltaMs: 16.0);
        }

        var cursor = _options.InspectEnabled ? "crosshair" : (_input?.Cursor ?? "default");
        var cursorUnchanged = string.Equals(cursor, _lastEmittedCursor, StringComparison.Ordinal);

        var pixelSpan = _backend.PixelBufferRgba;
        var pixelHash = ComputeFastPixelHash(pixelSpan, physW, physH);
        var pixelsIdentical = _hasLastEncodedFrame &&
                              pixelHash == _lastEncodedPixelHash &&
                              physW == _lastEncodedPhysW &&
                              physH == _lastEncodedPhysH &&
                              _lastEncodedPngBase64.Length > 0;

        if (skipEmitIfPixelsAndCursorUnchanged && pixelsIdentical && cursorUnchanged && LastFrame is not null)
        {
            return null!;
        }

        string base64;
        if (pixelsIdentical)
        {
            base64 = _lastEncodedPngBase64;
        }
        else
        {
            var pngBytes = _backend.EncodeSnapshotPngBytes() ?? Array.Empty<byte>();
            base64 = Convert.ToBase64String(pngBytes);
            _hasLastEncodedFrame = true;
            _lastEncodedPixelHash = pixelHash;
            _lastEncodedPhysW = physW;
            _lastEncodedPhysH = physH;
            _lastEncodedPngBase64 = base64;
        }

        sw.Stop();

        var nodeCount = CountAliveNodes(_arena, _hostRoot, _nodeCountStack);
        var seq = ++_frameSequence;
        var scenarioInfos = _cachedScenarioInfos ??
            [new PreviewScenarioInfo("default", $"Default ({_lastDocument?.ComponentName ?? "Component"})", "default")];

        _lastEmittedCursor = cursor;

        var props = PreviewPropsInspector.CollectProps(_liveComponent, _lastDocument, _resolver, _userPropOverrides);

        var notification = new PreviewFrameNotification(
            SessionId: _sessionId,
            FilePath: _filePath,
            FrameSequence: seq,
            Mode: _activeMode,
            StatusMessage: _statusMessage,
            PngBase64: base64,
            LogicalWidth: logicalW,
            LogicalHeight: logicalH,
            PhysicalWidth: physW,
            PhysicalHeight: physH,
            Scale: scale,
            RenderMs: Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            NodeCount: nodeCount,
            ComponentName: _lastDocument?.ComponentName ?? Path.GetFileNameWithoutExtension(_filePath),
            Cursor: cursor,
            Theme: PreviewThemeHelper.NormalizeThemeName(_options.Theme),
            PrimaryColor: _options.PrimaryColor,
            Scenarios: scenarioInfos,
            ActiveScenarioId: _activeScenarioId,
            Diagnostics: _diagnostics,
            InspectHighlight: _inspectHighlight,
            Props: props);

        LastFrame = notification;
        if (emitNotification)
        {
            _onFrame(notification);
        }
        return notification;
    }

    private static ulong ComputeFastPixelHash(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (rgba.IsEmpty) return 0UL;

        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        var hash = fnvOffset ^ ((ulong)width << 32) ^ (uint)height;
        var words = MemoryMarshal.Cast<byte, ulong>(rgba);
        var len = words.Length;

        // Unrolled 64-bit word scan across the entire pixel buffer (~0.18 ms for 1920x1200 RGBA8888, zero false positives)
        var i = 0;
        for (; i + 4 <= len; i += 4)
        {
            hash = (hash ^ words[i]) * fnvPrime;
            hash = (hash ^ words[i + 1]) * fnvPrime;
            hash = (hash ^ words[i + 2]) * fnvPrime;
            hash = (hash ^ words[i + 3]) * fnvPrime;
        }
        for (; i < len; i++)
        {
            hash = (hash ^ words[i]) * fnvPrime;
        }

        for (var b = len * 8; b < rgba.Length; b++)
        {
            hash = (hash ^ rgba[b]) * fnvPrime;
        }

        return hash;
    }

    private static void PaintInspectOverlay(DisplayList dl, PreviewBoxModel box)
    {
        var rect = new LayoutRect(box.X, box.Y, Math.Max(1f, box.Width), Math.Max(1f, box.Height));
        dl.DrawRect(rect, new ColorRgba(22, 119, 255, 42).Packed);
        dl.DrawBorderRRect(rect, radius: 2f, strokeWidth: 1.5f, new ColorRgba(22, 119, 255, 235).Packed);
    }

    private void OnAsyncFrameWorkEnqueued()
    {
        // Only wake from background threads (e.g. AsyncImageLoader / NodeImageBinding completions);
        // synchronous UI-thread operations flush directly inside RenderAndEmitFrame.
        if (_disposed || _scheduler.CheckAccess())
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _asyncFrameWakePending, 1, 0) != 0)
        {
            return;
        }

        _postToSessionThread(() =>
        {
            Interlocked.Exchange(ref _asyncFrameWakePending, 0);
            if (_disposed || _arena is null || _pipeline is null)
            {
                return;
            }
            RenderAndEmitFrame(emitNotification: true, skipEmitIfPixelsAndCursorUnchanged: true);
        });
    }

    private void EnsurePipelineInitialized()
    {
        _backend ??= new SkiaWasmRenderBackend(sharedFontManager: _sharedFontManager);

        if (_arena is not null && _pipeline is not null)
        {
            return;
        }

        _arena = new NodeArena(512);
        _layout = new FlexLayoutEngine { TextMeasurer = _backend.TextMeasurer };
        var animations = new AnimationController();
        animations.AttachToArena(_arena);

        _pipeline = new RenderFramePipeline(_arena, _scheduler, _layout, _backend)
        {
            CaretBlinkEnabled = false,
            Animations = animations
        };

        _ambientHandles.Add(FileDialogAmbient.Register(_arena, _fileDialogs));
        _ambientHandles.Add(InputServicesAmbient.Register(
            _arena,
            clipboard: _clipboard,
            imeBridge: null,
            textMeasurer: _layout.TextMeasurer));
        ThemeAmbient.Publish(_arena, in _theme, ActiveStyleCache);

        _hostRoot = _arena.CreateNode(ElementTag.Root, "PreviewHostRoot");
        _focus = new FocusManager(_arena);
        _overlays = PortalOverlayManager.Create(_arena, _hostRoot, _focus);
        _input = new PreviewInputRouter(_arena, _hostRoot, _layout, _pipeline, _focus, _overlays);
        _pipeline.StyleRecalcHook = () =>
        {
            if (_arena is not null && !_hostRoot.IsNone && _arena.IsAlive(_hostRoot))
            {
                StyleResolver.ResolveDirtyTree(_arena, _hostRoot);
                if (_activeExtendedLayoutSheets.Count > 0)
                {
                    PreviewExtendedLayoutEvaluator.ApplyTree(_arena, _hostRoot, _activeExtendedLayoutSheets);
                }
            }
        };
    }

    private void ConfigureHostRootFraming(int logicalW, int logicalH)
    {
        ref var rootSpec = ref _arena!.GetLayoutSpec(_hostRoot);
        rootSpec.IsFlexRow = false;
        rootSpec.HasExplicitWidth = true;
        rootSpec.HasExplicitHeight = true;
        rootSpec.Width = logicalW;
        rootSpec.Height = logicalH;

        var isStandaloneControl = false;
        var isFullWidthControl = false;

        if (!_mountedRoot.IsNone && _arena.IsAlive(_mountedRoot) &&
            (_overlays is null || !_overlays.HasOpenOverlays))
        {
            var tag = _arena.GetTag(_mountedRoot);
            ref readonly var childSpec = ref _arena.GetLayoutSpec(_mountedRoot);
            var ext = LayoutStyleTable.GetStyle(_arena, _mountedRoot);

            if (tag is ElementTag.Button or ElementTag.Input or ElementTag.Span or ElementTag.Text or ElementTag.Path or ElementTag.Image)
            {
                var wantsFullWidth = childSpec.FlexGrow > 0f
                    || (ext.Width.IsPercent && ext.Width.Value >= 80f)
                    || (childSpec.HasExplicitWidth && childSpec.Width >= logicalW * 0.85f);
                if (wantsFullWidth)
                {
                    isFullWidthControl = true;
                }
                else
                {
                    isStandaloneControl = true;
                }
            }
            else if (tag == ElementTag.Div &&
                     childSpec.FlexGrow <= 0f &&
                     !ext.Height.IsPercent &&
                     !(childSpec.HasExplicitHeight && childSpec.Height >= logicalH * 0.85f))
            {
                if (!childSpec.HasExplicitWidth && !ext.Width.IsPercent && childSpec.HasExplicitHeight && childSpec.Height > 0f && childSpec.Height <= 56f)
                {
                    isFullWidthControl = true;
                }
                else if (IsIntrinsicControlRootDiv(_arena, _mountedRoot, in ext, logicalW))
                {
                    isStandaloneControl = true;
                }
            }
        }

        var hostDecl = new StyleDeclaration
        {
            IsFlexRow = false,
            Width = logicalW,
            Height = logicalH,
            Background = _theme.Alias.ColorBgLayout,
            Color = _theme.Alias.ColorText
        };

        if (isStandaloneControl)
        {
            hostDecl.AlignItems = 2;      // Center horizontally so intrinsic control width is preserved
            hostDecl.JustifyContent = 1;  // Center vertically on the component stage
            hostDecl.Padding = EdgeInsets.All(24f);
        }
        else if (isFullWidthControl)
        {
            hostDecl.AlignItems = 0;      // Stretch block-width controls inside stage padding
            hostDecl.JustifyContent = 1;
            hostDecl.Padding = EdgeInsets.All(24f);
        }
        else
        {
            hostDecl.AlignItems = 0;
            hostDecl.JustifyContent = 0;
            hostDecl.Padding = EdgeInsets.Zero;
        }

        StyleResolver.SetInlineStyle(_arena, _hostRoot, hostDecl);
        StyleResolver.ResolveDirtyTree(_arena, _hostRoot);
    }

    private static bool IsIntrinsicControlRootDiv(
        NodeArena arena,
        NodeId node,
        in ExtendedLayoutStyle ext,
        int viewportW)
    {
        ref readonly var spec = ref arena.GetLayoutSpec(node);
        if (ext.Width.IsPercent || (spec.HasExplicitWidth && spec.Width >= viewportW * 0.85f))
        {
            return false;
        }

        if (spec.HasExplicitWidth && spec.Width > 0f && spec.Width <= viewportW * 0.75f)
        {
            return true;
        }

        foreach (var atom in arena.GetClassAtoms(node))
        {
            var cls = CssAtomRegistry.GetName(atom);
            if (string.IsNullOrEmpty(cls)) continue;
            if (cls.EndsWith("-switch", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-checkbox-wrapper", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-checkbox", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-radio-wrapper", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-radio", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-tag", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-badge", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-avatar", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-segmented", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-enum-selector", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-rate", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-stepper", StringComparison.OrdinalIgnoreCase) ||
                cls.EndsWith("-chip", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("-chart", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void ResetRuntimePipeline(bool disposeBundle)
    {
        if (_arena is not null)
        {
            using var scope = _scheduler.EnterScope();
            if (_liveComponent is not null)
            {
                try
                {
                    _liveComponent.Unmount(_arena);
                    _liveComponent.Dispose();
                }
                catch
                {
                    // Ignore component teardown errors during preview reload.
                }
                _liveComponent = null;
            }

            for (var i = _mountedHybridComponents.Count - 1; i >= 0; i--)
            {
                try
                {
                    _mountedHybridComponents[i].Unmount(_arena);
                    _mountedHybridComponents[i].Dispose();
                }
                catch
                {
                    // Ignore hybrid child teardown errors during preview reload.
                }
            }
            _mountedHybridComponents.Clear();
        }
        else
        {
            _liveComponent = null;
            _mountedHybridComponents.Clear();
        }

        for (var i = _ambientHandles.Count - 1; i >= 0; i--)
        {
            try { _ambientHandles[i].Dispose(); } catch { }
        }
        _ambientHandles.Clear();

        _activeExtendedLayoutSheets.Clear();
        _mountedRoot = NodeId.None;
        _lastGlobalHotSheet = null;
        _inspectHighlight = null;
        _lastInspectNodeId = 0;
        _lastEmittedCursor = "default";

        // Intentionally preserve `_backend` (`SkiaWasmRenderBackend`) and `ActiveStyleCache` across remounts
        // so SKSurface native memory, shaped paragraphs, text measurements, and 380+ library stylesheets stay warm;
        // clear only per-arena RepaintBoundary SKPicture entries whose NodeId indices restart in the new NodeArena.
        _backend?.InvalidateLayerCache();
        _pipeline = null;
        _input = null;
        _overlays = null;
        _focus = null;
        _layout = null;
        _arena = null;
        _hostRoot = NodeId.None;

        if (disposeBundle && _loadedBundle is not null)
        {
            _loadedBundle.Dispose();
            _loadedBundle = null;
        }

        EnsurePipelineInitialized();
    }

    private (string? FilePath, WowUiDocument? Document) ResolveChildComponentSource(Type componentType)
    {
        var typeKey = componentType.FullName ?? componentType.Name;
        if (_childDocCache.TryGetValue(typeKey, out var cached))
        {
            return cached;
        }

        var searchRoot = _projectInfo?.ProjectDirectory ?? _workspaceRoot ?? Path.GetDirectoryName(_filePath);
        var simpleName = StripArity(componentType.Name);
        var index = _resolver.GetProjectWowUiIndex(searchRoot);
        if (index.TryGetValue(simpleName, out var foundPath) &&
            _resolver.TryGetFileText(foundPath, out var src))
        {
            var fsPath = foundPath.Replace('/', Path.DirectorySeparatorChar);
            var parsed = WowUiParser.Parse(fsPath, src, _resolver);
            _childDocCache[typeKey] = (fsPath, parsed);
            return (fsPath, parsed);
        }

        return (null, null);
    }

    private static bool HasFatalParseDiagnostics(WowUiDocument doc)
    {
        for (var i = 0; i < doc.Diagnostics.Count; i++)
        {
            if (doc.Diagnostics[i].Severity == WowDiagnosticSeverity.Error)
            {
                return true;
            }
        }
        return false;
    }

    private PreviewDiagnostic[] ExtractParseDiagnostics(WowUiDocument doc)
    {
        if (doc.Diagnostics.Count == 0) return Array.Empty<PreviewDiagnostic>();
        var list = new PreviewDiagnostic[doc.Diagnostics.Count];
        for (var i = 0; i < doc.Diagnostics.Count; i++)
        {
            var d = doc.Diagnostics[i];
            list[i] = new PreviewDiagnostic(
                d.Code,
                d.Message,
                d.Severity switch
                {
                    WowDiagnosticSeverity.Error => "error",
                    WowDiagnosticSeverity.Warning => "warning",
                    _ => "info"
                },
                string.IsNullOrEmpty(d.FilePath) ? _filePath : d.FilePath,
                Math.Max(1, d.Line),
                Math.Max(1, d.Column));
        }
        return list;
    }

    private static int CountAliveNodes(NodeArena arena, NodeId root, Stack<NodeId> stack)
    {
        if (root.IsNone || !arena.IsAlive(root)) return 0;
        var count = 0;
        stack.Clear();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!arena.IsAlive(n)) continue;
            count++;
            var c = arena.GetTopology(n).FirstChild;
            while (!c.IsNone)
            {
                stack.Push(c);
                c = arena.GetTopology(c).NextSibling;
            }
        }
        return count;
    }

    private static PreviewOptions SanitizeOptions(PreviewOptions opts)
    {
        return new PreviewOptions(
            Theme: PreviewThemeHelper.NormalizeThemeName(opts.Theme),
            PrimaryColor: string.IsNullOrWhiteSpace(opts.PrimaryColor) ? null : opts.PrimaryColor.Trim(),
            Width: opts.Width > 0 ? Math.Clamp(opts.Width, 160, 3840) : 960,
            Height: opts.Height > 0 ? Math.Clamp(opts.Height, 120, 2160) : 640,
            Scale: opts.Scale > 0f ? Math.Clamp(opts.Scale, 0.5f, 3f) : 1f,
            ScenarioId: string.IsNullOrWhiteSpace(opts.ScenarioId) ? null : opts.ScenarioId.Trim(),
            InspectEnabled: opts.InspectEnabled,
            Mode: string.IsNullOrWhiteSpace(opts.Mode) ? "auto" : opts.Mode.Trim().ToLowerInvariant(),
            VectorInspectOverlay: opts.VectorInspectOverlay);
    }

    private void CancelPendingBuild()
    {
        var prev = Interlocked.Exchange(ref _buildCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingBuild();
        _scheduler.FrameWorkEnqueued -= OnAsyncFrameWorkEnqueued;

        if (_arena is not null)
        {
            using var scope = _scheduler.EnterScope();
            if (_liveComponent is not null)
            {
                try
                {
                    _liveComponent.Unmount(_arena);
                    _liveComponent.Dispose();
                }
                catch { }
                _liveComponent = null;
            }
            for (var i = _mountedHybridComponents.Count - 1; i >= 0; i--)
            {
                try
                {
                    _mountedHybridComponents[i].Unmount(_arena);
                    _mountedHybridComponents[i].Dispose();
                }
                catch { }
            }
            _mountedHybridComponents.Clear();
        }

        for (var i = _ambientHandles.Count - 1; i >= 0; i--)
        {
            try { _ambientHandles[i].Dispose(); } catch { }
        }
        _ambientHandles.Clear();
        _activeExtendedLayoutSheets.Clear();

        _backend?.Dispose();
        _backend = null;
        _loadedBundle?.Dispose();
        _loadedBundle = null;
    }
}
