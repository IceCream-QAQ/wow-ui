using System.Globalization;
using WowUI.Controls;
using WowUI.Core;
using WowUI.DevTools.Protocol;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.DevTools;

public sealed partial class InAppDevToolsPanel
{
    private sealed class RetainedPropertyRow
    {
        public required DevToolsCssPropertySpec Spec;
        public required NodeId GroupHeaderNode;
        public required NodeId RowNode;
        public required NodeId ModifiedRailNode;
        public required NodeId NameLabelNode;
        public required NodeId SourceBadgeButton;
        public DevToolsInlineInput? InlineInput;
        public NodeId ColorSwatchButton;
        public NodeId DropdownButton;
        public NodeId AutoPillButton;
        public (string Value, NodeId Button)[]? SegmentedButtons;
        public required NodeId RevertButton;
        public required NodeId PinButton;
        public StyleRuleMatchDto? CurrentWinningRule;
        public string CurrentDisplayValue = string.Empty;
        public bool IsVisible = true;
    }

    private sealed class RetainedComponentPropRow
    {
        public required NodeId RowNode;
        public required NodeId ModifiedRailNode;
        public required NodeId NameLabelNode;
        public required NodeId BadgeNode;
        public required NodeId ReadOnlyTextNode;
        public required NodeId BoolButton;
        public required NodeId DropdownButton;
        public required NodeId ColorSwatchButton;
        public required DevToolsInlineInput Input;
        public string PropertyName = string.Empty;
        public string EditorKind = string.Empty;
        public string CurrentValue = string.Empty;
        public string[]? EnumOptions;
        public bool IsVisible;
    }

    private sealed class PooledOptionButton
    {
        public required NodeId ButtonNode;
        public string OptionValue = string.Empty;
        public bool IsPropertySuggestion;
    }

    private readonly HashSet<string> _pinnedCssProperties =
    [
with(StringComparer.OrdinalIgnoreCase),         "background", "color", "padding", "gap", "border-radius"
    ];

    private readonly List<RetainedPropertyRow> _pinnedPropertyRows = [with(8)];
    private readonly List<RetainedPropertyRow> _catalogPropertyRows = [with(36)];
    private readonly List<RetainedComponentPropRow> _componentPropertyRows = [with(16)];
    private readonly List<PooledOptionButton> _dropdownOptionPool = [with(12)];
    private readonly List<PooledOptionButton> _autocompleteChipPool = [with(8)];
    private readonly List<DevToolsInlineInput> _propertiesTabOrder = [with(48)];

    // Properties explorer retained nodes
    private NodeId _propertiesEmptyCard = NodeId.None;
    private NodeId _propertiesWorkspaceCol = NodeId.None;
    private DevToolsInlineInput? _propFilterInput;
    private NodeId _propCountTextNode = NodeId.None;
    private NodeId _pinnedGroupContainer = NodeId.None;
    private NodeId _pinnedRowsHost = NodeId.None;
    private NodeId _componentGroupContainer = NodeId.None;
    private NodeId _componentGroupTitleNode = NodeId.None;
    private NodeId _componentRowsHost = NodeId.None;
    private NodeId _catalogRowsHost = NodeId.None;

    // Dropdown menu flyout (shared inside inspector pane — pooled, zero node destruction, live hover preview!)
    private NodeId _dropdownPopupCard = NodeId.None;
    private NodeId _dropdownPopupTitle = NodeId.None;
    private NodeId _dropdownOptionsWrap = NodeId.None;
    private string? _openDropdownKey;
    private Action<string>? _dropdownOnPicked;
    private Func<string, bool>? _dropdownOnHoverPreview;

    // Color picker popup
    private DevToolsColorPickerPopup? _colorPickerPopup;

    // 4-edge inline Box Model retained inputs (Layout / Computed sub-tab)
    private NodeId _computedEmptyCard = NodeId.None;
    private NodeId _computedWorkspaceCol = NodeId.None;
    private DevToolsInlineInput? _bmMarginTop;
    private DevToolsInlineInput? _bmMarginRight;
    private DevToolsInlineInput? _bmMarginBottom;
    private DevToolsInlineInput? _bmMarginLeft;
    private DevToolsInlineInput? _bmBorderTop;
    private DevToolsInlineInput? _bmBorderRight;
    private DevToolsInlineInput? _bmBorderBottom;
    private DevToolsInlineInput? _bmBorderLeft;
    private DevToolsInlineInput? _bmPaddingTop;
    private DevToolsInlineInput? _bmPaddingRight;
    private DevToolsInlineInput? _bmPaddingBottom;
    private DevToolsInlineInput? _bmPaddingLeft;
    private DevToolsInlineInput? _bmContentWidth;
    private DevToolsInlineInput? _bmContentHeight;
    private (string Value, NodeId Button)[]? _layoutDirButtons;
    private (string Value, NodeId Button)[]? _layoutJustifyButtons;
    private (string Value, NodeId Button)[]? _layoutAlignButtons;
    private NodeId _computedSummaryBounds = NodeId.None;
    private NodeId _computedSummaryPos = NodeId.None;
    private NodeId _computedSummaryOverflow = NodeId.None;
    private NodeId _computedSummaryFont = NodeId.None;
    private NodeId _computedSummaryTransform = NodeId.None;

    // CSS Autocomplete bar in Styles sub-tab
    private NodeId _cssAutocompleteBar = NodeId.None;
    private string _propFilterQuery = string.Empty;
    private bool _propShowOnlyModified;

    /// <summary>Node handle for the Properties sub-tab search/filter input when mounted.</summary>
    public NodeId PropertyFilterInputNode => _propFilterInput?.Node ?? NodeId.None;

    /// <summary>Node handle for the Properties sub-tab "Modified" filter toggle button when mounted.</summary>
    public NodeId PropertyOnlyModifiedButtonNode { get; private set; } = NodeId.None;

    /// <summary>True while the native 2D HSV Color Picker popover is open.</summary>
    public bool IsColorPickerOpen => _colorPickerPopup is { IsOpen: true };

    /// <summary>True while the enum/option Dropdown popover is open.</summary>
    public bool IsDropdownOpen => _openDropdownKey is not null
        && _arena is not null
        && !_dropdownPopupCard.IsNone
        && _arena.IsAlive(_dropdownPopupCard)
        && LayoutStyleTable.GetStyle(_arena, _dropdownPopupCard).Display != LayoutDisplayMode.None;

    /// <summary>Returns the currently visible dropdown option button nodes when <see cref="IsDropdownOpen"/> is true.</summary>
    public IReadOnlyList<NodeId> GetOpenDropdownOptionNodes()
    {
        if (!IsDropdownOpen || _arena is null) return [];
        var list = new List<NodeId>(_dropdownOptionPool.Count);
        for (var i = 0; i < _dropdownOptionPool.Count; i++)
        {
            var n = _dropdownOptionPool[i].ButtonNode;
            if (!n.IsNone && _arena.IsAlive(n) && LayoutStyleTable.GetStyle(_arena, n).Display != LayoutDisplayMode.None)
            {
                list.Add(n);
            }
        }
        return list;
    }

    /// <summary>Node handle for the dropdown trigger button of a canonical CSS property in the Properties sub-tab.</summary>
    public NodeId GetPropertyDropdownButtonNode(string canonicalProperty)
    {
        var norm = DevToolsCssEngine.NormalizePropertyName(canonicalProperty);
        for (var i = 0; i < _pinnedPropertyRows.Count; i++)
        {
            if (_pinnedPropertyRows[i].IsVisible && string.Equals(_pinnedPropertyRows[i].Spec.CanonicalName, norm, StringComparison.OrdinalIgnoreCase))
            {
                return _pinnedPropertyRows[i].DropdownButton;
            }
        }
        for (var i = 0; i < _catalogPropertyRows.Count; i++)
        {
            if (string.Equals(_catalogPropertyRows[i].Spec.CanonicalName, norm, StringComparison.OrdinalIgnoreCase))
            {
                return _catalogPropertyRows[i].DropdownButton;
            }
        }
        return NodeId.None;
    }

    /// <summary>Node handle for the inline Box Model <c>padding-top</c> input inside the Layout/Computed sub-tab.</summary>
    public NodeId BoxModelPaddingTopInputNode => _bmPaddingTop?.Node ?? NodeId.None;

    /// <summary>Node handle for the inline Box Model <c>margin-left</c> input inside the Layout/Computed sub-tab.</summary>
    public NodeId BoxModelMarginLeftInputNode => _bmMarginLeft?.Node ?? NodeId.None;

    /// <summary>Node handle for the inline Box Model center <c>width</c> input inside the Layout/Computed sub-tab.</summary>
    public NodeId BoxModelWidthInputNode => _bmContentWidth?.Node ?? NodeId.None;

    /// <summary>Returns the inline property editor input node for a canonical CSS property in the Properties sub-tab.</summary>
    public NodeId GetPropertyEditorInputNode(string canonicalProperty)
    {
        var norm = DevToolsCssEngine.NormalizePropertyName(canonicalProperty);
        for (var i = 0; i < _pinnedPropertyRows.Count; i++)
        {
            if (_pinnedPropertyRows[i].IsVisible && string.Equals(_pinnedPropertyRows[i].Spec.CanonicalName, norm, StringComparison.OrdinalIgnoreCase))
            {
                return _pinnedPropertyRows[i].InlineInput?.Node ?? NodeId.None;
            }
        }
        for (var i = 0; i < _catalogPropertyRows.Count; i++)
        {
            if (string.Equals(_catalogPropertyRows[i].Spec.CanonicalName, norm, StringComparison.OrdinalIgnoreCase))
            {
                return _catalogPropertyRows[i].InlineInput?.Node ?? NodeId.None;
            }
        }
        return NodeId.None;
    }

    /// <summary>Returns the color swatch trigger button node for a color CSS property in the Properties sub-tab.</summary>
    public NodeId GetPropertyColorSwatchButtonNode(string canonicalProperty)
    {
        var norm = DevToolsCssEngine.NormalizePropertyName(canonicalProperty);
        for (var i = 0; i < _pinnedPropertyRows.Count; i++)
        {
            if (_pinnedPropertyRows[i].IsVisible && string.Equals(_pinnedPropertyRows[i].Spec.CanonicalName, norm, StringComparison.OrdinalIgnoreCase))
            {
                return _pinnedPropertyRows[i].ColorSwatchButton;
            }
        }
        for (var i = 0; i < _catalogPropertyRows.Count; i++)
        {
            if (string.Equals(_catalogPropertyRows[i].Spec.CanonicalName, norm, StringComparison.OrdinalIgnoreCase))
            {
                return _catalogPropertyRows[i].ColorSwatchButton;
            }
        }
        return NodeId.None;
    }

    /// <summary>
    /// Increments or decrements the numeric token containing (or closest to) <paramref name="caretIndex"/> inside a CSS
    /// value string (for example nudging <c>20px</c> in <c>"8px 20px"</c> when the caret rests on the second number).
    /// </summary>
    public static bool TryNudgeNumericTokenAt(
        string raw,
        int caretIndex,
        int direction,
        double stepMultiplier,
        out string result)
        => DevToolsInlineInput.TryNudgeNumericTokenAt(raw, caretIndex, direction, stepMultiplier, out result, out _, out _);

    private void ClearRetainedInspectorHandles()
    {
        _pinnedPropertyRows.Clear();
        _catalogPropertyRows.Clear();
        _componentPropertyRows.Clear();
        _dropdownOptionPool.Clear();
        _autocompleteChipPool.Clear();
        _propertiesTabOrder.Clear();
        _propertiesEmptyCard = NodeId.None;
        _propertiesWorkspaceCol = NodeId.None;
        _propFilterInput = null;
        PropertyOnlyModifiedButtonNode = NodeId.None;
        _propCountTextNode = NodeId.None;
        _pinnedGroupContainer = NodeId.None;
        _pinnedRowsHost = NodeId.None;
        _componentGroupContainer = NodeId.None;
        _componentGroupTitleNode = NodeId.None;
        _componentRowsHost = NodeId.None;
        _catalogRowsHost = NodeId.None;
        _dropdownPopupCard = NodeId.None;
        _dropdownPopupTitle = NodeId.None;
        _dropdownOptionsWrap = NodeId.None;
        _openDropdownKey = null;
        _dropdownOnPicked = null;
        _dropdownOnHoverPreview = null;
        _colorPickerPopup = null;

        _computedEmptyCard = NodeId.None;
        _computedWorkspaceCol = NodeId.None;
        _bmMarginTop = null;
        _bmMarginRight = null;
        _bmMarginBottom = null;
        _bmMarginLeft = null;
        _bmBorderTop = null;
        _bmBorderRight = null;
        _bmBorderBottom = null;
        _bmBorderLeft = null;
        _bmPaddingTop = null;
        _bmPaddingRight = null;
        _bmPaddingBottom = null;
        _bmPaddingLeft = null;
        _bmContentWidth = null;
        _bmContentHeight = null;
        _layoutDirButtons = null;
        _layoutJustifyButtons = null;
        _layoutAlignButtons = null;
        _computedSummaryBounds = NodeId.None;
        _computedSummaryPos = NodeId.None;
        _computedSummaryOverflow = NodeId.None;
        _computedSummaryFont = NodeId.None;
        _computedSummaryTransform = NodeId.None;
        _cssAutocompleteBar = NodeId.None;
    }

    private bool IsAnyPropertyOrBoxInputFocused()
    {
        if (_propFilterInput?.IsActivelyEditing == true) return true;
        if (_colorPickerPopup?.IsAnyInputFocused == true) return true;
        for (var i = 0; i < _pinnedPropertyRows.Count; i++)
        {
            if (_pinnedPropertyRows[i].InlineInput?.IsActivelyEditing == true) return true;
        }
        for (var i = 0; i < _catalogPropertyRows.Count; i++)
        {
            if (_catalogPropertyRows[i].InlineInput?.IsActivelyEditing == true) return true;
        }
        for (var i = 0; i < _componentPropertyRows.Count; i++)
        {
            if (_componentPropertyRows[i].IsVisible && _componentPropertyRows[i].Input.IsActivelyEditing) return true;
        }

        return (_bmMarginTop?.IsActivelyEditing ?? false)
            || (_bmMarginRight?.IsActivelyEditing ?? false)
            || (_bmMarginBottom?.IsActivelyEditing ?? false)
            || (_bmMarginLeft?.IsActivelyEditing ?? false)
            || (_bmBorderTop?.IsActivelyEditing ?? false)
            || (_bmBorderRight?.IsActivelyEditing ?? false)
            || (_bmBorderBottom?.IsActivelyEditing ?? false)
            || (_bmBorderLeft?.IsActivelyEditing ?? false)
            || (_bmPaddingTop?.IsActivelyEditing ?? false)
            || (_bmPaddingRight?.IsActivelyEditing ?? false)
            || (_bmPaddingBottom?.IsActivelyEditing ?? false)
            || (_bmPaddingLeft?.IsActivelyEditing ?? false)
            || (_bmContentWidth?.IsActivelyEditing ?? false)
            || (_bmContentHeight?.IsActivelyEditing ?? false);
    }

    private void MountSharedInspectorPopovers(NodeArena arena, NodeId inspectorHost)
    {
        // 1. Shared Pooled Enum / Option Dropdown Popover Card (with live hover preview!)
        _dropdownPopupCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsDropdownPopup", ClassCard);
        SetDisplayVisible(arena, _dropdownPopupCard, false);
        StyleResolver.SetInlineStyle(arena, _dropdownPopupCard, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .Padding(6f)
            .Gap(4f)
            .Background(new ColorRgba(20, 26, 38, 252))
            .Border(1f, AccentBlue)
            .BorderRadius(5f)
            .Declaration);
        arena.AppendChild(inspectorHost, _dropdownPopupCard);

        var ddHdr = CreateScopedNode(arena, ElementTag.Div, "DevToolsDropdownHdr", ClassRow);
        arena.AppendChild(_dropdownPopupCard, ddHdr);
        _dropdownPopupTitle = CreateScopedNode(arena, ElementTag.Text, "DevToolsDropdownTitle", ClassCardTitle);
        StyleResolver.SetInlineStyle(arena, _dropdownPopupTitle, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(_dropdownPopupTitle, "Select Option (hover to preview)");
        arena.AppendChild(ddHdr, _dropdownPopupTitle);
        AddMiniActionButton(arena, ddHdr, "DevToolsDropdownClose", "×", () => CloseDropdownPopup(cancelPreview: true));

        _dropdownOptionsWrap = CreateScopedNode(arena, ElementTag.Div, "DevToolsDropdownOpts", ClassRow);
        LayoutStyleTable.Edit(arena, _dropdownOptionsWrap).FlexWrap = FlexWrap.Wrap;
        arena.AppendChild(_dropdownPopupCard, _dropdownOptionsWrap);

        // 2. Shared 2D HSV + Token Color Picker Popover Card
        _colorPickerPopup = new DevToolsColorPickerPopup(
            PanelPipeline ?? _agent.Pipeline,
            StyleKey.ScopeId,
            ClassInput,
            ClassInputPlaceholder,
            ClassInputFocused,
            ClassMiniBtn);
        _colorPickerPopup.Mount(arena, inspectorHost, Clipboard);
    }

    private void OpenDropdownPopup(
        string key,
        string title,
        string[] options,
        string currentValue,
        Action<string> onPicked,
        Func<string, bool>? onHoverPreview = null)
    {
        if (_arena is null || _dropdownPopupCard.IsNone || !_arena.IsAlive(_dropdownPopupCard)) return;
        if (_openDropdownKey == key && LayoutStyleTable.GetStyle(_arena, _dropdownPopupCard).Display != LayoutDisplayMode.None)
        {
            CloseDropdownPopup(cancelPreview: true);
            return;
        }

        _colorPickerPopup?.Close(cancelPreview: true);
        _agent.CancelActivePreview();
        _openDropdownKey = key;
        _dropdownOnPicked = onPicked;
        _dropdownOnHoverPreview = onHoverPreview;
        _arena.SetText(_dropdownPopupTitle, $"{title} (hover to preview)");

        while (_dropdownOptionPool.Count < options.Length)
        {
            var idx = _dropdownOptionPool.Count;
            var btn = CreateScopedNode(_arena, ElementTag.Button, $"DdPoolOpt_{idx}", ClassMiniBtn);
            var slot = new PooledOptionButton { ButtonNode = btn };

            _arena.AddEventListener(btn, EventKind.PointerEnter, evt =>
            {
                _ = evt;
                if (_openDropdownKey is not null && _dropdownOnHoverPreview is not null)
                {
                    _dropdownOnHoverPreview(slot.OptionValue);
                    RequestPanelFrame();
                }
            });
            _arena.AddEventListener(btn, EventKind.PointerLeave, _ =>
            {
                if (_openDropdownKey is not null)
                {
                    _agent.CancelActivePreview();
                    RequestPanelFrame();
                }
            });
            _arena.BindEvent(btn, EventKind.Click, () =>
            {
                var pickedAction = _dropdownOnPicked;
                var val = slot.OptionValue;
                CloseDropdownPopup(cancelPreview: true);
                pickedAction?.Invoke(val);
            });

            _arena.AppendChild(_dropdownOptionsWrap, btn);
            _dropdownOptionPool.Add(slot);
        }

        for (var i = 0; i < _dropdownOptionPool.Count; i++)
        {
            var slot = _dropdownOptionPool[i];
            if (i >= options.Length)
            {
                SetDisplayVisible(_arena, slot.ButtonNode, false);
                continue;
            }
            slot.OptionValue = options[i];
            SetDisplayVisible(_arena, slot.ButtonNode, true);
            _arena.ToggleClass(slot.ButtonNode, ClassToolBtnActive,
                string.Equals(options[i], currentValue, StringComparison.OrdinalIgnoreCase));
            _arena.SetText(slot.ButtonNode, options[i]);
        }

        SetDisplayVisible(_arena, _dropdownPopupCard, true);
        StyleResolver.ResolveTree(_arena, _dropdownPopupCard);
        _arena.MarkDirty(_dropdownPopupCard, DirtyFlags.Layout | DirtyFlags.Paint);
        RequestPanelFrame();
    }

    private void CloseDropdownPopup(bool cancelPreview = true)
    {
        _openDropdownKey = null;
        _dropdownOnPicked = null;
        _dropdownOnHoverPreview = null;
        if (cancelPreview)
        {
            _agent.CancelActivePreview();
        }
        if (_arena is not null && !_dropdownPopupCard.IsNone && _arena.IsAlive(_dropdownPopupCard))
        {
            SetDisplayVisible(_arena, _dropdownPopupCard, false);
            _arena.MarkDirty(_dropdownPopupCard, DirtyFlags.Layout | DirtyFlags.Paint);
            RequestPanelFrame();
        }
    }

    // ─── Retained Properties Sub-Tab (OpenDevTools-Inspired Explorer) ───────────────────

    private void BuildRetainedPropertiesPane(NodeArena arena, NodeId paneHost)
    {
        _propertiesEmptyCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsPropsEmpty", ClassCard);
        arena.AppendChild(paneHost, _propertiesEmptyCard);
        AddTextLine(arena, _propertiesEmptyCard, ClassCardTitle, "Properties Explorer");
        AddTextLine(arena, _propertiesEmptyCard, ClassMutedText, "Select a component or element to inspect and live-preview properties.");

        _propertiesWorkspaceCol = CreateScopedNode(arena, ElementTag.Div, "DevToolsPropsCol");
        StyleResolver.SetInlineStyle(arena, _propertiesWorkspaceCol, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .Gap(5f)
            .Declaration);
        arena.AppendChild(paneHost, _propertiesWorkspaceCol);

        // 1. Filter & Options Toolbar
        var filterCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsPropFilterBar", ClassCard);
        arena.AppendChild(_propertiesWorkspaceCol, filterCard);
        var filterRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsPropFilterRow", ClassRow);
        arena.AppendChild(filterCard, filterRow);

        _propFilterInput = CreateInlineInput(
            arena,
            filterRow,
            "DevToolsPropFilterInput",
            _propFilterQuery,
            "Filter properties (e.g. pad, color, flex)...",
            flexGrow: 1f,
            enableNumericNudge: false,
            commitOnBlur: false,
            onTextChanged: q =>
            {
                _propFilterQuery = q;
                SyncRetainedPropertiesPane(ResolveCurrentSelectedDto());
                RequestPanelFrame();
            },
            onCommit: q =>
            {
                _propFilterQuery = q;
                SyncRetainedPropertiesPane(ResolveCurrentSelectedDto());
                RequestPanelFrame();
            });

        _propCountTextNode = CreateScopedNode(arena, ElementTag.Text, "DevToolsPropCount", ClassMutedText);
        arena.SetText(_propCountTextNode, "0/0");
        arena.AppendChild(filterRow, _propCountTextNode);

        PropertyOnlyModifiedButtonNode = CreateScopedNode(arena, ElementTag.Button, "DevToolsPropOnlyMod", ClassMiniBtn);
        if (_propShowOnlyModified) arena.ToggleClass(PropertyOnlyModifiedButtonNode, ClassToolBtnActive, true);
        arena.SetText(PropertyOnlyModifiedButtonNode, "Modified");
        arena.BindEvent(PropertyOnlyModifiedButtonNode, EventKind.Click, () =>
        {
            _propShowOnlyModified = !_propShowOnlyModified;
            arena.ToggleClass(PropertyOnlyModifiedButtonNode, ClassToolBtnActive, _propShowOnlyModified);
            StyleResolver.ResolveNode(arena, PropertyOnlyModifiedButtonNode);
            SyncRetainedPropertiesPane(ResolveCurrentSelectedDto());
            RequestPanelFrame();
        });
        arena.AppendChild(filterRow, PropertyOnlyModifiedButtonNode);

        // 2. Component @param & Signal Group (pooled, zero-destroy!)
        _componentGroupContainer = CreateScopedNode(arena, ElementTag.Div, "DevToolsCompPropsCard", ClassCard);
        SetDisplayVisible(arena, _componentGroupContainer, false);
        arena.AppendChild(_propertiesWorkspaceCol, _componentGroupContainer);

        _componentGroupTitleNode = CreateScopedNode(arena, ElementTag.Text, "DevToolsCompPropsTitle", ClassCardTitle);
        arena.SetText(_componentGroupTitleNode, "Component (@param & Signal)");
        arena.AppendChild(_componentGroupContainer, _componentGroupTitleNode);

        _componentRowsHost = CreateScopedNode(arena, ElementTag.Div, "DevToolsCompRowsHost");
        StyleResolver.SetInlineStyle(arena, _componentRowsHost, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .Gap(3f)
            .Declaration);
        arena.AppendChild(_componentGroupContainer, _componentRowsHost);

        // 3. Pinned Properties Group (pre-built for all catalog properties and toggled via Display so pinning never destroys nodes!)
        _pinnedGroupContainer = CreateScopedNode(arena, ElementTag.Div, "DevToolsPinnedPropsCard", ClassCard);
        arena.AppendChild(_propertiesWorkspaceCol, _pinnedGroupContainer);
        AddTextLine(arena, _pinnedGroupContainer, ClassCardTitle, "Pinned");

        _pinnedRowsHost = CreateScopedNode(arena, ElementTag.Div, "DevToolsPinnedRowsHost");
        StyleResolver.SetInlineStyle(arena, _pinnedRowsHost, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .Gap(3f)
            .Declaration);
        arena.AppendChild(_pinnedGroupContainer, _pinnedRowsHost);

        for (var i = 0; i < DevToolsCssCatalog.Properties.Length; i++)
        {
            var spec = DevToolsCssCatalog.Properties[i];
            var pinRow = CreateRetainedCssPropertyRow(arena, _pinnedRowsHost, spec, isPinnedClone: true);
            _pinnedPropertyRows.Add(pinRow);
        }

        // 4. Categorized CSS & Layout Properties Card
        _catalogRowsHost = CreateScopedNode(arena, ElementTag.Div, "DevToolsCatalogPropsCard", ClassCard);
        arena.AppendChild(_propertiesWorkspaceCol, _catalogRowsHost);

        DevToolsPropertyGroupKind? lastGroup = null;
        for (var i = 0; i < DevToolsCssCatalog.Properties.Length; i++)
        {
            var spec = DevToolsCssCatalog.Properties[i];
            var hdrNode = NodeId.None;
            if (lastGroup != spec.Group)
            {
                lastGroup = spec.Group;
                hdrNode = CreateScopedNode(arena, ElementTag.Text, $"PropGrp_{spec.Group}", ClassCardTitle);
                StyleResolver.SetInlineStyle(arena, hdrNode, new StyleDeclaration { Margin = new EdgeInsets(i == 0 ? 0f : 4f, 0f, 1f, 0f) });
                arena.SetText(hdrNode, DevToolsCssCatalog.GetGroupTitle(spec.Group));
                arena.AppendChild(_catalogRowsHost, hdrNode);
            }

            var row = CreateRetainedCssPropertyRow(arena, _catalogRowsHost, spec, isPinnedClone: false);
            row.GroupHeaderNode = hdrNode;
            _catalogPropertyRows.Add(row);
        }

        RebuildPropertiesTabFocusChain();
    }

    private void RebuildPropertiesTabFocusChain()
    {
        _propertiesTabOrder.Clear();
        for (var i = 0; i < _componentPropertyRows.Count; i++)
        {
            var r = _componentPropertyRows[i];
            if (r.IsVisible && IsInputKindForComponent(r.EditorKind))
            {
                _propertiesTabOrder.Add(r.Input);
            }
        }
        for (var i = 0; i < _pinnedPropertyRows.Count; i++)
        {
            if (_pinnedPropertyRows[i].IsVisible && _pinnedPropertyRows[i].InlineInput is { } inp) _propertiesTabOrder.Add(inp);
        }
        for (var i = 0; i < _catalogPropertyRows.Count; i++)
        {
            if (_catalogPropertyRows[i].IsVisible && _catalogPropertyRows[i].InlineInput is { } inp) _propertiesTabOrder.Add(inp);
        }
    }

    private static bool IsInputKindForComponent(string kind)
        => !string.Equals(kind, "ReadOnly", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(kind, "Bool", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(kind, "Enum", StringComparison.OrdinalIgnoreCase);

    private void NavigatePropertyTabFocus(DevToolsInlineInput current, bool reverse)
    {
        RebuildPropertiesTabFocusChain();
        if (_propertiesTabOrder.Count <= 1) return;
        var idx = _propertiesTabOrder.IndexOf(current);
        if (idx < 0) return;
        var nextIdx = (idx + (reverse ? -1 : 1) + _propertiesTabOrder.Count) % _propertiesTabOrder.Count;
        _propertiesTabOrder[nextIdx].FocusProgrammatically(selectAll: true);
    }

    private RetainedPropertyRow CreateRetainedCssPropertyRow(
        NodeArena arena,
        NodeId host,
        DevToolsCssPropertySpec spec,
        bool isPinnedClone)
    {
        var prefix = isPinnedClone ? "PinProp" : "CatProp";
        var rowNode = CreateScopedNode(arena, ElementTag.Div, $"{prefix}_{spec.CanonicalName}", ClassDeclRow);
        StyleResolver.SetInlineStyle(arena, rowNode, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow()
            .Gap(4f)
            .Padding(2f, 3f)
            .Background(new ColorRgba(16, 21, 30, 255))
            .BorderRadius(3f)
            .AlignCenter()
            .Declaration);
        arena.AppendChild(host, rowNode);

        var railNode = CreateScopedNode(arena, ElementTag.Div, $"{prefix}Rail_{spec.CanonicalName}");
        SetNoShrink(arena, railNode);
        StyleResolver.SetInlineStyle(arena, railNode, new InlineStyleBuilder(new StyleDeclaration())
            .Width(2f)
            .Height(16f)
            .Background(new ColorRgba(0, 0, 0, 0))
            .BorderRadius(1f)
            .Declaration);
        arena.AppendChild(rowNode, railNode);

        var nameNode = CreateScopedNode(arena, ElementTag.Text, $"{prefix}Name_{spec.CanonicalName}", ClassPropKey);
        SetNoShrink(arena, nameNode);
        StyleResolver.SetInlineStyle(arena, nameNode, new StyleDeclaration { Width = 92f });
        arena.SetText(nameNode, Truncate(spec.DisplayName, 15));
        arena.AppendChild(rowNode, nameNode);

        var badgeBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}Src_{spec.CanonicalName}", ClassMiniBtn);
        SetNoShrink(arena, badgeBtn);
        StyleResolver.SetInlineStyle(arena, badgeBtn, new InlineStyleBuilder(new StyleDeclaration())
            .Height(16f)
            .Padding(0f, 4f)
            .FontSize(9f)
            .BorderRadius(3f)
            .Declaration);
        arena.SetText(badgeBtn, "Default");
        arena.AppendChild(rowNode, badgeBtn);

        var slot = new RetainedPropertyRow
        {
            Spec = spec,
            GroupHeaderNode = NodeId.None,
            RowNode = rowNode,
            ModifiedRailNode = railNode,
            NameLabelNode = nameNode,
            SourceBadgeButton = badgeBtn,
            RevertButton = NodeId.None,
            PinButton = NodeId.None
        };

        arena.BindEvent(badgeBtn, EventKind.Click, () =>
        {
            if (slot.CurrentWinningRule is { } rule)
            {
                if (!string.IsNullOrEmpty(rule.SourceFile) && TryOpenSourceLocation(rule.SourceFile, rule.SourceLine))
                {
                    return;
                }
                _activeRuleEditTarget = new RuleEditTarget(rule.ScopeId, rule.SheetIndex, rule.RuleIndex, rule.Selector);
                SelectElementsSubTab(DevToolsElementsSubTab.Styles);
                SetStatus($"Jumped to winning rule '{rule.Selector}'.");
            }
            else
            {
                SelectElementsSubTab(DevToolsElementsSubTab.Styles);
            }
        });

        switch (spec.ControlKind)
        {
            case DevToolsCssControlKind.Segmented when spec.Options is { Length: > 0 } opts:
            {
                var segWrap = CreateScopedNode(arena, ElementTag.Div, $"{prefix}Seg_{spec.CanonicalName}", ClassRow);
                StyleResolver.SetInlineStyle(arena, segWrap, new InlineStyleBuilder(new StyleDeclaration())
                    .FlexRow()
                    .FlexGrow(1f)
                    .Gap(2f)
                    .Declaration);
                arena.AppendChild(rowNode, segWrap);

                var pairs = new (string Value, NodeId Button)[opts.Length];
                for (var o = 0; o < opts.Length; o++)
                {
                    var optVal = opts[o];
                    var shortLbl = spec.ShortOptionLabels is not null && o < spec.ShortOptionLabels.Length
                        ? spec.ShortOptionLabels[o]
                        : optVal;
                    var sBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}SegOpt_{spec.CanonicalName}_{o}", ClassMiniBtn);
                    StyleResolver.SetInlineStyle(arena, sBtn, new StyleDeclaration { FlexGrow = 1f, Height = 19f, FontSize = 9.5f });
                    arena.SetText(sBtn, shortLbl);
                    arena.AddEventListener(sBtn, EventKind.PointerEnter, evt =>
                    {
                        _ = evt;
                        PreviewCssPropertyForSelected(spec.CanonicalName, optVal);
                        RequestPanelFrame();
                    });
                    arena.AddEventListener(sBtn, EventKind.PointerLeave, _ =>
                    {
                        _agent.CancelActivePreview();
                        RequestPanelFrame();
                    });
                    arena.BindEvent(sBtn, EventKind.Click, () => ApplyCssPropertyForSelected(spec.CanonicalName, optVal));
                    arena.AppendChild(segWrap, sBtn);
                    pairs[o] = (optVal, sBtn);
                }
                slot.SegmentedButtons = pairs;
                break;
            }

            case DevToolsCssControlKind.Dropdown when spec.Options is { Length: > 0 } ddOpts:
            {
                var ddBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}Dd_{spec.CanonicalName}", ClassMiniBtn);
                StyleResolver.SetInlineStyle(arena, ddBtn, new InlineStyleBuilder(new StyleDeclaration())
                    .FlexGrow(1f)
                    .Height(20f)
                    .Padding(1f, 6f)
                    .Background(InputBg)
                    .Declaration);
                arena.SetText(ddBtn, ddOpts[0] + " ▾");
                arena.BindEvent(ddBtn, EventKind.Click, () =>
                {
                    OpenDropdownPopup(
                        $"{prefix}:{spec.CanonicalName}",
                        spec.DisplayName,
                        ddOpts,
                        slot.CurrentDisplayValue,
                        picked => ApplyCssPropertyForSelected(spec.CanonicalName, picked),
                        hovered => PreviewCssPropertyForSelected(spec.CanonicalName, hovered));
                });
                arena.AppendChild(rowNode, ddBtn);
                slot.DropdownButton = ddBtn;
                break;
            }

            case DevToolsCssControlKind.Color:
            {
                var swBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}ColorSw_{spec.CanonicalName}");
                SetNoShrink(arena, swBtn);
                StyleResolver.SetInlineStyle(arena, swBtn, new InlineStyleBuilder(new StyleDeclaration())
                    .Width(18f)
                    .Height(18f)
                    .BorderRadius(3f)
                    .Border(1f, new ColorRgba(255, 255, 255, 110))
                    .Background(AccentBlue)
                    .Declaration);
                arena.BindEvent(swBtn, EventKind.Click, () =>
                {
                    CloseDropdownPopup(cancelPreview: true);
                    _colorPickerPopup?.Open(
                        spec.DisplayName,
                        slot.CurrentDisplayValue,
                        LastSnapshot?.Theme,
                        pickedColor => ApplyCssPropertyForSelected(spec.CanonicalName, pickedColor),
                        previewColor => PreviewCssPropertyForSelected(spec.CanonicalName, previewColor),
                        () => { _agent.CancelActivePreview(); RequestPanelFrame(); });
                });
                arena.AppendChild(rowNode, swBtn);
                slot.ColorSwatchButton = swBtn;

                DevToolsInlineInput? colorInput = null;
                colorInput = CreateRetainedRowInput(
                    arena,
                    rowNode,
                    $"{prefix}In_{spec.CanonicalName}",
                    "#000000",
                    enableNudge: false,
                    onPreview: val => PreviewCssPropertyForSelected(spec.CanonicalName, val),
                    onTryCommit: val => TryCommitCssPropertyForSelected(spec.CanonicalName, val),
                    onNudge: null,
                    onTab: rev => { if (colorInput is not null) NavigatePropertyTabFocus(colorInput, rev); });
                slot.InlineInput = colorInput;
                break;
            }

            default:
            {
                var isNumeric = spec.ControlKind == DevToolsCssControlKind.NumberUnit;
                DevToolsInlineInput? numInput = null;
                numInput = CreateRetainedRowInput(
                    arena,
                    rowNode,
                    $"{prefix}In_{spec.CanonicalName}",
                    spec.DefaultUnit is not null ? "0" + spec.DefaultUnit : string.Empty,
                    enableNudge: isNumeric,
                    onPreview: val => PreviewCssPropertyForSelected(spec.CanonicalName, NormalizeUnitValue(val, spec.DefaultUnit)),
                    onTryCommit: val => TryCommitCssPropertyForSelected(spec.CanonicalName, NormalizeUnitValue(val, spec.DefaultUnit)),
                    onNudge: val => ApplyCssPropertyForSelected(spec.CanonicalName, NormalizeUnitValue(val, spec.DefaultUnit)),
                    onTab: rev => { if (numInput is not null) NavigatePropertyTabFocus(numInput, rev); });

                if (isNumeric)
                {
                    numInput.AttachScrubHandle(arena, nameNode);
                    _scrubLabelNodes.Add(nameNode);
                }
                slot.InlineInput = numInput;

                if (spec.AllowAuto)
                {
                    var autoBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}Auto_{spec.CanonicalName}", ClassMiniBtn);
                    SetNoShrink(arena, autoBtn);
                    StyleResolver.SetInlineStyle(arena, autoBtn, new StyleDeclaration { Height = 18f, Padding = new EdgeInsets(0f, 3f, 0f, 3f), FontSize = 9f });
                    arena.SetText(autoBtn, "auto");
                    arena.BindEvent(autoBtn, EventKind.Click, () => ApplyCssPropertyForSelected(spec.CanonicalName, "auto"));
                    arena.AppendChild(rowNode, autoBtn);
                    slot.AutoPillButton = autoBtn;
                }
                break;
            }
        }

        var revBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}Rev_{spec.CanonicalName}", ClassMiniBtn);
        SetNoShrink(arena, revBtn);
        arena.ToggleClass(revBtn, ClassActionBtnWarn, true);
        StyleResolver.SetInlineStyle(arena, revBtn, new StyleDeclaration { Width = 18f, Height = 18f, Padding = new EdgeInsets(0f, 3f, 0f, 3f) });
        arena.SetText(revBtn, "↺");
        arena.BindEvent(revBtn, EventKind.Click, () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone)
            {
                ExecuteAndReport(new DevToolsCommandDto("removeInlineProperty", NodeId: sel.RawValue, Property: spec.CanonicalName));
            }
        });
        arena.AppendChild(rowNode, revBtn);
        slot.RevertButton = revBtn;

        var pinBtn = CreateScopedNode(arena, ElementTag.Button, $"{prefix}Pin_{spec.CanonicalName}", ClassMiniBtn);
        SetNoShrink(arena, pinBtn);
        StyleResolver.SetInlineStyle(arena, pinBtn, new StyleDeclaration { Width = 18f, Height = 18f, Padding = new EdgeInsets(0f, 3f, 0f, 3f) });
        arena.SetText(pinBtn, _pinnedCssProperties.Contains(spec.CanonicalName) ? "★" : "☆");
        arena.BindEvent(pinBtn, EventKind.Click, () =>
        {
            if (!_pinnedCssProperties.Remove(spec.CanonicalName))
            {
                _pinnedCssProperties.Add(spec.CanonicalName);
            }
            if (_arena is not null)
            {
                SyncRetainedPropertiesPane(ResolveCurrentSelectedDto());
                StyleResolver.ResolveTree(_arena, _propertiesWorkspaceCol);
                _arena.MarkDirty(_propertiesWorkspaceCol, DirtyFlags.Layout | DirtyFlags.Paint);
                RequestPanelFrame();
            }
        });
        arena.AppendChild(rowNode, pinBtn);
        slot.PinButton = pinBtn;

        return slot;
    }

    private DevToolsInlineInput CreateRetainedRowInput(
        NodeArena arena,
        NodeId parent,
        string debugName,
        string placeholder,
        bool enableNudge,
        Func<string, bool> onPreview,
        Func<string, bool> onTryCommit,
        Action<string>? onNudge,
        Action<bool>? onTab)
    {
        var node = CreateScopedNode(arena, ElementTag.Input, debugName, ClassInput);
        StyleResolver.SetInlineStyle(arena, node, new StyleDeclaration { FlexGrow = 1f, Height = 20f });
        arena.AppendChild(parent, node);

        var ctrl = new DevToolsInlineInput(
            PanelPipeline ?? _agent.Pipeline,
            initialValue: string.Empty,
            placeholder: placeholder,
            placeholderClassAtom: ClassInputPlaceholder,
            focusedClassAtom: ClassInputFocused,
            clipboard: Clipboard,
            enableNumericNudge: enableNudge,
            onNudge: onNudge,
            onCancel: () => { _agent.CancelActivePreview(); RequestPanelFrame(); },
            commitOnBlur: true,
            onTabNavigate: onTab,
            onLivePreview: onPreview,
            onTryCommit: onTryCommit,
            invalidClassAtom: ClassInputInvalid);
        ctrl.Attach(arena, node);
        return ctrl;
    }

    private static string NormalizeUnitValue(string rawValue, string? defaultUnit)
    {
        var v = (rawValue ?? string.Empty).Trim();
        if (v.Length == 0 || defaultUnit is null) return v;
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num))
        {
            return v + defaultUnit;
        }
        return v;
    }

    private bool PreviewCssPropertyForSelected(string canonicalProperty, string value)
    {
        var sel = _agent.Overlay.SelectedNode;
        if (sel.IsNone || !_agent.Arena.IsAlive(sel)) return false;
        var ok = _agent.PreviewInlineProperty(sel, canonicalProperty, value);
        if (ok)
        {
            SetStatus($"[Preview] {canonicalProperty}: {(string.IsNullOrWhiteSpace(value) ? "(baseline)" : value)}  (Esc to revert)");
        }
        return ok;
    }

    private bool TryCommitCssPropertyForSelected(string canonicalProperty, string value)
    {
        var sel = _agent.Overlay.SelectedNode;
        if (sel.IsNone || !_agent.Arena.IsAlive(sel)) return false;
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return ExecuteAndReport(new DevToolsCommandDto("removeInlineProperty", NodeId: sel.RawValue, Property: canonicalProperty)).Success;
        }
        return ExecuteAndReport(new DevToolsCommandDto(
            "setInlineStyle",
            NodeId: sel.RawValue,
            Property: canonicalProperty,
            Value: trimmed)).Success;
    }

    private void ApplyCssPropertyForSelected(string canonicalProperty, string value)
        => _ = TryCommitCssPropertyForSelected(canonicalProperty, value);

    private void SyncRetainedPropertiesPane(ElementNodeDto? selectedDto)
    {
        if (_arena is null || _propertiesWorkspaceCol.IsNone || !_arena.IsAlive(_propertiesWorkspaceCol)) return;

        var hasSel = selectedDto is not null;
        SetDisplayVisible(_arena, _propertiesEmptyCard, !hasSel);
        SetDisplayVisible(_arena, _propertiesWorkspaceCol, hasSel);
        if (selectedDto is null) return;

        var q = _propFilterQuery.Trim();
        var totalProps = DevToolsCssCatalog.Properties.Length + (selectedDto.ComponentProperties?.Length ?? 0);
        var visibleCount = 0;

        // 1. Sync pooled Component @param & Signal properties (ZERO DestroySubtree!)
        SyncComponentPropertyRows(_arena, selectedDto, q, ref visibleCount);

        // 2. Sync pre-built Pinned rows (toggled purely via Display!)
        var anyPinnedVisible = false;
        for (var i = 0; i < _pinnedPropertyRows.Count; i++)
        {
            var row = _pinnedPropertyRows[i];
            var isPinned = _pinnedCssProperties.Contains(row.Spec.CanonicalName);
            if (!isPinned)
            {
                row.IsVisible = false;
                SetDisplayVisible(_arena, row.RowNode, false);
                continue;
            }

            var resolved = DevToolsCssCatalog.ResolveProperty(selectedDto, row.Spec);
            var matches = MatchesPropertyFilter(row.Spec, resolved, q, _propShowOnlyModified);
            row.IsVisible = matches;
            SetDisplayVisible(_arena, row.RowNode, matches);
            if (matches)
            {
                anyPinnedVisible = true;
                SyncSingleCssPropertyRow(_arena, row, resolved);
            }
        }
        SetDisplayVisible(_arena, _pinnedGroupContainer, anyPinnedVisible);

        // 3. Sync Categorized rows + group headers
        var currentGroupHeader = NodeId.None;
        var currentGroupHasVisible = false;

        for (var i = 0; i < _catalogPropertyRows.Count; i++)
        {
            var row = _catalogPropertyRows[i];
            if (!row.GroupHeaderNode.IsNone)
            {
                if (!currentGroupHeader.IsNone)
                {
                    SetDisplayVisible(_arena, currentGroupHeader, currentGroupHasVisible);
                }
                currentGroupHeader = row.GroupHeaderNode;
                currentGroupHasVisible = false;
            }

            var resolved = DevToolsCssCatalog.ResolveProperty(selectedDto, row.Spec);
            var matches = MatchesPropertyFilter(row.Spec, resolved, q, _propShowOnlyModified);
            row.IsVisible = matches;
            SetDisplayVisible(_arena, row.RowNode, matches);
            if (matches)
            {
                currentGroupHasVisible = true;
                visibleCount++;
                SyncSingleCssPropertyRow(_arena, row, resolved);
            }
        }
        if (!currentGroupHeader.IsNone)
        {
            SetDisplayVisible(_arena, currentGroupHeader, currentGroupHasVisible);
        }

        if (!_propCountTextNode.IsNone && _arena.IsAlive(_propCountTextNode))
        {
            _arena.SetText(_propCountTextNode, FormattableString.Invariant($"{visibleCount}/{totalProps}"));
        }
    }

    private static bool MatchesPropertyFilter(
        DevToolsCssPropertySpec spec,
        in ResolvedPropertyValueInfo resolved,
        string query,
        bool onlyModified)
    {
        if (onlyModified && !resolved.IsInlineModified) return false;
        if (query.Length == 0) return true;
        return spec.CanonicalName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || spec.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || resolved.DisplayValue.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SyncSingleCssPropertyRow(NodeArena arena, RetainedPropertyRow row, in ResolvedPropertyValueInfo resolved)
    {
        row.CurrentWinningRule = resolved.WinningRule;
        row.CurrentDisplayValue = resolved.DisplayValue;

        StyleResolver.SetInlineStyle(arena, row.ModifiedRailNode, new InlineStyleBuilder(new StyleDeclaration())
            .Width(2f)
            .Height(16f)
            .Background(resolved.IsInlineModified ? AccentBlue : new ColorRgba(0, 0, 0, 0))
            .BorderRadius(1f)
            .Declaration);

        var badgeBg = resolved.SourceKind switch
        {
            DevToolsValueSourceKind.Inline => new ColorRgba(20, 64, 118, 255),
            DevToolsValueSourceKind.ScopedRule => new ColorRgba(46, 30, 84, 255),
            DevToolsValueSourceKind.GlobalRule => new ColorRgba(22, 56, 58, 255),
            _ => new ColorRgba(24, 30, 42, 255)
        };
        var badgeFg = resolved.SourceKind switch
        {
            DevToolsValueSourceKind.Inline => AccentLightBlue,
            DevToolsValueSourceKind.ScopedRule => AccentPurple,
            DevToolsValueSourceKind.GlobalRule => AccentCyan,
            _ => TextDim
        };
        StyleResolver.SetInlineStyle(arena, row.SourceBadgeButton, new InlineStyleBuilder(new StyleDeclaration())
            .Height(16f)
            .Padding(0f, 4f)
            .Background(badgeBg)
            .Border(1f, badgeBg)
            .BorderRadius(3f)
            .Color(badgeFg)
            .FontSize(9f)
            .Declaration);
        arena.SetText(row.SourceBadgeButton, DevToolsCssCatalog.GetSourceBadgeLabel(resolved.SourceKind));

        row.InlineInput?.SyncExternalText(resolved.DisplayValue);

        if (!row.ColorSwatchButton.IsNone && arena.IsAlive(row.ColorSwatchButton))
        {
            var col = ColorRgba.TryParse(resolved.DisplayValue, out var parsed) ? parsed : new ColorRgba(0, 0, 0, 0);
            StyleResolver.SetInlineStyle(arena, row.ColorSwatchButton, new InlineStyleBuilder(new StyleDeclaration())
                .Width(18f)
                .Height(18f)
                .BorderRadius(3f)
                .Border(1f, new ColorRgba(255, 255, 255, 110))
                .Background(col)
                .Declaration);
        }

        if (!row.DropdownButton.IsNone && arena.IsAlive(row.DropdownButton))
        {
            arena.SetText(row.DropdownButton, Truncate(resolved.DisplayValue, 16) + " ▾");
        }

        if (row.SegmentedButtons is { } segs)
        {
            for (var i = 0; i < segs.Length; i++)
            {
                var active = string.Equals(segs[i].Value, resolved.DisplayValue, StringComparison.OrdinalIgnoreCase);
                arena.ToggleClass(segs[i].Button, ClassToolBtnActive, active);
            }
        }

        if (!row.AutoPillButton.IsNone && arena.IsAlive(row.AutoPillButton))
        {
            arena.ToggleClass(row.AutoPillButton, ClassToolBtnActive,
                string.Equals(resolved.DisplayValue, "auto", StringComparison.OrdinalIgnoreCase));
        }

        SetDisplayVisible(arena, row.RevertButton, resolved.SourceKind == DevToolsValueSourceKind.Inline);

        var isPinned = _pinnedCssProperties.Contains(row.Spec.CanonicalName);
        arena.SetText(row.PinButton, isPinned ? "★" : "☆");
        arena.ToggleClass(row.PinButton, ClassToolBtnActive, isPinned);
    }

    private void SyncComponentPropertyRows(NodeArena arena, ElementNodeDto selectedDto, string query, ref int visibleCount)
    {
        var compProps = selectedDto.ComponentProperties;
        if (compProps is null || compProps.Length == 0)
        {
            for (var i = 0; i < _componentPropertyRows.Count; i++)
            {
                _componentPropertyRows[i].IsVisible = false;
                SetDisplayVisible(arena, _componentPropertyRows[i].RowNode, false);
            }
            SetDisplayVisible(arena, _componentGroupContainer, false);
            return;
        }

        var compTitle = !string.IsNullOrEmpty(selectedDto.ComponentName)
            ? $"<{selectedDto.ComponentName}> Properties ({compProps.Length})"
            : $"Component Properties ({compProps.Length})";
        arena.SetText(_componentGroupTitleNode, compTitle);

        while (_componentPropertyRows.Count < compProps.Length)
        {
            _componentPropertyRows.Add(CreatePooledComponentPropRow(arena, _componentRowsHost, _componentPropertyRows.Count));
        }

        var anyVisible = false;
        for (var i = 0; i < _componentPropertyRows.Count; i++)
        {
            var slot = _componentPropertyRows[i];
            if (i >= compProps.Length)
            {
                slot.IsVisible = false;
                SetDisplayVisible(arena, slot.RowNode, false);
                continue;
            }

            var cp = compProps[i];
            var matches = (!_propShowOnlyModified || cp.IsModified)
                && (query.Length == 0
                    || cp.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || cp.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || cp.TypeName.Contains(query, StringComparison.OrdinalIgnoreCase));

            slot.PropertyName = cp.Name;
            slot.EditorKind = cp.IsReadOnly ? "ReadOnly" : cp.EditorKind;
            slot.CurrentValue = cp.Value;
            slot.EnumOptions = cp.EnumOptions;
            slot.IsVisible = matches;

            SetDisplayVisible(arena, slot.RowNode, matches);
            if (!matches) continue;

            anyVisible = true;
            visibleCount++;

            StyleResolver.SetInlineStyle(arena, slot.ModifiedRailNode, new InlineStyleBuilder(new StyleDeclaration())
                .Width(2f).Height(16f)
                .Background(cp.IsModified ? AccentCyan : new ColorRgba(0, 0, 0, 0))
                .BorderRadius(1f).Declaration);

            arena.SetText(slot.NameLabelNode, Truncate(cp.Name, 16));
            arena.SetText(slot.BadgeNode, cp.Category);

            var isRo = cp.IsReadOnly || string.Equals(cp.EditorKind, "ReadOnly", StringComparison.OrdinalIgnoreCase);
            var isBool = !isRo && string.Equals(cp.EditorKind, "Bool", StringComparison.OrdinalIgnoreCase);
            var isEnum = !isRo && string.Equals(cp.EditorKind, "Enum", StringComparison.OrdinalIgnoreCase);
            var isColor = !isRo && string.Equals(cp.EditorKind, "Color", StringComparison.OrdinalIgnoreCase);
            var showInput = !isRo && !isBool && !isEnum;

            SetDisplayVisible(arena, slot.ReadOnlyTextNode, isRo);
            SetDisplayVisible(arena, slot.BoolButton, isBool);
            SetDisplayVisible(arena, slot.DropdownButton, isEnum);
            SetDisplayVisible(arena, slot.ColorSwatchButton, isColor);
            SetDisplayVisible(arena, slot.Input.Node, showInput);

            if (isRo)
            {
                arena.SetText(slot.ReadOnlyTextNode, Truncate(cp.Value, 26));
            }
            else if (isBool)
            {
                var isTrue = string.Equals(cp.Value, "true", StringComparison.OrdinalIgnoreCase);
                arena.ToggleClass(slot.BoolButton, ClassToolBtnActive, isTrue);
                arena.SetText(slot.BoolButton, isTrue ? "✓ True" : "False");
            }
            else if (isEnum)
            {
                arena.SetText(slot.DropdownButton, Truncate(cp.Value, 16) + " ▾");
            }
            else
            {
                if (isColor)
                {
                    var col = ColorRgba.TryParse(cp.Value, out var c) ? c : AccentBlue;
                    StyleResolver.SetInlineStyle(arena, slot.ColorSwatchButton, new InlineStyleBuilder(new StyleDeclaration())
                        .Width(18f).Height(18f).BorderRadius(3f)
                        .Border(1f, new ColorRgba(255, 255, 255, 110))
                        .Background(col).Declaration);
                }
                slot.Input.SyncExternalText(cp.Value);
            }
        }

        SetDisplayVisible(arena, _componentGroupContainer, anyVisible);
    }

    private RetainedComponentPropRow CreatePooledComponentPropRow(NodeArena arena, NodeId host, int index)
    {
        var rowNode = CreateScopedNode(arena, ElementTag.Div, $"CompPropPoolRow_{index}", ClassDeclRow);
        StyleResolver.SetInlineStyle(arena, rowNode, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().Gap(4f).Padding(2f, 3f).Background(new ColorRgba(15, 22, 34, 255)).BorderRadius(3f).AlignCenter().Declaration);
        arena.AppendChild(host, rowNode);

        var rail = CreateScopedNode(arena, ElementTag.Div, $"CompPropRail_{index}");
        SetNoShrink(arena, rail);
        StyleResolver.SetInlineStyle(arena, rail, new StyleDeclaration { Width = 2f, Height = 16f });
        arena.AppendChild(rowNode, rail);

        var nameLbl = CreateScopedNode(arena, ElementTag.Text, $"CompPropName_{index}", ClassPropKey);
        SetNoShrink(arena, nameLbl);
        StyleResolver.SetInlineStyle(arena, nameLbl, new StyleDeclaration { Width = 92f });
        arena.AppendChild(rowNode, nameLbl);

        var badge = CreateScopedNode(arena, ElementTag.Text, $"CompPropBadge_{index}", ClassMutedText);
        SetNoShrink(arena, badge);
        StyleResolver.SetInlineStyle(arena, badge, new InlineStyleBuilder(new StyleDeclaration())
            .Padding(1f, 4f).Background(new ColorRgba(17, 62, 66, 255)).BorderRadius(3f)
            .Color(AccentCyan).FontSize(9f).Declaration);
        arena.AppendChild(rowNode, badge);

        var editorHost = CreateScopedNode(arena, ElementTag.Div, $"CompPropEd_{index}", ClassRow);
        StyleResolver.SetInlineStyle(arena, editorHost, new StyleDeclaration { FlexGrow = 1f });
        arena.AppendChild(rowNode, editorHost);

        var roText = CreateScopedNode(arena, ElementTag.Text, $"CompPropRo_{index}", ClassMutedText);
        arena.AppendChild(editorHost, roText);

        var boolBtn = CreateScopedNode(arena, ElementTag.Button, $"CompPropBool_{index}", ClassMiniBtn);
        StyleResolver.SetInlineStyle(arena, boolBtn, new StyleDeclaration { FlexGrow = 1f, Height = 20f });
        arena.AppendChild(editorHost, boolBtn);

        var ddBtn = CreateScopedNode(arena, ElementTag.Button, $"CompPropEnum_{index}", ClassMiniBtn);
        StyleResolver.SetInlineStyle(arena, ddBtn, new StyleDeclaration { FlexGrow = 1f, Height = 20f, Background = InputBg });
        arena.AppendChild(editorHost, ddBtn);

        var colSwBtn = CreateScopedNode(arena, ElementTag.Button, $"CompPropColSw_{index}");
        SetNoShrink(arena, colSwBtn);
        StyleResolver.SetInlineStyle(arena, colSwBtn, new StyleDeclaration { Width = 18f, Height = 18f, BorderRadius = 3f });
        arena.AppendChild(editorHost, colSwBtn);

        RetainedComponentPropRow? slotRef = null;

        bool PreviewCompVal(string nextVal)
        {
            var sel = _agent.Overlay.SelectedNode;
            if (sel.IsNone || slotRef is null || slotRef.PropertyName.Length == 0) return false;
            var ok = _agent.PreviewComponentProperty(sel, slotRef.PropertyName, nextVal);
            if (ok) SetStatus($"[Preview] {slotRef.PropertyName} = {nextVal}  (Esc to revert)");
            return ok;
        }

        bool TryCommitCompVal(string nextVal)
        {
            var sel = _agent.Overlay.SelectedNode;
            if (sel.IsNone || slotRef is null || slotRef.PropertyName.Length == 0) return false;
            return ExecuteAndReport(new DevToolsCommandDto(
                "setComponentProperty",
                NodeId: sel.RawValue,
                Property: slotRef.PropertyName,
                Value: nextVal)).Success;
        }

        var compInput = CreateRetainedRowInput(
            arena,
            editorHost,
            $"CompPropIn_{index}",
            "value",
            enableNudge: true,
            onPreview: PreviewCompVal,
            onTryCommit: TryCommitCompVal,
            onNudge: v => _ = TryCommitCompVal(v),
            onTab: rev => { if (slotRef is not null) NavigatePropertyTabFocus(slotRef.Input, rev); });

        var slot = new RetainedComponentPropRow
        {
            RowNode = rowNode,
            ModifiedRailNode = rail,
            NameLabelNode = nameLbl,
            BadgeNode = badge,
            ReadOnlyTextNode = roText,
            BoolButton = boolBtn,
            DropdownButton = ddBtn,
            ColorSwatchButton = colSwBtn,
            Input = compInput
        };
        slotRef = slot;

        arena.BindEvent(boolBtn, EventKind.Click, () =>
        {
            var curTrue = string.Equals(slot.CurrentValue, "true", StringComparison.OrdinalIgnoreCase);
            _ = TryCommitCompVal(curTrue ? "false" : "true");
        });

        arena.BindEvent(ddBtn, EventKind.Click, () =>
        {
            var opts = slot.EnumOptions ?? [];
            if (opts.Length > 0)
            {
                OpenDropdownPopup(
                    $"comp:{slot.PropertyName}",
                    slot.PropertyName,
                    opts,
                    slot.CurrentValue,
                    picked => _ = TryCommitCompVal(picked),
                    hovered => PreviewCompVal(hovered));
            }
        });

        arena.BindEvent(colSwBtn, EventKind.Click, () =>
        {
            _colorPickerPopup?.Open(
                slot.PropertyName,
                slot.CurrentValue,
                LastSnapshot?.Theme,
                picked => _ = TryCommitCompVal(picked),
                preview => PreviewCompVal(preview),
                () => { _agent.CancelActivePreview(); RequestPanelFrame(); });
        });

        return slot;
    }

    // ─── Retained 4-Edge Inline Box Model (Layout / Computed Sub-Tab) ───────────────────

    private void BuildRetainedComputedPane(NodeArena arena, NodeId paneHost)
    {
        _computedEmptyCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsComputedEmpty", ClassCard);
        arena.AppendChild(paneHost, _computedEmptyCard);
        AddTextLine(arena, _computedEmptyCard, ClassMutedText, "Select an element to edit its 4-edge Box Model and Flex alignment.");

        _computedWorkspaceCol = CreateScopedNode(arena, ElementTag.Div, "DevToolsComputedCol");
        StyleResolver.SetInlineStyle(arena, _computedWorkspaceCol, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(5f).Declaration);
        arena.AppendChild(paneHost, _computedWorkspaceCol);

        var boxCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsBoxCard", ClassCard);
        arena.AppendChild(_computedWorkspaceCol, boxCard);
        AddTextLine(arena, boxCard, ClassCardTitle, "Interactive 4-Edge Box Model (live preview as you type or ↑/↓)");

        _ = BuildThicknessRing(
            arena, boxCard, "BoxMarginRing", "margin",
            new ColorRgba(246, 178, 107, 34), new ColorRgba(246, 178, 107, 215), new ColorRgba(246, 178, 107, 255),
            "margin-top", "margin-right", "margin-bottom", "margin-left",
            out _bmMarginTop, out _bmMarginRight, out _bmMarginBottom, out _bmMarginLeft,
            out var marginInnerSlot);

        _ = BuildThicknessRing(
            arena, marginInnerSlot, "BoxBorderRing", "border",
            new ColorRgba(255, 229, 153, 30), new ColorRgba(255, 229, 153, 210), new ColorRgba(255, 229, 153, 255),
            "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
            out _bmBorderTop, out _bmBorderRight, out _bmBorderBottom, out _bmBorderLeft,
            out var borderInnerSlot);

        _ = BuildThicknessRing(
            arena, borderInnerSlot, "BoxPaddingRing", "padding",
            new ColorRgba(147, 196, 125, 34), new ColorRgba(147, 196, 125, 215), new ColorRgba(147, 196, 125, 255),
            "padding-top", "padding-right", "padding-bottom", "padding-left",
            out _bmPaddingTop, out _bmPaddingRight, out _bmPaddingBottom, out _bmPaddingLeft,
            out var paddingInnerSlot);

        var contentBox = CreateScopedNode(arena, ElementTag.Div, "BoxContentCenter");
        StyleResolver.SetInlineStyle(arena, contentBox, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow()
            .JustifyCenter()
            .AlignCenter()
            .Padding(4f, 6f)
            .Gap(3f)
            .Background(new ColorRgba(64, 150, 255, 52))
            .Border(1f, AccentBlue)
            .BorderRadius(4f)
            .Declaration);
        arena.AppendChild(paddingInnerSlot, contentBox);

        _bmContentWidth = CreateBoxEdgeInput(arena, contentBox, "BoxWidthIn", "width", widthPx: 46f);
        AddTextLine(arena, contentBox, ClassMetaText, "×");
        _bmContentHeight = CreateBoxEdgeInput(arena, contentBox, "BoxHeightIn", "height", widthPx: 46f);

        var alignCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsAlignCard", ClassCard);
        arena.AppendChild(_computedWorkspaceCol, alignCard);
        AddTextLine(arena, alignCard, ClassCardTitle, "Flex Direction & Alignment (hover to preview)");

        _layoutDirButtons = AddAlignmentSegmentedRow(arena, alignCard, "Direction", "flex-direction",
            [("row", "Row"), ("column", "Column"), ("row-reverse", "Row-R"), ("column-reverse", "Col-R")]);
        _layoutJustifyButtons = AddAlignmentSegmentedRow(arena, alignCard, "Justify", "justify-content",
            [("flex-start", "Start"), ("center", "Center"), ("flex-end", "End"), ("space-between", "Between")]);
        _layoutAlignButtons = AddAlignmentSegmentedRow(arena, alignCard, "Align", "align-items",
            [("stretch", "Stretch"), ("flex-start", "Start"), ("center", "Center"), ("flex-end", "End")]);

        var metricsCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsComputedMetrics", ClassCard);
        arena.AppendChild(_computedWorkspaceCol, metricsCard);
        AddTextLine(arena, metricsCard, ClassCardTitle, "Computed Metrics");

        _computedSummaryBounds = AddRetainedMetricRow(arena, metricsCard, "Bounds");
        _computedSummaryPos = AddRetainedMetricRow(arena, metricsCard, "Display / Pos");
        _computedSummaryOverflow = AddRetainedMetricRow(arena, metricsCard, "Overflow");
        _computedSummaryFont = AddRetainedMetricRow(arena, metricsCard, "Typography");
        _computedSummaryTransform = AddRetainedMetricRow(arena, metricsCard, "Transform");
    }

    private NodeId BuildThicknessRing(
        NodeArena arena,
        NodeId parent,
        string debugName,
        string label,
        ColorRgba bg,
        ColorRgba border,
        ColorRgba labelColor,
        string topProp,
        string rightProp,
        string bottomProp,
        string leftProp,
        out DevToolsInlineInput topIn,
        out DevToolsInlineInput rightIn,
        out DevToolsInlineInput bottomIn,
        out DevToolsInlineInput leftIn,
        out NodeId centerSlot)
    {
        var ring = CreateScopedNode(arena, ElementTag.Div, debugName);
        StyleResolver.SetInlineStyle(arena, ring, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn()
            .Padding(3f, 4f)
            .Gap(2f)
            .Background(bg)
            .Border(1f, border)
            .BorderRadius(4f)
            .Declaration);
        arena.AppendChild(parent, ring);

        var topRow = CreateScopedNode(arena, ElementTag.Div, debugName + "_Top", ClassRow);
        var topRowDecl = new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().AlignCenter().Declaration;
        topRowDecl.JustifyContent = (byte)JustifyContent.SpaceBetween;
        StyleResolver.SetInlineStyle(arena, topRow, topRowDecl);
        arena.AppendChild(ring, topRow);

        var hdrLbl = CreateScopedNode(arena, ElementTag.Text, debugName + "_Lbl");
        StyleResolver.SetInlineStyle(arena, hdrLbl, new InlineStyleBuilder(new StyleDeclaration())
            .Width(42f).FontSize(9.5f).Color(labelColor).Declaration);
        arena.SetText(hdrLbl, label);
        arena.AppendChild(topRow, hdrLbl);

        topIn = CreateBoxEdgeInput(arena, topRow, debugName + "_T", topProp, widthPx: 38f);

        var spacer = CreateScopedNode(arena, ElementTag.Div, debugName + "_Sp");
        StyleResolver.SetInlineStyle(arena, spacer, new StyleDeclaration { Width = 42f, Height = 1f });
        arena.AppendChild(topRow, spacer);

        var midRow = CreateScopedNode(arena, ElementTag.Div, debugName + "_Mid", ClassRow);
        StyleResolver.SetInlineStyle(arena, midRow, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().Gap(3f).AlignCenter().Declaration);
        arena.AppendChild(ring, midRow);

        leftIn = CreateBoxEdgeInput(arena, midRow, debugName + "_L", leftProp, widthPx: 34f);

        centerSlot = CreateScopedNode(arena, ElementTag.Div, debugName + "_Center");
        StyleResolver.SetInlineStyle(arena, centerSlot, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().FlexGrow(1f).Declaration);
        arena.AppendChild(midRow, centerSlot);

        rightIn = CreateBoxEdgeInput(arena, midRow, debugName + "_R", rightProp, widthPx: 34f);

        var botRow = CreateScopedNode(arena, ElementTag.Div, debugName + "_Bot", ClassRow);
        StyleResolver.SetInlineStyle(arena, botRow, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().JustifyCenter().AlignCenter().Declaration);
        arena.AppendChild(ring, botRow);

        bottomIn = CreateBoxEdgeInput(arena, botRow, debugName + "_B", bottomProp, widthPx: 38f);
        return ring;
    }

    private DevToolsInlineInput CreateBoxEdgeInput(NodeArena arena, NodeId parent, string name, string cssProp, float widthPx)
    {
        var node = CreateScopedNode(arena, ElementTag.Input, name, ClassInput);
        SetNoShrink(arena, node);
        StyleResolver.SetInlineStyle(arena, node, new InlineStyleBuilder(new StyleDeclaration())
            .Width(widthPx)
            .Height(17f)
            .Padding(1f, 3f)
            .Background(new ColorRgba(11, 15, 22, 215))
            .Border(1f, new ColorRgba(68, 82, 108, 180))
            .BorderRadius(3f)
            .FontSize(9.5f)
            .Declaration);
        arena.AppendChild(parent, node);

        bool PreviewEdge(string raw) => PreviewCssPropertyForSelected(cssProp, NormalizeUnitValue(raw, "px"));
        bool CommitEdge(string raw) => TryCommitCssPropertyForSelected(cssProp, NormalizeUnitValue(raw, "px"));

        var ctrl = new DevToolsInlineInput(
            PanelPipeline ?? _agent.Pipeline,
            initialValue: "0",
            placeholder: "0",
            placeholderClassAtom: ClassInputPlaceholder,
            focusedClassAtom: ClassInputFocused,
            clipboard: Clipboard,
            enableNumericNudge: true,
            onNudge: v => _ = CommitEdge(v),
            onCancel: () => { _agent.CancelActivePreview(); RequestPanelFrame(); },
            commitOnBlur: true,
            onLivePreview: PreviewEdge,
            onTryCommit: CommitEdge,
            invalidClassAtom: ClassInputInvalid);
        ctrl.Attach(arena, node);
        return ctrl;
    }

    private (string Value, NodeId Button)[] AddAlignmentSegmentedRow(
        NodeArena arena,
        NodeId card,
        string label,
        string cssProperty,
        (string Value, string Label)[] options)
    {
        var row = CreateScopedNode(arena, ElementTag.Div, $"AlignRow_{cssProperty}", ClassRow);
        arena.AppendChild(card, row);

        var lbl = CreateScopedNode(arena, ElementTag.Text, $"AlignLbl_{cssProperty}", ClassMutedText);
        SetNoShrink(arena, lbl);
        StyleResolver.SetInlineStyle(arena, lbl, new StyleDeclaration { Width = 64f });
        arena.SetText(lbl, label);
        arena.AppendChild(row, lbl);

        var arr = new (string Value, NodeId Button)[options.Length];
        for (var i = 0; i < options.Length; i++)
        {
            var (optVal, optLbl) = options[i];
            var btn = CreateScopedNode(arena, ElementTag.Button, $"AlignBtn_{cssProperty}_{i}", ClassMiniBtn);
            StyleResolver.SetInlineStyle(arena, btn, new StyleDeclaration { FlexGrow = 1f, Height = 19f, FontSize = 9.5f });
            arena.SetText(btn, optLbl);
            arena.AddEventListener(btn, EventKind.PointerEnter, evt =>
            {
                _ = evt;
                PreviewCssPropertyForSelected(cssProperty, optVal);
                RequestPanelFrame();
            });
            arena.AddEventListener(btn, EventKind.PointerLeave, _ =>
            {
                _agent.CancelActivePreview();
                RequestPanelFrame();
            });
            arena.BindEvent(btn, EventKind.Click, () => ApplyCssPropertyForSelected(cssProperty, optVal));
            arena.AppendChild(row, btn);
            arr[i] = (optVal, btn);
        }
        return arr;
    }

    private static NodeId AddRetainedMetricRow(NodeArena arena, NodeId card, string key)
    {
        var row = CreateScopedNode(arena, ElementTag.Div, $"MetricRow_{key}", ClassRow);
        arena.AppendChild(card, row);
        var kNode = CreateScopedNode(arena, ElementTag.Text, "MetricK", ClassMutedText);
        SetNoShrink(arena, kNode);
        StyleResolver.SetInlineStyle(arena, kNode, new StyleDeclaration { Width = 84f });
        arena.SetText(kNode, key);
        arena.AppendChild(row, kNode);

        var vNode = CreateScopedNode(arena, ElementTag.Text, "MetricV", ClassMetaText);
        StyleResolver.SetInlineStyle(arena, vNode, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(vNode, "-");
        arena.AppendChild(row, vNode);
        return vNode;
    }

    private void SyncRetainedComputedPane(ElementNodeDto? selectedDto)
    {
        if (_arena is null || _computedWorkspaceCol.IsNone || !_arena.IsAlive(_computedWorkspaceCol)) return;

        var hasSel = selectedDto is not null;
        SetDisplayVisible(_arena, _computedEmptyCard, !hasSel);
        SetDisplayVisible(_arena, _computedWorkspaceCol, hasSel);
        if (selectedDto is null) return;

        var bm = selectedDto.BoxModel;
        var cs = selectedDto.ComputedStyle;

        _bmMarginTop?.SyncExternalText(FormatBoxNum(bm.Margin.Top));
        _bmMarginRight?.SyncExternalText(FormatBoxNum(bm.Margin.Right));
        _bmMarginBottom?.SyncExternalText(FormatBoxNum(bm.Margin.Bottom));
        _bmMarginLeft?.SyncExternalText(FormatBoxNum(bm.Margin.Left));

        _bmBorderTop?.SyncExternalText(FormatBoxNum(bm.Border.Top));
        _bmBorderRight?.SyncExternalText(FormatBoxNum(bm.Border.Right));
        _bmBorderBottom?.SyncExternalText(FormatBoxNum(bm.Border.Bottom));
        _bmBorderLeft?.SyncExternalText(FormatBoxNum(bm.Border.Left));

        _bmPaddingTop?.SyncExternalText(FormatBoxNum(bm.Padding.Top));
        _bmPaddingRight?.SyncExternalText(FormatBoxNum(bm.Padding.Right));
        _bmPaddingBottom?.SyncExternalText(FormatBoxNum(bm.Padding.Bottom));
        _bmPaddingLeft?.SyncExternalText(FormatBoxNum(bm.Padding.Left));

        _bmContentWidth?.SyncExternalText(FormatBoxNum(bm.BorderBox.Width));
        _bmContentHeight?.SyncExternalText(FormatBoxNum(bm.BorderBox.Height));

        SyncSegmentedActive(_arena, _layoutDirButtons, cs.FlexDirection);
        SyncSegmentedActive(_arena, _layoutJustifyButtons, cs.JustifyContent);
        SyncSegmentedActive(_arena, _layoutAlignButtons, cs.AlignItems);

        _arena.SetText(_computedSummaryBounds,
            FormattableString.Invariant($"({bm.BorderBox.X:0.#}, {bm.BorderBox.Y:0.#})  {bm.BorderBox.Width:0.#} × {bm.BorderBox.Height:0.#} px"));
        _arena.SetText(_computedSummaryPos,
            $"{cs.Display} / {cs.Position}" + (cs.ZIndex.HasValue ? $" (z:{cs.ZIndex.Value})" : ""));
        _arena.SetText(_computedSummaryOverflow, $"{cs.OverflowX} / {cs.OverflowY}");
        _arena.SetText(_computedSummaryFont,
            FormattableString.Invariant($"{cs.FontSize:0.#}px / w:{cs.FontWeight} / lh:{cs.LineHeight:0.##}"));
        _arena.SetText(_computedSummaryTransform,
            FormattableString.Invariant($"op:{cs.Opacity:0.##} t({cs.TranslateX:0},{cs.TranslateY:0}) s({cs.ScaleX:0.##},{cs.ScaleY:0.##}) r({cs.RotationDeg:0}°)"));
    }

    private static string FormatBoxNum(float val) => val.ToString("0.#", CultureInfo.InvariantCulture);

    private static void SyncSegmentedActive(NodeArena arena, (string Value, NodeId Button)[]? buttons, string current)
    {
        if (buttons is null) return;
        for (var i = 0; i < buttons.Length; i++)
        {
            arena.ToggleClass(buttons[i].Button, ClassToolBtnActive,
                string.Equals(buttons[i].Value, current, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void SetDisplayVisible(NodeArena arena, NodeId node, bool visible)
    {
        if (node.IsNone || !arena.IsAlive(node)) return;
        var mode = visible ? LayoutDisplayMode.Flex : LayoutDisplayMode.None;
        ref var ext = ref LayoutStyleTable.Edit(arena, node);
        if (ext.Display != mode)
        {
            ext.Display = mode;
            arena.MarkDirty(node, DirtyFlags.Layout | DirtyFlags.Paint);
        }
    }

    // ─── Pooled CSS Property & Value Autocomplete Strip (With Hover Preview!) ───────────

    private void EnsureAutocompletePool(NodeArena arena, int needed)
    {
        while (_autocompleteChipPool.Count < needed)
        {
            var idx = _autocompleteChipPool.Count;
            var chip = CreateScopedNode(arena, ElementTag.Button, $"CssAcPoolChip_{idx}", ClassMiniBtn);
            var slot = new PooledOptionButton { ButtonNode = chip };

            arena.AddEventListener(chip, EventKind.PointerEnter, evt =>
            {
                _ = evt;
                if (!slot.IsPropertySuggestion && slot.OptionValue.Length > 0)
                {
                    PreviewDraftFreeformCssValue(slot.OptionValue);
                    RequestPanelFrame();
                }
            });
            arena.AddEventListener(chip, EventKind.PointerLeave, evt =>
            {
                _ = evt;
                if (!slot.IsPropertySuggestion)
                {
                    _agent.CancelActivePreview();
                    if (_cssValInput?.IsFocused == true && _cssValDraft.Length > 0)
                    {
                        PreviewDraftFreeformCssValue(_cssValDraft);
                    }
                    RequestPanelFrame();
                }
            });
            // Accept on PointerDown before the text input's Blur fires!
            arena.AddEventListener(chip, EventKind.PointerDown, evt =>
            {
                if (slot.IsPropertySuggestion)
                {
                    _cssPropDraft = slot.OptionValue;
                    _cssPropInput?.SetTextSilently(slot.OptionValue);
                    _cssValInput?.FocusProgrammatically(selectAll: true);
                    RefreshCssAutocompleteSuggestions(forPropertyInput: false);
                }
                else
                {
                    _cssValDraft = slot.OptionValue;
                    _cssValInput?.SetTextSilently(slot.OptionValue);
                    CommitCurrentFreeformCssDraft();
                }
                evt.StopPropagation();
            });

            arena.AppendChild(_cssAutocompleteBar, chip);
            _autocompleteChipPool.Add(slot);
        }
    }

    private void RefreshCssAutocompleteSuggestions(bool forPropertyInput)
    {
        if (_arena is null || _cssAutocompleteBar.IsNone || !_arena.IsAlive(_cssAutocompleteBar)) return;

        if (forPropertyInput)
        {
            var list = new List<string>(6);
            DevToolsCssCatalog.GetPropertySuggestions(_cssPropInput?.Text ?? _cssPropDraft, list, maxResults: 6);
            if (list.Count == 0)
            {
                SetDisplayVisible(_arena, _cssAutocompleteBar, false);
                return;
            }

            EnsureAutocompletePool(_arena, list.Count);
            for (var i = 0; i < _autocompleteChipPool.Count; i++)
            {
                var slot = _autocompleteChipPool[i];
                if (i >= list.Count)
                {
                    SetDisplayVisible(_arena, slot.ButtonNode, false);
                    continue;
                }
                slot.IsPropertySuggestion = true;
                slot.OptionValue = list[i];
                StyleResolver.SetInlineStyle(_arena, slot.ButtonNode, null);
                _arena.SetText(slot.ButtonNode, list[i]);
                SetDisplayVisible(_arena, slot.ButtonNode, true);
            }
        }
        else
        {
            var list = new List<(string Value, string? Label, string? SwatchHex)>(6);
            DevToolsCssCatalog.GetValueSuggestions(
                _cssPropInput?.Text ?? _cssPropDraft,
                _cssValInput?.Text ?? _cssValDraft,
                LastSnapshot?.Theme,
                list,
                maxResults: 6);

            if (list.Count == 0)
            {
                SetDisplayVisible(_arena, _cssAutocompleteBar, false);
                return;
            }

            EnsureAutocompletePool(_arena, list.Count);
            for (var i = 0; i < _autocompleteChipPool.Count; i++)
            {
                var slot = _autocompleteChipPool[i];
                if (i >= list.Count)
                {
                    SetDisplayVisible(_arena, slot.ButtonNode, false);
                    continue;
                }
                var (val, lbl, swatch) = list[i];
                slot.IsPropertySuggestion = false;
                slot.OptionValue = val;
                if (!string.IsNullOrEmpty(swatch) && ColorRgba.TryParse(swatch, out var col))
                {
                    StyleResolver.SetInlineStyle(_arena, slot.ButtonNode, new InlineStyleBuilder(new StyleDeclaration())
                        .Border(1.5f, col).Declaration);
                }
                else
                {
                    StyleResolver.SetInlineStyle(_arena, slot.ButtonNode, null);
                }
                _arena.SetText(slot.ButtonNode, lbl is not null ? $"{val} ({Truncate(lbl, 11)})" : val);
                SetDisplayVisible(_arena, slot.ButtonNode, true);
            }
        }

        SetDisplayVisible(_arena, _cssAutocompleteBar, true);
        StyleResolver.ResolveTree(_arena, _cssAutocompleteBar);
        _arena.MarkDirty(_cssAutocompleteBar, DirtyFlags.Layout | DirtyFlags.Paint);
        RequestPanelFrame();
    }
}
