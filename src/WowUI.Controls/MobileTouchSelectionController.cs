using System.Globalization;
using System.Runtime.CompilerServices;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.Controls;

/// <summary>Identifies a mobile touch text-selection handle managed by <see cref="MobileTouchSelectionController"/>.</summary>
public enum MobileSelectionHandleKind : byte
{
    /// <summary>No handle active.</summary>
    None = 0,

    /// <summary>Left (selection start) teardrop handle whose apex points up-right to <see cref="TextEditModel.SelectionStart"/>.</summary>
    Left = 1,

    /// <summary>Right (selection end) teardrop handle whose apex points up-left to <see cref="TextEditModel.SelectionEnd"/>.</summary>
    Right = 2
}

/// <summary>Floating text editing actions presented in <see cref="MobileTouchSelectionController"/>'s dark capsule callout.</summary>
public enum MobileEditMenuAction : byte
{
    /// <summary>Copies the selected range to <see cref="IClipboard"/> and deletes it (disabled on read-only or password inputs).</summary>
    Cut = 0,

    /// <summary>Copies the selected range to <see cref="IClipboard"/> (disabled on password inputs for privacy protection).</summary>
    Copy = 1,

    /// <summary>Inserts plain text from <see cref="IClipboard"/> at the caret or replacing the active selection (disabled when read-only).</summary>
    Paste = 2,

    /// <summary>Selects the entire input buffer and reveals both teardrop handles.</summary>
    SelectAll = 3
}

/// <summary>
/// Zero-reflection cross-platform mobile touch text selection and floating edit menu controller.
/// Connects <see cref="TextEditModel"/>, <see cref="PortalOverlayManager"/>, <see cref="TextInputStateTable"/>,
/// and ambient <see cref="InputServicesAmbient"/> (<see cref="IClipboard"/>, <see cref="ITextMeasurer"/>,
/// <see cref="ITextCaretMeasurer"/>) plus <see cref="MobileHapticsAmbient"/>:
/// <list type="bullet">
/// <item><description>Double-tap (<see cref="EventKind.DoubleClick"/>) or 500ms long-press (<see cref="EventKind.ContextMenu"/>) selects the touched word (or opens the paste callout at the caret when empty).</description></item>
/// <item><description>Native GPU vector Left and Right Teardrop Handles (<see cref="VectorPathTable"/>) support pointer-captured real-time dragging to expand, shrink, or cross-flip <see cref="TextEditModel.SelectionStart"/> / <see cref="TextEditModel.SelectionEnd"/>.</description></item>
/// <item><description>Native GPU dark capsule floating menu renders <c>Cut</c>, <c>Copy</c>, <c>Paste</c>, and <c>Select All</c>, automatically disabling <c>Cut</c>/<c>Copy</c> on password inputs and <c>Cut</c>/<c>Paste</c> on read-only inputs.</description></item>
/// </list>
/// </summary>
public sealed class MobileTouchSelectionController : IDisposable
{
    /// <summary>Logical width of each teardrop selection handle touch box in dp.</summary>
    public const float HandleWidth = 24f;

    /// <summary>Logical height of each teardrop selection handle touch box in dp.</summary>
    public const float HandleHeight = 28f;

    /// <summary>Logical height of the dark capsule floating edit menu in dp.</summary>
    public const float MenuHeight = 36f;

    private const float MenuHorizontalPadding = 8f;
    private const float MenuItemGap = 2f;
    private const float MenuOffsetFromText = 10f;

    private static readonly ColorRgba HandleFillColor = new(22, 119, 255, 255); // #1677FF
    private static readonly ColorRgba CapsuleBgColor = new(31, 31, 31, 245);    // #1F1F1F
    private static readonly ColorRgba CapsuleBorderColor = new(62, 62, 62, 255);
    private static readonly ColorRgba CapsuleTextColor = new(255, 255, 255, 255);
    private static readonly ColorRgba CapsuleDividerColor = new(255, 255, 255, 42);
    private static readonly BoxShadowLayer CapsuleShadow = new(0f, 4f, 12f, 0f, new ColorRgba(0, 0, 0, 96));

    // Pre-parsed static immutable GPU vector specs (0 per-instance / per-frame path parsing allocations).
    // Left teardrop: sharp apex at top-right (23, 0), smooth 270-degree bulb centered at (12, 11) radius 11.
    private static readonly NodeVectorPathSpec LeftTeardropSpec = NodeVectorPathSpec.FromLayer(
        new VectorPathLayer(
            VectorPath.ParseSvg("M 23 0 L 23 11 A 11 11 0 1 1 12 0 Z"),
            ViewBoxWidth: 24f,
            ViewBoxHeight: 28f,
            FillRgba: HandleFillColor.Packed,
            UseCurrentColorForFill: false));

    // Right teardrop: sharp apex at top-left (1, 0), smooth 270-degree bulb centered at (12, 11) radius 11.
    private static readonly NodeVectorPathSpec RightTeardropSpec = NodeVectorPathSpec.FromLayer(
        new VectorPathLayer(
            VectorPath.ParseSvg("M 1 0 L 12 0 A 11 11 0 1 1 1 11 Z"),
            ViewBoxWidth: 24f,
            ViewBoxHeight: 28f,
            FillRgba: HandleFillColor.Packed,
            UseCurrentColorForFill: false));

    private sealed class ArenaRegistrySlot
    {
        public MobileTouchSelectionController? ActiveController;
        public readonly Dictionary<int, (byte Generation, MobileTouchSelectionController Controller)> ByNode = [];
    }

    private static readonly ConditionalWeakTable<NodeArena, ArenaRegistrySlot> ArenaRegistries = [];

    private readonly PortalOverlayManager? _explicitOverlayManager;
    private readonly NodeId _triggerRootNode;
    private PortalOverlayManager? _ownedFallbackOverlayManager;
    private NodeId _ownedFallbackLayerRoot = NodeId.None;

    private OverlayEntry? _menuOverlay;
    private OverlayEntry? _leftHandleOverlay;
    private OverlayEntry? _rightHandleOverlay;
    private NodeId _leftHandlePathNode = NodeId.None;
    private NodeId _rightHandlePathNode = NodeId.None;

    private int _dragPointerId = -1;
    private int _dragFixedAnchorOffset;
    private float _dragFingerOffsetX;
    private float _dragFingerOffsetY;
    private bool _closingOverlays;
    private bool _suppressBlurHide;
    private bool _disposed;

    /// <summary>
    /// Creates and attaches a <see cref="MobileTouchSelectionController"/> to <paramref name="inputNode"/>
    /// (and optional outer wrapper <paramref name="triggerRootNode"/>).
    /// </summary>
    public MobileTouchSelectionController(
        NodeArena arena,
        NodeId inputNode,
        TextEditModel editModel,
        PortalOverlayManager? overlayManager = null,
        IClipboard? clipboard = null,
        ITextMeasurer? textMeasurer = null,
        ITextCaretMeasurer? caretMeasurer = null,
        IMobileHapticsService? haptics = null,
        NodeId triggerRootNode = default)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(editModel);

        Arena = arena;
        InputNode = inputNode;
        _triggerRootNode = !triggerRootNode.IsNone && triggerRootNode != inputNode ? triggerRootNode : NodeId.None;
        EditModel = editModel;
        _explicitOverlayManager = overlayManager;
        Clipboard = clipboard;
        TextMeasurer = textMeasurer;
        CaretMeasurer = caretMeasurer;
        Haptics = haptics;

        var slot = ArenaRegistries.GetOrCreateValue(arena);
        if (!inputNode.IsNone && arena.IsAlive(inputNode))
        {
            slot.ByNode[inputNode.Index] = (inputNode.Generation, this);
            arena.AddEventListener(inputNode, EventKind.ContextMenu, OnInputContextMenu);
            arena.AddEventListener(inputNode, EventKind.DoubleClick, OnInputDoubleClick);
            arena.AddEventListener(inputNode, EventKind.Blur, OnInputBlur);
            arena.AddEventListener(inputNode, EventKind.TextInput, OnInputTypingDismiss);
            arena.AddEventListener(inputNode, EventKind.KeyDown, OnInputKeyDownDismiss);
        }

        if (!_triggerRootNode.IsNone && arena.IsAlive(_triggerRootNode))
        {
            slot.ByNode[_triggerRootNode.Index] = (_triggerRootNode.Generation, this);
            arena.AddEventListener(_triggerRootNode, EventKind.ContextMenu, OnInputContextMenu);
            arena.AddEventListener(_triggerRootNode, EventKind.DoubleClick, OnInputDoubleClick);
        }

        EditModel.TextChanged += OnModelTextChanged;
        EditModel.SelectionChanged += OnModelSelectionChanged;
    }

    /// <summary>Returns the currently active (open) <see cref="MobileTouchSelectionController"/> for <paramref name="arena"/>, or <see langword="null"/>.</summary>
    public static MobileTouchSelectionController? TryGetActiveForArena(NodeArena? arena)
        => arena is not null && ArenaRegistries.TryGetValue(arena, out var slot) && slot.ActiveController is { IsActive: true } active
            ? active
            : null;

    /// <summary>Looks up the <see cref="MobileTouchSelectionController"/> attached to <paramref name="node"/> (or its nearest wrapper ancestor).</summary>
    public static MobileTouchSelectionController? TryGetForNode(NodeArena? arena, NodeId node)
    {
        if (arena is null || node.IsNone || !arena.IsAlive(node) || !ArenaRegistries.TryGetValue(arena, out var slot))
        {
            return null;
        }

        var cur = node;
        for (var depth = 0; depth < 3 && !cur.IsNone && arena.IsAlive(cur); depth++)
        {
            if (slot.ByNode.TryGetValue(cur.Index, out var entry)
                && entry.Generation == cur.Generation
                && !entry.Controller._disposed)
            {
                return entry.Controller;
            }
            cur = arena.GetTopology(cur).Parent;
        }

        return null;
    }

    /// <summary>Owning <see cref="NodeArena"/>.</summary>
    public NodeArena Arena { get; }

    /// <summary>Target <see cref="ElementTag.Input"/> node.</summary>
    public NodeId InputNode { get; }

    /// <summary>Underlying grapheme-safe <see cref="TextEditModel"/> manipulated by touch selection and menu commands.</summary>
    public TextEditModel EditModel { get; }

    /// <summary>Optional explicit clipboard override (falls back to <see cref="InputServicesAmbient.TryGetClipboard"/>).</summary>
    public IClipboard? Clipboard { get; set; }

    /// <summary>Optional explicit text measurer override (falls back to <see cref="InputServicesAmbient.TryGetTextMeasurer"/>).</summary>
    public ITextMeasurer? TextMeasurer { get; set; }

    /// <summary>Optional explicit caret/selection measurer override (falls back to <see cref="TextCaretMeasurerAmbient.TryGet"/>).</summary>
    public ITextCaretMeasurer? CaretMeasurer { get; set; }

    /// <summary>Optional explicit haptics service override (falls back to <see cref="MobileHapticsAmbient.TryGet"/>).</summary>
    public IMobileHapticsService? Haptics { get; set; }

    /// <summary>Explicit password privacy flag disabling <c>Cut</c> and <c>Copy</c> actions.</summary>
    public bool IsPassword { get; set; }

    /// <summary>Optional dynamic predicate reporting whether the input is currently in password mode.</summary>
    public Func<bool>? IsPasswordProvider { get; set; }

    /// <summary>Optional explicit viewport bounds used to clamp and flip the floating edit capsule.</summary>
    public LayoutRect ViewportRect { get; set; }

    /// <summary>Optional callback invoked whenever an edit menu action (<c>Cut</c>, <c>Copy</c>, <c>Paste</c>, <c>SelectAll</c>) executes.</summary>
    public Action<MobileEditMenuAction>? ActionExecuted { get; set; }

    /// <summary>Effective password privacy state resolved from <see cref="IsPassword"/>, <see cref="IsPasswordProvider"/>, or <see cref="NodeTextInputOptionsTable"/>.</summary>
    public bool EffectiveIsPassword => IsPassword
        || (IsPasswordProvider?.Invoke() ?? false)
        || (NodeTextInputOptionsTable.TryGetOptions(Arena, InputNode, out var opts) && opts.IsPassword);

    /// <summary>True when visual glyphs in <see cref="InputNode"/> are masked as <c>•</c> bullets (1 bullet per grapheme cluster).</summary>
    public bool EffectiveIsMaskedPassword
    {
        get
        {
            if (IsPassword || (IsPasswordProvider?.Invoke() ?? false))
            {
                if (NodeTextInputOptionsTable.TryGetOptions(Arena, InputNode, out var tableOpts)
                    && tableOpts.KeyboardType == TextInputKeyboardType.VisiblePassword)
                {
                    return false;
                }
                return true;
            }

            return NodeTextInputOptionsTable.TryGetOptions(Arena, InputNode, out var opts) && opts.IsMaskedPassword;
        }
    }

    /// <summary>True while the floating selection menu and/or teardrop handles are mounted and open.</summary>
    public bool IsActive => !_disposed
        && ((_menuOverlay is { IsOpen: true })
            || (_leftHandleOverlay is { IsOpen: true })
            || (_rightHandleOverlay is { IsOpen: true }));

    /// <summary>True while the dark capsule floating edit menu is mounted and visible.</summary>
    public bool IsMenuVisible => !_disposed && _menuOverlay is { IsOpen: true } && !MenuCapsuleNode.IsNone && Arena.IsAlive(MenuCapsuleNode);

    /// <summary>True while both Left and Right teardrop selection handles are mounted and visible.</summary>
    public bool AreHandlesVisible => !_disposed
        && _leftHandleOverlay is { IsOpen: true }
        && _rightHandleOverlay is { IsOpen: true }
        && !LeftHandleNode.IsNone && Arena.IsAlive(LeftHandleNode)
        && !RightHandleNode.IsNone && Arena.IsAlive(RightHandleNode);

    /// <summary>Which teardrop selection handle is currently being dragged, or <see cref="MobileSelectionHandleKind.None"/>.</summary>
    public MobileSelectionHandleKind ActiveDraggingHandle { get; private set; }

    /// <summary>True when <c>Cut</c> is currently permitted (has selection, editable, and NOT a password input).</summary>
    public bool CanCut => EditModel.HasSelection && !EditModel.IsReadOnly && !EffectiveIsPassword;

    /// <summary>True when <c>Copy</c> is currently permitted (has selection and NOT a password input).</summary>
    public bool CanCopy => EditModel.HasSelection && !EffectiveIsPassword;

    /// <summary>True when <c>Paste</c> is currently permitted (editable and clipboard contains non-empty plain text).</summary>
    public bool CanPaste => !EditModel.IsReadOnly && HasPasteableClipboardText();

    /// <summary>True when <c>Select All</c> is currently permitted (non-empty text not already fully selected).</summary>
    public bool CanSelectAll => EditModel.Text.Length > 0
        && !(EditModel.SelectionStart == 0 && EditModel.SelectionEnd == EditModel.Text.Length);

    /// <summary>Mounted left teardrop handle hit-target node, or <see cref="NodeId.None"/> when hidden.</summary>
    public NodeId LeftHandleNode { get; private set; } = NodeId.None;

    /// <summary>Mounted right teardrop handle hit-target node, or <see cref="NodeId.None"/> when hidden.</summary>
    public NodeId RightHandleNode { get; private set; } = NodeId.None;

    /// <summary>Mounted dark capsule floating menu container node, or <see cref="NodeId.None"/> when hidden.</summary>
    public NodeId MenuCapsuleNode { get; private set; } = NodeId.None;

    /// <summary>Mounted <c>Cut</c> action button node, or <see cref="NodeId.None"/> when unavailable/disabled.</summary>
    public NodeId CutButtonNode { get; private set; } = NodeId.None;

    /// <summary>Mounted <c>Copy</c> action button node, or <see cref="NodeId.None"/> when unavailable/disabled.</summary>
    public NodeId CopyButtonNode { get; private set; } = NodeId.None;

    /// <summary>Mounted <c>Paste</c> action button node, or <see cref="NodeId.None"/> when unavailable/disabled.</summary>
    public NodeId PasteButtonNode { get; private set; } = NodeId.None;

    /// <summary>Mounted <c>Select All</c> action button node, or <see cref="NodeId.None"/> when unavailable/disabled.</summary>
    public NodeId SelectAllButtonNode { get; private set; } = NodeId.None;

    /// <summary>Most recently computed viewport bounding box of the left teardrop handle.</summary>
    public LayoutRect LeftHandleRect { get; private set; }

    /// <summary>Most recently computed viewport bounding box of the right teardrop handle.</summary>
    public LayoutRect RightHandleRect { get; private set; }

    /// <summary>Most recently computed viewport bounding box of the dark capsule floating menu.</summary>
    public LayoutRect MenuCapsuleRect { get; private set; }

    /// <summary>Checks whether <paramref name="action"/> is currently enabled for the active input state.</summary>
    public bool IsActionEnabled(MobileEditMenuAction action) => action switch
    {
        MobileEditMenuAction.Cut => CanCut,
        MobileEditMenuAction.Copy => CanCopy,
        MobileEditMenuAction.Paste => CanPaste,
        MobileEditMenuAction.SelectAll => CanSelectAll,
        _ => false
    };

    /// <summary>
    /// Handles a 500ms touch long-press at viewport coordinate <c>(viewportX, viewportY)</c>:
    /// selects the touched word (or places the caret when empty/whitespace), triggers tactile feedback,
    /// and mounts the GPU teardrop handles and dark capsule floating menu.
    /// </summary>
    public bool HandleLongPress(float viewportX, float viewportY)
        => ActivateAtViewportPoint(viewportX, viewportY, MobileHapticFeedbackKind.MediumImpact);

    /// <summary>
    /// Handles a double-tap at viewport coordinate <c>(viewportX, viewportY)</c>:
    /// selects the touched word (or places the caret when empty), triggers tactile feedback,
    /// and mounts the GPU teardrop handles and dark capsule floating menu.
    /// </summary>
    public bool HandleDoubleTap(float viewportX, float viewportY)
        => ActivateAtViewportPoint(viewportX, viewportY, MobileHapticFeedbackKind.Selection);

    /// <summary>Explicitly shows or refreshes the touch selection handles and floating capsule menu for the current <see cref="EditModel"/> selection.</summary>
    public bool Show()
    {
        if (_disposed || InputNode.IsNone || !Arena.IsAlive(InputNode) || IsInputDisabled())
        {
            return false;
        }

        SyncInputSelectionVisualState();
        RebuildOverlays();
        return IsActive;
    }

    /// <summary>Recomputes teardrop handle and floating capsule menu coordinates (e.g. after scroll, resize, or selection change).</summary>
    public void RefreshLayout()
    {
        if (_disposed || !IsActive)
        {
            return;
        }

        if (InputNode.IsNone || !Arena.IsAlive(InputNode) || IsInputDisabled())
        {
            Hide();
            return;
        }

        SyncInputSelectionVisualState();
        RebuildOverlays();
    }

    /// <summary>
    /// Programmatically drags <paramref name="handle"/> so its selection boundary tracks viewport coordinate
    /// <c>(viewportX, viewportY)</c> in real time, updating <see cref="TextEditModel.SelectionStart"/> /
    /// <see cref="TextEditModel.SelectionEnd"/>, <see cref="TextInputStateTable"/>, handle geometry, and menu placement.
    /// </summary>
    public void DragHandleTo(MobileSelectionHandleKind handle, float viewportX, float viewportY)
    {
        if (_disposed || handle == MobileSelectionHandleKind.None || InputNode.IsNone || !Arena.IsAlive(InputNode))
        {
            return;
        }

        var fixedAnchor = ActiveDraggingHandle == handle
            ? _dragFixedAnchorOffset
            : (handle == MobileSelectionHandleKind.Left ? EditModel.SelectionEnd : EditModel.SelectionStart);

        var targetOffset = HitTestUtf16Offset(viewportX, viewportY);
        var prevStart = EditModel.SelectionStart;
        var prevEnd = EditModel.SelectionEnd;

        EditModel.SetSelection(fixedAnchor, targetOffset);
        SyncInputSelectionVisualState();

        if (EditModel.SelectionStart != prevStart || EditModel.SelectionEnd != prevEnd)
        {
            EffectiveHaptics?.Trigger(MobileHapticFeedbackKind.Selection);
        }

        if (IsActive)
        {
            RebuildOverlays();
        }
    }

    /// <summary>Executes the specified <see cref="MobileEditMenuAction"/> if currently permitted.</summary>
    public bool ExecuteAction(MobileEditMenuAction action) => action switch
    {
        MobileEditMenuAction.Cut => ExecuteCut(),
        MobileEditMenuAction.Copy => ExecuteCopy(),
        MobileEditMenuAction.Paste => ExecutePaste(),
        MobileEditMenuAction.SelectAll => ExecuteSelectAll(),
        _ => false
    };

    /// <summary>Executes <c>Cut</c> (blocked when read-only or password) and dismisses the floating menu.</summary>
    public bool ExecuteCut()
    {
        if (!CanCut || EffectiveClipboard is not { } clipboard)
        {
            return false;
        }

        _suppressBlurHide = true;
        try
        {
            if (!EditModel.Cut(clipboard))
            {
                return false;
            }
        }
        finally
        {
            _suppressBlurHide = false;
        }

        SyncInputSelectionVisualState();
        EffectiveHaptics?.Trigger(MobileHapticFeedbackKind.LightImpact);
        ActionExecuted?.Invoke(MobileEditMenuAction.Cut);
        Hide();
        return true;
    }

    /// <summary>Executes <c>Copy</c> (blocked on password inputs to protect privacy) and dismisses the floating menu.</summary>
    public bool ExecuteCopy()
    {
        if (!CanCopy || EffectiveClipboard is not { } clipboard)
        {
            return false;
        }

        if (!EditModel.Copy(clipboard))
        {
            return false;
        }

        EffectiveHaptics?.Trigger(MobileHapticFeedbackKind.LightImpact);
        ActionExecuted?.Invoke(MobileEditMenuAction.Copy);
        Hide();
        return true;
    }

    /// <summary>Executes <c>Paste</c> from <see cref="IClipboard"/> (blocked when read-only) and dismisses the floating menu.</summary>
    public bool ExecutePaste()
    {
        if (!CanPaste || EffectiveClipboard is not { } clipboard)
        {
            return false;
        }

        _suppressBlurHide = true;
        try
        {
            if (!EditModel.Paste(clipboard))
            {
                return false;
            }
        }
        finally
        {
            _suppressBlurHide = false;
        }

        SyncInputSelectionVisualState();
        EffectiveHaptics?.Trigger(MobileHapticFeedbackKind.LightImpact);
        ActionExecuted?.Invoke(MobileEditMenuAction.Paste);
        Hide();
        return true;
    }

    /// <summary>Executes <c>Select All</c>, revealing both teardrop handles and refreshing available menu actions.</summary>
    public bool ExecuteSelectAll()
    {
        if (EditModel.Text.Length == 0)
        {
            return false;
        }

        EditModel.SelectAll();
        SyncInputSelectionVisualState();
        EffectiveHaptics?.Trigger(MobileHapticFeedbackKind.Selection);
        ActionExecuted?.Invoke(MobileEditMenuAction.SelectAll);
        RebuildOverlays();
        return true;
    }

    /// <summary>Dismisses and destroys all floating menu and teardrop handle overlays with zero leaked nodes.</summary>
    public void Hide()
    {
        EndHandleDragInternal();
        CloseAllOverlaysInternal();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Hide();

        EditModel.TextChanged -= OnModelTextChanged;
        EditModel.SelectionChanged -= OnModelSelectionChanged;

        if (ArenaRegistries.TryGetValue(Arena, out var slot))
        {
            if (ReferenceEquals(slot.ActiveController, this))
            {
                slot.ActiveController = null;
            }
            if (!InputNode.IsNone && slot.ByNode.TryGetValue(InputNode.Index, out var e1) && ReferenceEquals(e1.Controller, this))
            {
                slot.ByNode.Remove(InputNode.Index);
            }
            if (!_triggerRootNode.IsNone && slot.ByNode.TryGetValue(_triggerRootNode.Index, out var e2) && ReferenceEquals(e2.Controller, this))
            {
                slot.ByNode.Remove(_triggerRootNode.Index);
            }
        }

        if (!InputNode.IsNone && Arena.IsAlive(InputNode))
        {
            Arena.RemoveEventListener(InputNode, EventKind.ContextMenu, OnInputContextMenu);
            Arena.RemoveEventListener(InputNode, EventKind.DoubleClick, OnInputDoubleClick);
            Arena.RemoveEventListener(InputNode, EventKind.Blur, OnInputBlur);
            Arena.RemoveEventListener(InputNode, EventKind.TextInput, OnInputTypingDismiss);
            Arena.RemoveEventListener(InputNode, EventKind.KeyDown, OnInputKeyDownDismiss);
        }

        if (!_triggerRootNode.IsNone && Arena.IsAlive(_triggerRootNode))
        {
            Arena.RemoveEventListener(_triggerRootNode, EventKind.ContextMenu, OnInputContextMenu);
            Arena.RemoveEventListener(_triggerRootNode, EventKind.DoubleClick, OnInputDoubleClick);
        }

        if (_ownedFallbackOverlayManager is not null)
        {
            _ownedFallbackOverlayManager.Dispose();
            _ownedFallbackOverlayManager = null;
        }
        if (!_ownedFallbackLayerRoot.IsNone && Arena.IsAlive(_ownedFallbackLayerRoot))
        {
            Arena.DestroySubtree(_ownedFallbackLayerRoot);
        }
        _ownedFallbackLayerRoot = NodeId.None;
    }

    private IClipboard? EffectiveClipboard => Clipboard ?? InputServicesAmbient.TryGetClipboard(Arena);

    private ITextMeasurer EffectiveTextMeasurer => TextMeasurer ?? InputServicesAmbient.TryGetTextMeasurer(Arena) ?? EstimatedTextMeasurer.Instance;

    private ITextCaretMeasurer? EffectiveCaretMeasurer => CaretMeasurer ?? TextCaretMeasurerAmbient.TryGet(Arena);

    private IMobileHapticsService? EffectiveHaptics => Haptics ?? MobileHapticsAmbient.TryGet(Arena);

    private bool ActivateAtViewportPoint(float viewportX, float viewportY, MobileHapticFeedbackKind hapticKind)
    {
        if (_disposed || InputNode.IsNone || !Arena.IsAlive(InputNode) || IsInputDisabled())
        {
            return false;
        }

        if (EditModel.Text.Length == 0)
        {
            EditModel.SetCaret(0);
        }
        else if (EffectiveIsMaskedPassword)
        {
            // Never leak interior word boundaries of a masked password; select full buffer while keeping Copy/Cut disabled.
            EditModel.SelectAll();
        }
        else
        {
            var hitOffset = HitTestUtf16Offset(viewportX, viewportY);
            _ = EditModel.SelectWordAt(hitOffset);
        }

        SyncInputSelectionVisualState();

        var hasAnyUi = EditModel.HasSelection || CanCut || CanCopy || CanPaste || CanSelectAll;
        if (!hasAnyUi)
        {
            Hide();
            return false;
        }

        EffectiveHaptics?.Trigger(hapticKind);
        RebuildOverlays();
        return IsActive;
    }

    private void RebuildOverlays()
    {
        var manager = ResolveOrCreateOverlayManager();
        if (manager is null)
        {
            return;
        }

        // Ensure at most one touch selection overlay controller is open per NodeArena.
        var slot = ArenaRegistries.GetOrCreateValue(Arena);
        if (slot.ActiveController is { } other && !ReferenceEquals(other, this))
        {
            other.Hide();
        }
        slot.ActiveController = this;

        ComputeSelectionViewportEndpoints(
            out var startX,
            out var startTop,
            out var startBottom,
            out var endX,
            out var endTop,
            out var endBottom);

        var hasSelection = EditModel.HasSelection;
        var hasMenuActions = CanCut || CanCopy || CanPaste || CanSelectAll;

        if (!hasSelection && !hasMenuActions)
        {
            CloseAllOverlaysInternal();
            return;
        }

        // Tear down previous overlays cleanly before mounting/updating current layout (unless actively dragging a handle!).
        if (ActiveDraggingHandle != MobileSelectionHandleKind.None
            && hasSelection
            && _leftHandleOverlay is { IsOpen: true }
            && _rightHandleOverlay is { IsOpen: true })
        {
            LeftHandleRect = new LayoutRect(startX - HandleWidth + 1f, startBottom, HandleWidth, HandleHeight);
            RightHandleRect = new LayoutRect(endX - 1f, endBottom, HandleWidth, HandleHeight);
            manager.SetOverlayRect(_leftHandleOverlay, LeftHandleRect);
            manager.SetOverlayRect(_rightHandleOverlay, RightHandleRect);
            PrepopulateHandleBox(_leftHandleOverlay.ContentNode, LeftHandleNode, LeftHandleRect);
            PrepopulateHandleBox(_rightHandleOverlay.ContentNode, RightHandleNode, RightHandleRect);

            if (_menuOverlay is { IsOpen: true } && hasMenuActions)
            {
                var menuAnchor = BuildSelectionMenuAnchorRect(startX, startTop, startBottom, endX, endTop, endBottom);
                var placement = ComputeMenuPlacement(menuAnchor, MenuCapsuleRect.Width, MenuHeight);
                MenuCapsuleRect = placement.PopupRect;
                manager.SetOverlayRect(_menuOverlay, MenuCapsuleRect);
                PrepopulateMenuBoxes(_menuOverlay.ContentNode, MenuCapsuleRect);
            }
            return;
        }

        CloseAllOverlaysInternal();

        // 1. Mount Dark Capsule Floating Menu first (lowest z-index of our trio, DismissOnClickOutside = true, DismissOnEscape = true)
        if (hasMenuActions)
        {
            Span<MobileEditMenuAction> actions = stackalloc MobileEditMenuAction[4];
            var actionCount = CollectEnabledActions(actions);
            if (actionCount > 0)
            {
                var menuWidth = ComputeCapsuleMenuWidth(actions[..actionCount]);
                var menuAnchor = BuildSelectionMenuAnchorRect(startX, startTop, startBottom, endX, endTop, endBottom);
                var placement = ComputeMenuPlacement(menuAnchor, menuWidth, MenuHeight);
                MenuCapsuleRect = placement.PopupRect;

                var actionsArray = actions[..actionCount].ToArray();
                _menuOverlay = manager.Open(new OverlayOptions
                {
                    Kind = OverlayKind.Popover,
                    DebugName = "MobileSelectionMenuPortal",
                    InitialRect = MenuCapsuleRect,
                    DismissOnClickOutside = true,
                    DismissOnEscape = true,
                    RestoreFocusOnClose = false,
                    OnClosed = OnOverlayExternallyClosed
                }, (ref ComponentMountContext ctx, NodeId parent, NodeId insertBefore, ref DisposableBag bag) =>
                {
                    BuildDarkCapsuleMenuSubtree(ref ctx, parent, insertBefore, ref bag, actionsArray, MenuCapsuleRect);
                });
                PrepopulateMenuBoxes(_menuOverlay.ContentNode, MenuCapsuleRect);
            }
        }

        // 2. Mount Left & Right GPU Vector Teardrop Handles ABOVE the menu (DismissOnClickOutside = false so touching a handle never dismisses!)
        if (hasSelection)
        {
            LeftHandleRect = new LayoutRect(startX - HandleWidth + 1f, startBottom, HandleWidth, HandleHeight);
            RightHandleRect = new LayoutRect(endX - 1f, endBottom, HandleWidth, HandleHeight);

            _leftHandleOverlay = manager.Open(new OverlayOptions
            {
                Kind = OverlayKind.Popover,
                DebugName = "MobileSelectionLeftHandlePortal",
                InitialRect = LeftHandleRect,
                DismissOnClickOutside = false,
                DismissOnEscape = false,
                RestoreFocusOnClose = false
            }, (ref ComponentMountContext ctx, NodeId parent, NodeId insertBefore, ref DisposableBag bag) =>
            {
                LeftHandleNode = BuildTeardropHandleSubtree(
                    ref ctx,
                    parent,
                    insertBefore,
                    ref bag,
                    MobileSelectionHandleKind.Left,
                    LeftTeardropSpec,
                    out _leftHandlePathNode);
            });
            PrepopulateHandleBox(_leftHandleOverlay.ContentNode, LeftHandleNode, LeftHandleRect);

            _rightHandleOverlay = manager.Open(new OverlayOptions
            {
                Kind = OverlayKind.Popover,
                DebugName = "MobileSelectionRightHandlePortal",
                InitialRect = RightHandleRect,
                DismissOnClickOutside = false,
                DismissOnEscape = false,
                RestoreFocusOnClose = false
            }, (ref ComponentMountContext ctx, NodeId parent, NodeId insertBefore, ref DisposableBag bag) =>
            {
                RightHandleNode = BuildTeardropHandleSubtree(
                    ref ctx,
                    parent,
                    insertBefore,
                    ref bag,
                    MobileSelectionHandleKind.Right,
                    RightTeardropSpec,
                    out _rightHandlePathNode);
            });
            PrepopulateHandleBox(_rightHandleOverlay.ContentNode, RightHandleNode, RightHandleRect);
        }
    }

    private void BuildDarkCapsuleMenuSubtree(
        ref ComponentMountContext ctx,
        NodeId parent,
        NodeId insertBefore,
        ref DisposableBag disposables,
        MobileEditMenuAction[] actions,
        LayoutRect capsuleRect)
    {
        var arena = ctx.Arena;
        var capsule = ctx.CreateElement(ElementTag.Div, "mobile-edit-menu-capsule");
        ctx.AttachChild(parent, capsule, insertBefore);
        MenuCapsuleNode = capsule;

        StyleResolver.SetInlineStyle(arena, capsule, new StyleDeclaration
        {
            IsFlexRow = true,
            AlignItems = 2, // Center
            JustifyContent = 1, // Center
            Width = capsuleRect.Width,
            Height = capsuleRect.Height,
            Padding = EdgeInsets.Symmetric(0f, MenuHorizontalPadding),
            Gap = MenuItemGap,
            Background = CapsuleBgColor,
            Border = EdgeInsets.All(1f),
            BorderColor = CapsuleBorderColor,
            BorderRadius = MenuHeight * 0.5f,
            BoxShadow = new BoxShadowToken(CapsuleShadow, LayerCount: 1),
            Color = CapsuleTextColor
        });

        for (var i = 0; i < actions.Length; i++)
        {
            if (i > 0)
            {
                var divider = ctx.CreateElement(ElementTag.Div, "mobile-edit-menu-divider");
                ctx.AttachChild(capsule, divider);
                StyleResolver.SetInlineStyle(arena, divider, new StyleDeclaration
                {
                    Width = 1f,
                    Height = 16f,
                    Background = CapsuleDividerColor
                });
            }

            var action = actions[i];
            var label = GetActionLabel(action);
            var itemW = MeasureActionButtonWidth(label);
            var btn = ctx.CreateElement(ElementTag.Button, $"mobile-edit-menu-{label}");
            ctx.AttachChild(capsule, btn);
            arena.SetText(btn, label);
            SemanticsTree.SetSemantics(arena, btn, SemanticsRole.Button, name: label, isEnabled: true, isFocusable: false);

            StyleResolver.SetInlineStyle(arena, btn, new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = 2,
                JustifyContent = 1,
                Width = itemW,
                Height = MenuHeight - 4f,
                Padding = EdgeInsets.Symmetric(0f, 8f),
                Background = new ColorRgba(0, 0, 0, 0),
                Border = EdgeInsets.Zero,
                BorderRadius = (MenuHeight - 4f) * 0.5f,
                Color = CapsuleTextColor,
                FontSize = 13f,
                FontWeight = 500
            });

            switch (action)
            {
                case MobileEditMenuAction.Cut:
                    CutButtonNode = btn;
                    break;
                case MobileEditMenuAction.Copy:
                    CopyButtonNode = btn;
                    break;
                case MobileEditMenuAction.Paste:
                    PasteButtonNode = btn;
                    break;
                case MobileEditMenuAction.SelectAll:
                    SelectAllButtonNode = btn;
                    break;
            }

            void OnButtonPointerDown(RoutedEvent evt)
            {
                // Prevent input blur when tapping floating edit menu buttons.
                _suppressBlurHide = true;
                evt.PreventDefault();
                evt.StopPropagation();
            }

            void OnButtonClick(RoutedEvent evt)
            {
                _suppressBlurHide = false;
                evt.PreventDefault();
                evt.StopPropagation();
                _ = ExecuteAction(action);
            }

            arena.AddEventListener(btn, EventKind.PointerDown, OnButtonPointerDown);
            arena.AddEventListener(btn, EventKind.Click, OnButtonClick);
            disposables.Add(new ActionDisposable(() =>
            {
                if (arena.IsAlive(btn))
                {
                    arena.RemoveEventListener(btn, EventKind.PointerDown, OnButtonPointerDown);
                    arena.RemoveEventListener(btn, EventKind.Click, OnButtonClick);
                }
            }));
        }
    }

    private NodeId BuildTeardropHandleSubtree(
        ref ComponentMountContext ctx,
        NodeId parent,
        NodeId insertBefore,
        ref DisposableBag disposables,
        MobileSelectionHandleKind kind,
        NodeVectorPathSpec vectorSpec,
        out NodeId pathNode)
    {
        var arena = ctx.Arena;
        var hitContainer = ctx.CreateElement(
            ElementTag.Div,
            kind == MobileSelectionHandleKind.Left ? "mobile-selection-handle-left" : "mobile-selection-handle-right");
        ctx.AttachChild(parent, hitContainer, insertBefore);

        StyleResolver.SetInlineStyle(arena, hitContainer, new StyleDeclaration
        {
            Width = HandleWidth,
            Height = HandleHeight,
            Background = new ColorRgba(0, 0, 0, 0)
        });

        var glyphNode = ctx.CreateElement(ElementTag.Path, "mobile-selection-handle-teardrop");
        ctx.AttachChild(hitContainer, glyphNode);
        arena.SetBoundaries(glyphNode, NodeBoundaryFlags.IgnoreHitTest);
        StyleResolver.SetInlineStyle(arena, glyphNode, new StyleDeclaration
        {
            Width = HandleWidth,
            Height = HandleHeight,
            Color = HandleFillColor
        });
        VectorPathTable.For(arena).Set(arena, glyphNode, vectorSpec);
        pathNode = glyphNode;

        void OnHandleDown(RoutedEvent evt)
        {
            _suppressBlurHide = true;
            ActiveDraggingHandle = kind;
            _dragPointerId = evt.PointerId;
            _dragFixedAnchorOffset = kind == MobileSelectionHandleKind.Left
                ? EditModel.SelectionEnd
                : EditModel.SelectionStart;

            var handleRect = kind == MobileSelectionHandleKind.Left ? LeftHandleRect : RightHandleRect;
            var tipX = kind == MobileSelectionHandleKind.Left ? handleRect.Right - 1f : handleRect.X + 1f;
            var lineMidY = handleRect.Y - 10f;
            _dragFingerOffsetX = evt.PointerX - tipX;
            _dragFingerOffsetY = evt.PointerY - lineMidY;

            arena.SetPointerCapture(hitContainer, evt.PointerId);
            evt.PreventDefault();
            evt.StopPropagation();
        }

        void OnHandleMove(RoutedEvent evt)
        {
            if (ActiveDraggingHandle != kind || (_dragPointerId != -1 && evt.PointerId != _dragPointerId))
            {
                return;
            }

            var targetTipX = evt.PointerX - _dragFingerOffsetX;
            var targetLineY = evt.PointerY - _dragFingerOffsetY;
            DragHandleTo(kind, targetTipX, targetLineY);
            evt.PreventDefault();
            evt.StopPropagation();
        }

        void OnHandleUpOrCancel(RoutedEvent evt)
        {
            if (ActiveDraggingHandle != kind)
            {
                return;
            }

            _suppressBlurHide = false;
            if (arena.HasPointerCapture(hitContainer, evt.PointerId))
            {
                _ = arena.ReleasePointerCapture(hitContainer, evt.PointerId);
            }
            EndHandleDragInternal();
            evt.PreventDefault();
            evt.StopPropagation();
            if (IsActive)
            {
                RebuildOverlays();
            }
        }

        arena.AddEventListener(hitContainer, EventKind.PointerDown, OnHandleDown);
        arena.AddEventListener(hitContainer, EventKind.PointerMove, OnHandleMove);
        arena.AddEventListener(hitContainer, EventKind.PointerUp, OnHandleUpOrCancel);
        arena.AddEventListener(hitContainer, EventKind.PointerCancel, OnHandleUpOrCancel);

        var capturedGlyph = glyphNode;
        disposables.Add(new ActionDisposable(() =>
        {
            VectorPathTable.TryGetFor(arena)?.Clear(arena, capturedGlyph);
            if (arena.IsAlive(hitContainer))
            {
                arena.RemoveEventListener(hitContainer, EventKind.PointerDown, OnHandleDown);
                arena.RemoveEventListener(hitContainer, EventKind.PointerMove, OnHandleMove);
                arena.RemoveEventListener(hitContainer, EventKind.PointerUp, OnHandleUpOrCancel);
                arena.RemoveEventListener(hitContainer, EventKind.PointerCancel, OnHandleUpOrCancel);
            }
        }));

        return hitContainer;
    }

    private void PrepopulateHandleBox(NodeId portalNode, NodeId handleNode, LayoutRect rect)
    {
        if (!portalNode.IsNone && Arena.IsAlive(portalNode))
        {
            Arena.GetBoxModel(portalNode).BorderBox = rect;
        }
        if (!handleNode.IsNone && Arena.IsAlive(handleNode))
        {
            Arena.GetBoxModel(handleNode).BorderBox = rect;
        }
    }

    private void PrepopulateMenuBoxes(NodeId portalNode, LayoutRect rect)
    {
        if (!portalNode.IsNone && Arena.IsAlive(portalNode))
        {
            Arena.GetBoxModel(portalNode).BorderBox = rect;
        }
        if (!MenuCapsuleNode.IsNone && Arena.IsAlive(MenuCapsuleNode))
        {
            Arena.GetBoxModel(MenuCapsuleNode).BorderBox = rect;

            var curX = rect.X + MenuHorizontalPadding;
            var btnY = rect.Y + 2f;
            var btnH = MathF.Max(1f, rect.Height - 4f);
            var child = Arena.GetTopology(MenuCapsuleNode).FirstChild;
            while (!child.IsNone)
            {
                if (Arena.IsAlive(child))
                {
                    var decl = StyleResolver.GetInlineStyle(Arena, child);
                    var childW = decl is not null && decl.Width.HasValue ? decl.Width.Value : 48f;
                    var childRect = new LayoutRect(curX, btnY, childW, btnH);
                    Arena.GetBoxModel(child).BorderBox = childRect;
                    curX += childW + MenuItemGap;
                }
                child = Arena.GetTopology(child).NextSibling;
            }
        }
    }

    private int CollectEnabledActions(Span<MobileEditMenuAction> destination)
    {
        var count = 0;
        if (CanCut && count < destination.Length) destination[count++] = MobileEditMenuAction.Cut;
        if (CanCopy && count < destination.Length) destination[count++] = MobileEditMenuAction.Copy;
        if (CanPaste && count < destination.Length) destination[count++] = MobileEditMenuAction.Paste;
        if (CanSelectAll && count < destination.Length) destination[count++] = MobileEditMenuAction.SelectAll;
        return count;
    }

    private float ComputeCapsuleMenuWidth(ReadOnlySpan<MobileEditMenuAction> actions)
    {
        var total = MenuHorizontalPadding * 2f + 2f;
        for (var i = 0; i < actions.Length; i++)
        {
            if (i > 0)
            {
                total += 1f + (MenuItemGap * 2f);
            }
            total += MeasureActionButtonWidth(GetActionLabel(actions[i]));
        }
        return MathF.Ceiling(total);
    }

    private float MeasureActionButtonWidth(string label)
    {
        var measured = EffectiveTextMeasurer.Measure(new TextMeasureRequest(label, 13f)).Width;
        return MathF.Max(44f, MathF.Ceiling(measured + 18f));
    }

    private static string GetActionLabel(MobileEditMenuAction action) => action switch
    {
        MobileEditMenuAction.Cut => "Cut",
        MobileEditMenuAction.Copy => "Copy",
        MobileEditMenuAction.Paste => "Paste",
        MobileEditMenuAction.SelectAll => "Select All",
        _ => string.Empty
    };

    private static LayoutRect BuildSelectionMenuAnchorRect(
        float startX,
        float startTop,
        float startBottom,
        float endX,
        float endTop,
        float endBottom)
    {
        var left = MathF.Min(startX, endX);
        var right = MathF.Max(startX, endX);
        var top = MathF.Min(startTop, endTop);
        var bottom = MathF.Max(startBottom, endBottom);
        return new LayoutRect(left, top, MathF.Max(2f, right - left), MathF.Max(16f, bottom - top));
    }

    private OverlayPlacementResult ComputeMenuPlacement(LayoutRect anchorRect, float menuWidth, float menuHeight)
    {
        var viewport = ResolveViewportRect();
        // If flipped below the selection line, leave room for the 28dp teardrop handles beneath the line.
        var topReq = new OverlayPlacementRequest(
            AnchorRect: anchorRect,
            PopupWidth: menuWidth,
            PopupHeight: menuHeight,
            ViewportRect: viewport,
            Placement: OverlayPlacement.Top,
            Offset: MenuOffsetFromText,
            ViewportPadding: 8f,
            AutoFlip: true,
            AutoShift: true);

        var res = OverlayPositioner.Compute(topReq);
        if (res.WasFlipped)
        {
            var paddedAnchor = new LayoutRect(anchorRect.X, anchorRect.Y, anchorRect.Width, anchorRect.Height + HandleHeight);
            res = OverlayPositioner.Compute(topReq with { AnchorRect = paddedAnchor, AutoFlip = false, Placement = OverlayPlacement.Bottom });
        }

        return res;
    }

    private LayoutRect ResolveViewportRect()
    {
        if (ViewportRect.Width > 0f && ViewportRect.Height > 0f)
        {
            return ViewportRect;
        }

        var root = FindArenaRoot(InputNode);
        if (!root.IsNone && Arena.IsAlive(root))
        {
            var rootBox = Arena.GetBoxModel(root).BorderBox;
            if (rootBox.Width > 0f && rootBox.Height > 0f)
            {
                return new LayoutRect(0f, 0f, rootBox.Width, rootBox.Height);
            }
        }

        return new LayoutRect(0f, 0f, 393f, 852f);
    }

    private void ComputeSelectionViewportEndpoints(
        out float startX,
        out float startTop,
        out float startBottom,
        out float endX,
        out float endTop,
        out float endBottom)
    {
        var vp = OverlayPositioner.ComputeNodeViewportRect(Arena, InputNode);
        ref var box = ref Arena.GetBoxModel(InputNode);
        var contentX = vp.X + box.Border.Left + box.Padding.Left;
        var contentY = vp.Y + box.Border.Top + box.Padding.Top;
        var contentW = box.ContentBox.Width > 0f
            ? box.ContentBox.Width
            : MathF.Max(1f, vp.Width - box.Border.Horizontal - box.Padding.Horizontal);
        var contentH = box.ContentBox.Height > 0f
            ? box.ContentBox.Height
            : MathF.Max(20f, vp.Height > 0f ? vp.Height - box.Border.Vertical - box.Padding.Vertical : 24f);

        var fontSize = Arena.GetVisualStyle(InputNode).FontSize;
        if (fontSize <= 0f)
        {
            fontSize = 16f;
        }

        var masked = EffectiveIsMaskedPassword;
        var visualText = masked ? BuildBulletString(EditModel.Text) : EditModel.Text;
        var visualStart = masked ? Utf16ToGraphemeIndex(EditModel.Text, EditModel.SelectionStart) : EditModel.SelectionStart;
        var visualEnd = masked ? Utf16ToGraphemeIndex(EditModel.Text, EditModel.SelectionEnd) : EditModel.SelectionEnd;

        var maxWidth = EditModel.IsMultiline ? MathF.Max(1f, contentW) : float.PositiveInfinity;
        var startGeom = MeasureVisualCaret(visualText, visualStart, fontSize, maxWidth);
        var endGeom = visualEnd == visualStart ? startGeom : MeasureVisualCaret(visualText, visualEnd, fontSize, maxWidth);

        var minClampX = vp.X;
        var maxClampX = vp.Width > 0f ? vp.Right : contentX + MathF.Max(200f, endGeom.X);

        startX = Math.Clamp(contentX + startGeom.X, minClampX, maxClampX);
        endX = Math.Clamp(contentX + endGeom.X, minClampX, maxClampX);

        if (EditModel.IsMultiline)
        {
            var lineH0 = MathF.Max(fontSize, startGeom.Height);
            var lineH1 = MathF.Max(fontSize, endGeom.Height);
            startTop = contentY + startGeom.Y;
            startBottom = startTop + lineH0;
            endTop = contentY + endGeom.Y;
            endBottom = endTop + lineH1;
        }
        else
        {
            var top = vp.Height > 0f ? vp.Y : contentY;
            var bottom = vp.Height > 0f ? vp.Bottom : (contentY + contentH);
            startTop = top;
            startBottom = bottom;
            endTop = top;
            endBottom = bottom;
        }
    }

    private TextCaretGeometry MeasureVisualCaret(string visualText, int visualIndex, float fontSize, float maxWidth)
    {
        if (EffectiveCaretMeasurer is { } caretMeasurer)
        {
            return caretMeasurer.MeasureCaret(visualText, visualIndex, fontSize, maxWidth, style: null);
        }

        return EstimatedTextCaretMeasurer.MeasureCaret(visualText, visualIndex, fontSize, maxWidth, style: null, EffectiveTextMeasurer);
    }

    private int HitTestUtf16Offset(float viewportX, float viewportY)
    {
        if (EditModel.Text.Length == 0)
        {
            return 0;
        }

        var vp = OverlayPositioner.ComputeNodeViewportRect(Arena, InputNode);
        ref var box = ref Arena.GetBoxModel(InputNode);
        var contentX = vp.X + box.Border.Left + box.Padding.Left;
        var contentY = vp.Y + box.Border.Top + box.Padding.Top;
        var contentW = box.ContentBox.Width > 0f
            ? box.ContentBox.Width
            : MathF.Max(1f, vp.Width - box.Border.Horizontal - box.Padding.Horizontal);

        var fontSize = Arena.GetVisualStyle(InputNode).FontSize;
        if (fontSize <= 0f)
        {
            fontSize = 16f;
        }

        var localX = viewportX - contentX;
        var localY = EditModel.IsMultiline ? (viewportY - contentY) : 0f;
        var maxWidth = EditModel.IsMultiline ? MathF.Max(1f, contentW) : float.PositiveInfinity;

        var masked = EffectiveIsMaskedPassword;
        var visualText = masked ? BuildBulletString(EditModel.Text) : EditModel.Text;

        int visualHit;
        if (EffectiveCaretMeasurer is { } caretMeasurer)
        {
            visualHit = caretMeasurer.HitTestCaretIndex(visualText, localX, localY, fontSize, maxWidth, style: null);
        }
        else
        {
            visualHit = EstimatedTextCaretMeasurer.HitTestCaretIndex(visualText, localX, localY, fontSize, maxWidth, style: null, EffectiveTextMeasurer);
        }

        return masked
            ? GraphemeIndexToUtf16(EditModel.Text, visualHit)
            : TextEditModel.SnapToGraphemeBoundary(EditModel.Text, visualHit, roundUp: false);
    }

    private void SyncInputSelectionVisualState()
    {
        if (InputNode.IsNone || !Arena.IsAlive(InputNode))
        {
            return;
        }

        var masked = EffectiveIsMaskedPassword;
        var caret = masked ? Utf16ToGraphemeIndex(EditModel.Text, EditModel.DisplayCaretIndex) : EditModel.DisplayCaretIndex;
        var selStart = EditModel.IsComposing
            ? caret
            : (masked ? Utf16ToGraphemeIndex(EditModel.Text, EditModel.SelectionStart) : EditModel.SelectionStart);
        var selEnd = EditModel.IsComposing
            ? caret
            : (masked ? Utf16ToGraphemeIndex(EditModel.Text, EditModel.SelectionEnd) : EditModel.SelectionEnd);

        TextInputStateTable.For(Arena).UpdateCaretAndSelection(
            Arena,
            InputNode,
            caretIndex: caret,
            selectionStart: selStart,
            selectionEnd: selEnd,
            isShowingPlaceholder: false,
            isReadOnly: EditModel.IsReadOnly,
            hideCaret: IsInputDisabled(),
            forceActivityBump: true);
    }

    private PortalOverlayManager? ResolveOrCreateOverlayManager()
    {
        if (_explicitOverlayManager is not null)
        {
            return _explicitOverlayManager;
        }

        if (PortalOverlayManager.TryGetForArena(Arena) is { } ambient)
        {
            return ambient;
        }

        if (_ownedFallbackOverlayManager is not null)
        {
            return _ownedFallbackOverlayManager;
        }

        var root = FindArenaRoot(InputNode);
        if (root.IsNone || !Arena.IsAlive(root))
        {
            return null;
        }

        _ownedFallbackLayerRoot = Arena.CreateNode(ElementTag.Overlay, "MobileSelectionFallbackOverlayRoot");
        Arena.AppendChild(root, _ownedFallbackLayerRoot);
        _ownedFallbackOverlayManager = new PortalOverlayManager(Arena, _ownedFallbackLayerRoot);
        return _ownedFallbackOverlayManager;
    }

    private NodeId FindArenaRoot(NodeId start)
    {
        var cur = start;
        var last = NodeId.None;
        while (!cur.IsNone && Arena.IsAlive(cur))
        {
            last = cur;
            cur = Arena.GetTopology(cur).Parent;
        }
        return last;
    }

    private void OnOverlayExternallyClosed(OverlayEntry entry, OverlayDismissReason reason)
    {
        if (_closingOverlays)
        {
            return;
        }

        // When user taps outside the floating edit menu (or presses system Back / Escape), tear down both handles cleanly too.
        CloseAllOverlaysInternal();
    }

    private void CloseAllOverlaysInternal()
    {
        if (_closingOverlays)
        {
            return;
        }

        _closingOverlays = true;
        try
        {
            if (!_leftHandlePathNode.IsNone)
            {
                VectorPathTable.TryGetFor(Arena)?.Clear(Arena, _leftHandlePathNode);
                _leftHandlePathNode = NodeId.None;
            }
            if (!_rightHandlePathNode.IsNone)
            {
                VectorPathTable.TryGetFor(Arena)?.Clear(Arena, _rightHandlePathNode);
                _rightHandlePathNode = NodeId.None;
            }

            var right = _rightHandleOverlay;
            var left = _leftHandleOverlay;
            var menu = _menuOverlay;

            _rightHandleOverlay = null;
            _leftHandleOverlay = null;
            _menuOverlay = null;

            LeftHandleNode = NodeId.None;
            RightHandleNode = NodeId.None;
            MenuCapsuleNode = NodeId.None;
            CutButtonNode = NodeId.None;
            CopyButtonNode = NodeId.None;
            PasteButtonNode = NodeId.None;
            SelectAllButtonNode = NodeId.None;
            LeftHandleRect = default;
            RightHandleRect = default;
            MenuCapsuleRect = default;

            if (right is { IsOpen: true })
            {
                _ = right.Close(OverlayDismissReason.Programmatic);
            }
            if (left is { IsOpen: true })
            {
                _ = left.Close(OverlayDismissReason.Programmatic);
            }
            if (menu is { IsOpen: true })
            {
                _ = menu.Close(OverlayDismissReason.Programmatic);
            }

            if (ArenaRegistries.TryGetValue(Arena, out var slot) && ReferenceEquals(slot.ActiveController, this))
            {
                slot.ActiveController = null;
            }
        }
        finally
        {
            _closingOverlays = false;
        }
    }

    private void EndHandleDragInternal()
    {
        ActiveDraggingHandle = MobileSelectionHandleKind.None;
        _dragPointerId = -1;
        _dragFingerOffsetX = 0f;
        _dragFingerOffsetY = 0f;
    }

    private bool HasPasteableClipboardText()
        => EffectiveClipboard is { } clipboard && clipboard.TryGetText(out var text) && !string.IsNullOrEmpty(text);

    private bool IsInputDisabled()
        => !InputNode.IsNone && Arena.IsAlive(InputNode) && (Arena.GetState(InputNode) & ElementStateFlags.Disabled) != 0;

    private void OnInputContextMenu(RoutedEvent evt)
    {
        if (_disposed || IsInputDisabled())
        {
            return;
        }

        if (HandleLongPress(evt.PointerX, evt.PointerY))
        {
            evt.PreventDefault();
            evt.StopPropagation();
        }
    }

    private void OnInputDoubleClick(RoutedEvent evt)
    {
        if (_disposed || IsInputDisabled())
        {
            return;
        }

        if (HandleDoubleTap(evt.PointerX, evt.PointerY))
        {
            evt.PreventDefault();
            evt.StopPropagation();
        }
    }

    private void OnInputBlur(RoutedEvent _)
    {
        if (!_suppressBlurHide && ActiveDraggingHandle == MobileSelectionHandleKind.None && IsActive)
        {
            Hide();
        }
    }

    private void OnInputTypingDismiss(RoutedEvent _)
    {
        if (IsActive && !_suppressBlurHide)
        {
            Hide();
        }
    }

    private void OnInputKeyDownDismiss(RoutedEvent evt)
    {
        if (IsActive && !_suppressBlurHide && evt.KeyCode != 0)
        {
            Hide();
        }
    }

    private void OnModelTextChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (IsActive && ActiveDraggingHandle == MobileSelectionHandleKind.None && !_suppressBlurHide)
        {
            SyncInputSelectionVisualState();
            RebuildOverlays();
        }
    }

    private void OnModelSelectionChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (IsActive && ActiveDraggingHandle == MobileSelectionHandleKind.None)
        {
            SyncInputSelectionVisualState();
        }
    }

    internal static string BuildBulletString(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var graphemes = Utf16ToGraphemeIndex(raw, raw.Length);
        return new string('\u2022', graphemes);
    }

    internal static int Utf16ToGraphemeIndex(string text, int utf16Offset)
    {
        if (string.IsNullOrEmpty(text) || utf16Offset <= 0)
        {
            return 0;
        }

        var limit = Math.Min(utf16Offset, text.Length);
        var count = 0;
        var idx = 0;
        while (idx < limit)
        {
            var len = Math.Max(1, StringInfo.GetNextTextElementLength(text.AsSpan(idx)));
            if (idx + len > limit)
            {
                break;
            }
            idx += len;
            count++;
        }
        return count;
    }

    internal static int GraphemeIndexToUtf16(string text, int graphemeIndex)
    {
        if (string.IsNullOrEmpty(text) || graphemeIndex <= 0)
        {
            return 0;
        }

        var count = 0;
        var idx = 0;
        while (idx < text.Length && count < graphemeIndex)
        {
            var len = Math.Max(1, StringInfo.GetNextTextElementLength(text.AsSpan(idx)));
            idx = Math.Min(text.Length, idx + len);
            count++;
        }
        return idx;
    }
}
