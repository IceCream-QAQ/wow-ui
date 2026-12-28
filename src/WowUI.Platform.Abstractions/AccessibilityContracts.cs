using WowUI.Core;

namespace WowUI.Platform.Abstractions;

/// <summary>Semantic property categories reported to assistive technologies when a node's accessibility state changes.</summary>
public enum AccessibilityPropertyKind : byte
{
    Name = 1,
    Value = 2,
    IsEnabled = 3,
    HasKeyboardFocus = 4,
    IsChecked = 5,
    HelpText = 6
}

/// <summary>Recorded accessibility property change notification for diagnostics and headless tests.</summary>
public readonly record struct AccessibilityPropertyChange(
    NodeId Node,
    AccessibilityPropertyKind Property,
    string? OldValue,
    string? NewValue);

/// <summary>
/// Platform-neutral accessibility bridge connecting a WowUI <see cref="NodeArena"/> semantic tree to a native
/// assistive technology backend (such as Windows UI Automation).
/// </summary>
public interface IAccessibilityBridge : IDisposable
{
    /// <summary>
    /// True when an assistive technology client (e.g. Windows Narrator or a UIA automation client) has queried
    /// or is actively listening to this bridge. Callers can skip expensive accessibility updates while false.
    /// </summary>
    bool IsClientActive { get; }

    /// <summary>
    /// Attaches the bridge to <paramref name="arena"/> rooted at <paramref name="root"/>, with an optional
    /// <paramref name="screenBoundsMapper"/> converting a <see cref="NodeId"/> into physical screen coordinates.
    /// </summary>
    void Attach(NodeArena arena, NodeId root, Func<NodeId, LayoutRect>? screenBoundsMapper = null);

    /// <summary>Detaches the bridge from the current <see cref="NodeArena"/> and disconnects any exposed providers.</summary>
    void Detach();

    /// <summary>Notifies the assistive technology backend that the semantic tree structure changed.</summary>
    void NotifyTreeChanged();

    /// <summary>Notifies the assistive technology backend that keyboard focus moved to <paramref name="focusedNode"/>.</summary>
    void NotifyFocusChanged(NodeId focusedNode);

    /// <summary>Notifies the assistive technology backend that a semantic property on <paramref name="node"/> changed.</summary>
    void NotifyPropertyChanged(
        NodeId node,
        AccessibilityPropertyKind property,
        string? oldValue = null,
        string? newValue = null);
}

/// <summary>
/// Deterministic headless <see cref="IAccessibilityBridge"/> implementation for unit testing semantic snapshots,
/// screen-coordinate mapping, focus/property notifications, and button invocation without an OS window.
/// </summary>
public sealed class InMemoryAccessibilityBridge : IAccessibilityBridge
{
    private readonly List<NodeId> _focusHistory = [];
    private readonly List<AccessibilityPropertyChange> _propertyChanges = [];
    private Func<NodeId, LayoutRect>? _screenBoundsMapper;
    private SemanticsSnapshot? _snapshot;
    private bool _snapshotDirty = true;
    private bool _disposed;

    /// <summary>True while attached to a <see cref="NodeArena"/>.</summary>
    public bool IsAttached => Arena is not null && !RootNode.IsNone;

    /// <inheritdoc />
    public bool IsClientActive { get; private set; }

    /// <summary>Currently attached <see cref="NodeArena"/>, or <see langword="null"/> when detached.</summary>
    public NodeArena? Arena { get; private set; }

    /// <summary>Root <see cref="NodeId"/> currently attached to this bridge.</summary>
    public NodeId RootNode { get; private set; } = NodeId.None;

    /// <summary>Number of times <see cref="NotifyTreeChanged"/> was received while attached.</summary>
    public int TreeChangedCount { get; private set; }

    /// <summary>Number of times a <see cref="SemanticsSnapshot"/> was rebuilt (verifies lazy 0-work inactive behavior).</summary>
    public int SnapshotBuildCount { get; private set; }

    /// <summary>Most recently reported focused node, or <see cref="NodeId.None"/>.</summary>
    public NodeId LastFocusedNode { get; private set; } = NodeId.None;

    /// <summary>Chronological record of focus notifications received while a client was active.</summary>
    public IReadOnlyList<NodeId> FocusHistory => _focusHistory;

    /// <summary>Chronological record of property-change notifications received while a client was active.</summary>
    public IReadOnlyList<AccessibilityPropertyChange> PropertyChanges => _propertyChanges;

    /// <summary>Toggles simulated assistive-technology client attachment for headless testing.</summary>
    public void SetClientActive(bool active)
    {
        IsClientActive = active;
        if (active)
        {
            _snapshotDirty = true;
        }
    }

    /// <inheritdoc />
    public void Attach(NodeArena arena, NodeId root, Func<NodeId, LayoutRect>? screenBoundsMapper = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Arena = arena;
        RootNode = root;
        _screenBoundsMapper = screenBoundsMapper;
        _snapshot = null;
        _snapshotDirty = true;
    }

    /// <inheritdoc />
    public void Detach()
    {
        Arena = null;
        RootNode = NodeId.None;
        _screenBoundsMapper = null;
        _snapshot = null;
        _snapshotDirty = true;
    }

    /// <inheritdoc />
    public void NotifyTreeChanged()
    {
        if (_disposed || !IsAttached)
        {
            return;
        }

        _snapshotDirty = true;
        if (IsClientActive)
        {
            TreeChangedCount++;
        }
    }

    /// <inheritdoc />
    public void NotifyFocusChanged(NodeId focusedNode)
    {
        if (_disposed || !IsAttached || !IsClientActive)
        {
            return;
        }

        LastFocusedNode = focusedNode;
        _focusHistory.Add(focusedNode);
        _snapshotDirty = true;
    }

    /// <inheritdoc />
    public void NotifyPropertyChanged(
        NodeId node,
        AccessibilityPropertyKind property,
        string? oldValue = null,
        string? newValue = null)
    {
        if (_disposed || !IsAttached || !IsClientActive)
        {
            return;
        }

        _propertyChanges.Add(new AccessibilityPropertyChange(node, property, oldValue, newValue));
        _snapshotDirty = true;
    }

    /// <summary>Returns the current semantic snapshot, building it lazily if dirty.</summary>
    public SemanticsSnapshot GetSnapshot(string? rootDefaultName = null)
    {
        if (!IsAttached || Arena is null)
        {
            return SemanticsSnapshot.Empty;
        }

        if (_snapshot is null || _snapshotDirty)
        {
            _snapshot = SemanticsTree.BuildSnapshot(Arena, RootNode, rootDefaultName);
            _snapshotDirty = false;
            SnapshotBuildCount++;
        }

        return _snapshot;
    }

    /// <summary>Returns screen bounds for <paramref name="node"/> using the configured mapper or border box.</summary>
    public LayoutRect GetScreenBounds(NodeId node)
    {
        if (Arena is null || !Arena.IsAlive(node))
        {
            return default;
        }

        return _screenBoundsMapper is not null
            ? _screenBoundsMapper(node)
            : Arena.GetBoxModel(node).BorderBox;
    }

    /// <summary>
    /// Simulates an assistive technology invoke action on <paramref name="node"/>:
    /// rejects dead, non-button, or disabled nodes and dispatches <see cref="EventKind.Click"/> when enabled.
    /// </summary>
    public bool TryInvoke(NodeId node)
    {
        if (Arena is null || !Arena.IsAlive(node))
        {
            return false;
        }

        var data = SemanticsTree.ResolveNode(Arena, node);
        if (data.Role != SemanticsRole.Button || !data.IsEnabled || data.IsHidden)
        {
            return false;
        }

        _ = Arena.DispatchEvent(node, EventKind.Click);
        _snapshotDirty = true;
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Detach();
        _focusHistory.Clear();
        _propertyChanges.Clear();
    }
}
