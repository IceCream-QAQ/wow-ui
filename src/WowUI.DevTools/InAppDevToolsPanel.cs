using System.Diagnostics;
using System.Globalization;
using WowUI.Controls;
using WowUI.Core;
using WowUI.DevTools.Protocol;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.DevTools;

/// <summary>Active top-level workspace tab displayed inside <see cref="InAppDevToolsPanel"/>.</summary>
public enum DevToolsTab : byte
{
    /// <summary>Interactive Hybrid/Component/Node tree, Properties explorer, 4-edge Box Model, Styles cascade, and Content editor.</summary>
    Elements = 0,

    /// <summary>Active theme hash, algorithms, motion toggle, primary color palette, and semantic color swatches.</summary>
    Tokens = 1,

    /// <summary>Live FPS, recent frame-time timeline, 6-stage proportional breakdown, and RepaintBoundary hit rate.</summary>
    Perf = 2,

    /// <summary>Live Working Set, Managed Heap, Force GC, Heap Snapshot Diff, Arena/GPU progress bars, and trend sparkline.</summary>
    Memory = 3,

    /// <summary>Reversible session Change Ledger with <c>.wowui</c> Go-to-Source links and CSS / AI Markdown export.</summary>
    Changes = 4
}

/// <summary>Inspector sub-tab inside the Elements workspace of <see cref="InAppDevToolsPanel"/>.</summary>
public enum DevToolsElementsSubTab : byte
{
    /// <summary>Live <c>element.style</c> declaration editor with autocomplete and in-place editable matched CSS cascade rules.</summary>
    Styles = 0,

    /// <summary>Interactive 4-edge inline Box Model (<c>ThicknessEditor</c>) and Flex alignment controls.</summary>
    Computed = 1,

    /// <summary>Alias for <see cref="Computed"/> (OpenDevTools-style Layout &amp; 4-edge Box Model tab).</summary>
    Layout = Computed,

    /// <summary>Live element text, debug name, CSS classes, <c>data-*</c> attributes, and DOM tree mutation tools.</summary>
    Content = 2,

    /// <summary>Categorized typed property explorer (Pinned, Component <c>@param</c>/<c>Signal</c>, Layout, Spacing, Appearance, Typography).</summary>
    Properties = 3
}

/// <summary>Hierarchy projection mode for the Elements tree in <see cref="InAppDevToolsPanel"/>.</summary>
public enum DevToolsTreeMode : byte
{
    /// <summary>Displays <c>.wowui</c> component boundaries inline alongside underlying visual nodes.</summary>
    Hybrid = 0,

    /// <summary>Filters the tree down to mounted <c>.wowui</c> / <see cref="WowComponent"/> boundaries only.</summary>
    Components = 1,

    /// <summary>Displays raw <see cref="NodeArena"/> retained visual nodes.</summary>
    Nodes = 2
}

/// <summary>Viewport docking edge for <see cref="InAppDevToolsPanel"/>.</summary>
public enum DevToolsDockPosition : byte
{
    /// <summary>Docked along the right edge of the viewport.</summary>
    Right = 0,

    /// <summary>Docked along the bottom edge of the viewport.</summary>
    Bottom = 1
}

/// <summary>
/// OpenDevTools &amp; Chrome-F12-grade native DevTools workbench rendered 100% directly by WowUI on GPU (zero HTML/browser).
/// Supports both in-window docking (Right / Bottom, Float / Split) and undocking into an independent native GPU window,
/// zero-destroy pooled node updates (no focus loss or re-entrant dead-node hazards), browser-style live temporary preview
/// as you type or hover options (<c>Esc</c> reverts, <c>Enter</c>/Blur commits), categorized rich <c>Properties</c> explorer,
/// 4-edge inline <c>BoxModel</c>, 2D HSV + Design Token color picker, zero-reflection <c>.wowui</c> component <c>@param</c>
/// editing, virtualized Hybrid/Components/Nodes tree, Live Change Ledger, and runtime popup/animation freeze controls.
/// </summary>
public sealed partial class InAppDevToolsPanel : WowComponent
{
    /// <summary>Component CSS scope key isolating DevTools panel styles from the inspected application.</summary>
    public static readonly ComponentStyleKey StyleKey = ComponentStyleKey.Register("WowUI.InAppDevToolsPanel");

    private const int PanelZIndex = 9000;
    private const float DefaultRightWidth = 480f;
    private const float DefaultBottomHeight = 330f;
    private const float BarTrackWidth = 376f;
    private const float TreeRowHeight = 24f;
    private const int VirtualTreeWindowSize = 240;

    private static readonly ushort ClassPanel = CssAtomRegistry.Intern("wdt-panel");
    private static readonly ushort ClassSplitter = CssAtomRegistry.Intern("wdt-splitter");
    private static readonly ushort ClassSplitterActive = CssAtomRegistry.Intern("wdt-splitter-active");
    private static readonly ushort ClassMainShell = CssAtomRegistry.Intern("wdt-main-shell");
    private static readonly ushort ClassHeader = CssAtomRegistry.Intern("wdt-header");
    private static readonly ushort ClassTitle = CssAtomRegistry.Intern("wdt-title");
    private static readonly ushort ClassToolBtn = CssAtomRegistry.Intern("wdt-tool-btn");
    private static readonly ushort ClassToolBtnActive = CssAtomRegistry.Intern("wdt-tool-btn-active");
    private static readonly ushort ClassToolBtnCyan = CssAtomRegistry.Intern("wdt-tool-btn-cyan");
    private static readonly ushort ClassToolBtnMagenta = CssAtomRegistry.Intern("wdt-tool-btn-magenta");
    private static readonly ushort ClassToolBtnAmber = CssAtomRegistry.Intern("wdt-tool-btn-amber");
    private static readonly ushort ClassCloseBtn = CssAtomRegistry.Intern("wdt-close-btn");
    private static readonly ushort ClassTabBar = CssAtomRegistry.Intern("wdt-tab-bar");
    private static readonly ushort ClassTabBtn = CssAtomRegistry.Intern("wdt-tab-btn");
    private static readonly ushort ClassTabBtnActive = CssAtomRegistry.Intern("wdt-tab-btn-active");
    private static readonly ushort ClassSubTabBar = CssAtomRegistry.Intern("wdt-subtab-bar");
    private static readonly ushort ClassSubTabBtn = CssAtomRegistry.Intern("wdt-subtab-btn");
    private static readonly ushort ClassSubTabBtnActive = CssAtomRegistry.Intern("wdt-subtab-btn-active");
    private static readonly ushort ClassBody = CssAtomRegistry.Intern("wdt-body");
    private static readonly ushort ClassSplitRow = CssAtomRegistry.Intern("wdt-split-row");
    private static readonly ushort ClassSplitPane = CssAtomRegistry.Intern("wdt-split-pane");
    private static readonly ushort ClassCard = CssAtomRegistry.Intern("wdt-card");
    private static readonly ushort ClassCardTitle = CssAtomRegistry.Intern("wdt-card-title");
    private static readonly ushort ClassTreeScroll = CssAtomRegistry.Intern("wdt-tree-scroll");
    private static readonly ushort ClassTreeRow = CssAtomRegistry.Intern("wdt-tree-row");
    private static readonly ushort ClassTreeRowSelected = CssAtomRegistry.Intern("wdt-tree-row-selected");
    private static readonly ushort ClassTreeRowHidden = CssAtomRegistry.Intern("wdt-tree-row-hidden");
    private static readonly ushort ClassTreeRowComponent = CssAtomRegistry.Intern("wdt-tree-row-comp");
    private static readonly ushort ClassActionBtn = CssAtomRegistry.Intern("wdt-action-btn");
    private static readonly ushort ClassActionBtnActive = CssAtomRegistry.Intern("wdt-action-btn-active");
    private static readonly ushort ClassActionBtnWarn = CssAtomRegistry.Intern("wdt-action-btn-warn");
    private static readonly ushort ClassMiniBtn = CssAtomRegistry.Intern("wdt-mini-btn");
    private static readonly ushort ClassCheckBtn = CssAtomRegistry.Intern("wdt-check-btn");
    private static readonly ushort ClassCheckBtnOff = CssAtomRegistry.Intern("wdt-check-btn-off");
    private static readonly ushort ClassRow = CssAtomRegistry.Intern("wdt-row");
    private static readonly ushort ClassMetaText = CssAtomRegistry.Intern("wdt-meta-text");
    private static readonly ushort ClassMutedText = CssAtomRegistry.Intern("wdt-muted-text");
    private static readonly ushort ClassOverriddenText = CssAtomRegistry.Intern("wdt-overridden-text");
    private static readonly ushort ClassPropKey = CssAtomRegistry.Intern("wdt-prop-key");
    private static readonly ushort ClassPropVal = CssAtomRegistry.Intern("wdt-prop-val");
    private static readonly ushort ClassRuleBlock = CssAtomRegistry.Intern("wdt-rule-block");
    private static readonly ushort ClassRuleSelector = CssAtomRegistry.Intern("wdt-rule-selector");
    private static readonly ushort ClassDeclRow = CssAtomRegistry.Intern("wdt-decl-row");
    private static readonly ushort ClassInput = CssAtomRegistry.Intern("wdt-input");
    private static readonly ushort ClassInputPlaceholder = CssAtomRegistry.Intern("wdt-input-placeholder");
    private static readonly ushort ClassInputFocused = CssAtomRegistry.Intern("wdt-input-focused");
    private static readonly ushort ClassInputInvalid = CssAtomRegistry.Intern("wdt-input-invalid");
    private static readonly ushort ClassChip = CssAtomRegistry.Intern("wdt-chip");
    private static readonly ushort ClassStatusBar = CssAtomRegistry.Intern("wdt-status-bar");
    private static readonly ushort ClassSwatchRow = CssAtomRegistry.Intern("wdt-swatch-row");

    private static readonly ColorRgba PanelBg = new(17, 20, 27, 255);
    private static readonly ColorRgba PanelBorder = new(48, 57, 74, 255);
    private static readonly ColorRgba CardBg = new(22, 27, 38, 255);
    private static readonly ColorRgba CardBorder = new(41, 50, 68, 255);
    private static readonly ColorRgba TreeBg = new(13, 17, 23, 255);
    private static readonly ColorRgba RuleBg = new(16, 20, 29, 255);
    private static readonly ColorRgba InputBg = new(11, 14, 20, 255);
    private static readonly ColorRgba AccentBlue = new(64, 150, 255, 255);
    private static readonly ColorRgba AccentLightBlue = new(145, 202, 255, 255);
    private static readonly ColorRgba AccentCyan = new(54, 207, 201, 255);
    private static readonly ColorRgba AccentGreen = new(82, 196, 26, 255);
    private static readonly ColorRgba AccentAmber = new(250, 173, 20, 255);
    private static readonly ColorRgba AccentRed = new(255, 77, 79, 255);
    private static readonly ColorRgba AccentPurple = new(179, 127, 235, 255);
    private static readonly ColorRgba TextPrimary = new(230, 236, 245, 255);
    private static readonly ColorRgba TextMuted = new(142, 155, 176, 255);
    private static readonly ColorRgba TextDim = new(96, 108, 128, 255);

    private static readonly ColorRgba StageInputColor = ColorRgba.FromHex("#597EF7");
    private static readonly ColorRgba StageReactiveColor = ColorRgba.FromHex("#B37FEB");
    private static readonly ColorRgba StageStyleColor = ColorRgba.FromHex("#F759AB");
    private static readonly ColorRgba StageLayoutColor = ColorRgba.FromHex("#FFA940");
    private static readonly ColorRgba StagePaintColor = ColorRgba.FromHex("#73D13D");
    private static readonly ColorRgba StageGpuColor = ColorRgba.FromHex("#36CFC9");

    private static readonly string[] StyleColorPalette =
    [
        "#1677FF", "#722ED1", "#13C2C2", "#52C41A", "#FAAD14", "#F5222D"
    ];

    private static readonly string[] BrandColorPalette =
    [
        "#1677FF", "#722ED1", "#13C2C2", "#52C41A", "#FA541C", "#EB2F96"
    ];

    private static readonly double[] SpeedScaleCycle = [1.0, 0.25, 0.1, 2.0];

    private sealed record RuleEditTarget(ushort ScopeId, int SheetIndex, int RuleIndex, string Selector);

    private readonly record struct FlatTreeEntry(
        ElementNodeDto Node,
        int Depth,
        bool HasChildren,
        bool IsCollapsed);

    private sealed class PooledTreeRow
    {
        public required NodeId RowNode;
        public required NodeId FoldHotspotNode;
        public uint TargetNodeId;
        public bool HasChildren;
    }

    private sealed class PooledBreadcrumbSlot
    {
        public required NodeId SepNode;
        public required NodeId ButtonNode;
        public uint TargetNodeId;
    }

    private readonly DevToolsAgent _agent;
    private readonly Func<NodeId> _inspectedRootProvider;
    private readonly List<NodeId> _elementRowNodes = new(64);
    private readonly List<uint> _elementRowTargetIds = new(64);
    private readonly List<FlatTreeEntry> _flatTreeEntries = new(128);
    private readonly List<PooledTreeRow> _treeRowPool = new(64);
    private readonly List<PooledBreadcrumbSlot> _breadcrumbPool = new(10);
    private readonly HashSet<uint> _collapsedNodeIds = [];
    private readonly HashSet<NodeId> _scrubLabelNodes = [];
    private readonly List<NodeId> _trackedVectorNodes = new(16);
    private readonly NodeId[] _tabButtons = new NodeId[5];
    private readonly NodeId[] _elementsSubTabButtons = new NodeId[4];
    private readonly NodeId[] _treeModeButtons = new NodeId[3];

    private IClipboard _clipboard = new InMemoryClipboard();
    private RenderFramePipeline? _panelPipeline;
    private NodeArena? _arena;
    private ResolvedStyleSheet? _panelSheet;
    private NodeId _splitterNode = NodeId.None;
    private NodeId _mainShell = NodeId.None;
    private NodeId _bodyContainer = NodeId.None;
    private NodeId _statusBarText = NodeId.None;
    private NodeId _pauseBadgeButton = NodeId.None;
    private float _savedTreeScrollY;
    private float _savedInspectorScrollY;

    // Retained Elements Workspace handles (persist across Refresh() to preserve focus & eliminate dead-node hazards!)
    private bool _hasRetainedElementsWorkspace;
    private bool _retainedHorizontalSplit;
    private NodeId _elementsWorkspaceRoot = NodeId.None;
    private NodeId _treeScrollNode = NodeId.None;
    private NodeId _treeEmptyLabelNode = NodeId.None;
    private NodeId _treeTopSpacerNode = NodeId.None;
    private NodeId _treeRowsHostNode = NodeId.None;
    private NodeId _treeBotSpacerNode = NodeId.None;
    private NodeId _inspectorScrollNode = NodeId.None;
    private NodeId _foldButtonNode = NodeId.None;
    private NodeId _breadcrumbHost = NodeId.None;
    private NodeId _breadcrumbHintNode = NodeId.None;
    private NodeId _breadcrumbEllipsisNode = NodeId.None;
    private NodeId _hideToolbarButton = NodeId.None;
    private NodeId _selectedIdentityText = NodeId.None;
    private NodeId _selectedSourceButton = NodeId.None;
    private string? _selectedSourceFile;
    private int _selectedSourceLine;
    private NodeId _propertiesPaneHost = NodeId.None;
    private NodeId _computedPaneHost = NodeId.None;
    private NodeId _stylesPaneHost = NodeId.None;
    private NodeId _contentPaneHost = NodeId.None;

    // Header buttons
    private NodeId _pickerButton = NodeId.None;
    private NodeId _undoButton = NodeId.None;
    private NodeId _redoButton = NodeId.None;
    private NodeId _boundsButton = NodeId.None;
    private NodeId _repaintButton = NodeId.None;
    private NodeId _freezePopupsButton = NodeId.None;
    private NodeId _clockSpeedButton = NodeId.None;
    private NodeId _clockFreezeButton = NodeId.None;
    private NodeId _clockStepButton = NodeId.None;
    private NodeId _splitButton = NodeId.None;
    private NodeId _dockButton = NodeId.None;
    private NodeId _undockButton = NodeId.None;
    private NodeId _webButton = NodeId.None;
    private NodeId _closeButton = NodeId.None;

    // Tab controls
    private NodeId _themeLightButton = NodeId.None;
    private NodeId _themeDarkButton = NodeId.None;
    private NodeId _themeCompactButton = NodeId.None;
    private NodeId _opacityDownButton = NodeId.None;
    private NodeId _opacityUpButton = NodeId.None;
    private NodeId _resetStyleButton = NodeId.None;
    private NodeId _copyCssButton = NodeId.None;
    private NodeId _forceGcButton = NodeId.None;
    private NodeId _takeMemorySnapshotButton = NodeId.None;

    // Native live inputs
    private DevToolsInlineInput? _searchInput;
    private DevToolsInlineInput? _cssPropInput;
    private DevToolsInlineInput? _cssValInput;
    private NodeId _cssApplyButton = NodeId.None;
    private DevToolsInlineInput? _textContentInput;
    private NodeId _textApplyButton = NodeId.None;
    private DevToolsInlineInput? _nameInput;
    private DevToolsInlineInput? _addClassInput;
    private DevToolsInlineInput? _attrNameInput;
    private DevToolsInlineInput? _attrValInput;

    // Persistent drafts across refresh cycles
    private string _searchQuery = string.Empty;
    private string _cssPropDraft = "background";
    private string _cssValDraft = "#722ED1";
    private string _attrNameDraft = "data-state";
    private string _attrValDraft = "active";
    private string _statusMessage = "Ready — F12 DevTools (Live preview as you type/hover, Esc revert, Enter/Blur commit)";
    private RuleEditTarget? _activeRuleEditTarget;

    // Resize drag state
    private bool _isDraggingSplitter;
    private float _dragStartPointer;
    private float _dragStartSize;

    // Optional viewport-split root padding restoration state
    private bool _splitViewport;
    private bool _isUndockedWindow;
    private bool _isRefreshPaused;
    private bool _hasAppliedSplitPadding;
    private NodeId _splitRootNode = NodeId.None;
    private StyleDeclaration? _savedRootInlineBeforeSplit;

    private NodeId _lastObservedSelected = NodeId.None;
    private bool _lastObservedBounds;
    private bool _lastObservedRepaint;
    private bool _lastObservedPicker;
    private bool _isRefreshing;
    private bool _overlaySubscribed;
    private DevToolsTab _activeTab = DevToolsTab.Elements;
    private DevToolsElementsSubTab _activeElementsSubTab = DevToolsElementsSubTab.Properties;
    private DevToolsTreeMode _treeMode = DevToolsTreeMode.Hybrid;
    private DevToolsDockPosition _dockPosition = DevToolsDockPosition.Right;
    private float _panelSize = DefaultRightWidth;
    private MemoryTelemetryDto? _baselineMemorySnapshot;

    /// <summary>Creates an unmounted native DevTools panel bound to <paramref name="agent"/>.</summary>
    public InAppDevToolsPanel(DevToolsAgent agent, Func<NodeId> inspectedRootProvider)
    {
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _inspectedRootProvider = inspectedRootProvider ?? throw new ArgumentNullException(nameof(inspectedRootProvider));
    }

    /// <summary>True while this panel is mounted inside a <see cref="NodeArena"/>.</summary>
    public bool IsOpen => !RootNode.IsNone && _arena is not null && _arena.IsAlive(RootNode);

    /// <summary>Currently active top-level tab inside the panel.</summary>
    public DevToolsTab ActiveTab => _activeTab;

    /// <summary>Currently active inspector sub-tab inside the Elements workspace.</summary>
    public DevToolsElementsSubTab ActiveElementsSubTab => _activeElementsSubTab;

    /// <summary>Current hierarchy projection mode (<c>Hybrid</c>, <c>Components</c>, or <c>Nodes</c>) of the Elements tree.</summary>
    public DevToolsTreeMode TreeMode
    {
        get => _treeMode;
        set
        {
            if (_treeMode == value) return;
            _treeMode = value;
            _savedTreeScrollY = 0f;
            if (IsOpen && _activeTab == DevToolsTab.Elements)
            {
                UpdateTreeModeButtonStates();
                RebuildTreeRowsOnly();
            }
        }
    }

    /// <summary>
    /// Optional render pipeline owning this panel's own window when undocked into an independent secondary window.
    /// Defaults to <see cref="DevToolsAgent.Pipeline"/> when docked in-app.
    /// </summary>
    public RenderFramePipeline? PanelPipeline
    {
        get => _panelPipeline;
        set => _panelPipeline = value;
    }

    /// <summary>
    /// True when this panel is mounted as the full-bleed root of an independent secondary DevTools window
    /// rather than docked along an edge of the inspected host window.
    /// </summary>
    public bool IsUndockedWindow
    {
        get => _isUndockedWindow;
        set
        {
            if (_isUndockedWindow == value) return;
            _isUndockedWindow = value;
            if (IsOpen && _arena is not null)
            {
                ApplyRootPositioning(_arena, RootNode);
                SyncViewportSplitPadding();
                ForceRebuildBody();
            }
        }
    }

    /// <summary>
    /// Task-Manager-style live refresh pause (toggled while holding <c>Ctrl</c> or clicking the status bar pause chip).
    /// </summary>
    public bool IsRefreshPaused
    {
        get => _isRefreshPaused;
        set
        {
            if (_isRefreshPaused == value) return;
            _isRefreshPaused = value;
            UpdatePauseIndicator();
            if (!value && IsOpen)
            {
                Refresh();
            }
            else
            {
                RequestPanelFrame();
            }
        }
    }

    /// <summary>Pinned baseline memory snapshot used for live leak/growth diffing in the Memory tab.</summary>
    public MemoryTelemetryDto? BaselineMemorySnapshot => _baselineMemorySnapshot;

    /// <summary>Clipboard integration used by Copy CSS, Change Ledger export, and input Copy/Cut/Paste shortcuts.</summary>
    public IClipboard Clipboard
    {
        get => _clipboard;
        set => _clipboard = value ?? new InMemoryClipboard();
    }

    /// <summary>Optional loopback HTTP URL of an active <see cref="DevToolsRemoteServer"/> shown in the header.</summary>
    public string? RemoteEndpointUrl { get; set; }

    /// <summary>Optional callback invoked when the user clicks the header <c>Web</c> button to launch the browser F12 view.</summary>
    public Action? OnOpenRemoteRequested { get; set; }

    /// <summary>Optional callback invoked when the user clicks the header <c>Window</c> / <c>Dock</c> button to undock or redock DevTools.</summary>
    public Action? OnUndockToggleRequested { get; set; }

    /// <summary>
    /// Optional host callback opening a <c>.wowui</c> or C# source file at a 1-based line number in the user's IDE.
    /// Return <see langword="true"/> if handled; otherwise DevTools falls back to launching VS Code / shell open.
    /// </summary>
    public Func<string, int, bool>? OpenSourceHandler { get; set; }

    /// <summary>Dock edge (<see cref="DevToolsDockPosition.Right"/> or <see cref="DevToolsDockPosition.Bottom"/>).</summary>
    public DevToolsDockPosition DockPosition
    {
        get => _dockPosition;
        set
        {
            if (_dockPosition == value) return;
            _dockPosition = value;
            _panelSize = value == DevToolsDockPosition.Right ? DefaultRightWidth : DefaultBottomHeight;
            if (IsOpen && _arena is not null)
            {
                ApplyRootPositioning(_arena, RootNode);
                SyncViewportSplitPadding();
                Refresh();
            }
        }
    }

    /// <summary>
    /// When <see langword="true"/>, reserves matching right/bottom padding on the inspected root so the application
    /// reflows alongside the docked DevTools panel instead of being overlapped.
    /// </summary>
    public bool SplitViewport
    {
        get => _splitViewport;
        set
        {
            if (_splitViewport == value) return;
            _splitViewport = value;
            if (IsOpen)
            {
                SyncViewportSplitPadding();
                UpdateHeaderToggleStates();
                if (_arena is not null && !_splitButton.IsNone && _arena.IsAlive(_splitButton))
                {
                    StyleResolver.ResolveNode(_arena, _splitButton);
                }
                _agent.Pipeline.RequestFrame();
                RequestPanelFrame();
            }
        }
    }

    /// <summary>Width (for right dock) or height (for bottom dock) in logical pixels.</summary>
    public float PanelSize
    {
        get => _panelSize;
        set
        {
            var clamped = _dockPosition == DevToolsDockPosition.Right
                ? Math.Clamp(value, 260f, 980f)
                : Math.Clamp(value, 220f, 680f);
            if (MathF.Abs(_panelSize - clamped) < 0.5f) return;
            var wasHorizontal = UseHorizontalElementsSplit;
            _panelSize = clamped;
            if (IsOpen && _arena is not null)
            {
                ApplyRootPositioning(_arena, RootNode);
                SyncViewportSplitPadding();
                if (_activeTab == DevToolsTab.Elements && wasHorizontal != UseHorizontalElementsSplit)
                {
                    ForceRebuildBody();
                }
                else
                {
                    _agent.Pipeline.RequestFrame();
                    RequestPanelFrame();
                }
            }
        }
    }

    /// <summary>Most recently captured snapshot displayed by this panel.</summary>
    public DevToolsFullSnapshotDto? LastSnapshot { get; private set; }

    /// <summary>Most recent feedback message displayed in the panel status bar.</summary>
    public string LastStatusMessage => _statusMessage;

    /// <summary>Clickable tree row <see cref="NodeId"/>s currently rendered in the Elements tab.</summary>
    public IReadOnlyList<NodeId> ElementRowNodes => _elementRowNodes;

    /// <summary>Inspected target <see cref="NodeId"/> raw values corresponding to <see cref="ElementRowNodes"/>.</summary>
    public IReadOnlyList<uint> ElementRowTargetIds => _elementRowTargetIds;

    /// <summary>Node handle for the header Element Picker toggle button when mounted.</summary>
    public NodeId PickerButtonNode => _pickerButton;

    /// <summary>Node handle for the header Undo button when mounted.</summary>
    public NodeId UndoButtonNode => _undoButton;

    /// <summary>Node handle for the header Redo button when mounted.</summary>
    public NodeId RedoButtonNode => _redoButton;

    /// <summary>Node handle for the header Dock position toggle button when mounted.</summary>
    public NodeId DockToggleButtonNode => _dockButton;

    /// <summary>Node handle for the header Undock / Dock Window toggle button when mounted.</summary>
    public NodeId UndockToggleButtonNode => _undockButton;

    /// <summary>Node handle for the header Popup Freeze toggle button when mounted.</summary>
    public NodeId PopupFreezeButtonNode => _freezePopupsButton;

    /// <summary>Node handle for the header Animation Clock speed button when mounted.</summary>
    public NodeId ClockSpeedButtonNode => _clockSpeedButton;

    /// <summary>Node handle for the header Animation Clock freeze/pause button when mounted.</summary>
    public NodeId ClockFreezeButtonNode => _clockFreezeButton;

    /// <summary>Node handle for the header Animation Clock single-frame step (<c>+16.7ms</c>) button when mounted.</summary>
    public NodeId ClockStepButtonNode => _clockStepButton;

    /// <summary>Node handle for the header Split/Float viewport toggle button when mounted.</summary>
    public NodeId SplitToggleButtonNode => _splitButton;

    /// <summary>Node handle for the header close (<c>×</c>) button when mounted.</summary>
    public NodeId CloseButtonNode => _closeButton;

    /// <summary>Node handle for the header Layout Bounds toggle button when mounted.</summary>
    public NodeId LayoutBoundsButtonNode => _boundsButton;

    /// <summary>Node handle for the header Repaint Boundaries toggle button when mounted.</summary>
    public NodeId RepaintBoundariesButtonNode => _repaintButton;

    /// <summary>Node handle for the drag-to-resize splitter strip when mounted.</summary>
    public NodeId ResizeSplitterNode => _splitterNode;

    /// <summary>Node handle for the Elements tab <c>-Op</c> button when mounted.</summary>
    public NodeId OpacityDownButtonNode => _opacityDownButton;

    /// <summary>Node handle for the Elements tab <c>+Op</c> button when mounted.</summary>
    public NodeId OpacityUpButtonNode => _opacityUpButton;

    /// <summary>Node handle for the Elements tab <c>Reset</c> inline style button when mounted.</summary>
    public NodeId ResetStyleButtonNode => _resetStyleButton;

    /// <summary>Node handle for the Copy CSS button when mounted.</summary>
    public NodeId CopyCssButtonNode => _copyCssButton;

    /// <summary>Node handle for the Elements tree search filter <see cref="ElementTag.Input"/>.</summary>
    public NodeId SearchInputNode => _searchInput?.Node ?? NodeId.None;

    /// <summary>Node handle for the freeform CSS property name <see cref="ElementTag.Input"/>.</summary>
    public NodeId CssPropertyInputNode => _cssPropInput?.Node ?? NodeId.None;

    /// <summary>Node handle for the freeform CSS property value <see cref="ElementTag.Input"/>.</summary>
    public NodeId CssValueInputNode => _cssValInput?.Node ?? NodeId.None;

    /// <summary>Node handle for the Apply CSS button.</summary>
    public NodeId CssApplyButtonNode => _cssApplyButton;

    /// <summary>Node handle for the element text content <see cref="ElementTag.Input"/>.</summary>
    public NodeId TextContentInputNode => _textContentInput?.Node ?? NodeId.None;

    /// <summary>Node handle for the Set Text button.</summary>
    public NodeId TextApplyButtonNode => _textApplyButton;

    /// <summary>Node handle for the Add Class <see cref="ElementTag.Input"/>.</summary>
    public NodeId AddClassInputNode => _addClassInput?.Node ?? NodeId.None;

    /// <summary>Node handle for the Memory tab <c>Force GC</c> button when the Memory tab is active.</summary>
    public NodeId ForceGcButtonNode => _forceGcButton;

    /// <summary>Node handle for the Memory tab <c>Snapshot</c> button when the Memory tab is active.</summary>
    public NodeId TakeMemorySnapshotButtonNode => _takeMemorySnapshotButton;

    /// <summary>Invoked when the user clicks the panel's <c>×</c> close button.</summary>
    public Action? OnCloseRequested { get; set; }

    /// <summary>Invoked whenever the active tab changes.</summary>
    public Action<DevToolsTab>? OnTabChanged { get; set; }

    /// <summary>Returns the header tab button <see cref="NodeId"/> for <paramref name="tab"/>.</summary>
    public NodeId GetTabButtonNode(DevToolsTab tab) => (int)tab < _tabButtons.Length ? _tabButtons[(int)tab] : NodeId.None;

    /// <summary>Returns the Elements inspector sub-tab button <see cref="NodeId"/> for <paramref name="subTab"/>.</summary>
    public NodeId GetElementsSubTabButtonNode(DevToolsElementsSubTab subTab)
        => (int)subTab < _elementsSubTabButtons.Length ? _elementsSubTabButtons[(int)subTab] : NodeId.None;

    /// <summary>Returns the Elements tree mode segmented button <see cref="NodeId"/> for <paramref name="mode"/>.</summary>
    public NodeId GetTreeModeButtonNode(DevToolsTreeMode mode)
        => (int)mode < _treeModeButtons.Length ? _treeModeButtons[(int)mode] : NodeId.None;

    /// <summary>Returns the Tokens tab theme switch button <see cref="NodeId"/> (<c>light</c>, <c>dark</c>, or <c>compact</c>).</summary>
    public NodeId GetThemeButtonNode(string preset)
    {
        if (string.Equals(preset, "light", StringComparison.OrdinalIgnoreCase)) return _themeLightButton;
        if (string.Equals(preset, "dark", StringComparison.OrdinalIgnoreCase)) return _themeDarkButton;
        if (string.Equals(preset, "compact", StringComparison.OrdinalIgnoreCase)) return _themeCompactButton;
        return NodeId.None;
    }

    /// <summary>Switches to <paramref name="tab"/> and immediately refreshes its rendered native UI.</summary>
    public void SelectTab(DevToolsTab tab)
    {
        var changed = _activeTab != tab;
        if (changed)
        {
            BlurAllPanelInputs();
            _agent.CancelActivePreview();
            _activeTab = tab;
            OnTabChanged?.Invoke(tab);
        }

        if (IsOpen)
        {
            if (changed)
            {
                _hasRetainedElementsWorkspace = false;
            }
            UpdateTabButtonStates();
            Refresh(ignorePause: true);
        }
    }

    /// <summary>Switches the active Elements inspector sub-tab (<c>Properties</c> / <c>Layout</c> / <c>Styles</c> / <c>Content</c>) without destroying retained inputs.</summary>
    public void SelectElementsSubTab(DevToolsElementsSubTab subTab)
    {
        if (_activeElementsSubTab != subTab)
        {
            BlurAllPanelInputs();
            _agent.CancelActivePreview();
            _activeElementsSubTab = subTab;
            _savedInspectorScrollY = 0f;
            CloseDropdownPopup();
            _colorPickerPopup?.Close();
        }
        if (IsOpen && _activeTab == DevToolsTab.Elements && _arena is not null)
        {
            if (_hasRetainedElementsWorkspace)
            {
                UpdateElementsSubTabVisibility(_arena);
                SyncRetainedElementsInspector(ResolveCurrentSelectedDto());
                StyleResolver.ResolveTree(_arena, _elementsWorkspaceRoot);
                _arena.MarkDirty(_elementsWorkspaceRoot, DirtyFlags.Layout | DirtyFlags.Paint);
                RequestPanelFrame();
            }
            else
            {
                Refresh(ignorePause: true);
            }
        }
    }

    /// <summary>Returns a custom cursor hint (resize splitter, numeric scrub handle, text input, hand) when <paramref name="hitNode"/> lies inside this panel.</summary>
    public CursorKind? ResolveCursorForNode(NodeId hitNode)
    {
        if (!IsOpen || _arena is null || hitNode.IsNone || !_arena.IsAlive(hitNode)) return null;
        if (!_splitterNode.IsNone && hitNode == _splitterNode && !_isUndockedWindow)
        {
            return _dockPosition == DevToolsDockPosition.Right ? CursorKind.ResizeEW : CursorKind.ResizeNS;
        }
        if (_scrubLabelNodes.Contains(hitNode)) return CursorKind.ResizeEW;
        if (_arena.GetTag(hitNode) == ElementTag.Input) return CursorKind.Text;
        if (_arena.GetTag(hitNode) == ElementTag.Button) return CursorKind.Hand;
        return null;
    }

    /// <summary>
    /// If <paramref name="hitNode"/> is one of this panel's Elements tree rows, returns <see langword="true"/>
    /// with the corresponding inspected target <see cref="NodeId"/> so hosts can live-highlight it in the viewport.
    /// </summary>
    public bool TryGetTreeRowTarget(NodeId hitNode, out NodeId target)
    {
        target = NodeId.None;
        if (!IsOpen || _arena is null || hitNode.IsNone || !_arena.IsAlive(hitNode)) return false;
        for (var i = 0; i < _elementRowNodes.Count; i++)
        {
            if (_elementRowNodes[i] == hitNode)
            {
                var candidate = new NodeId(_elementRowTargetIds[i]);
                if (_agent.Arena.IsAlive(candidate) && !_agent.IsNodeExcluded(candidate))
                {
                    target = candidate;
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Handles keyboard shortcuts (<c>Ctrl+F</c> search/filter, <c>Ctrl+Z</c>/<c>Ctrl+Y</c> undo/redo,
    /// <c>H</c> hide toggle, <c>Esc</c> close popovers &amp; cancel previews, arrow-key tree navigation).
    /// </summary>
    public bool HandlePanelKeyDown(VirtualKey key, KeyModifiers modifiers)
    {
        if (!IsOpen || _arena is null) return false;

        var ctrl = (modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        var shift = (modifiers & KeyModifiers.Shift) != 0;

        if (ctrl && !shift && key == VirtualKey.F && _activeTab == DevToolsTab.Elements)
        {
            if (_activeElementsSubTab == DevToolsElementsSubTab.Properties && _propFilterInput is not null && !(_searchInput?.IsFocused ?? false))
            {
                _propFilterInput.FocusProgrammatically(selectAll: true);
            }
            else
            {
                _searchInput?.FocusProgrammatically(selectAll: true);
            }
            return true;
        }

        if (key == VirtualKey.Escape && (_openDropdownKey is not null || IsColorPickerOpen || _agent.HasActivePreview))
        {
            CloseDropdownPopup(cancelPreview: true);
            _colorPickerPopup?.Close(cancelPreview: true);
            _agent.CancelActivePreview();
            RequestPanelFrame();
            return true;
        }

        if (IsAnyPanelInputFocused()) return false;

        if (ctrl && key == VirtualKey.Z)
        {
            ExecuteAndReport(new DevToolsCommandDto(shift ? "redo" : "undo"));
            return true;
        }
        if (ctrl && key == VirtualKey.Y)
        {
            ExecuteAndReport(new DevToolsCommandDto("redo"));
            return true;
        }

        if (!ctrl && modifiers == KeyModifiers.None && _activeTab == DevToolsTab.Elements)
        {
            var sel = _agent.Overlay.SelectedNode;
            if (key == VirtualKey.H && !sel.IsNone && _agent.Arena.IsAlive(sel))
            {
                ExecuteAndReport(new DevToolsCommandDto("toggleHidden", NodeId: sel.RawValue));
                return true;
            }
            if (key is VirtualKey.Up or VirtualKey.Down && _flatTreeEntries.Count > 0)
            {
                NavigateTreeSelectionByDelta(key == VirtualKey.Up ? -1 : +1);
                return true;
            }
            if (key == VirtualKey.Left && !sel.IsNone)
            {
                if (!_collapsedNodeIds.Contains(sel.RawValue))
                {
                    _collapsedNodeIds.Add(sel.RawValue);
                    RebuildTreeRowsOnly();
                }
                else
                {
                    var p = _agent.Arena.GetTopology(sel).Parent;
                    if (!p.IsNone && _agent.Arena.IsAlive(p))
                    {
                        ExecuteAndReport(new DevToolsCommandDto("selectNode", NodeId: p.RawValue));
                    }
                }
                return true;
            }
            if (key == VirtualKey.Right && !sel.IsNone && _collapsedNodeIds.Remove(sel.RawValue))
            {
                RebuildTreeRowsOnly();
                return true;
            }
        }
        return false;
    }

    private void NavigateTreeSelectionByDelta(int delta)
    {
        if (_flatTreeEntries.Count == 0) return;
        var curId = _agent.Overlay.SelectedNode.RawValue;
        var idx = -1;
        for (var i = 0; i < _flatTreeEntries.Count; i++)
        {
            if (_flatTreeEntries[i].Node.NodeId == curId) { idx = i; break; }
        }
        var nextIdx = idx < 0 ? 0 : Math.Clamp(idx + delta, 0, _flatTreeEntries.Count - 1);
        if (nextIdx != idx)
        {
            ExecuteAndReport(new DevToolsCommandDto("selectNode", NodeId: _flatTreeEntries[nextIdx].Node.NodeId));
        }
    }

    /// <summary>Scrolls the nearest scrollable pane inside the DevTools panel containing <paramref name="hitNode"/>.</summary>
    public bool HandleWheelAt(NodeId hitNode, float deltaY)
    {
        if (_arena is null || !IsOpen) return false;
        var cur = hitNode;
        while (!cur.IsNone && _arena.IsAlive(cur))
        {
            if (cur == _treeScrollNode && LayoutStyleTable.ScrollBy(_arena, _treeScrollNode, 0f, deltaY))
            {
                _savedTreeScrollY = LayoutStyleTable.GetScrollState(_arena, _treeScrollNode).ScrollOffsetY;
                RebuildTreeRowsOnly();
                return true;
            }
            if (cur == _inspectorScrollNode && LayoutStyleTable.ScrollBy(_arena, _inspectorScrollNode, 0f, deltaY))
            {
                _savedInspectorScrollY = LayoutStyleTable.GetScrollState(_arena, _inspectorScrollNode).ScrollOffsetY;
                RequestPanelFrame();
                return true;
            }
            if (cur == _bodyContainer && LayoutStyleTable.ScrollBy(_arena, _bodyContainer, 0f, deltaY))
            {
                RequestPanelFrame();
                return true;
            }
            if (cur == RootNode) break;
            cur = _arena.GetTopology(cur).Parent;
        }
        return ScrollElementsTreeBy(deltaY);
    }

    /// <summary>Scrolls the active Elements tree scrollport (or panel body) vertically by <paramref name="deltaY"/> logical pixels.</summary>
    public bool ScrollElementsTreeBy(float deltaY)
    {
        if (_arena is null) return false;
        if (!_treeScrollNode.IsNone && _arena.IsAlive(_treeScrollNode) && LayoutStyleTable.ScrollBy(_arena, _treeScrollNode, 0f, deltaY))
        {
            _savedTreeScrollY = LayoutStyleTable.GetScrollState(_arena, _treeScrollNode).ScrollOffsetY;
            RebuildTreeRowsOnly();
            return true;
        }
        if (!_inspectorScrollNode.IsNone && _arena.IsAlive(_inspectorScrollNode) && LayoutStyleTable.ScrollBy(_arena, _inspectorScrollNode, 0f, deltaY))
        {
            _savedInspectorScrollY = LayoutStyleTable.GetScrollState(_arena, _inspectorScrollNode).ScrollOffsetY;
            RequestPanelFrame();
            return true;
        }
        if (!_bodyContainer.IsNone && _arena.IsAlive(_bodyContainer) && LayoutStyleTable.ScrollBy(_arena, _bodyContainer, 0f, deltaY))
        {
            RequestPanelFrame();
            return true;
        }
        return false;
    }

    /// <summary>Captures a fresh telemetry snapshot and incrementally updates the active tab's native WowUI controls.</summary>
    public void Refresh() => Refresh(ignorePause: false);

    private void Refresh(bool ignorePause)
    {
        if (_isRefreshing || _arena is null || RootNode.IsNone || !_arena.IsAlive(RootNode))
        {
            return;
        }
        if (_isRefreshPaused && !ignorePause)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            DevToolsFullSnapshotDto snapshot;
            using (_agent.Reactive.EnterScope())
            {
                var inspectedRoot = _inspectedRootProvider();
                snapshot = _agent.CaptureFullSnapshot(inspectedRoot);
            }
            LastSnapshot = snapshot;

            _lastObservedSelected = _agent.Overlay.SelectedNode;
            _lastObservedBounds = _agent.Overlay.ShowLayoutBounds;
            _lastObservedRepaint = _agent.Overlay.ShowRepaintBoundaries;
            _lastObservedPicker = _agent.Overlay.IsPickerActive;

            UpdateHeaderToggleStates();
            UpdateTabButtonStates();
            UpdateChangesTabBadge(snapshot);
            SyncOrRebuildActiveTabBody(_arena, snapshot);
            UpdateStatusBarText();
            UpdatePauseIndicator();

            StyleResolver.ResolveTree(_arena, RootNode);
            _arena.MarkDirty(RootNode, DirtyFlags.Layout | DirtyFlags.Paint);
            RequestPanelFrame();
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ForceRebuildBody()
    {
        _hasRetainedElementsWorkspace = false;
        Refresh(ignorePause: true);
    }

    private void RequestPanelFrame()
    {
        if (_panelPipeline is not null && !ReferenceEquals(_panelPipeline, _agent.Pipeline))
        {
            _panelPipeline.RequestFrame();
        }
        _agent.Pipeline.RequestFrame();
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        var arena = ctx.Arena;
        _arena = arena;
        _panelSheet ??= BuildPanelStyleSheet();
        StyleResolver.RegisterScopedStyleSheet(arena, _panelSheet);

        var root = CreateScopedNode(arena, ElementTag.Overlay, "InAppDevToolsPanel", ClassPanel);
        arena.SetBoundaries(root, NodeBoundaryFlags.RepaintBoundary | NodeBoundaryFlags.RelayoutBoundary);

        _splitterNode = CreateScopedNode(arena, ElementTag.Div, "DevToolsSplitter", ClassSplitter);
        ref var splitExt = ref LayoutStyleTable.Edit(arena, _splitterNode);
        splitExt.HasFlexShrink = true;
        splitExt.FlexShrink = 0f;
        arena.AddEventListener(_splitterNode, EventKind.PointerDown, evt =>
        {
            if (_isUndockedWindow) return;
            _isDraggingSplitter = true;
            _dragStartPointer = _dockPosition == DevToolsDockPosition.Right ? evt.PointerX : evt.PointerY;
            _dragStartSize = _panelSize;
            arena.ToggleClass(_splitterNode, ClassSplitterActive, true);
            StyleResolver.ResolveNode(arena, _splitterNode);
            evt.StopPropagation();
        });
        arena.AddEventListener(_splitterNode, EventKind.PointerMove, evt =>
        {
            if (!_isDraggingSplitter) return;
            var curPos = _dockPosition == DevToolsDockPosition.Right ? evt.PointerX : evt.PointerY;
            var delta = _dragStartPointer - curPos;
            PanelSize = _dragStartSize + delta;
            evt.StopPropagation();
        });
        arena.AddEventListener(_splitterNode, EventKind.PointerUp, evt =>
        {
            if (!_isDraggingSplitter) return;
            _isDraggingSplitter = false;
            if (arena.IsAlive(_splitterNode))
            {
                arena.ToggleClass(_splitterNode, ClassSplitterActive, false);
                StyleResolver.ResolveNode(arena, _splitterNode);
            }
            evt.StopPropagation();
        });
        arena.AppendChild(root, _splitterNode);

        _mainShell = CreateScopedNode(arena, ElementTag.Div, "DevToolsMainShell", ClassMainShell);
        arena.AppendChild(root, _mainShell);

        ApplyRootPositioning(arena, root);

        // Header Bar
        var header = CreateScopedNode(arena, ElementTag.Div, "DevToolsHeader", ClassHeader);
        arena.AppendChild(_mainShell, header);

        _pickerButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsPickBtn", ClassToolBtn);
        arena.SetText(_pickerButton, "Pick");
        arena.BindEvent(_pickerButton, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("setPickerMode", PickerMode: !_agent.Overlay.IsPickerActive));
        });
        arena.AppendChild(header, _pickerButton);

        var title = CreateScopedNode(arena, ElementTag.Text, "DevToolsTitle", ClassTitle);
        arena.SetText(title, "WowUI F12");
        arena.AppendChild(header, title);

        _undoButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsUndoBtn", ClassToolBtn);
        arena.SetText(_undoButton, "↶");
        arena.BindEvent(_undoButton, EventKind.Click, () => ExecuteAndReport(new DevToolsCommandDto("undo")));
        arena.AppendChild(header, _undoButton);

        _redoButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsRedoBtn", ClassToolBtn);
        arena.SetText(_redoButton, "↷");
        arena.BindEvent(_redoButton, EventKind.Click, () => ExecuteAndReport(new DevToolsCommandDto("redo")));
        arena.AppendChild(header, _redoButton);

        _boundsButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsBoundsBtn", ClassToolBtn);
        arena.SetText(_boundsButton, "Bounds");
        arena.BindEvent(_boundsButton, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("setOverlayFlags", ShowLayoutBounds: !_agent.Overlay.ShowLayoutBounds));
        });
        arena.AppendChild(header, _boundsButton);

        _repaintButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsRepaintBtn", ClassToolBtn);
        arena.SetText(_repaintButton, "RB");
        arena.BindEvent(_repaintButton, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("setOverlayFlags", ShowRepaintBoundaries: !_agent.Overlay.ShowRepaintBoundaries));
        });
        arena.AppendChild(header, _repaintButton);

        _freezePopupsButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsFreezePopupsBtn", ClassToolBtn);
        arena.SetText(_freezePopupsButton, "Pop");
        arena.BindEvent(_freezePopupsButton, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("setPopupFreeze", Enabled: !_agent.IsPopupFreezeEnabled));
        });
        arena.AppendChild(header, _freezePopupsButton);

        _clockSpeedButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsClockSpeedBtn", ClassToolBtn);
        arena.SetText(_clockSpeedButton, "1x");
        arena.BindEvent(_clockSpeedButton, EventKind.Click, () =>
        {
            var cur = _agent.ClockTimeScale;
            var next = 1.0;
            for (var i = 0; i < SpeedScaleCycle.Length; i++)
            {
                if (Math.Abs(cur - SpeedScaleCycle[i]) < 0.02)
                {
                    next = SpeedScaleCycle[(i + 1) % SpeedScaleCycle.Length];
                    break;
                }
            }
            ExecuteAndReport(new DevToolsCommandDto("setAnimationClock", TimeScale: next));
        });
        arena.AppendChild(header, _clockSpeedButton);

        _clockFreezeButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsClockFreezeBtn", ClassToolBtn);
        arena.SetText(_clockFreezeButton, "||");
        arena.BindEvent(_clockFreezeButton, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("setAnimationClock", Enabled: !_agent.IsClockFrozen));
        });
        arena.AppendChild(header, _clockFreezeButton);

        _clockStepButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsClockStepBtn", ClassToolBtn);
        SetDisplayVisible(arena, _clockStepButton, false);
        arena.SetText(_clockStepButton, "+16ms");
        arena.BindEvent(_clockStepButton, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("stepAnimationClock", StepMs: 16.6667));
        });
        arena.AppendChild(header, _clockStepButton);

        _splitButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsSplitBtn", ClassToolBtn);
        arena.SetText(_splitButton, _splitViewport ? "Split" : "Float");
        arena.BindEvent(_splitButton, EventKind.Click, () => SplitViewport = !SplitViewport);
        arena.AppendChild(header, _splitButton);

        _dockButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsDockBtn", ClassToolBtn);
        arena.SetText(_dockButton, _dockPosition == DevToolsDockPosition.Right ? "Dock:B" : "Dock:R");
        arena.BindEvent(_dockButton, EventKind.Click, () =>
        {
            DockPosition = _dockPosition == DevToolsDockPosition.Right
                ? DevToolsDockPosition.Bottom
                : DevToolsDockPosition.Right;
        });
        arena.AppendChild(header, _dockButton);

        if (OnUndockToggleRequested is not null)
        {
            _undockButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsUndockBtn", ClassToolBtn);
            arena.SetText(_undockButton, _isUndockedWindow ? "DockIn" : "Win↗");
            arena.BindEvent(_undockButton, EventKind.Click, () => OnUndockToggleRequested?.Invoke());
            arena.AppendChild(header, _undockButton);
        }

        if (!string.IsNullOrWhiteSpace(RemoteEndpointUrl) || OnOpenRemoteRequested is not null)
        {
            _webButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsWebBtn", ClassToolBtn);
            arena.SetText(_webButton, "Web");
            arena.BindEvent(_webButton, EventKind.Click, () =>
            {
                if (OnOpenRemoteRequested is not null)
                {
                    OnOpenRemoteRequested();
                    SetStatus($"Opened remote F12: {RemoteEndpointUrl ?? "browser"}");
                }
                else if (!string.IsNullOrWhiteSpace(RemoteEndpointUrl))
                {
                    _clipboard.SetText(RemoteEndpointUrl);
                    SetStatus($"Copied remote F12 URL: {RemoteEndpointUrl}");
                }
            });
            arena.AppendChild(header, _webButton);
        }

        _closeButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsCloseBtn", ClassCloseBtn);
        arena.SetText(_closeButton, "×");
        arena.BindEvent(_closeButton, EventKind.Click, () =>
        {
            _agent.CancelActivePreview();
            _agent.Overlay.IsPickerActive = false;
            var handler = OnCloseRequested;
            if (handler is not null)
            {
                handler();
            }
            else if (_arena is not null)
            {
                Unmount(_arena);
            }
        });
        arena.AppendChild(header, _closeButton);

        // 5 interactive top-level tabs
        var tabBar = CreateScopedNode(arena, ElementTag.Div, "DevToolsTabBar", ClassTabBar);
        arena.AppendChild(_mainShell, tabBar);

        AddTabButton(arena, tabBar, DevToolsTab.Elements, "Elements");
        AddTabButton(arena, tabBar, DevToolsTab.Changes, "Changes");
        AddTabButton(arena, tabBar, DevToolsTab.Tokens, "Tokens");
        AddTabButton(arena, tabBar, DevToolsTab.Perf, "Perf");
        AddTabButton(arena, tabBar, DevToolsTab.Memory, "Memory");

        _bodyContainer = CreateScopedNode(arena, ElementTag.ScrollView, "DevToolsBody", ClassBody);
        LayoutStyleTable.Edit(arena, _bodyContainer).SetOverflow(OverflowMode.Hidden, OverflowMode.Scroll);
        arena.AppendChild(_mainShell, _bodyContainer);

        var statusBar = CreateScopedNode(arena, ElementTag.Div, "DevToolsStatusBar", ClassStatusBar);
        ref var sbExt = ref LayoutStyleTable.Edit(arena, statusBar);
        sbExt.HasFlexShrink = true;
        sbExt.FlexShrink = 0f;
        arena.AppendChild(_mainShell, statusBar);

        _statusBarText = CreateScopedNode(arena, ElementTag.Text, "DevToolsStatusText", ClassMutedText);
        StyleResolver.SetInlineStyle(arena, _statusBarText, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(_statusBarText, _statusMessage);
        arena.AppendChild(statusBar, _statusBarText);

        _pauseBadgeButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsRefreshPauseBtn", ClassMiniBtn);
        StyleResolver.SetInlineStyle(arena, _pauseBadgeButton, new StyleDeclaration { Height = 15f, FontSize = 9f, Padding = new EdgeInsets(0f, 4f, 0f, 4f) });
        arena.SetText(_pauseBadgeButton, "Live");
        arena.BindEvent(_pauseBadgeButton, EventKind.Click, () => IsRefreshPaused = !_isRefreshPaused);
        arena.AppendChild(statusBar, _pauseBadgeButton);

        return root;
    }

    /// <inheritdoc />
    protected override void OnMounted()
    {
        if (!RootNode.IsNone && ReferenceEquals(_arena, _agent.Arena))
        {
            _agent.ExcludedSubtreeRoot = RootNode;
        }
        else
        {
            _agent.ExcludedSubtreeRoot = NodeId.None;
        }

        if (!_overlaySubscribed)
        {
            _agent.Overlay.Changed += HandleOverlayChanged;
            _overlaySubscribed = true;
        }

        SyncViewportSplitPadding();
        Refresh(ignorePause: true);
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        _agent.CancelActivePreview();
        RestoreViewportSplitPadding();
        DevToolsIcons.ClearTrackedIcons(_arena, _trackedVectorNodes);

        if (_overlaySubscribed)
        {
            _agent.Overlay.Changed -= HandleOverlayChanged;
            _overlaySubscribed = false;
        }

        _agent.Overlay.IsPickerActive = false;
        _isDraggingSplitter = false;

        if (!RootNode.IsNone && _agent.ExcludedSubtreeRoot == RootNode)
        {
            _agent.ExcludedSubtreeRoot = NodeId.None;
        }

        ClearTransientControlHandles();
        _hasRetainedElementsWorkspace = false;
        _splitterNode = NodeId.None;
        _mainShell = NodeId.None;
        _bodyContainer = NodeId.None;
        _statusBarText = NodeId.None;
        _pauseBadgeButton = NodeId.None;
        _pickerButton = NodeId.None;
        _undoButton = NodeId.None;
        _redoButton = NodeId.None;
        _boundsButton = NodeId.None;
        _repaintButton = NodeId.None;
        _freezePopupsButton = NodeId.None;
        _clockSpeedButton = NodeId.None;
        _clockFreezeButton = NodeId.None;
        _clockStepButton = NodeId.None;
        _splitButton = NodeId.None;
        _dockButton = NodeId.None;
        _undockButton = NodeId.None;
        _webButton = NodeId.None;
        _closeButton = NodeId.None;
        _collapsedNodeIds.Clear();
        _activeRuleEditTarget = null;
        Array.Clear(_tabButtons);
        Array.Clear(_elementsSubTabButtons);
        Array.Clear(_treeModeButtons);
        _arena = null;
        _agent.Pipeline.RequestFrame();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_arena is not null && !RootNode.IsNone && _arena.IsAlive(RootNode))
            {
                Unmount(_arena);
            }
            else if (_overlaySubscribed)
            {
                RestoreViewportSplitPadding();
                _agent.Overlay.Changed -= HandleOverlayChanged;
                _overlaySubscribed = false;
                if (!RootNode.IsNone && _agent.ExcludedSubtreeRoot == RootNode)
                {
                    _agent.ExcludedSubtreeRoot = NodeId.None;
                }
            }
        }
        base.Dispose(disposing);
    }

    private void ClearTransientControlHandles()
    {
        _elementRowNodes.Clear();
        _elementRowTargetIds.Clear();
        _flatTreeEntries.Clear();
        _treeRowPool.Clear();
        _breadcrumbPool.Clear();
        _scrubLabelNodes.Clear();
        ClearRetainedInspectorHandles();
        ClearRetainedStylesAndContentHandles();

        _elementsWorkspaceRoot = NodeId.None;
        _treeScrollNode = NodeId.None;
        _treeEmptyLabelNode = NodeId.None;
        _treeTopSpacerNode = NodeId.None;
        _treeRowsHostNode = NodeId.None;
        _treeBotSpacerNode = NodeId.None;
        _inspectorScrollNode = NodeId.None;
        _foldButtonNode = NodeId.None;
        _breadcrumbHost = NodeId.None;
        _breadcrumbHintNode = NodeId.None;
        _breadcrumbEllipsisNode = NodeId.None;
        _hideToolbarButton = NodeId.None;
        _selectedIdentityText = NodeId.None;
        _selectedSourceButton = NodeId.None;
        _selectedSourceFile = null;
        _selectedSourceLine = 0;
        _propertiesPaneHost = NodeId.None;
        _computedPaneHost = NodeId.None;
        _stylesPaneHost = NodeId.None;
        _contentPaneHost = NodeId.None;

        _themeLightButton = NodeId.None;
        _themeDarkButton = NodeId.None;
        _themeCompactButton = NodeId.None;
        _opacityDownButton = NodeId.None;
        _opacityUpButton = NodeId.None;
        _resetStyleButton = NodeId.None;
        _copyCssButton = NodeId.None;
        _forceGcButton = NodeId.None;
        _takeMemorySnapshotButton = NodeId.None;
        _cssApplyButton = NodeId.None;
        _textApplyButton = NodeId.None;
        _searchInput = null;
        _cssPropInput = null;
        _cssValInput = null;
        _textContentInput = null;
        _nameInput = null;
        _addClassInput = null;
        _attrNameInput = null;
        _attrValInput = null;
        Array.Clear(_elementsSubTabButtons);
        Array.Clear(_treeModeButtons);
    }

    private bool IsAnyPanelInputFocused()
        => (_searchInput?.IsActivelyEditing ?? false)
        || (_cssPropInput?.IsActivelyEditing ?? false)
        || (_cssValInput?.IsActivelyEditing ?? false)
        || (_textContentInput?.IsActivelyEditing ?? false)
        || (_nameInput?.IsActivelyEditing ?? false)
        || (_addClassInput?.IsActivelyEditing ?? false)
        || (_attrNameInput?.IsActivelyEditing ?? false)
        || (_attrValInput?.IsActivelyEditing ?? false)
        || IsAnyPropertyOrBoxInputFocused()
        || IsAnyInlineRuleInputFocused();

    private void BlurAllPanelInputs()
    {
        _searchInput?.BlurProgrammatically();
        _cssPropInput?.BlurProgrammatically();
        _cssValInput?.BlurProgrammatically();
        _textContentInput?.BlurProgrammatically();
        _nameInput?.BlurProgrammatically();
        _addClassInput?.BlurProgrammatically();
        _attrNameInput?.BlurProgrammatically();
        _attrValInput?.BlurProgrammatically();
        _propFilterInput?.BlurProgrammatically();
        for (var i = 0; i < _pinnedPropertyRows.Count; i++) _pinnedPropertyRows[i].InlineInput?.BlurProgrammatically();
        for (var i = 0; i < _catalogPropertyRows.Count; i++) _catalogPropertyRows[i].InlineInput?.BlurProgrammatically();
        for (var i = 0; i < _componentPropertyRows.Count; i++) _componentPropertyRows[i].Input?.BlurProgrammatically();
        for (var i = 0; i < _inlineRuleInputs.Count; i++) _inlineRuleInputs[i].BlurProgrammatically();
        _bmMarginTop?.BlurProgrammatically();
        _bmMarginRight?.BlurProgrammatically();
        _bmMarginBottom?.BlurProgrammatically();
        _bmMarginLeft?.BlurProgrammatically();
        _bmBorderTop?.BlurProgrammatically();
        _bmBorderRight?.BlurProgrammatically();
        _bmBorderBottom?.BlurProgrammatically();
        _bmBorderLeft?.BlurProgrammatically();
        _bmPaddingTop?.BlurProgrammatically();
        _bmPaddingRight?.BlurProgrammatically();
        _bmPaddingBottom?.BlurProgrammatically();
        _bmPaddingLeft?.BlurProgrammatically();
        _bmContentWidth?.BlurProgrammatically();
        _bmContentHeight?.BlurProgrammatically();
    }

    private void SetStatus(string message)
    {
        _statusMessage = message;
        UpdateStatusBarText();
    }

    private void UpdateStatusBarText()
    {
        if (_arena is not null && !_statusBarText.IsNone && _arena.IsAlive(_statusBarText))
        {
            _arena.SetText(_statusBarText, Truncate(_statusMessage, _isUndockedWindow ? 120 : 72));
        }
    }

    private void UpdatePauseIndicator()
    {
        if (_arena is null || _pauseBadgeButton.IsNone || !_arena.IsAlive(_pauseBadgeButton)) return;
        _arena.SetText(_pauseBadgeButton, _isRefreshPaused ? "Paused (Ctrl)" : "Live");
        _arena.ToggleClass(_pauseBadgeButton, ClassActionBtnWarn, _isRefreshPaused);
        StyleResolver.ResolveNode(_arena, _pauseBadgeButton);
    }

    private DevToolsCommandResultDto ExecuteAndReport(DevToolsCommandDto cmd, bool refreshAfter = true)
    {
        DevToolsCommandResultDto res;
        using (_agent.Reactive.EnterScope())
        {
            res = _agent.ExecuteCommand(cmd);
        }
        if (!string.IsNullOrWhiteSpace(res.Message))
        {
            _statusMessage = (res.Success ? "[OK] " : "[ERR] ") + res.Message;
        }
        if (refreshAfter)
        {
            Refresh(ignorePause: true);
        }
        else
        {
            UpdateStatusBarText();
            UpdateHeaderToggleStates();
            RequestPanelFrame();
        }
        return res;
    }

    private bool TryOpenSourceLocation(string? filePath, int line)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (OpenSourceHandler is not null && OpenSourceHandler(filePath, Math.Max(1, line)))
        {
            SetStatus($"Opened source {Path.GetFileName(filePath)}:{Math.Max(1, line)}");
            return true;
        }

        _clipboard.SetText(line > 0 ? $"{filePath}:{line}" : filePath);
        try
        {
            if (File.Exists(filePath))
            {
                _ = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
                SetStatus($"Opened & copied path: {Path.GetFileName(filePath)}:{Math.Max(1, line)}");
                return true;
            }
        }
        catch
        {
            // Fallback to clipboard copy on headless / sandboxed machines.
        }
        SetStatus($"Copied source location: {Path.GetFileName(filePath)}:{Math.Max(1, line)}");
        return true;
    }

    private void SyncViewportSplitPadding()
    {
        if (_arena is null || _isUndockedWindow || !ReferenceEquals(_arena, _agent.Arena))
        {
            RestoreViewportSplitPadding();
            return;
        }
        if (!_splitViewport)
        {
            RestoreViewportSplitPadding();
            return;
        }

        var inspectedRoot = _inspectedRootProvider();
        if (inspectedRoot.IsNone || !_agent.Arena.IsAlive(inspectedRoot) || inspectedRoot == RootNode)
        {
            return;
        }

        if (!_hasAppliedSplitPadding || _splitRootNode != inspectedRoot)
        {
            RestoreViewportSplitPadding();
            _savedRootInlineBeforeSplit = StyleResolver.GetInlineStyle(_agent.Arena, inspectedRoot);
            _splitRootNode = inspectedRoot;
            _hasAppliedSplitPadding = true;
        }

        var baseDecl = _savedRootInlineBeforeSplit?.Clone() ?? new StyleDeclaration();
        var curPad = baseDecl.Padding.HasValue ? baseDecl.Padding.Value : _agent.Arena.GetBoxModel(inspectedRoot).Padding;
        if (_dockPosition == DevToolsDockPosition.Right)
        {
            baseDecl.Padding = curPad with { Right = curPad.Right + _panelSize };
        }
        else
        {
            baseDecl.Padding = curPad with { Bottom = curPad.Bottom + _panelSize };
        }
        baseDecl.PaddingLength = Optional<CssEdgeInsets>.None;
        StyleResolver.SetInlineStyle(_agent.Arena, inspectedRoot, baseDecl);
        _agent.Arena.MarkDirty(inspectedRoot, DirtyFlags.Layout | DirtyFlags.Paint);
    }

    private void RestoreViewportSplitPadding()
    {
        if (!_hasAppliedSplitPadding) return;
        _hasAppliedSplitPadding = false;
        if (!_splitRootNode.IsNone && _agent.Arena.IsAlive(_splitRootNode))
        {
            StyleResolver.SetInlineStyle(_agent.Arena, _splitRootNode, _savedRootInlineBeforeSplit?.Clone());
            _agent.Arena.MarkDirty(_splitRootNode, DirtyFlags.Layout | DirtyFlags.Paint);
        }
        _splitRootNode = NodeId.None;
        _savedRootInlineBeforeSplit = null;
    }

    private void HandleOverlayChanged()
    {
        if (_isRefreshing || !IsOpen) return;

        var selChanged = _agent.Overlay.SelectedNode != _lastObservedSelected;
        var boundsChanged = _agent.Overlay.ShowLayoutBounds != _lastObservedBounds;
        var rbChanged = _agent.Overlay.ShowRepaintBoundaries != _lastObservedRepaint;
        var pickerChanged = _agent.Overlay.IsPickerActive != _lastObservedPicker;

        if (!selChanged && !boundsChanged && !rbChanged && !pickerChanged) return;

        if (selChanged)
        {
            _agent.CancelActivePreview();
            _activeRuleEditTarget = null;
            CloseDropdownPopup(cancelPreview: false);
            _colorPickerPopup?.Close(cancelPreview: false);
        }

        if (selChanged && _activeTab == DevToolsTab.Elements)
        {
            Refresh(ignorePause: true);
            return;
        }

        _lastObservedSelected = _agent.Overlay.SelectedNode;
        _lastObservedBounds = _agent.Overlay.ShowLayoutBounds;
        _lastObservedRepaint = _agent.Overlay.ShowRepaintBoundaries;
        _lastObservedPicker = _agent.Overlay.IsPickerActive;
        UpdateHeaderToggleStates();
        if (_arena is not null && !RootNode.IsNone && _arena.IsAlive(RootNode))
        {
            ResolveIfAlive(_arena, _pickerButton);
            ResolveIfAlive(_arena, _boundsButton);
            ResolveIfAlive(_arena, _repaintButton);
            ResolveIfAlive(_arena, _undoButton);
            ResolveIfAlive(_arena, _redoButton);
        }
        RequestPanelFrame();
    }

    private static void ResolveIfAlive(NodeArena arena, NodeId node)
    {
        if (!node.IsNone && arena.IsAlive(node)) StyleResolver.ResolveNode(arena, node);
    }

    private void AddTabButton(NodeArena arena, NodeId tabBar, DevToolsTab tab, string label)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsTab_{tab}", ClassTabBtn);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, () => SelectTab(tab));
        arena.AppendChild(tabBar, btn);
        _tabButtons[(int)tab] = btn;
    }

    private void UpdateChangesTabBadge(DevToolsFullSnapshotDto snapshot)
    {
        if (_arena is null) return;
        var btn = _tabButtons[(int)DevToolsTab.Changes];
        if (btn.IsNone || !_arena.IsAlive(btn)) return;
        var count = snapshot.Changes?.Length ?? _agent.ChangeCount;
        _arena.SetText(btn, count > 0 ? FormattableString.Invariant($"Changes ({count})") : "Changes");
    }

    private void UpdateHeaderToggleStates()
    {
        if (_arena is null) return;
        if (!_pickerButton.IsNone && _arena.IsAlive(_pickerButton))
        {
            _arena.ToggleClass(_pickerButton, ClassToolBtnCyan, _agent.Overlay.IsPickerActive);
            var layerCount = _agent.Overlay.HitLayerCount;
            _arena.SetText(_pickerButton, _agent.Overlay.IsPickerActive && layerCount > 1
                ? FormattableString.Invariant($"Pick {(_agent.Overlay.HitLayerIndex + 1)}/{layerCount}")
                : "Pick");
        }
        if (!_boundsButton.IsNone && _arena.IsAlive(_boundsButton))
            _arena.ToggleClass(_boundsButton, ClassToolBtnActive, _agent.Overlay.ShowLayoutBounds);
        if (!_repaintButton.IsNone && _arena.IsAlive(_repaintButton))
            _arena.ToggleClass(_repaintButton, ClassToolBtnMagenta, _agent.Overlay.ShowRepaintBoundaries);
        if (!_freezePopupsButton.IsNone && _arena.IsAlive(_freezePopupsButton))
            _arena.ToggleClass(_freezePopupsButton, ClassToolBtnAmber, _agent.IsPopupFreezeEnabled);
        if (!_clockSpeedButton.IsNone && _arena.IsAlive(_clockSpeedButton))
        {
            var scale = _agent.ClockTimeScale;
            _arena.SetText(_clockSpeedButton, FormattableString.Invariant($"{scale:0.##}x"));
            _arena.ToggleClass(_clockSpeedButton, ClassToolBtnAmber, Math.Abs(scale - 1.0) > 0.01);
        }
        if (!_clockFreezeButton.IsNone && _arena.IsAlive(_clockFreezeButton))
        {
            var frozen = _agent.IsClockFrozen;
            _arena.SetText(_clockFreezeButton, frozen ? "▶" : "||");
            _arena.ToggleClass(_clockFreezeButton, ClassToolBtnAmber, frozen);
            SetDisplayVisible(_arena, _clockStepButton, frozen);
        }
        if (!_splitButton.IsNone && _arena.IsAlive(_splitButton))
        {
            SetDisplayVisible(_arena, _splitButton, !_isUndockedWindow);
            _arena.ToggleClass(_splitButton, ClassToolBtnActive, _splitViewport);
            _arena.SetText(_splitButton, _splitViewport ? "Split" : "Float");
        }
        if (!_dockButton.IsNone && _arena.IsAlive(_dockButton))
        {
            SetDisplayVisible(_arena, _dockButton, !_isUndockedWindow);
            _arena.SetText(_dockButton, _dockPosition == DevToolsDockPosition.Right ? "Dock:B" : "Dock:R");
        }
        if (!_undockButton.IsNone && _arena.IsAlive(_undockButton))
        {
            _arena.ToggleClass(_undockButton, ClassToolBtnCyan, _isUndockedWindow);
            _arena.SetText(_undockButton, _isUndockedWindow ? "DockIn" : "Win↗");
        }
        if (!_undoButton.IsNone && _arena.IsAlive(_undoButton))
            _arena.ToggleClass(_undoButton, ClassToolBtnActive, _agent.CanUndo);
        if (!_redoButton.IsNone && _arena.IsAlive(_redoButton))
            _arena.ToggleClass(_redoButton, ClassToolBtnActive, _agent.CanRedo);
    }

    private void UpdateTabButtonStates()
    {
        if (_arena is null) return;
        for (var i = 0; i < _tabButtons.Length; i++)
        {
            var btn = _tabButtons[i];
            if (!btn.IsNone && _arena.IsAlive(btn))
            {
                _arena.ToggleClass(btn, ClassTabBtnActive, i == (int)_activeTab);
            }
        }
    }

    private void SyncOrRebuildActiveTabBody(NodeArena arena, DevToolsFullSnapshotDto snapshot)
    {
        if (_bodyContainer.IsNone || !arena.IsAlive(_bodyContainer)) return;

        var horizontal = UseHorizontalElementsSplit;
        if (_activeTab == DevToolsTab.Elements)
        {
            if (!_hasRetainedElementsWorkspace
                || _retainedHorizontalSplit != horizontal
                || _elementsWorkspaceRoot.IsNone
                || !arena.IsAlive(_elementsWorkspaceRoot))
            {
                SaveScrollOffsets(arena);
                ClearChildren(arena, _bodyContainer);
                ClearTransientControlHandles();
                BuildRetainedElementsWorkspace(arena, _bodyContainer, horizontal);
                _hasRetainedElementsWorkspace = true;
                _retainedHorizontalSplit = horizontal;
            }

            SyncRetainedElementsWorkspace(arena, snapshot);
            return;
        }

        _hasRetainedElementsWorkspace = false;
        ClearChildren(arena, _bodyContainer);
        ClearTransientControlHandles();

        switch (_activeTab)
        {
            case DevToolsTab.Changes:
                BuildChangesTab(arena, _bodyContainer, snapshot);
                break;
            case DevToolsTab.Tokens:
                BuildTokensTab(arena, _bodyContainer, snapshot);
                break;
            case DevToolsTab.Perf:
                BuildPerfTab(arena, _bodyContainer, snapshot);
                break;
            case DevToolsTab.Memory:
                BuildMemoryTab(arena, _bodyContainer, snapshot);
                break;
        }
    }

    private void SaveScrollOffsets(NodeArena arena)
    {
        if (!_treeScrollNode.IsNone && arena.IsAlive(_treeScrollNode))
        {
            _savedTreeScrollY = LayoutStyleTable.GetScrollState(arena, _treeScrollNode).ScrollOffsetY;
        }
        if (!_inspectorScrollNode.IsNone && arena.IsAlive(_inspectorScrollNode))
        {
            _savedInspectorScrollY = LayoutStyleTable.GetScrollState(arena, _inspectorScrollNode).ScrollOffsetY;
        }
    }

    private bool UseHorizontalElementsSplit => _isUndockedWindow || _dockPosition == DevToolsDockPosition.Bottom || _panelSize >= 640f;

    private ElementNodeDto? ResolveCurrentSelectedDto()
    {
        var selectedId = _agent.Overlay.SelectedNode.RawValue;
        return LastSnapshot?.RootElement is not null && selectedId != 0u
            ? FindNodeById(LastSnapshot.RootElement, selectedId)
            : null;
    }

    private void BuildRetainedElementsWorkspace(NodeArena arena, NodeId parent, bool horizontalSplit)
    {
        NodeId treeColumn;
        NodeId inspectorColumn;

        if (horizontalSplit)
        {
            var splitContainer = CreateScopedNode(arena, ElementTag.Div, "DevToolsElementsSplit", ClassSplitRow);
            StyleResolver.SetInlineStyle(arena, splitContainer, new InlineStyleBuilder(new StyleDeclaration())
                .FlexRow().FlexGrow(1f).Gap(6f).Declaration);
            arena.AppendChild(parent, splitContainer);
            _elementsWorkspaceRoot = splitContainer;

            treeColumn = CreateScopedNode(arena, ElementTag.Div, "DevToolsTreePane", ClassSplitPane);
            StyleResolver.SetInlineStyle(arena, treeColumn, new InlineStyleBuilder(new StyleDeclaration())
                .FlexColumn().FlexGrow(0.95f).Gap(4f).Declaration);
            arena.AppendChild(splitContainer, treeColumn);

            inspectorColumn = CreateScopedNode(arena, ElementTag.ScrollView, "DevToolsInspectorPane", ClassSplitPane);
            LayoutStyleTable.Edit(arena, inspectorColumn).SetOverflow(OverflowMode.Hidden, OverflowMode.Scroll);
            StyleResolver.SetInlineStyle(arena, inspectorColumn, new InlineStyleBuilder(new StyleDeclaration())
                .FlexColumn().FlexGrow(1.2f).Gap(5f).Declaration);
            if (_savedInspectorScrollY > 0f)
            {
                LayoutStyleTable.SetScrollOffset(arena, inspectorColumn, 0f, _savedInspectorScrollY);
            }
            arena.AppendChild(splitContainer, inspectorColumn);
            _inspectorScrollNode = inspectorColumn;
        }
        else
        {
            var vertCol = CreateScopedNode(arena, ElementTag.Div, "DevToolsElementsVert");
            StyleResolver.SetInlineStyle(arena, vertCol, new InlineStyleBuilder(new StyleDeclaration())
                .FlexColumn().Gap(5f).Declaration);
            arena.AppendChild(parent, vertCol);
            _elementsWorkspaceRoot = vertCol;
            treeColumn = vertCol;
            inspectorColumn = vertCol;
        }

        // ── Left Pane 1: Tree Mode Switcher (Hybrid | Comp | Nodes) + ↑Par + Fold
        var treeTopBar = CreateScopedNode(arena, ElementTag.Div, "DevToolsTreeModeRow", ClassRow);
        SetNoShrink(arena, treeTopBar);
        arena.AppendChild(treeColumn, treeTopBar);

        AddTreeModeButton(arena, treeTopBar, DevToolsTreeMode.Hybrid, "Hybrid");
        AddTreeModeButton(arena, treeTopBar, DevToolsTreeMode.Components, "Comp");
        AddTreeModeButton(arena, treeTopBar, DevToolsTreeMode.Nodes, "Nodes");

        AddMiniActionButton(arena, treeTopBar, "DevToolsSelectParent", "↑Par", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone && _agent.Arena.IsAlive(sel))
            {
                var p = _agent.Arena.GetTopology(sel).Parent;
                if (!p.IsNone && _agent.Arena.IsAlive(p))
                {
                    ExecuteAndReport(new DevToolsCommandDto("selectNode", NodeId: p.RawValue));
                }
            }
        });

        _foldButtonNode = AddMiniActionButton(arena, treeTopBar, "DevToolsToggleFold", "Fold", () =>
        {
            var sel = _agent.Overlay.SelectedNode.RawValue;
            if (sel != 0u)
            {
                if (!_collapsedNodeIds.Remove(sel)) _collapsedNodeIds.Add(sel);
                RebuildTreeRowsOnly();
            }
        });

        var searchRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsSearchRow", ClassRow);
        SetNoShrink(arena, searchRow);
        arena.AppendChild(treeColumn, searchRow);

        _searchInput = CreateInlineInput(
            arena,
            searchRow,
            debugName: "DevToolsSearchInput",
            initialValue: _searchQuery,
            placeholder: "Find component / tag / .class / #name (Ctrl+F)...",
            flexGrow: 1f,
            enableNumericNudge: false,
            commitOnBlur: false,
            onTextChanged: q =>
            {
                _searchQuery = q;
                _savedTreeScrollY = 0f;
                RebuildTreeRowsOnly();
            },
            onCommit: q =>
            {
                _searchQuery = q;
                RebuildTreeRowsOnly();
            });

        // ── Left Pane 2: Zero-Destroy Pooled Virtualized Elements Tree
        var treeScroll = CreateScopedNode(arena, ElementTag.ScrollView, "DevToolsElementsTree", ClassTreeScroll);
        ref var treeScrollExt = ref LayoutStyleTable.Edit(arena, treeScroll);
        treeScrollExt.SetOverflow(OverflowMode.Hidden, OverflowMode.Scroll);
        if (horizontalSplit)
        {
            StyleResolver.SetInlineStyle(arena, treeScroll, new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f).Declaration);
        }
        else
        {
            treeScrollExt.HasFlexShrink = true;
            treeScrollExt.FlexShrink = 0f;
            StyleResolver.SetInlineStyle(arena, treeScroll, new InlineStyleBuilder(new StyleDeclaration())
                .Height(204f).Declaration);
        }
        arena.AddEventListener(treeScroll, EventKind.Scroll, evt =>
        {
            var dy = MathF.Abs(evt.DeltaY) > 0.01f ? evt.DeltaY : 24f;
            _ = ScrollElementsTreeBy(dy);
        });
        if (_savedTreeScrollY > 0f)
        {
            LayoutStyleTable.SetScrollOffset(arena, treeScroll, 0f, _savedTreeScrollY);
        }
        arena.AppendChild(treeColumn, treeScroll);
        _treeScrollNode = treeScroll;

        _treeEmptyLabelNode = CreateScopedNode(arena, ElementTag.Text, "TreeEmptyText", ClassMutedText);
        SetDisplayVisible(arena, _treeEmptyLabelNode, false);
        arena.AppendChild(treeScroll, _treeEmptyLabelNode);

        _treeTopSpacerNode = CreateScopedNode(arena, ElementTag.Div, "TreeVirtualTopSpacer");
        SetNoShrink(arena, _treeTopSpacerNode);
        SetDisplayVisible(arena, _treeTopSpacerNode, false);
        arena.AppendChild(treeScroll, _treeTopSpacerNode);

        _treeRowsHostNode = CreateScopedNode(arena, ElementTag.Div, "TreePooledRowsHost");
        StyleResolver.SetInlineStyle(arena, _treeRowsHostNode, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(1f).Declaration);
        arena.AppendChild(treeScroll, _treeRowsHostNode);

        _treeBotSpacerNode = CreateScopedNode(arena, ElementTag.Div, "TreeVirtualBotSpacer");
        SetNoShrink(arena, _treeBotSpacerNode);
        SetDisplayVisible(arena, _treeBotSpacerNode, false);
        arena.AppendChild(treeScroll, _treeBotSpacerNode);

        // ── Left Pane 3: Zero-Destroy Pooled Clickable Ancestor Breadcrumb Bar
        _breadcrumbHost = CreateScopedNode(arena, ElementTag.Div, "DevToolsCrumbRow", ClassRow);
        SetNoShrink(arena, _breadcrumbHost);
        LayoutStyleTable.Edit(arena, _breadcrumbHost).FlexWrap = FlexWrap.Wrap;
        arena.AppendChild(treeColumn, _breadcrumbHost);

        _breadcrumbHintNode = CreateScopedNode(arena, ElementTag.Text, "DevToolsCrumbHint", ClassMutedText);
        arena.AppendChild(_breadcrumbHost, _breadcrumbHintNode);

        _breadcrumbEllipsisNode = CreateScopedNode(arena, ElementTag.Text, "DevToolsCrumbEllipsis", ClassMutedText);
        arena.SetText(_breadcrumbEllipsisNode, "… ›");
        SetDisplayVisible(arena, _breadcrumbEllipsisNode, false);
        arena.AppendChild(_breadcrumbHost, _breadcrumbEllipsisNode);

        // ── Left Pane 4: Quick DOM Toolbar
        var domBar = CreateScopedNode(arena, ElementTag.Div, "DevToolsDomToolbar", ClassRow);
        SetNoShrink(arena, domBar);
        arena.AppendChild(treeColumn, domBar);

        AddMiniActionButton(arena, domBar, "DevToolsAddDiv", "+Div", () => InsertChildQuick("div", null));
        AddMiniActionButton(arena, domBar, "DevToolsAddTxt", "+Txt", () => InsertChildQuick("text", "New Text"));
        AddMiniActionButton(arena, domBar, "DevToolsAddBtn", "+Btn", () => InsertChildQuick("button", "Button"));
        AddMiniActionButton(arena, domBar, "DevToolsDupNode", "Dup", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("duplicateNode", NodeId: sel.RawValue));
        });
        _hideToolbarButton = AddMiniActionButton(arena, domBar, "DevToolsHideNode", "Hide", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("toggleHidden", NodeId: sel.RawValue));
        });
        var delBtn = AddMiniActionButton(arena, domBar, "DevToolsDelNode", "Del", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("deleteNode", NodeId: sel.RawValue));
        });
        arena.ToggleClass(delBtn, ClassActionBtnWarn, true);

        // ── Right Pane 1: Selected Element Identity + Go-to-Source + Copy CSS Banner
        var identityCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsIdentityBar", ClassCard);
        SetNoShrink(arena, identityCard);
        arena.AppendChild(inspectorColumn, identityCard);

        var idRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsIdentityRow", ClassRow);
        arena.AppendChild(identityCard, idRow);

        _selectedIdentityText = CreateScopedNode(arena, ElementTag.Text, "DevToolsSelectedHeader", ClassCardTitle);
        StyleResolver.SetInlineStyle(arena, _selectedIdentityText, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(_selectedIdentityText, "No element selected");
        arena.AppendChild(idRow, _selectedIdentityText);

        _selectedSourceButton = CreateScopedNode(arena, ElementTag.Button, "DevToolsGoToSourceBtn", ClassMiniBtn);
        SetDisplayVisible(arena, _selectedSourceButton, false);
        arena.BindEvent(_selectedSourceButton, EventKind.Click, () =>
        {
            _ = TryOpenSourceLocation(_selectedSourceFile, _selectedSourceLine);
        });
        arena.AppendChild(idRow, _selectedSourceButton);

        _copyCssButton = AddMiniActionButton(arena, idRow, "DevToolsCopyCss", "Copy CSS", () =>
        {
            var selId = _agent.Overlay.SelectedNode.RawValue;
            if (selId == 0u)
            {
                SetStatus("Select an element first to copy CSS.");
                return;
            }
            var res = _agent.ExecuteCommand(new DevToolsCommandDto("exportCss", NodeId: selId));
            if (res.Success && !string.IsNullOrWhiteSpace(res.ExportedCss))
            {
                _clipboard.SetText(res.ExportedCss);
                SetStatus("Copied live CSS diff to clipboard!");
            }
            else
            {
                SetStatus(res.Message ?? "No CSS changes to copy.");
            }
            RequestPanelFrame();
        });

        // ── Right Pane 2: Sub-Tabs Bar (Properties | Layout | Styles | Content)
        var subTabBar = CreateScopedNode(arena, ElementTag.Div, "DevToolsSubTabBar", ClassSubTabBar);
        SetNoShrink(arena, subTabBar);
        arena.AppendChild(inspectorColumn, subTabBar);

        AddElementsSubTabButton(arena, subTabBar, DevToolsElementsSubTab.Properties, "Properties");
        AddElementsSubTabButton(arena, subTabBar, DevToolsElementsSubTab.Computed, "Layout");
        AddElementsSubTabButton(arena, subTabBar, DevToolsElementsSubTab.Styles, "Styles");
        AddElementsSubTabButton(arena, subTabBar, DevToolsElementsSubTab.Content, "Content");

        // ── Right Pane 3: Shared Popover Slot (Dropdown + 2D HSV Color Picker)
        MountSharedInspectorPopovers(arena, inspectorColumn);

        // ── Right Pane 4: Retained Sub-Tab Content Panes
        _propertiesPaneHost = CreateRetainedSubTabPane(arena, inspectorColumn, "DevToolsPropertiesPane");
        BuildRetainedPropertiesPane(arena, _propertiesPaneHost);

        _computedPaneHost = CreateRetainedSubTabPane(arena, inspectorColumn, "DevToolsComputedPane");
        BuildRetainedComputedPane(arena, _computedPaneHost);

        _stylesPaneHost = CreateRetainedSubTabPane(arena, inspectorColumn, "DevToolsStylesPane");
        BuildRetainedStylesPane(arena, _stylesPaneHost);

        _contentPaneHost = CreateRetainedSubTabPane(arena, inspectorColumn, "DevToolsContentPane");
        BuildRetainedContentPane(arena, _contentPaneHost);

        UpdateTreeModeButtonStates();
        UpdateElementsSubTabVisibility(arena);
    }

    private static NodeId CreateRetainedSubTabPane(NodeArena arena, NodeId parent, string name)
    {
        var host = CreateScopedNode(arena, ElementTag.Div, name);
        StyleResolver.SetInlineStyle(arena, host, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(5f).Declaration);
        arena.AppendChild(parent, host);
        return host;
    }

    private void AddTreeModeButton(NodeArena arena, NodeId bar, DevToolsTreeMode mode, string label)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsTreeMode_{mode}", ClassMiniBtn);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, () => TreeMode = mode);
        arena.AppendChild(bar, btn);
        _treeModeButtons[(int)mode] = btn;
    }

    private void UpdateTreeModeButtonStates()
    {
        if (_arena is null) return;
        for (var i = 0; i < _treeModeButtons.Length; i++)
        {
            var b = _treeModeButtons[i];
            if (!b.IsNone && _arena.IsAlive(b))
            {
                _arena.ToggleClass(b, ClassToolBtnActive, i == (int)_treeMode);
            }
        }
    }

    private void UpdateElementsSubTabVisibility(NodeArena arena)
    {
        for (var i = 0; i < _elementsSubTabButtons.Length; i++)
        {
            var btn = _elementsSubTabButtons[i];
            if (!btn.IsNone && arena.IsAlive(btn))
            {
                arena.ToggleClass(btn, ClassSubTabBtnActive, i == (int)_activeElementsSubTab);
            }
        }

        SetDisplayVisible(arena, _propertiesPaneHost, _activeElementsSubTab == DevToolsElementsSubTab.Properties);
        SetDisplayVisible(arena, _computedPaneHost, _activeElementsSubTab == DevToolsElementsSubTab.Computed);
        SetDisplayVisible(arena, _stylesPaneHost, _activeElementsSubTab == DevToolsElementsSubTab.Styles);
        SetDisplayVisible(arena, _contentPaneHost, _activeElementsSubTab == DevToolsElementsSubTab.Content);
    }

    private void SyncRetainedElementsWorkspace(NodeArena arena, DevToolsFullSnapshotDto snapshot)
    {
        var selectedId = _agent.Overlay.SelectedNode.RawValue;
        ElementNodeDto? selectedDto = snapshot.RootElement is not null && selectedId != 0u
            ? FindNodeById(snapshot.RootElement, selectedId)
            : null;

        _searchInput?.SyncExternalText(_searchQuery);
        if (!_foldButtonNode.IsNone && arena.IsAlive(_foldButtonNode))
        {
            arena.SetText(_foldButtonNode, selectedId != 0u && _collapsedNodeIds.Contains(selectedId) ? "Exp" : "Fold");
        }
        if (!_hideToolbarButton.IsNone && arena.IsAlive(_hideToolbarButton))
        {
            var isHidden = selectedDto is { IsHidden: true };
            arena.SetText(_hideToolbarButton, isHidden ? "Show" : "Hide");
            arena.ToggleClass(_hideToolbarButton, ClassToolBtnActive, isHidden);
        }

        // Sync pooled virtualized tree rows (ZERO DestroySubtree!)
        if (!_treeScrollNode.IsNone && arena.IsAlive(_treeScrollNode))
        {
            _elementRowNodes.Clear();
            _elementRowTargetIds.Clear();
            PopulateElementTreeRows(arena, snapshot.RootElement, selectedId, ref selectedDto);
        }

        // Sync pooled clickable breadcrumbs (ZERO DestroySubtree!)
        SyncClickableBreadcrumbs(arena, snapshot.RootElement, selectedId);

        // Sync selected element identity & Go-to-Source header
        SyncSelectedElementHeader(arena, selectedDto);

        // Sync active retained inspector sub-tabs (ZERO DestroySubtree!)
        UpdateElementsSubTabVisibility(arena);
        SyncRetainedElementsInspector(selectedDto);
    }

    private void SyncSelectedElementHeader(NodeArena arena, ElementNodeDto? selectedDto)
    {
        if (_selectedIdentityText.IsNone || !arena.IsAlive(_selectedIdentityText)) return;
        if (selectedDto is null)
        {
            arena.SetText(_selectedIdentityText, _agent.Overlay.IsPickerActive
                ? "PICK MODE — hover & click any element (wheel cycles layers)"
                : "No element selected — click tree or Pick (Ctrl+Shift+C)");
            SetDisplayVisible(arena, _selectedSourceButton, false);
            return;
        }

        var compPrefix = !string.IsNullOrEmpty(selectedDto.ComponentName)
            ? $"<{selectedDto.ComponentName}> "
            : string.Empty;
        var cls = selectedDto.Classes.Length > 0 ? $" .{string.Join('.', selectedDto.Classes)}" : string.Empty;
        var nm = !string.IsNullOrEmpty(selectedDto.Name) && !selectedDto.Name.Equals(selectedDto.Tag, StringComparison.OrdinalIgnoreCase)
            ? $" #{selectedDto.Name}"
            : string.Empty;
        arena.SetText(_selectedIdentityText, Truncate($"{compPrefix}<{selectedDto.Tag}>{nm}{cls}", _isUndockedWindow ? 64 : 38));

        var srcFile = selectedDto.ComponentSourceFile;
        var srcLine = selectedDto.ComponentSourceLine;
        if (string.IsNullOrEmpty(srcFile) && selectedDto.MatchedRules is { Length: > 0 } rules)
        {
            for (var i = rules.Length - 1; i >= 0; i--)
            {
                if (!string.IsNullOrEmpty(rules[i].SourceFile))
                {
                    srcFile = rules[i].SourceFile;
                    srcLine = rules[i].SourceLine;
                    break;
                }
            }
        }

        _selectedSourceFile = srcFile;
        _selectedSourceLine = srcLine;
        if (!string.IsNullOrEmpty(srcFile))
        {
            var fn = Path.GetFileName(srcFile);
            var loc = srcLine > 0 ? $"{fn}:{srcLine} ↗" : $"{fn} ↗";
            arena.SetText(_selectedSourceButton, Truncate(loc, 22));
            SetDisplayVisible(arena, _selectedSourceButton, true);
        }
        else
        {
            SetDisplayVisible(arena, _selectedSourceButton, false);
        }
    }

    private void SyncRetainedElementsInspector(ElementNodeDto? selectedDto)
    {
        SyncRetainedPropertiesPane(selectedDto);
        SyncRetainedComputedPane(selectedDto);
        SyncRetainedStylesPane(selectedDto);
        SyncRetainedContentPane(selectedDto);
    }

    private void SyncClickableBreadcrumbs(NodeArena arena, ElementNodeDto? root, uint selectedId)
    {
        if (_breadcrumbHost.IsNone || !arena.IsAlive(_breadcrumbHost)) return;

        if (root is null || selectedId == 0u)
        {
            SetDisplayVisible(arena, _breadcrumbHintNode, true);
            arena.SetText(_breadcrumbHintNode,
                _agent.Overlay.IsPickerActive
                    ? "PICK: wheel cycles overlapping layers, Alt includes hit-test-off, Esc/right-click cancels"
                    : "Tip: Press Ctrl+Shift over any control to quick-inspect");
            SetDisplayVisible(arena, _breadcrumbEllipsisNode, false);
            for (var i = 0; i < _breadcrumbPool.Count; i++)
            {
                SetDisplayVisible(arena, _breadcrumbPool[i].SepNode, false);
                SetDisplayVisible(arena, _breadcrumbPool[i].ButtonNode, false);
            }
            return;
        }

        var chain = new List<ElementNodeDto>(10);
        if (!CollectBreadcrumbNodes(root, selectedId, chain) || chain.Count == 0)
        {
            SetDisplayVisible(arena, _breadcrumbHintNode, true);
            arena.SetText(_breadcrumbHintNode, $"Node #{selectedId}");
            SetDisplayVisible(arena, _breadcrumbEllipsisNode, false);
            for (var i = 0; i < _breadcrumbPool.Count; i++)
            {
                SetDisplayVisible(arena, _breadcrumbPool[i].SepNode, false);
                SetDisplayVisible(arena, _breadcrumbPool[i].ButtonNode, false);
            }
            return;
        }

        SetDisplayVisible(arena, _breadcrumbHintNode, false);
        var startIdx = Math.Max(0, chain.Count - (_isUndockedWindow ? 7 : 4));
        SetDisplayVisible(arena, _breadcrumbEllipsisNode, startIdx > 0);

        var visibleCount = chain.Count - startIdx;
        while (_breadcrumbPool.Count < visibleCount)
        {
            var slotIndex = _breadcrumbPool.Count;
            var sep = CreateScopedNode(arena, ElementTag.Text, $"CrumbSep_{slotIndex}", ClassMutedText);
            arena.SetText(sep, "›");
            arena.AppendChild(_breadcrumbHost, sep);

            var btn = CreateScopedNode(arena, ElementTag.Button, $"CrumbBtn_{slotIndex}", ClassMiniBtn);
            StyleResolver.SetInlineStyle(arena, btn, new StyleDeclaration { Height = 17f, Padding = new EdgeInsets(0f, 4f, 0f, 4f), FontSize = 9.5f });
            var slot = new PooledBreadcrumbSlot { SepNode = sep, ButtonNode = btn, TargetNodeId = 0u };
            arena.BindEvent(btn, EventKind.Click, () =>
            {
                if (slot.TargetNodeId != 0u)
                {
                    ExecuteAndReport(new DevToolsCommandDto("selectNode", NodeId: slot.TargetNodeId));
                }
            });
            arena.AppendChild(_breadcrumbHost, btn);
            _breadcrumbPool.Add(slot);
        }

        for (var i = 0; i < _breadcrumbPool.Count; i++)
        {
            var slot = _breadcrumbPool[i];
            if (i >= visibleCount)
            {
                SetDisplayVisible(arena, slot.SepNode, false);
                SetDisplayVisible(arena, slot.ButtonNode, false);
                continue;
            }

            var item = chain[startIdx + i];
            var isCur = item.NodeId == selectedId;
            var label = item.IsComponentRoot && !string.IsNullOrEmpty(item.ComponentName)
                ? $"<{item.ComponentName}>"
                : (item.Classes.Length > 0 ? $"{item.Tag}.{item.Classes[0]}" : item.Tag);

            slot.TargetNodeId = item.NodeId;
            SetDisplayVisible(arena, slot.SepNode, i > 0);
            SetDisplayVisible(arena, slot.ButtonNode, true);
            arena.ToggleClass(slot.ButtonNode, ClassToolBtnActive, isCur);
            arena.SetText(slot.ButtonNode, Truncate(label, 18));
        }
    }

    private void InsertChildQuick(string tag, string? text)
    {
        var target = _agent.Overlay.SelectedNode;
        if (target.IsNone || !_agent.Arena.IsAlive(target))
        {
            target = _inspectedRootProvider();
        }
        if (target.IsNone || !_agent.Arena.IsAlive(target)) return;
        ExecuteAndReport(new DevToolsCommandDto("insertElement", NodeId: target.RawValue, Tag: tag, Text: text, PositionMode: "append"));
    }

    private void RebuildTreeRowsOnly()
    {
        if (_arena is null || _treeScrollNode.IsNone || !_arena.IsAlive(_treeScrollNode) || LastSnapshot is null)
        {
            return;
        }

        _elementRowNodes.Clear();
        _elementRowTargetIds.Clear();
        ElementNodeDto? selDto = null;
        PopulateElementTreeRows(_arena, LastSnapshot.RootElement, _agent.Overlay.SelectedNode.RawValue, ref selDto);
        StyleResolver.ResolveTree(_arena, _treeScrollNode);
        _arena.MarkDirty(_treeScrollNode, DirtyFlags.Layout | DirtyFlags.Paint);
        RequestPanelFrame();
    }

    private void PopulateElementTreeRows(
        NodeArena arena,
        ElementNodeDto? rootElement,
        uint selectedId,
        ref ElementNodeDto? selectedDto)
    {
        _flatTreeEntries.Clear();
        if (rootElement is null)
        {
            arena.SetText(_treeEmptyLabelNode, "(No inspected nodes)");
            SetDisplayVisible(arena, _treeEmptyLabelNode, true);
            SetDisplayVisible(arena, _treeTopSpacerNode, false);
            SetDisplayVisible(arena, _treeBotSpacerNode, false);
            HidePooledTreeRowsFrom(arena, 0);
            return;
        }

        var q = _searchQuery.Trim();
        FlattenVisibleTree(rootElement, depth: 0, selectedId, q, ref selectedDto);

        if (_flatTreeEntries.Count == 0)
        {
            arena.SetText(_treeEmptyLabelNode,
                _treeMode == DevToolsTreeMode.Components && q.Length == 0
                    ? "(No mounted .wowui components found — switch to Hybrid or Nodes)"
                    : $"(No elements matching \"{q}\")");
            SetDisplayVisible(arena, _treeEmptyLabelNode, true);
            SetDisplayVisible(arena, _treeTopSpacerNode, false);
            SetDisplayVisible(arena, _treeBotSpacerNode, false);
            HidePooledTreeRowsFrom(arena, 0);
            return;
        }

        SetDisplayVisible(arena, _treeEmptyLabelNode, false);
        if (selectedDto is null && selectedId != 0u)
        {
            selectedDto = FindNodeById(rootElement, selectedId);
        }

        var totalRows = _flatTreeEntries.Count;
        var firstIdx = 0;
        var endIdx = totalRows;
        if (totalRows > VirtualTreeWindowSize)
        {
            var approxFirst = (int)MathF.Floor(_savedTreeScrollY / TreeRowHeight) - 30;
            firstIdx = Math.Clamp(approxFirst, 0, totalRows - VirtualTreeWindowSize);
            endIdx = Math.Min(totalRows, firstIdx + VirtualTreeWindowSize);
        }

        if (firstIdx > 0)
        {
            StyleResolver.SetInlineStyle(arena, _treeTopSpacerNode, new StyleDeclaration { Height = firstIdx * TreeRowHeight });
            SetDisplayVisible(arena, _treeTopSpacerNode, true);
        }
        else
        {
            SetDisplayVisible(arena, _treeTopSpacerNode, false);
        }

        var windowCount = endIdx - firstIdx;
        EnsureTreeRowPoolCapacity(arena, windowCount);

        for (var w = 0; w < windowCount; w++)
        {
            var entry = _flatTreeEntries[firstIdx + w];
            var slot = _treeRowPool[w];
            SyncPooledTreeRow(arena, slot, in entry, selectedId);
            _elementRowNodes.Add(slot.RowNode);
            _elementRowTargetIds.Add(entry.Node.NodeId);
        }
        HidePooledTreeRowsFrom(arena, windowCount);

        if (endIdx < totalRows)
        {
            StyleResolver.SetInlineStyle(arena, _treeBotSpacerNode, new StyleDeclaration { Height = (totalRows - endIdx) * TreeRowHeight });
            SetDisplayVisible(arena, _treeBotSpacerNode, true);
        }
        else
        {
            SetDisplayVisible(arena, _treeBotSpacerNode, false);
        }
    }

    private void EnsureTreeRowPoolCapacity(NodeArena arena, int needed)
    {
        while (_treeRowPool.Count < needed)
        {
            var idx = _treeRowPool.Count;
            var row = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRow_{idx}", ClassTreeRow);
            SetNoShrink(arena, row);
            LayoutStyleTable.Edit(arena, row).Position = PositionType.Relative;

            var foldHotspot = CreateScopedNode(arena, ElementTag.Button, $"FoldPoolHotspot_{idx}");
            ref var fhExt = ref LayoutStyleTable.Edit(arena, foldHotspot);
            fhExt.Position = PositionType.Absolute;
            fhExt.InsetTop = LayoutLength.Px(0f);
            StyleResolver.SetInlineStyle(arena, foldHotspot, new InlineStyleBuilder(new StyleDeclaration())
                .Width(18f)
                .Height(22f)
                .Background(new ColorRgba(0, 0, 0, 0))
                .Border(0f, new ColorRgba(0, 0, 0, 0))
                .Declaration);
            arena.AppendChild(row, foldHotspot);

            var slot = new PooledTreeRow
            {
                RowNode = row,
                FoldHotspotNode = foldHotspot,
                TargetNodeId = 0u,
                HasChildren = false
            };

            arena.AddEventListener(foldHotspot, EventKind.Click, evt =>
            {
                if (slot.HasChildren && slot.TargetNodeId != 0u)
                {
                    if (!_collapsedNodeIds.Remove(slot.TargetNodeId)) _collapsedNodeIds.Add(slot.TargetNodeId);
                    RebuildTreeRowsOnly();
                }
                evt.StopPropagation();
            });

            arena.BindEvent(row, EventKind.Click, () =>
            {
                if (slot.TargetNodeId != 0u)
                {
                    ExecuteAndReport(new DevToolsCommandDto("selectNode", NodeId: slot.TargetNodeId));
                }
            });
            arena.AddEventListener(row, EventKind.DoubleClick, evt =>
            {
                _ = evt;
                if (slot.TargetNodeId != 0u)
                {
                    _ = _agent.ExecuteCommand(new DevToolsCommandDto("selectNode", NodeId: slot.TargetNodeId));
                    SelectElementsSubTab(DevToolsElementsSubTab.Content);
                }
            });
            arena.AddEventListener(row, EventKind.PointerEnter, _ =>
            {
                var t = new NodeId(slot.TargetNodeId);
                if (!t.IsNone && _agent.Arena.IsAlive(t) && !_agent.IsNodeExcluded(t))
                {
                    _agent.Overlay.HoveredNode = t;
                }
            });
            arena.AddEventListener(row, EventKind.PointerLeave, _ =>
            {
                if (_agent.Overlay.HoveredNode.RawValue == slot.TargetNodeId)
                {
                    _agent.Overlay.HoveredNode = NodeId.None;
                }
            });

            arena.AppendChild(_treeRowsHostNode, row);
            _treeRowPool.Add(slot);
        }
    }

    private void SyncPooledTreeRow(NodeArena arena, PooledTreeRow slot, in FlatTreeEntry entry, uint selectedId)
    {
        var node = entry.Node;
        var isSelected = node.NodeId == selectedId;
        var isComp = _treeMode != DevToolsTreeMode.Nodes && node.IsComponentRoot && !string.IsNullOrEmpty(node.ComponentName);

        slot.TargetNodeId = node.NodeId;
        slot.HasChildren = entry.HasChildren;
        SetDisplayVisible(arena, slot.RowNode, true);

        arena.ToggleClass(slot.RowNode, ClassTreeRowSelected, isSelected);
        arena.ToggleClass(slot.RowNode, ClassTreeRowComponent, !isSelected && isComp);
        arena.ToggleClass(slot.RowNode, ClassTreeRowHidden, node.IsHidden);

        var indent = new string(' ', Math.Min(entry.Depth, 14) * 2);
        var arrow = entry.HasChildren ? (entry.IsCollapsed ? "▸ " : "▾ ") : "  ";
        var primaryTag = isComp ? $"{node.ComponentName} ({node.Tag})" : node.Tag;
        var cls = node.Classes.Length > 0 ? $" .{node.Classes[0]}" : string.Empty;
        var showDebugName = !string.IsNullOrEmpty(node.Name)
            && !node.Name.Equals(node.Tag, StringComparison.OrdinalIgnoreCase)
            && !node.Name.Equals(node.ComponentName, StringComparison.OrdinalIgnoreCase);
        var dbg = showDebugName ? $" #{node.Name}" : string.Empty;
        var txt = string.IsNullOrWhiteSpace(node.Text) ? string.Empty : $" \"{Truncate(node.Text, 16)}\"";
        var hid = node.IsHidden ? " [hidden]" : string.Empty;
        var rb = node.BoundaryFlags.Contains("RepaintBoundary", StringComparison.Ordinal) ? " [RB]" : string.Empty;
        var mod = node.InlineOverrides is { Length: > 0 } ? " *" : string.Empty;
        var maxChars = _isUndockedWindow ? 78 : 56;
        var label = Truncate($"{indent}{arrow}<{primaryTag}>{cls}{dbg}{txt}{hid}{rb}{mod}", maxChars);
        arena.SetText(slot.RowNode, label);

        if (entry.HasChildren)
        {
            LayoutStyleTable.Edit(arena, slot.FoldHotspotNode).InsetLeft = LayoutLength.Px(Math.Min(entry.Depth * 7f, 72f));
            SetDisplayVisible(arena, slot.FoldHotspotNode, true);
        }
        else
        {
            SetDisplayVisible(arena, slot.FoldHotspotNode, false);
        }
    }

    private void HidePooledTreeRowsFrom(NodeArena arena, int startIndex)
    {
        for (var i = startIndex; i < _treeRowPool.Count; i++)
        {
            SetDisplayVisible(arena, _treeRowPool[i].RowNode, false);
        }
    }

    private void FlattenVisibleTree(
        ElementNodeDto node,
        int depth,
        uint selectedId,
        string query,
        ref ElementNodeDto? selectedDto)
    {
        if (node.NodeId == selectedId)
        {
            selectedDto = node;
        }

        if (query.Length > 0 && !SubtreeMatchesQuery(node, query))
        {
            return;
        }

        var includeSelf = _treeMode != DevToolsTreeMode.Components
            || node.IsComponentRoot
            || depth == 0;

        if (includeSelf)
        {
            var hasVisibleChildren = node.Children.Length > 0;
            var isCollapsed = hasVisibleChildren && query.Length == 0 && _collapsedNodeIds.Contains(node.NodeId);
            _flatTreeEntries.Add(new FlatTreeEntry(node, depth, hasVisibleChildren, isCollapsed));

            if (isCollapsed)
            {
                return;
            }
        }

        var childDepth = includeSelf ? depth + 1 : depth;
        for (var i = 0; i < node.Children.Length; i++)
        {
            FlattenVisibleTree(node.Children[i], childDepth, selectedId, query, ref selectedDto);
        }
    }

    private static bool NodeMatchesQuery(ElementNodeDto node, string q)
    {
        if (q.Length == 0) return true;
        if (node.Tag.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(node.ComponentName) && node.ComponentName.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(node.Name) && node.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(node.Text) && node.Text.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        for (var i = 0; i < node.Classes.Length; i++)
        {
            if (node.Classes[i].Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool SubtreeMatchesQuery(ElementNodeDto node, string q)
    {
        if (q.Length == 0 || NodeMatchesQuery(node, q)) return true;
        for (var i = 0; i < node.Children.Length; i++)
        {
            if (SubtreeMatchesQuery(node.Children[i], q)) return true;
        }
        return false;
    }

    private void AddElementsSubTabButton(NodeArena arena, NodeId bar, DevToolsElementsSubTab subTab, string label)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsSubTab_{label}", ClassSubTabBtn);
        if (_activeElementsSubTab == subTab) arena.ToggleClass(btn, ClassSubTabBtnActive, true);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, () => SelectElementsSubTab(subTab));
        arena.AppendChild(bar, btn);
        _elementsSubTabButtons[(int)subTab] = btn;
    }

    private DevToolsInlineInput CreateInlineInput(
        NodeArena arena,
        NodeId parent,
        string debugName,
        string? initialValue,
        string placeholder,
        float flexGrow = 1f,
        float? fixedWidth = null,
        bool enableNumericNudge = false,
        bool commitOnBlur = true,
        Action<string>? onTextChanged = null,
        Action<string>? onCommit = null,
        Action<string>? onNudge = null,
        Action? onCancel = null,
        Action<bool>? onTabNavigate = null,
        Func<string, bool>? onLivePreview = null,
        Func<string, bool>? onTryCommit = null)
    {
        var node = CreateScopedNode(arena, ElementTag.Input, debugName, ClassInput);
        var decl = new StyleDeclaration();
        if (fixedWidth.HasValue) decl.Width = fixedWidth.Value;
        else decl.FlexGrow = flexGrow;
        StyleResolver.SetInlineStyle(arena, node, decl);
        arena.AppendChild(parent, node);

        var ctrl = new DevToolsInlineInput(
            _panelPipeline ?? _agent.Pipeline,
            initialValue,
            placeholder,
            ClassInputPlaceholder,
            ClassInputFocused,
            _clipboard,
            enableNumericNudge,
            onTextChanged,
            onCommit,
            onNudge,
            onCancel: onCancel,
            commitOnBlur: commitOnBlur,
            onTabNavigate: onTabNavigate,
            onLivePreview: onLivePreview,
            onTryCommit: onTryCommit,
            invalidClassAtom: ClassInputInvalid);
        ctrl.Attach(arena, node);
        return ctrl;
    }

    private static NodeId AddMiniActionButton(NodeArena arena, NodeId parent, string debugName, string label, Action onClick)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, debugName, ClassMiniBtn);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, onClick);
        arena.AppendChild(parent, btn);
        return btn;
    }

    private static void SetNoShrink(NodeArena arena, NodeId node)
    {
        ref var ext = ref LayoutStyleTable.Edit(arena, node);
        ext.HasFlexShrink = true;
        ext.FlexShrink = 0f;
    }

    private void ApplyRootPositioning(NodeArena arena, NodeId root)
    {
        ref var ext = ref LayoutStyleTable.Edit(arena, root);
        ext.Position = PositionType.Fixed;
        ext.SetZIndex(PanelZIndex);
        ext.SetOverflow(OverflowMode.Hidden, OverflowMode.Hidden);

        var decl = new StyleDeclaration();
        var builder = new InlineStyleBuilder(decl);

        if (_isUndockedWindow)
        {
            ext.SetInset(
                top: LayoutLength.Px(0f),
                right: LayoutLength.Px(0f),
                bottom: LayoutLength.Px(0f),
                left: LayoutLength.Px(0f));
            builder.FlexRow();
            decl.Width = Optional<float>.None;
            decl.Height = Optional<float>.None;
        }
        else if (_dockPosition == DevToolsDockPosition.Right)
        {
            ext.SetInset(
                top: LayoutLength.Px(0f),
                right: LayoutLength.Px(0f),
                bottom: LayoutLength.Px(0f),
                left: LayoutLength.Auto);
            builder.FlexRow().Width(_panelSize);
            decl.Height = Optional<float>.None;
        }
        else
        {
            ext.SetInset(
                top: LayoutLength.Auto,
                right: LayoutLength.Px(0f),
                bottom: LayoutLength.Px(0f),
                left: LayoutLength.Px(0f));
            builder.FlexColumn().Height(_panelSize);
            decl.Width = Optional<float>.None;
        }

        StyleResolver.SetInlineStyle(arena, root, decl);

        if (!_splitterNode.IsNone && arena.IsAlive(_splitterNode))
        {
            SetDisplayVisible(arena, _splitterNode, !_isUndockedWindow);
            var sDecl = new StyleDeclaration();
            if (_dockPosition == DevToolsDockPosition.Right) sDecl.Width = 5f;
            else sDecl.Height = 5f;
            StyleResolver.SetInlineStyle(arena, _splitterNode, sDecl);
        }
    }

    private static NodeId CreateScopedNode(NodeArena arena, ElementTag tag, string debugName, ushort classAtom = 0)
    {
        var node = arena.CreateNode(tag, debugName);
        StyleResolver.SetNodeScope(arena, node, StyleKey.ScopeId);
        if (classAtom != 0)
        {
            arena.ToggleClass(node, classAtom, true);
            if (classAtom == ClassHeader || classAtom == ClassTabBar || classAtom == ClassSubTabBar
                || classAtom == ClassCard || classAtom == ClassSwatchRow || classAtom == ClassRuleBlock)
            {
                SetNoShrink(arena, node);
            }
        }
        return node;
    }

    private static void ClearChildren(NodeArena arena, NodeId parent)
    {
        var child = arena.GetTopology(parent).FirstChild;
        while (!child.IsNone)
        {
            var next = arena.GetTopology(child).NextSibling;
            arena.DestroySubtree(child);
            child = next;
        }
    }

    private static ElementNodeDto? FindNodeById(ElementNodeDto node, uint targetId)
    {
        if (node.NodeId == targetId) return node;
        for (var i = 0; i < node.Children.Length; i++)
        {
            var found = FindNodeById(node.Children[i], targetId);
            if (found is not null) return found;
        }
        return null;
    }

    private static bool CollectBreadcrumbNodes(ElementNodeDto node, uint targetId, List<ElementNodeDto> chain)
    {
        chain.Add(node);
        if (node.NodeId == targetId) return true;
        for (var i = 0; i < node.Children.Length; i++)
        {
            if (CollectBreadcrumbNodes(node.Children[i], targetId, chain)) return true;
        }
        chain.RemoveAt(chain.Count - 1);
        return false;
    }

    private static void AddTextLine(NodeArena arena, NodeId parent, ushort classAtom, string text)
    {
        var node = CreateScopedNode(arena, ElementTag.Text, "DevToolsText", classAtom);
        arena.SetText(node, text);
        arena.AppendChild(parent, node);
    }

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        return string.Concat(text.AsSpan(0, Math.Max(1, maxChars - 1)), "…");
    }

    private static ResolvedStyleSheet BuildPanelStyleSheet()
    {
        var css = new StyleSheetBuilder(StyleKey.ScopeId);

        css.Rule(".wdt-panel")
            .Background(PanelBg)
            .Border(1f, PanelBorder)
            .Color(TextPrimary)
            .FontSize(11.5f);

        css.Rule(".wdt-splitter")
            .Background(new ColorRgba(34, 42, 58, 255));

        css.Rule(".wdt-splitter:hover")
            .Background(AccentBlue);

        css.Rule(".wdt-splitter.wdt-splitter-active")
            .Background(AccentCyan);

        css.Rule(".wdt-main-shell")
            .FlexColumn()
            .FlexGrow(1f)
            .Padding(6f)
            .Gap(5f);

        css.Rule(".wdt-header")
            .FlexRow()
            .Height(24f)
            .Gap(3f)
            .AlignCenter();

        css.Rule(".wdt-title")
            .FlexGrow(1f)
            .FontSize(11.5f)
            .FontWeight(600)
            .Color(AccentLightBlue);

        css.Rule(".wdt-tool-btn")
            .Height(22f)
            .Padding(2f, 5f)
            .Background(new ColorRgba(28, 34, 46, 255))
            .Border(1f, PanelBorder)
            .BorderRadius(4f)
            .Color(TextMuted)
            .FontSize(10f);

        css.Rule(".wdt-tool-btn:hover")
            .BorderColor(AccentBlue)
            .Color(TextPrimary);

        css.Rule(".wdt-tool-btn.wdt-tool-btn-active")
            .Background(new ColorRgba(21, 52, 89, 255))
            .BorderColor(AccentBlue)
            .Color(AccentLightBlue);

        css.Rule(".wdt-tool-btn.wdt-tool-btn-cyan")
            .Background(new ColorRgba(17, 62, 66, 255))
            .BorderColor(AccentCyan)
            .Color(new ColorRgba(135, 232, 222, 255));

        css.Rule(".wdt-tool-btn.wdt-tool-btn-magenta")
            .Background(new ColorRgba(78, 22, 52, 255))
            .BorderColor(new ColorRgba(255, 64, 129, 255))
            .Color(new ColorRgba(255, 133, 192, 255));

        css.Rule(".wdt-tool-btn.wdt-tool-btn-amber")
            .Background(new ColorRgba(72, 48, 16, 255))
            .BorderColor(AccentAmber)
            .Color(new ColorRgba(255, 214, 102, 255));

        css.Rule(".wdt-close-btn")
            .Width(22f)
            .Height(22f)
            .Padding(1f, 5f)
            .Background(new ColorRgba(58, 27, 34, 255))
            .Border(1f, new ColorRgba(125, 48, 60, 255))
            .BorderRadius(4f)
            .Color(new ColorRgba(255, 140, 145, 255))
            .FontSize(12f);

        css.Rule(".wdt-close-btn:hover")
            .Background(new ColorRgba(125, 36, 48, 255))
            .Color(ColorRgba.FromHex("#FFFFFF"));

        css.Rule(".wdt-tab-bar")
            .FlexRow()
            .Height(24f)
            .Gap(4f);

        css.Rule(".wdt-tab-btn")
            .FlexGrow(1f)
            .Height(24f)
            .Padding(3f, 5f)
            .Background(new ColorRgba(26, 32, 44, 255))
            .Border(1f, CardBorder)
            .BorderRadius(4f)
            .Color(TextMuted)
            .FontSize(10.5f);

        css.Rule(".wdt-tab-btn:hover")
            .BorderColor(AccentBlue)
            .Color(TextPrimary);

        css.Rule(".wdt-tab-btn.wdt-tab-btn-active")
            .Background(new ColorRgba(21, 52, 89, 255))
            .BorderColor(AccentBlue)
            .Color(AccentLightBlue);

        css.Rule(".wdt-subtab-bar")
            .FlexRow()
            .Height(22f)
            .Gap(3f);

        css.Rule(".wdt-subtab-btn")
            .FlexGrow(1f)
            .Height(22f)
            .Padding(2f, 6f)
            .Background(new ColorRgba(20, 25, 35, 255))
            .Border(1f, CardBorder)
            .BorderRadius(4f)
            .Color(TextMuted)
            .FontSize(10.5f);

        css.Rule(".wdt-subtab-btn:hover")
            .BorderColor(AccentBlue)
            .Color(TextPrimary);

        css.Rule(".wdt-subtab-btn.wdt-subtab-btn-active")
            .Background(new ColorRgba(24, 48, 82, 255))
            .BorderColor(AccentBlue)
            .Color(AccentLightBlue);

        css.Rule(".wdt-body")
            .FlexColumn()
            .FlexGrow(1f)
            .Gap(5f);

        css.Rule(".wdt-split-row")
            .FlexRow()
            .FlexGrow(1f)
            .Gap(6f);

        css.Rule(".wdt-split-pane")
            .FlexColumn()
            .Gap(4f);

        css.Rule(".wdt-card")
            .FlexColumn()
            .Padding(5f)
            .Gap(3f)
            .Background(CardBg)
            .Border(1f, CardBorder)
            .BorderRadius(5f);

        css.Rule(".wdt-card-title")
            .FontSize(11f)
            .FontWeight(600)
            .Color(AccentLightBlue);

        css.Rule(".wdt-tree-scroll")
            .FlexColumn()
            .Padding(3f)
            .Gap(1f)
            .Background(TreeBg)
            .Border(1f, CardBorder)
            .BorderRadius(5f);

        css.Rule(".wdt-tree-row")
            .Height(23f)
            .Padding(3f, 6f)
            .Background(new ColorRgba(18, 23, 32, 255))
            .Border(1f, new ColorRgba(26, 33, 46, 255))
            .BorderRadius(3f)
            .Color(TextPrimary)
            .FontSize(11f);

        css.Rule(".wdt-tree-row.wdt-tree-row-comp")
            .Background(new ColorRgba(19, 28, 40, 255))
            .BorderColor(new ColorRgba(38, 66, 92, 255))
            .Color(new ColorRgba(135, 232, 222, 255));

        css.Rule(".wdt-tree-row:hover")
            .Background(new ColorRgba(30, 40, 56, 255))
            .BorderColor(new ColorRgba(64, 150, 255, 160));

        css.Rule(".wdt-tree-row.wdt-tree-row-selected")
            .Background(new ColorRgba(24, 58, 102, 255))
            .BorderColor(AccentBlue)
            .Color(ColorRgba.FromHex("#FFFFFF"));

        css.Rule(".wdt-tree-row.wdt-tree-row-hidden")
            .Color(TextDim)
            .Opacity(0.65f);

        css.Rule(".wdt-row")
            .FlexRow()
            .Gap(4f)
            .AlignCenter();

        css.Rule(".wdt-action-btn")
            .FlexGrow(1f)
            .Height(22f)
            .Padding(2f, 4f)
            .Background(new ColorRgba(30, 38, 52, 255))
            .Border(1f, PanelBorder)
            .BorderRadius(4f)
            .Color(TextPrimary)
            .FontSize(10.5f);

        css.Rule(".wdt-action-btn:hover")
            .BorderColor(AccentBlue)
            .Background(new ColorRgba(36, 52, 76, 255));

        css.Rule(".wdt-action-btn.wdt-action-btn-active")
            .Background(new ColorRgba(21, 52, 89, 255))
            .BorderColor(AccentBlue)
            .Color(AccentLightBlue);

        css.Rule(".wdt-action-btn.wdt-action-btn-warn")
            .Background(new ColorRgba(52, 29, 36, 255))
            .BorderColor(new ColorRgba(128, 52, 66, 255))
            .Color(new ColorRgba(255, 163, 158, 255));

        css.Rule(".wdt-mini-btn")
            .Height(20f)
            .Padding(1f, 5f)
            .Background(new ColorRgba(28, 35, 48, 255))
            .Border(1f, PanelBorder)
            .BorderRadius(3f)
            .Color(TextPrimary)
            .FontSize(10f);

        css.Rule(".wdt-mini-btn:hover")
            .BorderColor(AccentBlue)
            .Background(new ColorRgba(36, 52, 76, 255));

        css.Rule(".wdt-mini-btn.wdt-tool-btn-active")
            .Background(new ColorRgba(21, 52, 89, 255))
            .BorderColor(AccentBlue)
            .Color(AccentLightBlue);

        css.Rule(".wdt-mini-btn.wdt-action-btn-warn")
            .Background(new ColorRgba(52, 29, 36, 255))
            .BorderColor(new ColorRgba(128, 52, 66, 255))
            .Color(new ColorRgba(255, 163, 158, 255));

        css.Rule(".wdt-check-btn")
            .Width(18f)
            .Height(18f)
            .Padding(0f, 3f)
            .Background(new ColorRgba(20, 56, 98, 255))
            .Border(1f, AccentBlue)
            .BorderRadius(3f)
            .Color(AccentLightBlue)
            .FontSize(10f);

        css.Rule(".wdt-check-btn.wdt-check-btn-off")
            .Background(InputBg)
            .BorderColor(PanelBorder)
            .Color(TextDim);

        css.Rule(".wdt-input")
            .Height(22f)
            .Padding(2f, 6f)
            .Background(InputBg)
            .Border(1f, PanelBorder)
            .BorderRadius(4f)
            .Color(TextPrimary)
            .FontSize(10.5f);

        css.Rule(".wdt-input.wdt-input-placeholder")
            .Color(TextDim);

        css.Rule(".wdt-input.wdt-input-focused")
            .BorderColor(AccentBlue)
            .Background(new ColorRgba(14, 20, 30, 255));

        css.Rule(".wdt-input.wdt-input-invalid")
            .BorderColor(AccentAmber)
            .Background(new ColorRgba(34, 24, 14, 255));

        css.Rule(".wdt-rule-block")
            .FlexColumn()
            .Padding(5f)
            .Gap(3f)
            .Background(RuleBg)
            .Border(1f, new ColorRgba(34, 42, 58, 255))
            .BorderRadius(5f);

        css.Rule(".wdt-rule-selector")
            .FontSize(10.5f)
            .FontWeight(600)
            .Color(new ColorRgba(229, 192, 123, 255));

        css.Rule(".wdt-decl-row")
            .FlexRow()
            .Gap(4f)
            .AlignCenter()
            .Padding(1f, 2f);

        css.Rule(".wdt-prop-key")
            .FontSize(10.5f)
            .Color(new ColorRgba(121, 192, 255, 255));

        css.Rule(".wdt-prop-val")
            .FontSize(10.5f)
            .Color(new ColorRgba(255, 166, 87, 255));

        css.Rule(".wdt-overridden-text")
            .FontSize(10.5f)
            .Color(TextDim);

        css.Rule(".wdt-chip")
            .Height(20f)
            .Padding(1f, 6f)
            .Background(new ColorRgba(28, 39, 58, 255))
            .Border(1f, new ColorRgba(58, 78, 112, 255))
            .BorderRadius(4f)
            .Color(AccentLightBlue)
            .FontSize(10f);

        css.Rule(".wdt-chip:hover")
            .BorderColor(AccentRed)
            .Color(new ColorRgba(255, 163, 158, 255));

        css.Rule(".wdt-status-bar")
            .FlexRow()
            .Height(18f)
            .Padding(1f, 4f)
            .Gap(4f)
            .Background(TreeBg)
            .Border(1f, CardBorder)
            .BorderRadius(3f)
            .AlignCenter();

        css.Rule(".wdt-meta-text")
            .FontSize(11f)
            .Color(TextPrimary);

        css.Rule(".wdt-muted-text")
            .FontSize(10.5f)
            .Color(TextMuted);

        css.Rule(".wdt-swatch-row")
            .FlexRow()
            .Height(26f)
            .Padding(4f, 8f)
            .Gap(8f)
            .AlignCenter()
            .Background(TreeBg)
            .Border(1f, new ColorRgba(34, 42, 58, 255))
            .BorderRadius(4f);

        return css.Build();
    }
}
