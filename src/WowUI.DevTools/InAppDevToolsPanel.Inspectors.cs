using System.Globalization;
using WowUI.Controls;
using WowUI.Core;
using WowUI.DevTools.Protocol;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.DevTools;

public sealed partial class InAppDevToolsPanel
{
    private sealed class PooledInlineDeclRow
    {
        public required NodeId RowNode;
        public required NodeId CheckButton;
        public required NodeId KeyLabel;
        public required NodeId ColorDotButton;
        public required DevToolsInlineInput ValueInput;
        public required NodeId DisabledTextNode;
        public required NodeId RemoveButton;
        public uint TargetNodeId;
        public string PropertyName = string.Empty;
        public string CurrentValue = string.Empty;
        public bool IsEnabled;
        public bool IsVisible;
    }

    private sealed class PooledRuleDeclRow
    {
        public required NodeId RowNode;
        public required NodeId CheckButton;
        public required NodeId KeyLabel;
        public required NodeId ColorDotButton;
        public required DevToolsInlineInput ValueInput;
        public ushort ScopeId;
        public int SheetIndex;
        public int RuleIndex;
        public string Selector = string.Empty;
        public string PropertyName = string.Empty;
        public string CurrentValue = string.Empty;
        public bool IsVisible;
    }

    private sealed class PooledRuleDisabledRow
    {
        public required NodeId RowNode;
        public required NodeId CheckButton;
        public required NodeId TextNode;
        public ushort ScopeId;
        public int SheetIndex;
        public int RuleIndex;
        public string PropertyName = string.Empty;
    }

    private sealed class PooledRuleBlock
    {
        public required NodeId BlockNode;
        public required NodeId SelectorButton;
        public required NodeId SourceButton;
        public required NodeId ResetButton;
        public required NodeId DeclsHost;
        public required NodeId DisabledHost;
        public readonly List<PooledRuleDeclRow> DeclPool = [with(8)];
        public readonly List<PooledRuleDisabledRow> DisPool = [with(4)];
        public ushort ScopeId;
        public int SheetIndex;
        public int RuleIndex;
        public string Selector = string.Empty;
        public string? SourceFile;
        public int SourceLine;
    }

    private sealed class PooledRemovableChip
    {
        public required NodeId ChipButton;
        public uint TargetNodeId;
        public string KeyOrClass = string.Empty;
    }

    private readonly List<DevToolsInlineInput> _inlineRuleInputs = [with(32)];
    private readonly List<PooledInlineDeclRow> _inlineDeclPool = [with(12)];
    private readonly List<PooledRuleBlock> _matchedRuleBlockPool = [with(8)];
    private readonly List<PooledRemovableChip> _classChipPool = [with(8)];
    private readonly List<PooledRemovableChip> _attrChipPool = [with(8)];
    private readonly (ElementStateFlags Flag, string Name, NodeId Button)[] _pseudoStateButtons = new (ElementStateFlags, string, NodeId)[4];

    // Retained Styles pane handles
    private NodeId _stylesTargetLabel = NodeId.None;
    private NodeId _stylesExitRuleEditBtn = NodeId.None;
    private NodeId _stylesEmptyCard = NodeId.None;
    private NodeId _stylesInlineCard = NodeId.None;
    private NodeId _stylesInlineEmptyText = NodeId.None;
    private NodeId _stylesInlineRowsHost = NodeId.None;
    private NodeId _stylesMatchedRulesCard = NodeId.None;
    private NodeId _stylesMatchedRulesTitle = NodeId.None;
    private NodeId _stylesMatchedRulesEmptyText = NodeId.None;
    private NodeId _stylesMatchedRulesHost = NodeId.None;

    // Retained Content pane handles
    private NodeId _contentEmptyCard = NodeId.None;
    private NodeId _contentWorkspaceCol = NodeId.None;
    private NodeId _contentHeaderTitle = NodeId.None;
    private NodeId _contentClassesTitle = NodeId.None;
    private NodeId _contentClassesWrap = NodeId.None;
    private NodeId _contentAttrsTitle = NodeId.None;
    private NodeId _contentAttrsWrap = NodeId.None;
    private NodeId _contentHideBtn = NodeId.None;

    private void ClearRetainedStylesAndContentHandles()
    {
        _inlineRuleInputs.Clear();
        _inlineDeclPool.Clear();
        _matchedRuleBlockPool.Clear();
        _classChipPool.Clear();
        _attrChipPool.Clear();
        Array.Clear(_pseudoStateButtons);
        _stylesTargetLabel = NodeId.None;
        _stylesExitRuleEditBtn = NodeId.None;
        _stylesEmptyCard = NodeId.None;
        _stylesInlineCard = NodeId.None;
        _stylesInlineEmptyText = NodeId.None;
        _stylesInlineRowsHost = NodeId.None;
        _stylesMatchedRulesCard = NodeId.None;
        _stylesMatchedRulesTitle = NodeId.None;
        _stylesMatchedRulesEmptyText = NodeId.None;
        _stylesMatchedRulesHost = NodeId.None;

        _contentEmptyCard = NodeId.None;
        _contentWorkspaceCol = NodeId.None;
        _contentHeaderTitle = NodeId.None;
        _contentClassesTitle = NodeId.None;
        _contentClassesWrap = NodeId.None;
        _contentAttrsTitle = NodeId.None;
        _contentAttrsWrap = NodeId.None;
        _contentHideBtn = NodeId.None;
    }

    private bool IsAnyInlineRuleInputFocused()
    {
        for (var i = 0; i < _inlineRuleInputs.Count; i++)
        {
            if (_inlineRuleInputs[i].IsActivelyEditing) return true;
        }
        return false;
    }

    // ─── Retained Zero-Destroy Styles Sub-Tab (Live Preview + Autocomplete) ─────────────

    private void BuildRetainedStylesPane(NodeArena arena, NodeId paneHost)
    {
        // 1. Force Pseudo-State (:hov) Card
        var hovCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsStyleHead", ClassCard);
        arena.AppendChild(paneHost, hovCard);

        var hovRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsHovRow", ClassRow);
        arena.AppendChild(hovCard, hovRow);
        _pseudoStateButtons[0] = CreateRetainedPseudoButton(arena, hovRow, ":hover", "hover", ElementStateFlags.Hover);
        _pseudoStateButtons[1] = CreateRetainedPseudoButton(arena, hovRow, ":active", "active", ElementStateFlags.Active);
        _pseudoStateButtons[2] = CreateRetainedPseudoButton(arena, hovRow, ":focus", "focus", ElementStateFlags.Focus);
        _pseudoStateButtons[3] = CreateRetainedPseudoButton(arena, hovRow, ":disabled", "disabled", ElementStateFlags.Disabled);

        // 2. Retained Freeform CSS Editor Card (live preview as you type!)
        var editorCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsStyleEditor", ClassCard);
        arena.AppendChild(paneHost, editorCard);

        var targetHdr = CreateScopedNode(arena, ElementTag.Div, "DevToolsEditTargetRow", ClassRow);
        arena.AppendChild(editorCard, targetHdr);

        _stylesTargetLabel = CreateScopedNode(arena, ElementTag.Text, "DevToolsEditTargetLbl", ClassCardTitle);
        StyleResolver.SetInlineStyle(arena, _stylesTargetLabel, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(_stylesTargetLabel, "element.style { ... }");
        arena.AppendChild(targetHdr, _stylesTargetLabel);

        _stylesExitRuleEditBtn = AddMiniActionButton(arena, targetHdr, "DevToolsExitRuleEdit", "element.style", () =>
        {
            _agent.CancelActivePreview();
            _activeRuleEditTarget = null;
            SyncRetainedStylesPane(ResolveCurrentSelectedDto());
            RequestPanelFrame();
        });
        SetDisplayVisible(arena, _stylesExitRuleEditBtn, false);

        ResetStyleButtonNode = CreateScopedNode(arena, ElementTag.Button, "DevToolsResetStyle", ClassMiniBtn);
        arena.ToggleClass(ResetStyleButtonNode, ClassActionBtnWarn, true);
        arena.SetText(ResetStyleButtonNode, "Reset");
        arena.BindEvent(ResetStyleButtonNode, EventKind.Click, () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (_activeRuleEditTarget is { } rt)
            {
                ExecuteAndReport(new DevToolsCommandDto("resetRuleStyle", ScopeId: rt.ScopeId, SheetIndex: rt.SheetIndex, RuleIndex: rt.RuleIndex));
            }
            else if (!sel.IsNone)
            {
                ExecuteAndReport(new DevToolsCommandDto("clearInlineStyle", NodeId: sel.RawValue));
            }
        });
        arena.AppendChild(targetHdr, ResetStyleButtonNode);

        var kvRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsCssInputRow", ClassRow);
        arena.AppendChild(editorCard, kvRow);

        _cssPropInput = CreateInlineInput(
            arena, kvRow, "DevToolsCssPropInput",
            _cssPropDraft, "property (or paste CSS)",
            flexGrow: 0.9f,
            enableNumericNudge: false,
            commitOnBlur: false,
            onTextChanged: t =>
            {
                _cssPropDraft = t;
                RefreshCssAutocompleteSuggestions(forPropertyInput: true);
                if (t.Contains(':', StringComparison.Ordinal) && _activeRuleEditTarget is null)
                {
                    var sel = _agent.Overlay.SelectedNode;
                    if (!sel.IsNone) _ = _agent.PreviewInlineCssBlock(sel, t);
                }
            },
            onCommit: _ => CommitCurrentFreeformCssDraft(),
            onCancel: () =>
            {
                _agent.CancelActivePreview();
                SetDisplayVisible(arena, _cssAutocompleteBar, false);
                RequestPanelFrame();
            },
            onTabNavigate: rev =>
            {
                if (!rev)
                {
                    _cssValInput?.FocusProgrammatically(selectAll: true);
                    RefreshCssAutocompleteSuggestions(forPropertyInput: false);
                }
            });

        _cssValInput = CreateInlineInput(
            arena, kvRow, "DevToolsCssValInput",
            _cssValDraft, "value (live preview, ↑/↓ nudge)",
            flexGrow: 1.1f,
            enableNumericNudge: true,
            commitOnBlur: true,
            onTextChanged: t =>
            {
                _cssValDraft = t;
                RefreshCssAutocompleteSuggestions(forPropertyInput: false);
            },
            onLivePreview: PreviewDraftFreeformCssValue,
            onTryCommit: val =>
            {
                _cssValDraft = val;
                return TryCommitCurrentFreeformCssDraft();
            },
            onNudge: val =>
            {
                _cssValDraft = val;
                _ = TryCommitCurrentFreeformCssDraft();
            },
            onCancel: () =>
            {
                _agent.CancelActivePreview();
                SetDisplayVisible(arena, _cssAutocompleteBar, false);
                RequestPanelFrame();
            },
            onTabNavigate: rev =>
            {
                if (rev)
                {
                    _cssPropInput?.FocusProgrammatically(selectAll: true);
                    RefreshCssAutocompleteSuggestions(forPropertyInput: true);
                }
            });

        CssApplyButtonNode = AddMiniActionButton(arena, kvRow, "DevToolsCssApplyBtn", "Apply", CommitCurrentFreeformCssDraft);
        arena.ToggleClass(CssApplyButtonNode, ClassToolBtnActive, true);

        _cssAutocompleteBar = CreateScopedNode(arena, ElementTag.Div, "DevToolsCssAutocomplete", ClassRow);
        LayoutStyleTable.Edit(arena, _cssAutocompleteBar).FlexWrap = FlexWrap.Wrap;
        SetDisplayVisible(arena, _cssAutocompleteBar, false);
        arena.AppendChild(editorCard, _cssAutocompleteBar);

        var quickRow1 = CreateScopedNode(arena, ElementTag.Div, "DevToolsStyleRow1", ClassRow);
        arena.AppendChild(editorCard, quickRow1);

        OpacityDownButtonNode = CreateScopedNode(arena, ElementTag.Button, "DevToolsOpacityDown", ClassActionBtn);
        arena.SetText(OpacityDownButtonNode, "-Op");
        arena.BindEvent(OpacityDownButtonNode, EventKind.Click, () => AdjustSelectedOpacity(-0.2f));
        arena.AppendChild(quickRow1, OpacityDownButtonNode);

        OpacityUpButtonNode = CreateScopedNode(arena, ElementTag.Button, "DevToolsOpacityUp", ClassActionBtn);
        arena.SetText(OpacityUpButtonNode, "+Op");
        arena.BindEvent(OpacityUpButtonNode, EventKind.Click, () => AdjustSelectedOpacity(+0.2f));
        arena.AppendChild(quickRow1, OpacityUpButtonNode);

        AddStyleStepButton(arena, quickRow1, "-Rad", () => AdjustSelectedNumericStyle("borderRadius", -4f, 0f, 32f, v => v.BorderRadius));
        AddStyleStepButton(arena, quickRow1, "+Rad", () => AdjustSelectedNumericStyle("borderRadius", +4f, 0f, 32f, v => v.BorderRadius));
        AddStyleStepButton(arena, quickRow1, "-Pad", () => AdjustSelectedPadding(-4f));
        AddStyleStepButton(arena, quickRow1, "+Pad", () => AdjustSelectedPadding(+4f));

        var bgRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsBgPaletteRow", ClassRow);
        arena.AppendChild(editorCard, bgRow);
        AddTextLine(arena, bgRow, ClassMutedText, "Bg:");
        for (var i = 0; i < StyleColorPalette.Length; i++)
        {
            var hex = StyleColorPalette[i];
            var sw = AddColorSwatchButton(arena, bgRow, $"DevToolsBg_{i}", hex, () =>
            {
                var sel = _agent.Overlay.SelectedNode;
                if (!sel.IsNone)
                {
                    ExecuteAndReport(new DevToolsCommandDto("setInlineStyle", NodeId: sel.RawValue, Property: "background", Value: hex));
                }
            });
            arena.AddEventListener(sw, EventKind.PointerEnter, evt =>
            {
                _ = evt;
                PreviewCssPropertyForSelected("background", hex);
                RequestPanelFrame();
            });
            arena.AddEventListener(sw, EventKind.PointerLeave, _ =>
            {
                _agent.CancelActivePreview();
                RequestPanelFrame();
            });
        }

        // 3. Pooled Inline Declarations & Matched Cascade Rules Containers (ZERO DestroySubtree!)
        _stylesEmptyCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsStylesNoSel", ClassCard);
        AddTextLine(arena, _stylesEmptyCard, ClassMutedText, "Select an element from the tree or Pick (Ctrl+Shift+C) to inspect styles.");
        arena.AppendChild(paneHost, _stylesEmptyCard);

        _stylesInlineCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsInlineDeclsCard", ClassCard);
        AddTextLine(arena, _stylesInlineCard, ClassCardTitle, "element.style Declarations (live preview in place)");
        _stylesInlineEmptyText = CreateScopedNode(arena, ElementTag.Text, "DevToolsInlineEmpty", ClassMutedText);
        arena.SetText(_stylesInlineEmptyText, "/* No inline overrides — edit in Properties tab or add above */");
        arena.AppendChild(_stylesInlineCard, _stylesInlineEmptyText);

        _stylesInlineRowsHost = CreateScopedNode(arena, ElementTag.Div, "DevToolsInlineRowsHost");
        StyleResolver.SetInlineStyle(arena, _stylesInlineRowsHost, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(2f).Declaration);
        arena.AppendChild(_stylesInlineCard, _stylesInlineRowsHost);
        arena.AppendChild(paneHost, _stylesInlineCard);

        _stylesMatchedRulesCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsMatchedRulesCard", ClassCard);
        _stylesMatchedRulesTitle = CreateScopedNode(arena, ElementTag.Text, "DevToolsMatchedRulesTitle", ClassCardTitle);
        arena.SetText(_stylesMatchedRulesTitle, "Matched Stylesheet Rules (0)");
        arena.AppendChild(_stylesMatchedRulesCard, _stylesMatchedRulesTitle);

        _stylesMatchedRulesEmptyText = CreateScopedNode(arena, ElementTag.Text, "DevToolsMatchedRulesEmpty", ClassMutedText);
        arena.SetText(_stylesMatchedRulesEmptyText, "(No matched stylesheet rules)");
        arena.AppendChild(_stylesMatchedRulesCard, _stylesMatchedRulesEmptyText);

        _stylesMatchedRulesHost = CreateScopedNode(arena, ElementTag.Div, "DevToolsMatchedRulesHost");
        StyleResolver.SetInlineStyle(arena, _stylesMatchedRulesHost, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(4f).Declaration);
        arena.AppendChild(_stylesMatchedRulesCard, _stylesMatchedRulesHost);
        arena.AppendChild(paneHost, _stylesMatchedRulesCard);
    }

    private (ElementStateFlags, string, NodeId) CreateRetainedPseudoButton(
        NodeArena arena,
        NodeId row,
        string label,
        string stateName,
        ElementStateFlags flag)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsHov_{stateName}", ClassActionBtn);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone)
            {
                ExecuteAndReport(new DevToolsCommandDto("toggleState", NodeId: sel.RawValue, StateName: stateName));
            }
        });
        arena.AppendChild(row, btn);
        return (flag, stateName, btn);
    }

    private bool PreviewDraftFreeformCssValue(string rawVal)
    {
        var rawProp = (_cssPropInput?.Text ?? _cssPropDraft).Trim();
        if (rawProp.Length == 0) return false;

        if (_activeRuleEditTarget is { } rt)
        {
            var ok = _agent.PreviewRuleProperty(rt.ScopeId, rt.SheetIndex, rt.RuleIndex, rawProp, rawVal);
            if (ok) SetStatus($"[Preview] {rt.Selector} -> {rawProp}: {rawVal}  (Esc to revert)");
            return ok;
        }

        var sel = _agent.Overlay.SelectedNode;
        if (sel.IsNone || !_agent.Arena.IsAlive(sel)) return false;
        var inlineOk = _agent.PreviewInlineProperty(sel, rawProp, rawVal);
        if (inlineOk) SetStatus($"[Preview] {rawProp}: {rawVal}  (Esc to revert)");
        return inlineOk;
    }

    private void CommitCurrentFreeformCssDraft() => _ = TryCommitCurrentFreeformCssDraft();

    private bool TryCommitCurrentFreeformCssDraft()
    {
        var sel = _agent.Overlay.SelectedNode;
        var rawProp = (_cssPropInput?.Text ?? _cssPropDraft).Trim();
        var rawVal = (_cssValInput?.Text ?? _cssValDraft).Trim();
        _cssPropDraft = rawProp;
        _cssValDraft = rawVal;

        if (_arena is not null && !_cssAutocompleteBar.IsNone && _arena.IsAlive(_cssAutocompleteBar))
        {
            SetDisplayVisible(_arena, _cssAutocompleteBar, false);
        }

        if (rawProp.Contains(':', StringComparison.Ordinal) && _activeRuleEditTarget is null && !sel.IsNone)
        {
            return ExecuteAndReport(new DevToolsCommandDto("applyCssText", NodeId: sel.RawValue, CssText: rawProp)).Success;
        }

        if (rawProp.Length == 0)
        {
            SetStatus("[ERR] Enter a CSS property (e.g. background, padding, width, display).");
            return false;
        }

        if (_activeRuleEditTarget is { } rt)
        {
            return ExecuteAndReport(new DevToolsCommandDto(
                "setRuleStyle",
                ScopeId: rt.ScopeId,
                SheetIndex: rt.SheetIndex,
                RuleIndex: rt.RuleIndex,
                Property: rawProp,
                Value: rawVal)).Success;
        }

        if (!sel.IsNone)
        {
            return ExecuteAndReport(new DevToolsCommandDto(
                "setInlineStyle",
                NodeId: sel.RawValue,
                Property: rawProp,
                Value: rawVal)).Success;
        }
        return false;
    }

    private void SyncRetainedStylesPane(ElementNodeDto? selectedDto)
    {
        if (_arena is null || _stylesInlineCard.IsNone || !_arena.IsAlive(_stylesInlineCard)) return;

        for (var i = 0; i < _pseudoStateButtons.Length; i++)
        {
            var (flag, _, btn) = _pseudoStateButtons[i];
            if (btn.IsNone || !_arena.IsAlive(btn)) continue;
            var isOn = selectedDto is not null
                && _agent.Arena.IsAlive(new NodeId(selectedDto.NodeId))
                && (_agent.Arena.GetState(new NodeId(selectedDto.NodeId)) & flag) != 0;
            _arena.ToggleClass(btn, ClassActionBtnActive, isOn);
        }

        _arena.SetText(_stylesTargetLabel, _activeRuleEditTarget is { } rt
            ? Truncate($"Rule: {rt.Selector} {{ ... }}", 36)
            : "element.style { ... }");
        SetDisplayVisible(_arena, _stylesExitRuleEditBtn, _activeRuleEditTarget is not null);
        if (!ResetStyleButtonNode.IsNone && _arena.IsAlive(ResetStyleButtonNode))
        {
            _arena.SetText(ResetStyleButtonNode, _activeRuleEditTarget is not null ? "Reset Rule" : "Reset");
        }

        var hasSel = selectedDto is not null;
        SetDisplayVisible(_arena, _stylesEmptyCard, !hasSel);
        SetDisplayVisible(_arena, _stylesInlineCard, hasSel);
        SetDisplayVisible(_arena, _stylesMatchedRulesCard, hasSel);
        if (selectedDto is null) return;

        // 1. Sync pooled element.style declarations (ZERO DestroySubtree!)
        var overrides = selectedDto.InlineOverrides;
        var ovCount = overrides?.Length ?? 0;
        SetDisplayVisible(_arena, _stylesInlineEmptyText, ovCount == 0);

        while (_inlineDeclPool.Count < ovCount)
        {
            _inlineDeclPool.Add(CreatePooledInlineDeclRow(_arena, _stylesInlineRowsHost, _inlineDeclPool.Count));
        }

        for (var i = 0; i < _inlineDeclPool.Count; i++)
        {
            var slot = _inlineDeclPool[i];
            if (i >= ovCount)
            {
                slot.IsVisible = false;
                SetDisplayVisible(_arena, slot.RowNode, false);
                continue;
            }

            var ov = overrides![i];
            slot.TargetNodeId = selectedDto.NodeId;
            slot.PropertyName = ov.Property;
            slot.CurrentValue = ov.Value;
            slot.IsEnabled = ov.Enabled;
            slot.IsVisible = true;
            SetDisplayVisible(_arena, slot.RowNode, true);

            _arena.ToggleClass(slot.CheckButton, ClassCheckBtnOff, !ov.Enabled);
            _arena.SetText(slot.CheckButton, ov.Enabled ? "✓" : " ");

            var normKey = DevToolsCssEngine.NormalizePropertyName(ov.Property) + ":";
            _arena.ToggleClass(slot.KeyLabel, ClassPropKey, ov.Enabled);
            _arena.ToggleClass(slot.KeyLabel, ClassOverriddenText, !ov.Enabled);
            _arena.SetText(slot.KeyLabel, normKey);

            if (ColorRgba.TryParse(ov.Value, out var swatchCol))
            {
                StyleResolver.SetInlineStyle(_arena, slot.ColorDotButton, new InlineStyleBuilder(new StyleDeclaration())
                    .Width(13f).Height(13f).Background(swatchCol)
                    .Border(1f, new ColorRgba(255, 255, 255, 110)).BorderRadius(3f).Declaration);
                SetDisplayVisible(_arena, slot.ColorDotButton, true);
            }
            else
            {
                SetDisplayVisible(_arena, slot.ColorDotButton, false);
            }

            SetDisplayVisible(_arena, slot.ValueInput.Node, ov.Enabled);
            SetDisplayVisible(_arena, slot.DisabledTextNode, !ov.Enabled);
            if (ov.Enabled)
            {
                slot.ValueInput.SyncExternalText(ov.Value);
            }
            else
            {
                _arena.SetText(slot.DisabledTextNode, $"/* {ov.Value} */");
            }
        }

        // 2. Sync pooled Matched Stylesheet Rules (ZERO DestroySubtree!)
        var rules = selectedDto.MatchedRules;
        var ruleCount = rules?.Length ?? 0;
        _arena.SetText(_stylesMatchedRulesTitle, $"Matched Stylesheet Rules ({ruleCount})");
        SetDisplayVisible(_arena, _stylesMatchedRulesEmptyText, ruleCount == 0);

        while (_matchedRuleBlockPool.Count < ruleCount)
        {
            _matchedRuleBlockPool.Add(CreatePooledRuleBlock(_arena, _stylesMatchedRulesHost, _matchedRuleBlockPool.Count));
        }

        for (var b = 0; b < _matchedRuleBlockPool.Count; b++)
        {
            var blockSlot = _matchedRuleBlockPool[b];
            if (b >= ruleCount)
            {
                SetDisplayVisible(_arena, blockSlot.BlockNode, false);
                continue;
            }

            // Highest specificity rules displayed first (reverse index)
            var rule = rules![ruleCount - 1 - b];
            blockSlot.ScopeId = rule.ScopeId;
            blockSlot.SheetIndex = rule.SheetIndex;
            blockSlot.RuleIndex = rule.RuleIndex;
            blockSlot.Selector = rule.Selector;
            blockSlot.SourceFile = rule.SourceFile;
            blockSlot.SourceLine = rule.SourceLine;
            SetDisplayVisible(_arena, blockSlot.BlockNode, true);

            StyleResolver.SetInlineStyle(_arena, blockSlot.SelectorButton, new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Background(new ColorRgba(0, 0, 0, 0))
                .Border(0f, new ColorRgba(0, 0, 0, 0))
                .Color(rule.IsModified ? AccentAmber : new ColorRgba(229, 192, 123, 255))
                .Declaration);
            var scopeTag = rule.IsScoped ? " [scoped]" : "";
            var modTag = rule.IsModified ? " *" : "";
            _arena.SetText(blockSlot.SelectorButton, Truncate($"{rule.Selector}{scopeTag}{modTag}", 34));

            if (!string.IsNullOrEmpty(rule.SourceFile))
            {
                var fn = Path.GetFileName(rule.SourceFile);
                var loc = rule.SourceLine > 0 ? $"{fn}:{rule.SourceLine} ↗" : $"{fn} ↗";
                _arena.SetText(blockSlot.SourceButton, Truncate(loc, 19));
                SetDisplayVisible(_arena, blockSlot.SourceButton, true);
            }
            else
            {
                SetDisplayVisible(_arena, blockSlot.SourceButton, false);
            }

            SetDisplayVisible(_arena, blockSlot.ResetButton, rule.IsModified);

            var overriddenSet = rule.OverriddenProperties is { Length: > 0 }
                ? new HashSet<string>(rule.OverriddenProperties, StringComparer.OrdinalIgnoreCase)
                : null;

            while (blockSlot.DeclPool.Count < rule.Declarations.Length)
            {
                blockSlot.DeclPool.Add(CreatePooledRuleDeclRow(_arena, blockSlot.DeclsHost, b, blockSlot.DeclPool.Count));
            }

            for (var d = 0; d < blockSlot.DeclPool.Count; d++)
            {
                var declSlot = blockSlot.DeclPool[d];
                if (d >= rule.Declarations.Length)
                {
                    declSlot.IsVisible = false;
                    SetDisplayVisible(_arena, declSlot.RowNode, false);
                    continue;
                }

                var rawDecl = rule.Declarations[d];
                var colon = rawDecl.IndexOf(':');
                var dk = colon > 0 ? rawDecl[..colon].Trim() : rawDecl;
                var dv = colon > 0 ? rawDecl[(colon + 1)..].Trim() : string.Empty;
                var isOverridden = overriddenSet is not null && overriddenSet.Contains(dk);

                declSlot.ScopeId = rule.ScopeId;
                declSlot.SheetIndex = rule.SheetIndex;
                declSlot.RuleIndex = rule.RuleIndex;
                declSlot.Selector = rule.Selector;
                declSlot.PropertyName = dk;
                declSlot.CurrentValue = dv;
                declSlot.IsVisible = true;
                SetDisplayVisible(_arena, declSlot.RowNode, true);

                _arena.ToggleClass(declSlot.KeyLabel, ClassPropKey, !isOverridden);
                _arena.ToggleClass(declSlot.KeyLabel, ClassOverriddenText, isOverridden);
                _arena.SetText(declSlot.KeyLabel, dk + ":");

                if (ColorRgba.TryParse(dv, out var col))
                {
                    StyleResolver.SetInlineStyle(_arena, declSlot.ColorDotButton, new InlineStyleBuilder(new StyleDeclaration())
                        .Width(13f).Height(13f).Background(col)
                        .Border(1f, new ColorRgba(255, 255, 255, 110)).BorderRadius(3f).Declaration);
                    SetDisplayVisible(_arena, declSlot.ColorDotButton, true);
                }
                else
                {
                    SetDisplayVisible(_arena, declSlot.ColorDotButton, false);
                }

                declSlot.ValueInput.SyncExternalText(dv);
            }

            var disDecls = rule.DisabledDeclarations;
            var disCount = disDecls?.Length ?? 0;
            while (blockSlot.DisPool.Count < disCount)
            {
                blockSlot.DisPool.Add(CreatePooledRuleDisabledRow(_arena, blockSlot.DisabledHost, b, blockSlot.DisPool.Count));
            }
            for (var d = 0; d < blockSlot.DisPool.Count; d++)
            {
                var disSlot = blockSlot.DisPool[d];
                if (d >= disCount)
                {
                    SetDisplayVisible(_arena, disSlot.RowNode, false);
                    continue;
                }
                var dd = disDecls![d];
                disSlot.ScopeId = rule.ScopeId;
                disSlot.SheetIndex = rule.SheetIndex;
                disSlot.RuleIndex = rule.RuleIndex;
                disSlot.PropertyName = dd.Property;
                SetDisplayVisible(_arena, disSlot.RowNode, true);
                _arena.SetText(disSlot.TextNode, Truncate($"/* {dd.Property}: {dd.Value}; */", 40));
            }
        }
    }

    private PooledInlineDeclRow CreatePooledInlineDeclRow(NodeArena arena, NodeId host, int index)
    {
        var dRow = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolOv_{index}", ClassDeclRow);
        arena.AppendChild(host, dRow);

        var chk = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolOvChk_{index}", ClassCheckBtn);
        arena.AppendChild(dRow, chk);

        var keyLbl = CreateScopedNode(arena, ElementTag.Text, $"DevToolsPoolOvKey_{index}", ClassPropKey);
        SetNoShrink(arena, keyLbl);
        arena.AppendChild(dRow, keyLbl);

        var dot = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolOvDot_{index}");
        SetNoShrink(arena, dot);
        arena.AppendChild(dRow, dot);

        PooledInlineDeclRow? slotRef = null;

        bool PreviewOv(string nextVal)
        {
            if (slotRef is null || slotRef.TargetNodeId == 0u) return false;
            return _agent.PreviewInlineProperty(new NodeId(slotRef.TargetNodeId), slotRef.PropertyName, nextVal);
        }

        bool CommitOv(string nextVal)
        {
            if (slotRef is null || slotRef.TargetNodeId == 0u) return false;
            return ExecuteAndReport(new DevToolsCommandDto(
                "setInlineStyle",
                NodeId: slotRef.TargetNodeId,
                Property: slotRef.PropertyName,
                Value: nextVal)).Success;
        }

        var valIn = CreateInlineInput(
            arena, dRow, $"DevToolsPoolOvValIn_{index}",
            string.Empty, "value",
            flexGrow: 1f,
            enableNumericNudge: true,
            commitOnBlur: true,
            onLivePreview: PreviewOv,
            onTryCommit: CommitOv,
            onNudge: v => _ = CommitOv(v),
            onCancel: () => { _agent.CancelActivePreview(); RequestPanelFrame(); });
        _inlineRuleInputs.Add(valIn);

        var disTxt = CreateScopedNode(arena, ElementTag.Text, $"DevToolsPoolOvDis_{index}", ClassOverriddenText);
        StyleResolver.SetInlineStyle(arena, disTxt, new StyleDeclaration { FlexGrow = 1f });
        arena.AppendChild(dRow, disTxt);

        var rmBtn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolOvRm_{index}", ClassMiniBtn);
        arena.ToggleClass(rmBtn, ClassActionBtnWarn, true);
        arena.SetText(rmBtn, "×");
        arena.AppendChild(dRow, rmBtn);

        var slot = new PooledInlineDeclRow
        {
            RowNode = dRow,
            CheckButton = chk,
            KeyLabel = keyLbl,
            ColorDotButton = dot,
            ValueInput = valIn,
            DisabledTextNode = disTxt,
            RemoveButton = rmBtn
        };
        slotRef = slot;

        arena.BindEvent(chk, EventKind.Click, () =>
        {
            if (slot.TargetNodeId != 0u)
            {
                ExecuteAndReport(new DevToolsCommandDto("toggleInlineProperty", NodeId: slot.TargetNodeId, Property: slot.PropertyName, Enabled: !slot.IsEnabled));
            }
        });
        arena.BindEvent(dot, EventKind.Click, () =>
        {
            if (slot.TargetNodeId == 0u) return;
            CloseDropdownPopup(cancelPreview: true);
            _colorPickerPopup?.Open(
                slot.PropertyName,
                slot.CurrentValue,
                LastSnapshot?.Theme,
                picked => _ = CommitOv(picked),
                preview => PreviewOv(preview),
                () => { _agent.CancelActivePreview(); RequestPanelFrame(); });
        });
        arena.BindEvent(rmBtn, EventKind.Click, () =>
        {
            if (slot.TargetNodeId != 0u)
            {
                ExecuteAndReport(new DevToolsCommandDto("removeInlineProperty", NodeId: slot.TargetNodeId, Property: slot.PropertyName));
            }
        });

        return slot;
    }

    private PooledRuleBlock CreatePooledRuleBlock(NodeArena arena, NodeId host, int blockIndex)
    {
        var block = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolRule_{blockIndex}", ClassRuleBlock);
        arena.AppendChild(host, block);

        var rHead = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolRuleHd_{blockIndex}", ClassRow);
        arena.AppendChild(block, rHead);

        var selBtn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRuleSel_{blockIndex}", ClassMiniBtn);
        arena.AppendChild(rHead, selBtn);

        var srcBtn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRuleSrc_{blockIndex}", ClassMiniBtn);
        arena.AppendChild(rHead, srcBtn);

        var resetBtn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRuleReset_{blockIndex}", ClassMiniBtn);
        arena.ToggleClass(resetBtn, ClassActionBtnWarn, true);
        arena.SetText(resetBtn, "↺");
        arena.AppendChild(rHead, resetBtn);

        var declsHost = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolRuleDecls_{blockIndex}");
        StyleResolver.SetInlineStyle(arena, declsHost, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(2f).Declaration);
        arena.AppendChild(block, declsHost);

        var disHost = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolRuleDis_{blockIndex}");
        StyleResolver.SetInlineStyle(arena, disHost, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(2f).Declaration);
        arena.AppendChild(block, disHost);

        var slot = new PooledRuleBlock
        {
            BlockNode = block,
            SelectorButton = selBtn,
            SourceButton = srcBtn,
            ResetButton = resetBtn,
            DeclsHost = declsHost,
            DisabledHost = disHost
        };

        arena.BindEvent(selBtn, EventKind.Click, () =>
        {
            _activeRuleEditTarget = new RuleEditTarget(slot.ScopeId, slot.SheetIndex, slot.RuleIndex, slot.Selector);
            SetStatus($"Target set to rule '{slot.Selector}' (add declarations above).");
            SyncRetainedStylesPane(ResolveCurrentSelectedDto());
            RequestPanelFrame();
        });
        arena.BindEvent(srcBtn, EventKind.Click, () =>
        {
            _ = TryOpenSourceLocation(slot.SourceFile, slot.SourceLine);
        });
        arena.BindEvent(resetBtn, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("resetRuleStyle", ScopeId: slot.ScopeId, SheetIndex: slot.SheetIndex, RuleIndex: slot.RuleIndex));
        });

        return slot;
    }

    private PooledRuleDeclRow CreatePooledRuleDeclRow(NodeArena arena, NodeId host, int blockIdx, int declIdx)
    {
        var dRow = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolRDecl_{blockIdx}_{declIdx}", ClassDeclRow);
        arena.AppendChild(host, dRow);

        var chk = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRChk_{blockIdx}_{declIdx}", ClassCheckBtn);
        arena.SetText(chk, "✓");
        arena.AppendChild(dRow, chk);

        var kNode = CreateScopedNode(arena, ElementTag.Text, $"DevToolsPoolRKey_{blockIdx}_{declIdx}", ClassPropKey);
        SetNoShrink(arena, kNode);
        arena.AppendChild(dRow, kNode);

        var dot = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRDot_{blockIdx}_{declIdx}");
        SetNoShrink(arena, dot);
        arena.AppendChild(dRow, dot);

        PooledRuleDeclRow? slotRef = null;

        bool PreviewRuleVal(string nextVal)
        {
            if (slotRef is null || slotRef.RuleIndex < 0) return false;
            var ok = _agent.PreviewRuleProperty(slotRef.ScopeId, slotRef.SheetIndex, slotRef.RuleIndex, slotRef.PropertyName, nextVal);
            if (ok) SetStatus($"[Preview] {slotRef.Selector} -> {slotRef.PropertyName}: {nextVal}  (Esc to revert)");
            return ok;
        }

        bool CommitRuleVal(string nextVal)
        {
            if (slotRef is null || slotRef.RuleIndex < 0) return false;
            return ExecuteAndReport(new DevToolsCommandDto(
                "setRuleStyle",
                ScopeId: slotRef.ScopeId,
                SheetIndex: slotRef.SheetIndex,
                RuleIndex: slotRef.RuleIndex,
                Property: slotRef.PropertyName,
                Value: nextVal)).Success;
        }

        var valIn = CreateInlineInput(
            arena, dRow, $"DevToolsPoolRValIn_{blockIdx}_{declIdx}",
            string.Empty, "value",
            flexGrow: 1f,
            enableNumericNudge: true,
            commitOnBlur: true,
            onLivePreview: PreviewRuleVal,
            onTryCommit: CommitRuleVal,
            onNudge: v => _ = CommitRuleVal(v),
            onCancel: () => { _agent.CancelActivePreview(); RequestPanelFrame(); });
        _inlineRuleInputs.Add(valIn);

        var slot = new PooledRuleDeclRow
        {
            RowNode = dRow,
            CheckButton = chk,
            KeyLabel = kNode,
            ColorDotButton = dot,
            ValueInput = valIn
        };
        slotRef = slot;

        arena.BindEvent(chk, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto(
                "toggleRuleProperty",
                ScopeId: slot.ScopeId,
                SheetIndex: slot.SheetIndex,
                RuleIndex: slot.RuleIndex,
                Property: slot.PropertyName,
                Enabled: false));
        });
        arena.BindEvent(dot, EventKind.Click, () =>
        {
            CloseDropdownPopup(cancelPreview: true);
            _colorPickerPopup?.Open(
                $"{slot.Selector} {slot.PropertyName}",
                slot.CurrentValue,
                LastSnapshot?.Theme,
                picked => _ = CommitRuleVal(picked),
                preview => PreviewRuleVal(preview),
                () => { _agent.CancelActivePreview(); RequestPanelFrame(); });
        });

        return slot;
    }

    private PooledRuleDisabledRow CreatePooledRuleDisabledRow(NodeArena arena, NodeId host, int blockIdx, int disIdx)
    {
        var dRow = CreateScopedNode(arena, ElementTag.Div, $"DevToolsPoolRDis_{blockIdx}_{disIdx}", ClassDeclRow);
        arena.AppendChild(host, dRow);

        var chk = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPoolRDisChk_{blockIdx}_{disIdx}", ClassCheckBtn);
        arena.ToggleClass(chk, ClassCheckBtnOff, true);
        arena.SetText(chk, " ");
        arena.AppendChild(dRow, chk);

        var txt = CreateScopedNode(arena, ElementTag.Text, $"DevToolsPoolRDisTxt_{blockIdx}_{disIdx}", ClassOverriddenText);
        arena.AppendChild(dRow, txt);

        var slot = new PooledRuleDisabledRow
        {
            RowNode = dRow,
            CheckButton = chk,
            TextNode = txt
        };

        arena.BindEvent(chk, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto(
                "toggleRuleProperty",
                ScopeId: slot.ScopeId,
                SheetIndex: slot.SheetIndex,
                RuleIndex: slot.RuleIndex,
                Property: slot.PropertyName,
                Enabled: true));
        });

        return slot;
    }

    // ─── Retained Zero-Destroy Content Sub-Tab ──────────────────────────────────────────

    private void BuildRetainedContentPane(NodeArena arena, NodeId paneHost)
    {
        _contentEmptyCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsContentEmpty", ClassCard);
        arena.AppendChild(paneHost, _contentEmptyCard);
        AddTextLine(arena, _contentEmptyCard, ClassMutedText, "Select an element to edit its text, classes, data-* attributes, or DOM structure.");

        _contentWorkspaceCol = CreateScopedNode(arena, ElementTag.Div, "DevToolsContentCol");
        StyleResolver.SetInlineStyle(arena, _contentWorkspaceCol, new InlineStyleBuilder(new StyleDeclaration())
            .FlexColumn().Gap(5f).Declaration);
        arena.AppendChild(paneHost, _contentWorkspaceCol);

        var textCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsContentTextCard", ClassCard);
        arena.AppendChild(_contentWorkspaceCol, textCard);
        _contentHeaderTitle = CreateScopedNode(arena, ElementTag.Text, "DevToolsContentHdr", ClassCardTitle);
        arena.SetText(_contentHeaderTitle, "Element Content");
        arena.AppendChild(textCard, _contentHeaderTitle);

        var textRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsTextEditRow", ClassRow);
        arena.AppendChild(textCard, textRow);
        AddTextLine(arena, textRow, ClassMutedText, "Text:");

        _textContentInput = CreateInlineInput(
            arena, textRow, "DevToolsTextInput",
            string.Empty,
            "Type live element text (live preview)...",
            flexGrow: 1f,
            enableNumericNudge: false,
            commitOnBlur: true,
            onLivePreview: val =>
            {
                var sel = _agent.Overlay.SelectedNode;
                return !sel.IsNone && _agent.PreviewElementText(sel, val);
            },
            onTryCommit: val =>
            {
                var sel = _agent.Overlay.SelectedNode;
                return !sel.IsNone && ExecuteAndReport(new DevToolsCommandDto("setText", NodeId: sel.RawValue, Text: val)).Success;
            },
            onCancel: () => { _agent.CancelActivePreview(); RequestPanelFrame(); });

        TextApplyButtonNode = AddMiniActionButton(arena, textRow, "DevToolsSetTextBtn", "Set", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone)
            {
                ExecuteAndReport(new DevToolsCommandDto("setText", NodeId: sel.RawValue, Text: _textContentInput?.Text ?? string.Empty));
            }
        });
        arena.ToggleClass(TextApplyButtonNode, ClassToolBtnActive, true);

        var nameRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsNameEditRow", ClassRow);
        arena.AppendChild(textCard, nameRow);
        AddTextLine(arena, nameRow, ClassMutedText, "Name:");
        _nameInput = CreateInlineInput(
            arena, nameRow, "DevToolsNameInput",
            string.Empty,
            "#debug-name",
            flexGrow: 1f,
            enableNumericNudge: false,
            commitOnBlur: true,
            onCommit: val =>
            {
                var sel = _agent.Overlay.SelectedNode;
                if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("setName", NodeId: sel.RawValue, Name: val));
            });
        AddMiniActionButton(arena, nameRow, "DevToolsSetNameBtn", "Set", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone)
            {
                ExecuteAndReport(new DevToolsCommandDto("setName", NodeId: sel.RawValue, Name: _nameInput?.Text ?? string.Empty));
            }
        });

        var clsCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsClassesCard", ClassCard);
        arena.AppendChild(_contentWorkspaceCol, clsCard);
        _contentClassesTitle = CreateScopedNode(arena, ElementTag.Text, "DevToolsClassesHdr", ClassCardTitle);
        arena.SetText(_contentClassesTitle, "CSS Classes (.cls)");
        arena.AppendChild(clsCard, _contentClassesTitle);

        _contentClassesWrap = CreateScopedNode(arena, ElementTag.Div, "DevToolsClassChips", ClassRow);
        LayoutStyleTable.Edit(arena, _contentClassesWrap).FlexWrap = FlexWrap.Wrap;
        arena.AppendChild(clsCard, _contentClassesWrap);

        var addClsRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsAddClassRow", ClassRow);
        arena.AppendChild(clsCard, addClsRow);
        _addClassInput = CreateInlineInput(
            arena, addClsRow, "DevToolsAddClassInput",
            string.Empty, "Add class name (Enter to apply)",
            flexGrow: 1f,
            enableNumericNudge: false,
            commitOnBlur: false,
            onCommit: cls =>
            {
                var sel = _agent.Overlay.SelectedNode;
                if (!sel.IsNone && !string.IsNullOrWhiteSpace(cls))
                {
                    _addClassInput?.SetTextSilently(string.Empty);
                    ExecuteAndReport(new DevToolsCommandDto("toggleClass", NodeId: sel.RawValue, ClassName: cls, Enabled: true));
                }
            });
        AddMiniActionButton(arena, addClsRow, "DevToolsAddClassBtn", "+ Class", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            var cls = _addClassInput?.Text.Trim() ?? string.Empty;
            if (!sel.IsNone && cls.Length > 0)
            {
                _addClassInput?.SetTextSilently(string.Empty);
                ExecuteAndReport(new DevToolsCommandDto("toggleClass", NodeId: sel.RawValue, ClassName: cls, Enabled: true));
            }
        });

        var attrCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsAttrCard", ClassCard);
        arena.AppendChild(_contentWorkspaceCol, attrCard);
        _contentAttrsTitle = CreateScopedNode(arena, ElementTag.Text, "DevToolsAttrsHdr", ClassCardTitle);
        arena.SetText(_contentAttrsTitle, "Attributes [data-*]");
        arena.AppendChild(attrCard, _contentAttrsTitle);

        _contentAttrsWrap = CreateScopedNode(arena, ElementTag.Div, "DevToolsAttrChips", ClassRow);
        LayoutStyleTable.Edit(arena, _contentAttrsWrap).FlexWrap = FlexWrap.Wrap;
        arena.AppendChild(attrCard, _contentAttrsWrap);

        var addAttrRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsAddAttrRow", ClassRow);
        arena.AppendChild(attrCard, addAttrRow);
        _attrNameInput = CreateInlineInput(
            arena, addAttrRow, "DevToolsAttrNameInput",
            _attrNameDraft, "data-key",
            flexGrow: 0.9f,
            commitOnBlur: false,
            onTextChanged: v => _attrNameDraft = v);
        _attrValInput = CreateInlineInput(
            arena, addAttrRow, "DevToolsAttrValInput",
            _attrValDraft, "value",
            flexGrow: 1f,
            commitOnBlur: false,
            onTextChanged: v => _attrValDraft = v,
            onCommit: val =>
            {
                var sel = _agent.Overlay.SelectedNode;
                var k = (_attrNameInput?.Text ?? _attrNameDraft).Trim();
                if (!sel.IsNone && k.Length > 0)
                    ExecuteAndReport(new DevToolsCommandDto("setAttribute", NodeId: sel.RawValue, AttributeName: k, AttributeValue: val));
            });
        AddMiniActionButton(arena, addAttrRow, "DevToolsAddAttrBtn", "+ Attr", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            var k = (_attrNameInput?.Text ?? _attrNameDraft).Trim();
            var v = _attrValInput?.Text ?? _attrValDraft;
            if (!sel.IsNone && k.Length > 0)
                ExecuteAndReport(new DevToolsCommandDto("setAttribute", NodeId: sel.RawValue, AttributeName: k, AttributeValue: v));
        });

        var domCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsDomActionsCard", ClassCard);
        arena.AppendChild(_contentWorkspaceCol, domCard);
        AddTextLine(arena, domCard, ClassCardTitle, "Live DOM Tree Actions");

        var domRow1 = CreateScopedNode(arena, ElementTag.Div, "DevToolsDomRow1", ClassRow);
        arena.AppendChild(domCard, domRow1);
        AddStyleStepButton(arena, domRow1, "+ Child Div", () => InsertChildQuick("div", null));
        AddStyleStepButton(arena, domRow1, "+ Child Text", () => InsertChildQuick("text", "Sample Text"));
        AddStyleStepButton(arena, domRow1, "+ Child Btn", () => InsertChildQuick("button", "Action"));

        var domRow2 = CreateScopedNode(arena, ElementTag.Div, "DevToolsDomRow2", ClassRow);
        arena.AppendChild(domCard, domRow2);
        AddStyleStepButton(arena, domRow2, "Move ↑", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("moveNode", NodeId: sel.RawValue, PositionMode: "up"));
        });
        AddStyleStepButton(arena, domRow2, "Move ↓", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("moveNode", NodeId: sel.RawValue, PositionMode: "down"));
        });
        AddStyleStepButton(arena, domRow2, "Duplicate", () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("duplicateNode", NodeId: sel.RawValue));
        });
        _contentHideBtn = CreateScopedNode(arena, ElementTag.Button, "DevToolsToggleHideBtn", ClassActionBtn);
        arena.SetText(_contentHideBtn, "Hide (H)");
        arena.BindEvent(_contentHideBtn, EventKind.Click, () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("toggleHidden", NodeId: sel.RawValue));
        });
        arena.AppendChild(domRow2, _contentHideBtn);

        var deleteFull = CreateScopedNode(arena, ElementTag.Button, "DevToolsDeleteFullBtn", ClassActionBtn);
        arena.ToggleClass(deleteFull, ClassActionBtnWarn, true);
        arena.SetText(deleteFull, "Delete");
        arena.BindEvent(deleteFull, EventKind.Click, () =>
        {
            var sel = _agent.Overlay.SelectedNode;
            if (!sel.IsNone) ExecuteAndReport(new DevToolsCommandDto("deleteNode", NodeId: sel.RawValue));
        });
        arena.AppendChild(domRow2, deleteFull);
    }

    private void SyncRetainedContentPane(ElementNodeDto? selectedDto)
    {
        if (_arena is null || _contentWorkspaceCol.IsNone || !_arena.IsAlive(_contentWorkspaceCol)) return;

        var hasSel = selectedDto is not null;
        SetDisplayVisible(_arena, _contentEmptyCard, !hasSel);
        SetDisplayVisible(_arena, _contentWorkspaceCol, hasSel);
        if (selectedDto is null) return;

        _arena.SetText(_contentHeaderTitle, $"Element Content (<{selectedDto.Tag}> #{selectedDto.NodeId})");
        _textContentInput?.SyncExternalText(selectedDto.Text ?? string.Empty);
        _nameInput?.SyncExternalText(selectedDto.Name ?? string.Empty);

        // Sync pooled class chips (ZERO DestroySubtree!)
        _arena.SetText(_contentClassesTitle, $"CSS Classes (.cls) ({selectedDto.Classes.Length}) — click chip to remove");
        while (_classChipPool.Count < selectedDto.Classes.Length)
        {
            var idx = _classChipPool.Count;
            var chip = CreateScopedNode(_arena, ElementTag.Button, $"DevToolsPoolCls_{idx}", ClassChip);
            var slot = new PooledRemovableChip { ChipButton = chip };
            _arena.BindEvent(chip, EventKind.Click, () =>
            {
                if (slot.TargetNodeId != 0u && slot.KeyOrClass.Length > 0)
                {
                    ExecuteAndReport(new DevToolsCommandDto("toggleClass", NodeId: slot.TargetNodeId, ClassName: slot.KeyOrClass, Enabled: false));
                }
            });
            _arena.AppendChild(_contentClassesWrap, chip);
            _classChipPool.Add(slot);
        }
        for (var i = 0; i < _classChipPool.Count; i++)
        {
            var slot = _classChipPool[i];
            if (i >= selectedDto.Classes.Length)
            {
                SetDisplayVisible(_arena, slot.ChipButton, false);
                continue;
            }
            slot.TargetNodeId = selectedDto.NodeId;
            slot.KeyOrClass = selectedDto.Classes[i];
            _arena.SetText(slot.ChipButton, $".{selectedDto.Classes[i]} ×");
            SetDisplayVisible(_arena, slot.ChipButton, true);
        }

        // Sync pooled data-* attribute chips (ZERO DestroySubtree!)
        var attrs = selectedDto.Attributes;
        var attrCount = attrs?.Length ?? 0;
        _arena.SetText(_contentAttrsTitle, $"Attributes [data-*] ({attrCount})");
        while (_attrChipPool.Count < attrCount)
        {
            var idx = _attrChipPool.Count;
            var chip = CreateScopedNode(_arena, ElementTag.Button, $"DevToolsPoolAttr_{idx}", ClassChip);
            var slot = new PooledRemovableChip { ChipButton = chip };
            _arena.BindEvent(chip, EventKind.Click, () =>
            {
                if (slot.TargetNodeId != 0u && slot.KeyOrClass.Length > 0)
                {
                    ExecuteAndReport(new DevToolsCommandDto("removeAttribute", NodeId: slot.TargetNodeId, AttributeName: slot.KeyOrClass));
                }
            });
            _arena.AppendChild(_contentAttrsWrap, chip);
            _attrChipPool.Add(slot);
        }
        for (var i = 0; i < _attrChipPool.Count; i++)
        {
            var slot = _attrChipPool[i];
            if (i >= attrCount)
            {
                SetDisplayVisible(_arena, slot.ChipButton, false);
                continue;
            }
            var a = attrs![i];
            slot.TargetNodeId = selectedDto.NodeId;
            slot.KeyOrClass = a.Name;
            _arena.SetText(slot.ChipButton, $"[{a.Name}=\"{Truncate(a.Value, 14)}\"] ×");
            SetDisplayVisible(_arena, slot.ChipButton, true);
        }

        if (!_contentHideBtn.IsNone && _arena.IsAlive(_contentHideBtn))
        {
            _arena.SetText(_contentHideBtn, selectedDto.IsHidden ? "Show (H)" : "Hide (H)");
        }
    }

    // ─── Live Change Ledger Tab ─────────────────────────────────────────────────────────

    private void BuildChangesTab(NodeArena arena, NodeId parent, DevToolsFullSnapshotDto snapshot)
    {
        var changes = snapshot.Changes ?? [];

        var barCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsChangesToolbar", ClassCard);
        arena.AppendChild(parent, barCard);

        var barRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsChangesBarRow", ClassRow);
        arena.AppendChild(barCard, barRow);

        var summaryLbl = CreateScopedNode(arena, ElementTag.Text, "DevToolsChangesSummary", ClassCardTitle);
        StyleResolver.SetInlineStyle(arena, summaryLbl, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(summaryLbl, changes.Length == 0
            ? "Live Change Ledger (0 changes)"
            : FormattableString.Invariant($"Live Change Ledger ({changes.Length} active edit{(changes.Length == 1 ? "" : "s")})"));
        arena.AppendChild(barRow, summaryLbl);

        if (changes.Length > 0)
        {
            AddMiniActionButton(arena, barRow, "DevToolsCopyAiDiff", "Copy for AI", () =>
            {
                var md = _agent.ExportChangesMarkdown();
                if (!string.IsNullOrWhiteSpace(md))
                {
                    Clipboard.SetText(md);
                    SetStatus($"Copied {changes.Length} live change(s) as AI Markdown summary!");
                }
                RequestPanelFrame();
            });

            var revAllBtn = AddMiniActionButton(arena, barRow, "DevToolsRevertAllChanges", "Revert All", () =>
            {
                ExecuteAndReport(new DevToolsCommandDto("revertAllChanges"));
            });
            arena.ToggleClass(revAllBtn, ClassActionBtnWarn, true);
        }

        if (changes.Length == 0)
        {
            var empty = CreateScopedNode(arena, ElementTag.Div, "DevToolsChangesEmpty", ClassCard);
            arena.AppendChild(parent, empty);
            AddTextLine(arena, empty, ClassMetaText, "No runtime changes recorded yet.");
            AddTextLine(arena, empty, ClassMutedText,
                "Edit any property, @param, Box Model edge, or stylesheet rule in the Elements tab to track Old → New values here, jump to .wowui source, or export for AI.");
            return;
        }

        for (var i = 0; i < changes.Length; i++)
        {
            var ch = changes[i];
            var card = CreateScopedNode(arena, ElementTag.Div, $"DevToolsChangeCard_{ch.ChangeId}", ClassCard);
            arena.AppendChild(parent, card);

            var topRow = CreateScopedNode(arena, ElementTag.Div, $"DevToolsChangeTop_{ch.ChangeId}", ClassRow);
            arena.AppendChild(card, topRow);

            var kindPill = CreateScopedNode(arena, ElementTag.Text, $"DevToolsChangeKind_{ch.ChangeId}");
            StyleResolver.SetInlineStyle(arena, kindPill, new InlineStyleBuilder(new StyleDeclaration())
                .Padding(1f, 5f)
                .Background(new ColorRgba(21, 52, 89, 255))
                .BorderRadius(3f)
                .Color(AccentLightBlue)
                .FontSize(9f)
                .Declaration);
            arena.SetText(kindPill, ch.Kind);
            arena.AppendChild(topRow, kindPill);

            var targetBtn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsChangeLocate_{ch.ChangeId}", ClassMiniBtn);
            StyleResolver.SetInlineStyle(arena, targetBtn, new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Background(new ColorRgba(0, 0, 0, 0))
                .Border(0f, new ColorRgba(0, 0, 0, 0))
                .Color(AccentCyan)
                .Declaration);
            arena.SetText(targetBtn, Truncate($"{ch.TargetLabel}  •  {ch.PropertyName}", 42));
            var capNodeId = ch.NodeId;
            arena.BindEvent(targetBtn, EventKind.Click, () =>
            {
                if (capNodeId != 0u)
                {
                    _ = _agent.ExecuteCommand(new DevToolsCommandDto("selectNode", NodeId: capNodeId));
                    SelectTab(DevToolsTab.Elements);
                }
            });
            arena.AppendChild(topRow, targetBtn);

            if (!string.IsNullOrEmpty(ch.SourceFile))
            {
                var fn = Path.GetFileName(ch.SourceFile);
                var loc = ch.SourceLine > 0 ? $"{fn}:{ch.SourceLine} ↗" : $"{fn} ↗";
                var capFile = ch.SourceFile;
                var capLine = ch.SourceLine;
                AddMiniActionButton(arena, topRow, $"DevToolsChangeSrc_{ch.ChangeId}", Truncate(loc, 18), () =>
                {
                    _ = TryOpenSourceLocation(capFile, capLine);
                });
            }

            var capId = ch.ChangeId;
            var revBtn = AddMiniActionButton(arena, topRow, $"DevToolsChangeRev_{ch.ChangeId}", "↺ Revert", () =>
            {
                ExecuteAndReport(new DevToolsCommandDto("revertChange", ChangeId: capId));
            });
            arena.ToggleClass(revBtn, ClassActionBtnWarn, true);

            var diffRow = CreateScopedNode(arena, ElementTag.Div, $"DevToolsChangeDiff_{ch.ChangeId}", ClassRow);
            arena.AppendChild(card, diffRow);

            if (ColorRgba.TryParse(ch.OldValue, out var oldCol))
            {
                AddTinyColorDot(arena, diffRow, oldCol);
            }
            AddTextLine(arena, diffRow, ClassOverriddenText, Truncate(ch.OldValue.Length == 0 ? "(unset)" : ch.OldValue, 22));
            AddTextLine(arena, diffRow, ClassMutedText, "→");
            if (ColorRgba.TryParse(ch.NewValue, out var newCol))
            {
                AddTinyColorDot(arena, diffRow, newCol);
            }
            AddTextLine(arena, diffRow, ClassPropVal, Truncate(ch.NewValue.Length == 0 ? "(unset)" : ch.NewValue, 26));
        }
    }

    private static void AddTinyColorDot(NodeArena arena, NodeId row, ColorRgba col)
    {
        var dot = CreateScopedNode(arena, ElementTag.Div, "ColorDot");
        StyleResolver.SetInlineStyle(arena, dot, new InlineStyleBuilder(new StyleDeclaration())
            .Width(12f)
            .Height(12f)
            .Background(col)
            .Border(1f, new ColorRgba(255, 255, 255, 90))
            .BorderRadius(2f)
            .Declaration);
        SetNoShrink(arena, dot);
        arena.AppendChild(row, dot);
    }

    private static NodeId AddColorSwatchButton(NodeArena arena, NodeId row, string debugName, string hex, Action onClick)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, debugName);
        var swDecl = new InlineStyleBuilder(new StyleDeclaration())
            .FlexGrow(1f)
            .Height(18f)
            .BorderRadius(4f)
            .Border(1f, new ColorRgba(255, 255, 255, 70))
            .Declaration;
        if (ColorRgba.TryParse(hex, out var col)) swDecl.Background = col;
        StyleResolver.SetInlineStyle(arena, btn, swDecl);
        arena.BindEvent(btn, EventKind.Click, onClick);
        arena.AppendChild(row, btn);
        return btn;
    }

    private static void AddStyleStepButton(NodeArena arena, NodeId row, string label, Action onClick)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsStyle_{label}", ClassActionBtn);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, onClick);
        arena.AppendChild(row, btn);
    }

    private void AdjustSelectedOpacity(float delta)
    {
        var sel = _agent.Overlay.SelectedNode;
        if (sel.IsNone || !_agent.Arena.IsAlive(sel)) return;

        var current = _agent.Arena.GetVisualStyle(sel).Opacity;
        var next = Math.Clamp(MathF.Round((current + delta) * 100f) / 100f, 0.2f, 1f);
        ExecuteAndReport(new DevToolsCommandDto(
            "setInlineStyle",
            NodeId: sel.RawValue,
            Property: "opacity",
            Value: next.ToString("0.00", CultureInfo.InvariantCulture)));
    }

    private void AdjustSelectedNumericStyle(string property, float delta, float min, float max, Func<NodeVisualStyle, float> reader)
    {
        var sel = _agent.Overlay.SelectedNode;
        if (sel.IsNone || !_agent.Arena.IsAlive(sel)) return;

        var current = reader(_agent.Arena.GetVisualStyle(sel));
        var next = Math.Clamp(MathF.Round(current + delta), min, max);
        ExecuteAndReport(new DevToolsCommandDto(
            "setInlineStyle",
            NodeId: sel.RawValue,
            Property: property,
            Value: FormattableString.Invariant($"{next:0}px")));
    }

    private void AdjustSelectedPadding(float delta)
    {
        var sel = _agent.Overlay.SelectedNode;
        if (sel.IsNone || !_agent.Arena.IsAlive(sel)) return;

        var current = _agent.Arena.GetBoxModel(sel).Padding.Top;
        var next = Math.Clamp(MathF.Round(current + delta), 0f, 48f);
        ExecuteAndReport(new DevToolsCommandDto(
            "setInlineStyle",
            NodeId: sel.RawValue,
            Property: "padding",
            Value: FormattableString.Invariant($"{next:0}px")));
    }

    // ─── Tokens, Perf, Memory Tabs ──────────────────────────────────────────────────────

    private void BuildTokensTab(NodeArena arena, NodeId parent, DevToolsFullSnapshotDto snapshot)
    {
        var t = snapshot.Theme;

        var metaCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsThemeMeta", ClassCard);
        arena.AppendChild(parent, metaCard);

        AddTextLine(arena, metaCard, ClassCardTitle, FormattableString.Invariant($"Theme Hash: 0x{t.ThemeHash:X8}"));
        AddTextLine(arena, metaCard, ClassMetaText,
            $"Algorithms: {(t.Algorithms.Length > 0 ? string.Join(" + ", t.Algorithms) : "Default")}");
        AddTextLine(arena, metaCard, ClassMutedText,
            FormattableString.Invariant($"Radius: {t.BorderRadius:F0}px | ControlH: {t.ControlHeight:F0}px | PadMD: {t.PaddingMD:F0}px"));

        var switchCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsThemeSwitch", ClassCard);
        arena.AppendChild(parent, switchCard);
        AddTextLine(arena, switchCard, ClassCardTitle, "Live Theme Presets & Motion");

        var btnRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsThemeBtnRow", ClassRow);
        arena.AppendChild(switchCard, btnRow);

        _themeLightButton = CreateThemePresetButton(arena, "Light", "light", !t.IsDark && !t.IsCompact);
        _themeDarkButton = CreateThemePresetButton(arena, "Dark", "dark", t.IsDark && !t.IsCompact);
        _themeCompactButton = CreateThemePresetButton(arena, "Compact", "compact", t.IsCompact);
        var motionBtn = CreateScopedNode(arena, ElementTag.Button, "DevToolsMotionToggle", ClassActionBtn);
        if (t.Motion) arena.ToggleClass(motionBtn, ClassActionBtnActive, true);
        arena.SetText(motionBtn, t.Motion ? "Motion:ON" : "Motion:OFF");
        arena.BindEvent(motionBtn, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("updateTheme", Motion: !t.Motion));
        });

        arena.AppendChild(btnRow, _themeLightButton);
        arena.AppendChild(btnRow, _themeDarkButton);
        arena.AppendChild(btnRow, _themeCompactButton);
        arena.AppendChild(btnRow, motionBtn);

        var brandRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsBrandRow", ClassRow);
        arena.AppendChild(switchCard, brandRow);
        AddTextLine(arena, brandRow, ClassMutedText, "Primary:");

        for (var i = 0; i < BrandColorPalette.Length; i++)
        {
            var hex = BrandColorPalette[i];
            var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsPrimary_{i}");
            var decl = new InlineStyleBuilder(new StyleDeclaration())
                .FlexGrow(1f)
                .Height(22f)
                .BorderRadius(4f)
                .Border(string.Equals(t.ColorPrimary, hex, StringComparison.OrdinalIgnoreCase) ? 2f : 1f, ColorRgba.FromHex("#FFFFFF"))
                .Declaration;
            if (ColorRgba.TryParse(hex, out var col)) decl.Background = col;
            StyleResolver.SetInlineStyle(arena, btn, decl);
            arena.BindEvent(btn, EventKind.Click, () =>
            {
                ExecuteAndReport(new DevToolsCommandDto("updateTheme", PrimaryHex: hex));
            });
            arena.AppendChild(brandRow, btn);
        }

        var swatchCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsSwatchCard", ClassCard);
        arena.AppendChild(parent, swatchCard);
        AddTextLine(arena, swatchCard, ClassCardTitle, "Resolved Design Token Swatches");

        AddTokenSwatch(arena, swatchCard, "ColorPrimary", t.ColorPrimary);
        AddTokenSwatch(arena, swatchCard, "ColorBgContainer", t.ColorBgContainer);
        AddTokenSwatch(arena, swatchCard, "ColorBgLayout", t.ColorBgLayout);
        AddTokenSwatch(arena, swatchCard, "ColorText", t.ColorText);
        AddTokenSwatch(arena, swatchCard, "ColorBorder", t.ColorBorder);
    }

    private NodeId CreateThemePresetButton(NodeArena arena, string label, string preset, bool isActive)
    {
        var btn = CreateScopedNode(arena, ElementTag.Button, $"DevToolsTheme_{preset}", ClassActionBtn);
        if (isActive) arena.ToggleClass(btn, ClassActionBtnActive, true);
        arena.SetText(btn, label);
        arena.BindEvent(btn, EventKind.Click, () =>
        {
            ExecuteAndReport(new DevToolsCommandDto("updateTheme", Preset: preset));
        });
        return btn;
    }

    private static void AddTokenSwatch(NodeArena arena, NodeId card, string tokenName, string hex)
    {
        var row = CreateScopedNode(arena, ElementTag.Div, $"Swatch_{tokenName}", ClassSwatchRow);
        arena.AppendChild(card, row);

        var chip = CreateScopedNode(arena, ElementTag.Div, $"Chip_{tokenName}");
        var decl = new StyleDeclaration();
        var builder = new InlineStyleBuilder(decl)
            .Width(18f)
            .Height(18f)
            .BorderRadius(4f)
            .Border(1f, new ColorRgba(120, 134, 158, 255));
        if (ColorRgba.TryParse(hex, out var color)) builder.Background(color);
        StyleResolver.SetInlineStyle(arena, chip, decl);
        arena.AppendChild(row, chip);

        var nameText = CreateScopedNode(arena, ElementTag.Text, $"SwatchName_{tokenName}", ClassMetaText);
        StyleResolver.SetInlineStyle(arena, nameText, new StyleDeclaration { FlexGrow = 1f });
        arena.SetText(nameText, tokenName);
        arena.AppendChild(row, nameText);

        AddTextLine(arena, row, ClassMutedText, hex);
    }

    private static void BuildPerfTab(NodeArena arena, NodeId parent, DevToolsFullSnapshotDto snapshot)
    {
        var latest = snapshot.RecentFrames.Length > 0
            ? snapshot.RecentFrames[^1]
            : new FrameTelemetryDto(0, 0, 0, 0, 0, 0, 0, 0, snapshot.Memory.ArenaActiveNodes, 0, 0, 0);

        var topCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsPerfSummary", ClassCard);
        arena.AppendChild(parent, topCard);

        var budgetTag = latest.TotalFrameMs <= 8.33 ? "120fps OK" : (latest.TotalFrameMs <= 16.67 ? "60fps OK" : "OVER 16.7ms");
        AddTextLine(arena, topCard, ClassCardTitle,
            FormattableString.Invariant($"FPS: {snapshot.AverageFps:F1} | #{latest.FrameNumber}: {latest.TotalFrameMs:F2} ms [{budgetTag}]"));
        AddTextLine(arena, topCard, ClassMetaText,
            FormattableString.Invariant($"Nodes: {latest.ActiveNodes} | LaidOut: {latest.NodesLaidOut} | DrawCmds: {latest.DrawCommands} | Alloc: {latest.ManagedAllocatedBytesDelta} B"));
        AddTextLine(arena, topCard, ClassMutedText,
            FormattableString.Invariant(
                $"RepaintBoundary: {snapshot.Memory.RepaintBoundaryHitRate * 100.0:F1}% ({snapshot.Memory.RepaintBoundaryCacheHits}H/{snapshot.Memory.RepaintBoundaryCacheMisses}M, {snapshot.Memory.RepaintBoundaryCount} layers)"));

        var timelineCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsPerfTimeline", ClassCard);
        arena.AppendChild(parent, timelineCard);

        var recent = snapshot.RecentFrames;
        var count = Math.Min(recent.Length, 24);
        AddTextLine(arena, timelineCard, ClassCardTitle, FormattableString.Invariant($"Recent Frame Timeline ({count} frames | green <=8.3ms, amber <=16.7ms)"));

        var barsRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsPerfBars");
        var barsDecl = new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow()
            .Height(42f)
            .Gap(2f)
            .Padding(4f)
            .Background(TreeBg)
            .BorderRadius(4f)
            .Declaration;
        barsDecl.AlignItems = (byte)AlignItems.End;
        StyleResolver.SetInlineStyle(arena, barsRow, barsDecl);
        arena.AppendChild(timelineCard, barsRow);

        if (count > 0)
        {
            var start = recent.Length - count;
            var maxMs = 16.7;
            for (var i = start; i < recent.Length; i++)
            {
                if (recent[i].TotalFrameMs > maxMs) maxMs = recent[i].TotalFrameMs;
            }
            var barW = MathF.Max(6f, (BarTrackWidth - 16f - ((count - 1) * 2f)) / Math.Max(count, 1));
            for (var i = start; i < recent.Length; i++)
            {
                var ms = recent[i].TotalFrameMs;
                var h = Math.Clamp((float)(ms / maxMs * 32.0), 4f, 32f);
                var col = ms <= 8.33 ? AccentGreen : (ms <= 16.67 ? AccentAmber : AccentRed);
                var bar = CreateScopedNode(arena, ElementTag.Div, "PerfFrameBar");
                StyleResolver.SetInlineStyle(arena, bar, new InlineStyleBuilder(new StyleDeclaration())
                    .Width(barW)
                    .Height(h)
                    .Background(col)
                    .BorderRadius(2f)
                    .Declaration);
                arena.AppendChild(barsRow, bar);
            }
        }

        var stagesCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsPerfStages", ClassCard);
        arena.AppendChild(parent, stagesCard);
        AddTextLine(arena, stagesCard, ClassCardTitle, "6-Stage Frame Pipeline Breakdown");

        var stageSum = Math.Max(0.0001,
            latest.InputMs + latest.ReactiveFlushMs + latest.StyleMs + latest.LayoutMs + latest.PaintRecordMs + latest.GpuSubmitMs);

        var stackedTrack = CreateScopedNode(arena, ElementTag.Div, "DevToolsPerfStackedTrack");
        StyleResolver.SetInlineStyle(arena, stackedTrack, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow()
            .Height(14f)
            .Background(TreeBg)
            .BorderRadius(4f)
            .Declaration);
        arena.AppendChild(stagesCard, stackedTrack);

        AddStackedSegment(arena, stackedTrack, latest.InputMs / stageSum, StageInputColor);
        AddStackedSegment(arena, stackedTrack, latest.ReactiveFlushMs / stageSum, StageReactiveColor);
        AddStackedSegment(arena, stackedTrack, latest.StyleMs / stageSum, StageStyleColor);
        AddStackedSegment(arena, stackedTrack, latest.LayoutMs / stageSum, StageLayoutColor);
        AddStackedSegment(arena, stackedTrack, latest.PaintRecordMs / stageSum, StagePaintColor);
        AddStackedSegment(arena, stackedTrack, latest.GpuSubmitMs / stageSum, StageGpuColor);

        AddStageRow(arena, stagesCard, "Input", latest.InputMs, stageSum, StageInputColor);
        AddStageRow(arena, stagesCard, "Reactive", latest.ReactiveFlushMs, stageSum, StageReactiveColor);
        AddStageRow(arena, stagesCard, "Style", latest.StyleMs, stageSum, StageStyleColor);
        AddStageRow(arena, stagesCard, "Layout", latest.LayoutMs, stageSum, StageLayoutColor);
        AddStageRow(arena, stagesCard, "Paint", latest.PaintRecordMs, stageSum, StagePaintColor);
        AddStageRow(arena, stagesCard, "GPU", latest.GpuSubmitMs, stageSum, StageGpuColor);
    }

    private static void AddStackedSegment(NodeArena arena, NodeId track, double ratio, ColorRgba color)
    {
        var w = (float)Math.Clamp(ratio * BarTrackWidth, 3.0, BarTrackWidth);
        var seg = CreateScopedNode(arena, ElementTag.Div, "PerfStackedSeg");
        StyleResolver.SetInlineStyle(arena, seg, new InlineStyleBuilder(new StyleDeclaration())
            .Width(w)
            .Height(14f)
            .Background(color)
            .Declaration);
        arena.AppendChild(track, seg);
    }

    private static void AddStageRow(NodeArena arena, NodeId card, string name, double ms, double totalMs, ColorRgba color)
    {
        var ratio = Math.Clamp(ms / totalMs, 0.0, 1.0);
        var row = CreateScopedNode(arena, ElementTag.Div, $"PerfStage_{name}");
        StyleResolver.SetInlineStyle(arena, row, new InlineStyleBuilder(new StyleDeclaration()).FlexColumn().Gap(2f).Declaration);
        arena.AppendChild(card, row);

        AddTextLine(arena, row, ClassMutedText, FormattableString.Invariant($"{name,-9} {ms,6:F3} ms  ({ratio * 100.0,4:F0}%)"));

        var track = CreateScopedNode(arena, ElementTag.Div, $"PerfStageTrack_{name}");
        StyleResolver.SetInlineStyle(arena, track, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().Height(6f).Background(new ColorRgba(29, 36, 50, 255)).BorderRadius(3f).Declaration);
        arena.AppendChild(row, track);

        var fill = CreateScopedNode(arena, ElementTag.Div, $"PerfStageFill_{name}");
        var fillWidth = (float)Math.Clamp(ratio * BarTrackWidth, 4.0, BarTrackWidth);
        StyleResolver.SetInlineStyle(arena, fill, new InlineStyleBuilder(new StyleDeclaration())
            .Width(fillWidth).Height(6f).Background(color).BorderRadius(3f).Declaration);
        arena.AppendChild(track, fill);
    }

    private void BuildMemoryTab(NodeArena arena, NodeId parent, DevToolsFullSnapshotDto snapshot)
    {
        var m = snapshot.Memory;

        var actionCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsMemActions", ClassCard);
        arena.AppendChild(parent, actionCard);

        var btnRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsMemBtnRow", ClassRow);
        arena.AppendChild(actionCard, btnRow);

        ForceGcButtonNode = CreateScopedNode(arena, ElementTag.Button, "DevToolsForceGcBtn", ClassActionBtn);
        arena.SetText(ForceGcButtonNode, "Force GC");
        arena.BindEvent(ForceGcButtonNode, EventKind.Click, () => ExecuteAndReport(new DevToolsCommandDto("forceGc")));
        arena.AppendChild(btnRow, ForceGcButtonNode);

        TakeMemorySnapshotButtonNode = CreateScopedNode(arena, ElementTag.Button, "DevToolsSnapMemBtn", ClassActionBtn);
        if (BaselineMemorySnapshot is not null) arena.ToggleClass(TakeMemorySnapshotButtonNode, ClassActionBtnActive, true);
        arena.SetText(TakeMemorySnapshotButtonNode, "Take Snapshot");
        arena.BindEvent(TakeMemorySnapshotButtonNode, EventKind.Click, () =>
        {
            BaselineMemorySnapshot = m;
            Refresh(ignorePause: true);
        });
        arena.AppendChild(btnRow, TakeMemorySnapshotButtonNode);

        var clearSnapBtn = CreateScopedNode(arena, ElementTag.Button, "DevToolsClearSnapBtn", ClassActionBtn);
        arena.SetText(clearSnapBtn, "Clear Diff");
        arena.BindEvent(clearSnapBtn, EventKind.Click, () =>
        {
            BaselineMemorySnapshot = null;
            Refresh(ignorePause: true);
        });
        arena.AppendChild(btnRow, clearSnapBtn);

        if (BaselineMemorySnapshot is { } b)
        {
            var dHeapKb = (m.ManagedHeapBytes - b.ManagedHeapBytes) / 1024.0;
            var dNodes = m.ArenaActiveNodes - b.ArenaActiveNodes;
            var dEffects = m.ActiveReactiveEffects - b.ActiveReactiveEffects;
            var dTexKb = (m.GpuTextureMemoryBytes - b.GpuTextureMemoryBytes) / 1024.0;
            AddTextLine(arena, actionCard, ClassMetaText,
                FormattableString.Invariant($"Δ Diff: Heap {dHeapKb:+0.0;-0.0;0.0} KB | Nodes {dNodes:+0;-0;0} | Effects {dEffects:+0;-0;0} | Tex {dTexKb:+0.0;-0.0;0.0} KB"));
        }

        var gcCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsMemGc", ClassCard);
        arena.AppendChild(parent, gcCard);
        AddTextLine(arena, gcCard, ClassCardTitle, "Process Working Set & Managed GC");
        AddTextLine(arena, gcCard, ClassMetaText,
            FormattableString.Invariant($"Heap: {m.ManagedHeapBytes / 1024.0:F1} KB | WorkingSet: {m.ProcessWorkingSetBytes / (1024.0 * 1024.0):F1} MB | Load: {m.GcMemoryLoadPercent}%"));
        AddTextLine(arena, gcCard, ClassMutedText,
            FormattableString.Invariant($"GC Gen0:{m.Gen0Collections}  Gen1:{m.Gen1Collections}  Gen2:{m.Gen2Collections} | TotalAlloc: {m.TotalAllocatedBytes / 1024.0:F0} KB"));

        var arenaCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsMemArena", ClassCard);
        arena.AppendChild(parent, arenaCard);
        AddTextLine(arena, arenaCard, ClassCardTitle, "Arena, StyleCache & GPU Resources");
        var arenaRatio = m.ArenaCapacity > 0 ? (double)m.ArenaActiveNodes / m.ArenaCapacity : 0.0;
        AddProgressBarRow(arena, arenaCard,
            FormattableString.Invariant($"Arena: {m.ArenaActiveNodes}/{m.ArenaCapacity} ({arenaRatio * 100.0:F0}%)"),
            arenaRatio, AccentGreen);

        var texRatio = m.GpuTextureCacheMaxBytes > 0 ? (double)m.GpuTextureMemoryBytes / m.GpuTextureCacheMaxBytes : 0.0;
        AddTextLine(arena, arenaCard, ClassMetaText,
            FormattableString.Invariant($"GPU: {m.GpuBackendName} | Tex: {m.GpuCachedTextures} ({m.GpuTextureMemoryBytes / 1024.0:F1} KB, {texRatio * 100.0:F1}%)"));
        AddTextLine(arena, arenaCard, ClassMutedText,
            FormattableString.Invariant($"StyleCache: {m.CachedStyleSheets} ({m.StyleCacheHits}H/{m.StyleCacheMisses}M) | Effects: {m.ActiveReactiveEffects} | DLs: {m.GpuCachedDisplayLists}"));

        var trendCard = CreateScopedNode(arena, ElementTag.Div, "DevToolsMemTrend", ClassCard);
        arena.AppendChild(parent, trendCard);
        var trend = snapshot.MemoryTrend ?? [];
        AddTextLine(arena, trendCard, ClassMutedText, FormattableString.Invariant($"Managed Heap Trend ({trend.Length} samples)"));

        var barsRow = CreateScopedNode(arena, ElementTag.Div, "DevToolsMemTrendBars");
        var barsDecl = new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().Height(40f).Gap(2f).Padding(4f).Background(TreeBg).BorderRadius(4f).Declaration;
        barsDecl.AlignItems = (byte)AlignItems.End;
        StyleResolver.SetInlineStyle(arena, barsRow, barsDecl);
        arena.AppendChild(trendCard, barsRow);

        var count = Math.Min(trend.Length, 28);
        if (count > 0)
        {
            var start = trend.Length - count;
            long maxHeap = 1;
            for (var i = start; i < trend.Length; i++)
            {
                if (trend[i].ManagedHeapBytes > maxHeap) maxHeap = trend[i].ManagedHeapBytes;
            }
            var barWidth = MathF.Max(6f, (BarTrackWidth - 16f - ((count - 1) * 2f)) / Math.Max(count, 1));
            for (var i = start; i < trend.Length; i++)
            {
                var h = Math.Clamp((float)((double)trend[i].ManagedHeapBytes / maxHeap * 30.0), 4f, 30f);
                var bar = CreateScopedNode(arena, ElementTag.Div, "MemTrendBar");
                StyleResolver.SetInlineStyle(arena, bar, new InlineStyleBuilder(new StyleDeclaration())
                    .Width(barWidth).Height(h).Background(AccentBlue).BorderRadius(2f).Declaration);
                arena.AppendChild(barsRow, bar);
            }
        }
    }

    private static void AddProgressBarRow(NodeArena arena, NodeId card, string labelText, double ratio, ColorRgba color)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        var row = CreateScopedNode(arena, ElementTag.Div, "DevToolsProgressRow");
        StyleResolver.SetInlineStyle(arena, row, new InlineStyleBuilder(new StyleDeclaration()).FlexColumn().Gap(2f).Declaration);
        arena.AppendChild(card, row);

        AddTextLine(arena, row, ClassMutedText, labelText);

        var track = CreateScopedNode(arena, ElementTag.Div, "DevToolsProgressTrack");
        StyleResolver.SetInlineStyle(arena, track, new InlineStyleBuilder(new StyleDeclaration())
            .FlexRow().Height(6f).Background(new ColorRgba(29, 36, 50, 255)).BorderRadius(3f).Declaration);
        arena.AppendChild(row, track);

        var fill = CreateScopedNode(arena, ElementTag.Div, "DevToolsProgressFill");
        var fillWidth = (float)Math.Clamp(clamped * BarTrackWidth, 4.0, BarTrackWidth);
        StyleResolver.SetInlineStyle(arena, fill, new InlineStyleBuilder(new StyleDeclaration())
            .Width(fillWidth).Height(6f).Background(color).BorderRadius(3f).Declaration);
        arena.AppendChild(track, fill);
    }
}
