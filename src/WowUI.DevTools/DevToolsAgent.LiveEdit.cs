using System.Globalization;
using System.Text;
using WowUI.Core;
using WowUI.DevTools.Protocol;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.DevTools;

public sealed partial class DevToolsAgent
{
    private const int MaxUndoHistory = 64;

    private sealed class NodeEditState
    {
        public bool HasBaseline;
        public ExtendedLayoutStyle Baseline;
        public Dictionary<string, string>? ActiveExtProps;
        public Dictionary<string, StyleOverrideDto>? DisabledInline;

        public bool IsEmpty => (ActiveExtProps is null || ActiveExtProps.Count == 0)
            && (DisabledInline is null || DisabledInline.Count == 0);
    }

    private sealed class RuleEditState
    {
        public StyleDeclaration? OriginalSnapshot;
        public Dictionary<string, string>? DisabledProps;
    }

    private sealed class UndoEntry(string label, Action undoAction, Action redoAction)
    {
        public string Label { get; } = label;
        public Action UndoAction { get; } = undoAction;
        public Action RedoAction { get; } = redoAction;
    }

    private readonly Dictionary<uint, NodeEditState> _nodeEdits = new();
    private readonly Dictionary<ulong, RuleEditState> _ruleEdits = new();
    private readonly List<UndoEntry> _undoStack = new(16);
    private readonly List<UndoEntry> _redoStack = new(16);
    private bool _isReplayingHistory;

    /// <summary>True when at least one DevTools edit can be undone.</summary>
    public bool CanUndo => _undoStack.Count > 0;

    /// <summary>True when at least one undone DevTools edit can be redone.</summary>
    public bool CanRedo => _redoStack.Count > 0;

    /// <summary>Human-readable label of the most recent undoable DevTools edit, or null.</summary>
    public string? LastUndoLabel => _undoStack.Count > 0 ? _undoStack[^1].Label : null;

    /// <summary>Human-readable label of the most recent redoable DevTools edit, or null.</summary>
    public string? LastRedoLabel => _redoStack.Count > 0 ? _redoStack[^1].Label : null;

    private static ulong PackRuleKey(ushort scopeId, int sheetIndex, int ruleIndex)
        => ((ulong)scopeId << 48) | (((ulong)(uint)(sheetIndex + 1) & 0xFFFFFFUL) << 24) | ((uint)ruleIndex & 0xFFFFFFUL);

    private void RecordUndo(string label, Action undoAction, Action redoAction)
    {
        if (_isReplayingHistory) return;
        _redoStack.Clear();
        if (_undoStack.Count >= MaxUndoHistory)
        {
            _undoStack.RemoveAt(0);
        }
        _undoStack.Add(new UndoEntry(label, undoAction, redoAction));
    }

    private NodeEditState GetOrCreateNodeEdit(NodeId target)
    {
        if (!_nodeEdits.TryGetValue(target.RawValue, out var st))
        {
            st = new NodeEditState();
            _nodeEdits[target.RawValue] = st;
        }
        return st;
    }

    private void PruneNodeEditIfEmpty(uint rawId)
    {
        if (_nodeEdits.TryGetValue(rawId, out var st) && st.IsEmpty)
        {
            _nodeEdits.Remove(rawId);
        }
    }

    private void RecordNodeStyleUndo(
        string label,
        NodeId target,
        StyleDeclaration? beforeDecl,
        NodeVisualStyle beforeVisual,
        ExtendedLayoutStyle beforeExt,
        StyleDeclaration? afterDecl,
        NodeVisualStyle afterVisual,
        ExtendedLayoutStyle afterExt)
    {
        RecordUndo(label,
            () => RestoreNodeVisualAndLayout(target, beforeDecl, beforeVisual, beforeExt),
            () => RestoreNodeVisualAndLayout(target, afterDecl, afterVisual, afterExt));
    }

    private void RestoreNodeVisualAndLayout(
        NodeId target,
        StyleDeclaration? decl,
        NodeVisualStyle visual,
        ExtendedLayoutStyle ext)
    {
        if (!_arena.IsAlive(target)) return;
        StyleResolver.SetInlineStyle(_arena, target, decl?.Clone());
        StyleResolver.SetInlineTransform(_arena, target, visual.TranslateX, visual.TranslateY, visual.Opacity);
        LayoutStyleTable.SetStyle(_arena, target, in ext);
        StyleResolver.ResolveNode(_arena, target);
        MarkNodeAndParentLayoutDirty(target);
        _pipeline.RequestFrame();
    }

    private bool TryExecuteExtendedCommand(string rawCmd, DevToolsCommandDto command, NodeId root, out DevToolsCommandResultDto result)
    {
        if (rawCmd.Equals("applyCssText", StringComparison.OrdinalIgnoreCase)) { result = HandleApplyCssText(command); return true; }
        if (rawCmd.Equals("toggleInlineProperty", StringComparison.OrdinalIgnoreCase)) { result = HandleToggleInlineProperty(command); return true; }
        if (rawCmd.Equals("setRuleStyle", StringComparison.OrdinalIgnoreCase)) { result = HandleSetRuleStyle(command, root); return true; }
        if (rawCmd.Equals("toggleRuleProperty", StringComparison.OrdinalIgnoreCase)) { result = HandleToggleRuleProperty(command, root); return true; }
        if (rawCmd.Equals("removeRuleProperty", StringComparison.OrdinalIgnoreCase)) { result = HandleRemoveRuleProperty(command, root); return true; }
        if (rawCmd.Equals("resetRuleStyle", StringComparison.OrdinalIgnoreCase)) { result = HandleResetRuleStyle(command, root); return true; }
        if (rawCmd.Equals("setName", StringComparison.OrdinalIgnoreCase)) { result = HandleSetName(command); return true; }
        if (rawCmd.Equals("setAttribute", StringComparison.OrdinalIgnoreCase)) { result = HandleSetAttribute(command); return true; }
        if (rawCmd.Equals("removeAttribute", StringComparison.OrdinalIgnoreCase)) { result = HandleRemoveAttribute(command); return true; }
        if (rawCmd.Equals("toggleHidden", StringComparison.OrdinalIgnoreCase)) { result = HandleToggleHidden(command); return true; }
        if (rawCmd.Equals("insertElement", StringComparison.OrdinalIgnoreCase)) { result = HandleInsertElement(command, root); return true; }
        if (rawCmd.Equals("duplicateNode", StringComparison.OrdinalIgnoreCase)) { result = HandleDuplicateNode(command, root); return true; }
        if (rawCmd.Equals("deleteNode", StringComparison.OrdinalIgnoreCase)) { result = HandleDeleteNode(command, root); return true; }
        if (rawCmd.Equals("moveNode", StringComparison.OrdinalIgnoreCase)) { result = HandleMoveNode(command); return true; }
        if (rawCmd.Equals("exportCss", StringComparison.OrdinalIgnoreCase)) { result = HandleExportCss(command); return true; }
        if (rawCmd.Equals("undo", StringComparison.OrdinalIgnoreCase)) { result = HandleUndo(command); return true; }
        if (rawCmd.Equals("redo", StringComparison.OrdinalIgnoreCase)) { result = HandleRedo(command); return true; }
        if (rawCmd.Equals("revertChange", StringComparison.OrdinalIgnoreCase)) { result = HandleRevertChange(command); return true; }
        if (rawCmd.Equals("revertAllChanges", StringComparison.OrdinalIgnoreCase)) { result = HandleRevertAllChanges(command); return true; }
        if (rawCmd.Equals("setPopupFreeze", StringComparison.OrdinalIgnoreCase)) { result = HandleSetPopupFreeze(command); return true; }
        if (rawCmd.Equals("setAnimationClock", StringComparison.OrdinalIgnoreCase)) { result = HandleSetAnimationClock(command); return true; }
        if (rawCmd.Equals("stepAnimationClock", StringComparison.OrdinalIgnoreCase)) { result = HandleStepAnimationClock(command); return true; }
        if (rawCmd.Equals("cyclePickLayer", StringComparison.OrdinalIgnoreCase)) { result = HandleCyclePickLayer(command); return true; }
        if (rawCmd.Equals("setComponentProperty", StringComparison.OrdinalIgnoreCase)) { result = HandleSetComponentProperty(command); return true; }

        result = default!;
        return false;
    }

    private DevToolsCommandResultDto ApplySingleInlineProperty(
        NodeId target,
        string rawProp,
        string rawValue,
        DevToolsCommandDto command,
        bool recordUndo = true,
        bool recordLedger = true)
    {
        var prop = (rawProp ?? string.Empty).Trim();
        var val = (rawValue ?? string.Empty).Trim();
        if (prop.Length == 0)
        {
            return new DevToolsCommandResultDto(false, command.Command, "Property name cannot be empty.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var canonical = DevToolsCssEngine.NormalizePropertyName(prop);
        var prevValForLedger = ReadActiveInlinePropertyValue(target, canonical) ?? string.Empty;
        var beforeDecl = StyleResolver.GetInlineStyle(_arena, target);
        var beforeVisual = _arena.GetVisualStyle(target);
        var beforeExt = LayoutStyleTable.GetStyle(_arena, target);

        if (_nodeEdits.TryGetValue(target.RawValue, out var existEdit) && existEdit.DisabledInline is not null)
        {
            existEdit.DisabledInline.Remove(canonical);
            PruneNodeEditIfEmpty(target.RawValue);
        }

        if (canonical == "opacity")
        {
            if (!DevToolsCssEngine.TryParseNumber(val, allowPxSuffix: false, out var opacity))
                return InvalidStyleValue(command, prop, val);
            var clamped = Math.Clamp(opacity, 0f, 1f);
            StyleResolver.SetInlineTransform(_arena, target, beforeVisual.TranslateX, beforeVisual.TranslateY, clamped);
            _pipeline.RequestFrame();
            if (recordUndo)
            {
                RecordNodeStyleUndo($"style opacity:{clamped:0.##}", target, beforeDecl, beforeVisual, beforeExt,
                    StyleResolver.GetInlineStyle(_arena, target), _arena.GetVisualStyle(target), LayoutStyleTable.GetStyle(_arena, target));
            }
            var formattedOp = clamped.ToString("0.###", CultureInfo.InvariantCulture);
            if (recordLedger) RecordInlineStyleInLedger(target, canonical, prevValForLedger, formattedOp);
            return StyleApplied(command, target, prop, formattedOp);
        }

        if (canonical is "translate-x" or "translate-y")
        {
            if (!DevToolsCssEngine.TryParseNumber(val, allowPxSuffix: true, out var delta))
                return InvalidStyleValue(command, prop, val);
            var tx = canonical == "translate-x" ? delta : beforeVisual.TranslateX;
            var ty = canonical == "translate-y" ? delta : beforeVisual.TranslateY;
            StyleResolver.SetInlineTransform(_arena, target, tx, ty, beforeVisual.Opacity);
            _pipeline.RequestFrame();
            if (recordUndo)
            {
                RecordNodeStyleUndo($"style {canonical}:{val}", target, beforeDecl, beforeVisual, beforeExt,
                    StyleResolver.GetInlineStyle(_arena, target), _arena.GetVisualStyle(target), LayoutStyleTable.GetStyle(_arena, target));
            }
            if (recordLedger) RecordInlineStyleInLedger(target, canonical, prevValForLedger, val);
            return StyleApplied(command, target, prop, val);
        }

        var isReverseFlexDir = canonical == "flex-direction"
            && (val.Equals("row-reverse", StringComparison.OrdinalIgnoreCase) || val.Equals("column-reverse", StringComparison.OrdinalIgnoreCase));

        if (DevToolsCssEngine.IsExtendedLayoutProperty(canonical) || isReverseFlexDir)
        {
            var st = GetOrCreateNodeEdit(target);
            if (!st.HasBaseline)
            {
                st.Baseline = beforeExt;
                st.HasBaseline = true;
            }
            ref var ext = ref LayoutStyleTable.Edit(_arena, target);
            if (!DevToolsCssEngine.TryApplyToExtendedLayout(ref ext, canonical, val, out var extErr))
            {
                return new DevToolsCommandResultDto(false, command.Command, extErr, command.RequestId, Overlay.SelectedNode.RawValue);
            }
            (st.ActiveExtProps ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[canonical] = val;
            var afterExt = ext;
            MarkNodeAndParentLayoutDirty(target);
            _pipeline.RequestFrame();

            if (recordUndo)
            {
                RecordNodeStyleUndo($"style {canonical}:{val}", target, beforeDecl, beforeVisual, beforeExt,
                    StyleResolver.GetInlineStyle(_arena, target), _arena.GetVisualStyle(target), afterExt);
            }
            if (recordLedger) RecordInlineStyleInLedger(target, canonical, prevValForLedger, val);
            return StyleApplied(command, target, prop, val);
        }

        if (canonical == "flex-direction"
            && _nodeEdits.TryGetValue(target.RawValue, out var fdSt)
            && fdSt.ActiveExtProps is not null
            && fdSt.ActiveExtProps.Remove("flex-direction"))
        {
            ref var fdExt = ref LayoutStyleTable.Edit(_arena, target);
            DevToolsCssEngine.RestoreExtendedProperty(ref fdExt, in fdSt.Baseline, "flex-direction");
            PruneNodeEditIfEmpty(target.RawValue);
        }

        var decl = beforeDecl?.Clone() ?? new StyleDeclaration();
        if (!DevToolsCssEngine.TryApplyToStyleDeclaration(decl, canonical, val, _arena, target, out var errMsg))
        {
            return new DevToolsCommandResultDto(false, command.Command, errMsg, command.RequestId, Overlay.SelectedNode.RawValue);
        }

        StyleResolver.SetInlineStyle(_arena, target, decl);
        _arena.MarkDirty(target, DirtyFlags.Layout | DirtyFlags.Paint);
        _pipeline.RequestFrame();

        if (recordUndo)
        {
            RecordNodeStyleUndo($"style {canonical}:{val}", target, beforeDecl, beforeVisual, beforeExt,
                decl.Clone(), _arena.GetVisualStyle(target), LayoutStyleTable.GetStyle(_arena, target));
        }
        if (recordLedger) RecordInlineStyleInLedger(target, canonical, prevValForLedger, val);

        return StyleApplied(command, target, prop, val);
    }

    private DevToolsCommandResultDto HandleApplyCssText(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "applyCssText", out var target, out var err)) return err!;
        var pairs = DevToolsCssEngine.ParseCssDeclarationBlock(command.CssText ?? command.Value ?? string.Empty);
        if (pairs.Count == 0)
        {
            return new DevToolsCommandResultDto(false, "applyCssText", "No valid 'property: value' declarations found.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var beforeDecl = StyleResolver.GetInlineStyle(_arena, target);
        var beforeVisual = _arena.GetVisualStyle(target);
        var beforeExt = LayoutStyleTable.GetStyle(_arena, target);
        var appliedCount = 0;
        string? firstErr = null;

        for (var i = 0; i < pairs.Count; i++)
        {
            var (p, v) = pairs[i];
            var subRes = ApplySingleInlineProperty(target, p, v, command, recordUndo: false);
            if (subRes.Success) appliedCount++;
            else firstErr ??= subRes.Message;
        }

        if (appliedCount == 0)
        {
            return new DevToolsCommandResultDto(false, "applyCssText", firstErr ?? "Failed to apply declarations.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        RecordNodeStyleUndo($"paste {appliedCount} CSS decl(s)", target, beforeDecl, beforeVisual, beforeExt,
            StyleResolver.GetInlineStyle(_arena, target), _arena.GetVisualStyle(target), LayoutStyleTable.GetStyle(_arena, target));

        var msg = firstErr is not null
            ? $"Applied {appliedCount}/{pairs.Count} declaration(s) (skipped: {firstErr})."
            : $"Applied {appliedCount} CSS declaration(s) to {target}.";
        return new DevToolsCommandResultDto(true, "applyCssText", msg, command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleToggleInlineProperty(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "toggleInlineProperty", out var target, out var err)) return err!;
        var rawProp = (command.Property ?? string.Empty).Trim();
        if (rawProp.Length == 0)
        {
            return new DevToolsCommandResultDto(false, "toggleInlineProperty", "Property is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var canonical = DevToolsCssEngine.NormalizePropertyName(rawProp);
        StyleOverrideDto? savedEntry = null;
        var hasDisabled = _nodeEdits.TryGetValue(target.RawValue, out var editSt)
            && editSt.DisabledInline is not null
            && editSt.DisabledInline.TryGetValue(canonical, out savedEntry);

        var wantEnabled = command.Enabled ?? hasDisabled;
        if (wantEnabled)
        {
            if (!hasDisabled || savedEntry is null)
            {
                return new DevToolsCommandResultDto(true, "toggleInlineProperty", $"{rawProp} is already enabled.", command.RequestId, Overlay.SelectedNode.RawValue);
            }

            editSt!.DisabledInline!.Remove(canonical);
            PruneNodeEditIfEmpty(target.RawValue);

            var res = ApplySingleInlineProperty(target, savedEntry.Property, savedEntry.Value, command, recordUndo: true);
            return res with { Command = "toggleInlineProperty", Message = $"Enabled {savedEntry.Property}: {savedEntry.Value}." };
        }
        else
        {
            var currentVal = ReadActiveInlinePropertyValue(target, canonical);
            if (currentVal is null)
            {
                return new DevToolsCommandResultDto(false, "toggleInlineProperty", $"Inline property '{rawProp}' is not currently active.", command.RequestId, Overlay.SelectedNode.RawValue);
            }

            var beforeDecl = StyleResolver.GetInlineStyle(_arena, target);
            var beforeVisual = _arena.GetVisualStyle(target);
            var beforeExt = LayoutStyleTable.GetStyle(_arena, target);

            var st = GetOrCreateNodeEdit(target);
            (st.DisabledInline ??= new Dictionary<string, StyleOverrideDto>(StringComparer.OrdinalIgnoreCase))[canonical] = new StyleOverrideDto(rawProp, currentVal, Enabled: false);

            RemoveInlinePropertyCore(target, canonical);
            RecordNodeStyleUndo($"disable {rawProp}", target, beforeDecl, beforeVisual, beforeExt,
                StyleResolver.GetInlineStyle(_arena, target), _arena.GetVisualStyle(target), LayoutStyleTable.GetStyle(_arena, target));

            return new DevToolsCommandResultDto(true, "toggleInlineProperty", $"Disabled {rawProp} (uncheck).", command.RequestId, Overlay.SelectedNode.RawValue);
        }
    }

    private string? ReadActiveInlinePropertyValue(NodeId target, string canonical)
    {
        if (canonical == "opacity") return FormattableString.Invariant($"{_arena.GetVisualStyle(target).Opacity:0.##}");
        if (canonical == "translate-x") return DevToolsCssEngine.FormatPx(_arena.GetVisualStyle(target).TranslateX);
        if (canonical == "translate-y") return DevToolsCssEngine.FormatPx(_arena.GetVisualStyle(target).TranslateY);
        if (_nodeEdits.TryGetValue(target.RawValue, out var st)
            && st.ActiveExtProps is not null
            && st.ActiveExtProps.TryGetValue(canonical, out var extVal))
        {
            return extVal;
        }
        var decl = StyleResolver.GetInlineStyle(_arena, target);
        return decl is not null ? DevToolsCssEngine.ReadFromStyleDeclaration(decl, canonical) : null;
    }

    private void RemoveInlinePropertyCore(NodeId target, string canonical)
    {
        if (canonical is "opacity" or "translate-x" or "translate-y")
        {
            var visual = _arena.GetVisualStyle(target);
            var tx = canonical == "translate-x" ? 0f : visual.TranslateX;
            var ty = canonical == "translate-y" ? 0f : visual.TranslateY;
            var op = canonical == "opacity" ? 1f : visual.Opacity;
            StyleResolver.SetInlineTransform(_arena, target, tx, ty, op);
        }

        if (_nodeEdits.TryGetValue(target.RawValue, out var st)
            && st.ActiveExtProps is not null
            && st.ActiveExtProps.Remove(canonical))
        {
            ref var ext = ref LayoutStyleTable.Edit(_arena, target);
            DevToolsCssEngine.RestoreExtendedProperty(ref ext, in st.Baseline, canonical);
            PruneNodeEditIfEmpty(target.RawValue);
            MarkNodeAndParentLayoutDirty(target);
        }

        var decl = StyleResolver.GetInlineStyle(_arena, target);
        if (decl is not null)
        {
            _ = DevToolsCssEngine.TryRemoveFromStyleDeclaration(decl, canonical);
            StyleResolver.SetInlineStyle(_arena, target, decl);
        }

        StyleResolver.ResolveNode(_arena, target);
        _arena.MarkDirty(target, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
        _pipeline.RequestFrame();
        _changeLedger.RemoveByKey($"inline:{target.RawValue}:{canonical}");
    }

    private void ClearExtendedAndDisabledOverrides(NodeId target)
    {
        if (_nodeEdits.Remove(target.RawValue, out var st) && st.HasBaseline)
        {
            LayoutStyleTable.SetStyle(_arena, target, in st.Baseline);
            MarkNodeAndParentLayoutDirty(target);
        }
    }

    private void MarkNodeAndParentLayoutDirty(NodeId target)
    {
        _arena.MarkDirty(target, DirtyFlags.Layout | DirtyFlags.Paint);
        var parent = _arena.GetTopology(target).Parent;
        if (!parent.IsNone && _arena.IsAlive(parent))
        {
            _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
        }
    }

    // ─── Matched Stylesheet Rule Live Editing ───────────────────────────────────────────

    private bool TryResolveRuleAddress(
        DevToolsCommandDto command,
        string cmdName,
        out ushort scopeId,
        out int sheetIndex,
        out int ruleIndex,
        out ulong ruleKey,
        out DevToolsCommandResultDto? error)
    {
        scopeId = 0;
        sheetIndex = -1;
        ruleIndex = -1;
        ruleKey = 0;
        error = null;
        if (!command.RuleIndex.HasValue || command.RuleIndex.Value < 0)
        {
            error = new DevToolsCommandResultDto(false, cmdName, $"{cmdName} requires a valid ruleIndex.", command.RequestId, Overlay.SelectedNode.RawValue);
            return false;
        }
        scopeId = command.ScopeId ?? (ushort)0;
        sheetIndex = command.SheetIndex ?? (scopeId != 0 ? -1 : 0);
        ruleIndex = command.RuleIndex.Value;
        ruleKey = PackRuleKey(scopeId, sheetIndex, ruleIndex);
        return true;
    }

    private RuleEditState EnsureOriginalRuleSnapshot(ushort scopeId, int sheetIndex, int ruleIndex, ulong ruleKey)
    {
        if (!_ruleEdits.TryGetValue(ruleKey, out var st))
        {
            st = new RuleEditState
            {
                OriginalSnapshot = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex)
            };
            _ruleEdits[ruleKey] = st;
        }
        return st;
    }

    private void ApplyRuleSnapshotAndResolve(ushort scopeId, int sheetIndex, int ruleIndex, StyleDeclaration snapshot, NodeId root)
    {
        if (StyleResolver.TryEditStyleRule(_arena, scopeId, sheetIndex, ruleIndex, d => d.CopyFrom(snapshot)))
        {
            ReResolveAfterRuleEdit(root);
        }
    }

    private void ReResolveAfterRuleEdit(NodeId root)
    {
        var effectiveRoot = !root.IsNone && _arena.IsAlive(root) ? root : InspectedRoot;
        if (!effectiveRoot.IsNone && _arena.IsAlive(effectiveRoot))
        {
            StyleResolver.ResolveTree(_arena, effectiveRoot);
            _arena.MarkDirty(effectiveRoot, DirtyFlags.Layout | DirtyFlags.Paint);
        }
        _pipeline.RequestFrame();
    }

    private DevToolsCommandResultDto HandleSetRuleStyle(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveRuleAddress(command, "setRuleStyle", out var scopeId, out var sheetIndex, out var ruleIndex, out var ruleKey, out var err)) return err!;
        var rawProp = (command.Property ?? string.Empty).Trim();
        var rawVal = (command.Value ?? string.Empty).Trim();
        if (rawProp.Length == 0)
        {
            return new DevToolsCommandResultDto(false, "setRuleStyle", "Property is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var canonical = DevToolsCssEngine.NormalizePropertyName(rawProp);
        var beforeDecl = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
        if (beforeDecl is null)
        {
            return new DevToolsCommandResultDto(false, "setRuleStyle", "Target stylesheet rule could not be resolved.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var testClone = beforeDecl.Clone();
        if (!DevToolsCssEngine.TryApplyToStyleDeclaration(testClone, canonical, rawVal, _arena, NodeId.None, out var parseErr))
        {
            return new DevToolsCommandResultDto(false, "setRuleStyle", parseErr, command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var st = EnsureOriginalRuleSnapshot(scopeId, sheetIndex, ruleIndex, ruleKey);
        st.DisabledProps?.Remove(canonical);

        if (!StyleResolver.TryEditStyleRule(_arena, scopeId, sheetIndex, ruleIndex, d => d.CopyFrom(testClone)))
        {
            return new DevToolsCommandResultDto(false, "setRuleStyle", "Failed to apply edit to stylesheet rule.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        ReResolveAfterRuleEdit(root);
        var afterDecl = testClone.Clone();
        RecordUndo($"rule {canonical}:{rawVal}",
            () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, beforeDecl, root),
            () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, afterDecl, root));

        var origVal = st.OriginalSnapshot is not null
            ? (DevToolsCssEngine.ReadFromStyleDeclaration(st.OriginalSnapshot, canonical) ?? string.Empty)
            : (DevToolsCssEngine.ReadFromStyleDeclaration(beforeDecl, canonical) ?? string.Empty);
        LookupRuleOrigin(scopeId, sheetIndex, ruleIndex, out var ruleSelector, out var ruleSrcFile, out var ruleSrcLine);
        _changeLedger.RecordOrUpdate(
            $"rule:{ruleKey}:{canonical}",
            "RuleStyle",
            Overlay.SelectedNode.RawValue,
            ruleSelector,
            canonical,
            origVal,
            rawVal,
            () =>
            {
                if (st.OriginalSnapshot is not null)
                {
                    var curClone = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
                    if (curClone is not null)
                    {
                        var origPropVal = DevToolsCssEngine.ReadFromStyleDeclaration(st.OriginalSnapshot, canonical);
                        if (origPropVal is not null)
                        {
                            _ = DevToolsCssEngine.TryApplyToStyleDeclaration(curClone, canonical, origPropVal, _arena, NodeId.None, out _);
                        }
                        else
                        {
                            _ = DevToolsCssEngine.TryRemoveFromStyleDeclaration(curClone, canonical);
                        }
                        ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, curClone, root);
                    }
                }
            },
            ruleSrcFile,
            ruleSrcLine);

        return new DevToolsCommandResultDto(true, "setRuleStyle", $"Updated matched rule {canonical}: {rawVal}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleToggleRuleProperty(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveRuleAddress(command, "toggleRuleProperty", out var scopeId, out var sheetIndex, out var ruleIndex, out var ruleKey, out var err)) return err!;
        var rawProp = (command.Property ?? string.Empty).Trim();
        if (rawProp.Length == 0)
        {
            return new DevToolsCommandResultDto(false, "toggleRuleProperty", "Property is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var canonical = DevToolsCssEngine.NormalizePropertyName(rawProp);
        var beforeDecl = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
        if (beforeDecl is null)
        {
            return new DevToolsCommandResultDto(false, "toggleRuleProperty", "Target stylesheet rule not found.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var st = EnsureOriginalRuleSnapshot(scopeId, sheetIndex, ruleIndex, ruleKey);
        string? savedVal = null;
        var hasDisabled = st.DisabledProps is not null && st.DisabledProps.TryGetValue(canonical, out savedVal);
        var wantEnabled = command.Enabled ?? hasDisabled;

        if (wantEnabled)
        {
            if (!hasDisabled || savedVal is null)
            {
                return new DevToolsCommandResultDto(true, "toggleRuleProperty", $"Rule property '{canonical}' is already enabled.", command.RequestId, Overlay.SelectedNode.RawValue);
            }

            st.DisabledProps!.Remove(canonical);
            var nextDecl = beforeDecl.Clone();
            if (!DevToolsCssEngine.TryApplyToStyleDeclaration(nextDecl, canonical, savedVal, _arena, NodeId.None, out var errMsg))
            {
                return new DevToolsCommandResultDto(false, "toggleRuleProperty", errMsg, command.RequestId, Overlay.SelectedNode.RawValue);
            }
            ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, nextDecl, root);
            RecordUndo($"enable rule {canonical}",
                () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, beforeDecl, root),
                () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, nextDecl, root));
            return new DevToolsCommandResultDto(true, "toggleRuleProperty", $"Re-enabled rule property {canonical}: {savedVal}.", command.RequestId, Overlay.SelectedNode.RawValue);
        }
        else
        {
            var currentVal = DevToolsCssEngine.ReadFromStyleDeclaration(beforeDecl, canonical);
            if (currentVal is null)
            {
                return new DevToolsCommandResultDto(false, "toggleRuleProperty", $"Rule property '{canonical}' is not active on this rule.", command.RequestId, Overlay.SelectedNode.RawValue);
            }

            var nextDecl = beforeDecl.Clone();
            if (!DevToolsCssEngine.TryRemoveFromStyleDeclaration(nextDecl, canonical))
            {
                return new DevToolsCommandResultDto(false, "toggleRuleProperty", $"Cannot disable property '{canonical}'.", command.RequestId, Overlay.SelectedNode.RawValue);
            }

            (st.DisabledProps ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[canonical] = currentVal;
            ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, nextDecl, root);
            RecordUndo($"disable rule {canonical}",
                () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, beforeDecl, root),
                () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, nextDecl, root));
            return new DevToolsCommandResultDto(true, "toggleRuleProperty", $"Disabled rule property {canonical}.", command.RequestId, Overlay.SelectedNode.RawValue);
        }
    }

    private DevToolsCommandResultDto HandleRemoveRuleProperty(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveRuleAddress(command, "removeRuleProperty", out var scopeId, out var sheetIndex, out var ruleIndex, out var ruleKey, out var err)) return err!;
        var canonical = DevToolsCssEngine.NormalizePropertyName((command.Property ?? string.Empty).Trim());
        var beforeDecl = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
        if (beforeDecl is null)
        {
            return new DevToolsCommandResultDto(false, "removeRuleProperty", "Target stylesheet rule not found.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var st = EnsureOriginalRuleSnapshot(scopeId, sheetIndex, ruleIndex, ruleKey);
        st.DisabledProps?.Remove(canonical);

        var nextDecl = beforeDecl.Clone();
        _ = DevToolsCssEngine.TryRemoveFromStyleDeclaration(nextDecl, canonical);
        ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, nextDecl, root);
        RecordUndo($"remove rule {canonical}",
            () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, beforeDecl, root),
            () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, nextDecl, root));
        return new DevToolsCommandResultDto(true, "removeRuleProperty", $"Removed rule property {canonical}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleResetRuleStyle(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveRuleAddress(command, "resetRuleStyle", out var scopeId, out var sheetIndex, out var ruleIndex, out var ruleKey, out var err)) return err!;
        if (!_ruleEdits.TryGetValue(ruleKey, out var st) || st.OriginalSnapshot is null)
        {
            return new DevToolsCommandResultDto(true, "resetRuleStyle", "Rule has no DevTools modifications.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var orig = st.OriginalSnapshot;
        var beforeDecl = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
        _ruleEdits.Remove(ruleKey);
        ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, orig, root);

        if (beforeDecl is not null)
        {
            RecordUndo("reset rule",
                () =>
                {
                    _ruleEdits[ruleKey] = new RuleEditState { OriginalSnapshot = orig };
                    ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, beforeDecl, root);
                },
                () =>
                {
                    _ruleEdits.Remove(ruleKey);
                    ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, orig, root);
                });
        }

        return new DevToolsCommandResultDto(true, "resetRuleStyle", "Restored matched rule to original declarations.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    // ─── Dynamic DOM Content, Attributes & Tree Editing ────────────────────────────────

    private DevToolsCommandResultDto HandleSetName(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "setName", out var target, out var err)) return err!;
        var prevName = _arena.GetDebugName(target);
        var nextName = command.Name ?? command.Value ?? string.Empty;
        _arena.SetDebugName(target, nextName);
        _pipeline.RequestFrame();
        RecordUndo($"rename #{nextName}",
            () => { if (_arena.IsAlive(target)) { _arena.SetDebugName(target, prevName); _pipeline.RequestFrame(); } },
            () => { if (_arena.IsAlive(target)) { _arena.SetDebugName(target, nextName); _pipeline.RequestFrame(); } });
        return new DevToolsCommandResultDto(true, "setName", $"Renamed {target} to '{_arena.GetDebugName(target)}'.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleSetAttribute(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "setAttribute", out var target, out var err)) return err!;
        var rawName = (command.AttributeName ?? command.Property ?? string.Empty).Trim();
        if (rawName.Length == 0)
        {
            return new DevToolsCommandResultDto(false, "setAttribute", "AttributeName is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var attrName = rawName.StartsWith("data-", StringComparison.OrdinalIgnoreCase) ? rawName.ToLowerInvariant() : "data-" + rawName.ToLowerInvariant();
        var nextVal = command.AttributeValue ?? command.Value ?? string.Empty;
        var prevVal = StyleResolver.GetDataAttribute(_arena, target, attrName);

        ApplyDataAttribute(target, attrName, nextVal);
        RecordUndo($"attr {attrName}={nextVal}",
            () => ApplyDataAttribute(target, attrName, prevVal),
            () => ApplyDataAttribute(target, attrName, nextVal));
        _changeLedger.RecordOrUpdate(
            $"attr:{target.RawValue}:{attrName}",
            "Attribute",
            target.RawValue,
            FormatNodeTargetLabel(target),
            attrName,
            prevVal ?? string.Empty,
            nextVal,
            () => ApplyDataAttribute(target, attrName, prevVal));

        return new DevToolsCommandResultDto(true, "setAttribute", $"Set [{attrName}=\"{nextVal}\"] on {target}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleRemoveAttribute(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "removeAttribute", out var target, out var err)) return err!;
        var rawName = (command.AttributeName ?? command.Property ?? string.Empty).Trim();
        if (rawName.Length == 0)
        {
            return new DevToolsCommandResultDto(false, "removeAttribute", "AttributeName is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var attrName = rawName.StartsWith("data-", StringComparison.OrdinalIgnoreCase) ? rawName.ToLowerInvariant() : "data-" + rawName.ToLowerInvariant();
        var prevVal = StyleResolver.GetDataAttribute(_arena, target, attrName);
        ApplyDataAttribute(target, attrName, null);

        if (prevVal is not null)
        {
            RecordUndo($"remove [{attrName}]",
                () => ApplyDataAttribute(target, attrName, prevVal),
                () => ApplyDataAttribute(target, attrName, null));
        }

        return new DevToolsCommandResultDto(true, "removeAttribute", $"Removed [{attrName}] from {target}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private void ApplyDataAttribute(NodeId target, string attrName, string? value)
    {
        if (!_arena.IsAlive(target)) return;
        if (value is null)
        {
            StyleResolver.RemoveDataAttribute(_arena, target, attrName);
            _changeLedger.RemoveByKey($"attr:{target.RawValue}:{attrName}");
        }
        else
        {
            StyleResolver.SetDataAttribute(_arena, target, attrName, value);
        }
        StyleResolver.ResolveNode(_arena, target);
        _arena.MarkDirty(target, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
        _pipeline.RequestFrame();
    }

    private DevToolsCommandResultDto HandleToggleHidden(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "toggleHidden", out var target, out var err)) return err!;
        var isCurrentlyHidden = LayoutStyleTable.GetStyle(_arena, target).Display == LayoutDisplayMode.None;
        var nextHidden = command.Enabled ?? !isCurrentlyHidden;
        if (nextHidden == isCurrentlyHidden)
        {
            return new DevToolsCommandResultDto(true, "toggleHidden", nextHidden ? "Element already hidden." : "Element already visible.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        if (nextHidden)
        {
            var res = ApplySingleInlineProperty(target, "display", "none", command, recordUndo: true);
            return res with { Command = "toggleHidden", Message = $"Hidden {target} (display: none)." };
        }

        var hadEdit = _nodeEdits.TryGetValue(target.RawValue, out var st);
        var restoredDisplay = hadEdit && st!.HasBaseline && st.Baseline.Display != LayoutDisplayMode.None
            ? DevToolsCssEngine.FormatDisplay(st.Baseline.Display)
            : "flex";

        if (hadEdit && st!.ActiveExtProps is not null && st.ActiveExtProps.ContainsKey("display"))
        {
            var beforeDecl = StyleResolver.GetInlineStyle(_arena, target);
            var beforeVisual = _arena.GetVisualStyle(target);
            var beforeExt = LayoutStyleTable.GetStyle(_arena, target);
            RemoveInlinePropertyCore(target, "display");
            RecordNodeStyleUndo("show element", target, beforeDecl, beforeVisual, beforeExt,
                StyleResolver.GetInlineStyle(_arena, target), _arena.GetVisualStyle(target), LayoutStyleTable.GetStyle(_arena, target));
            return new DevToolsCommandResultDto(true, "toggleHidden", $"Shown {target} (display: {restoredDisplay}).", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var showRes = ApplySingleInlineProperty(target, "display", restoredDisplay, command, recordUndo: true);
        return showRes with { Command = "toggleHidden", Message = $"Shown {target} (display: {restoredDisplay})." };
    }

    private DevToolsCommandResultDto HandleInsertElement(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveTargetNode(command, "insertElement", out var target, out var err)) return err!;
        var tag = ParseElementTag(command.Tag);
        var posMode = (command.PositionMode ?? "append").Trim().ToLowerInvariant();

        NodeId parent;
        NodeId beforeSibling = NodeId.None;
        if (posMode is "before" or "after")
        {
            parent = _arena.GetTopology(target).Parent;
            if (parent.IsNone || !_arena.IsAlive(parent))
            {
                return new DevToolsCommandResultDto(false, "insertElement", "Cannot insert sibling around root node; use 'append'.", command.RequestId, Overlay.SelectedNode.RawValue);
            }
            beforeSibling = posMode == "before" ? target : _arena.GetTopology(target).NextSibling;
        }
        else
        {
            parent = target;
        }

        var debugName = !string.IsNullOrWhiteSpace(command.Name) ? command.Name.Trim() : $"DevTools{tag}";
        var created = _arena.CreateNode(tag, debugName);
        var parentScope = StyleResolver.GetNodeScope(_arena, parent);
        if (parentScope != 0) StyleResolver.SetNodeScope(_arena, created, parentScope);

        var initialText = command.Text;
        if (initialText is null && tag is ElementTag.Text or ElementTag.Button or ElementTag.Span)
        {
            initialText = tag == ElementTag.Button ? "New Button" : "New Text";
        }
        if (!string.IsNullOrEmpty(initialText)) _arena.SetText(created, initialText);

        if (!string.IsNullOrWhiteSpace(command.ClassName))
        {
            var clsParts = command.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < clsParts.Length; i++)
            {
                var c = clsParts[i].TrimStart('.');
                if (c.Length > 0) _arena.ToggleClass(created, CssAtomRegistry.Intern(c), true);
            }
        }

        if (beforeSibling.IsNone) _arena.AppendChild(parent, created);
        else _arena.InsertBefore(parent, created, beforeSibling);

        if (string.IsNullOrWhiteSpace(command.CssText) && string.IsNullOrWhiteSpace(command.ClassName))
        {
            if (tag == ElementTag.Button)
            {
                StyleResolver.SetInlineStyle(_arena, created, new StyleDeclaration
                {
                    Padding = new EdgeInsets(6f, 12f, 6f, 12f),
                    Background = ColorRgba.FromHex("#1677FF"),
                    Color = ColorRgba.FromHex("#FFFFFF"),
                    BorderRadius = 6f,
                    FontSize = 13f
                });
            }
            else if (tag == ElementTag.Div)
            {
                StyleResolver.SetInlineStyle(_arena, created, new StyleDeclaration
                {
                    Padding = EdgeInsets.All(8f),
                    Border = EdgeInsets.All(1f),
                    BorderColor = ColorRgba.FromHex("#4096FF"),
                    Background = new ColorRgba(64, 150, 255, 28),
                    BorderRadius = 4f
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(command.CssText))
        {
            var decls = DevToolsCssEngine.ParseCssDeclarationBlock(command.CssText);
            for (var i = 0; i < decls.Count; i++)
            {
                _ = ApplySingleInlineProperty(created, decls[i].Property, decls[i].Value, command, recordUndo: false);
            }
        }

        StyleResolver.ResolveNode(_arena, created);
        MarkNodeAndParentLayoutDirty(created);
        Overlay.SelectedNode = created;
        _pipeline.RequestFrame();

        return new DevToolsCommandResultDto(
            Success: true,
            Command: "insertElement",
            Message: $"Inserted <{tag.ToString().ToLowerInvariant()}> ({created}).",
            RequestId: command.RequestId,
            SelectedNodeId: created.RawValue,
            CreatedNodeId: created.RawValue);
    }

    private DevToolsCommandResultDto HandleDuplicateNode(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveTargetNode(command, "duplicateNode", out var target, out var err)) return err!;
        var parent = _arena.GetTopology(target).Parent;
        if (target == root || parent.IsNone || !_arena.IsAlive(parent))
        {
            return new DevToolsCommandResultDto(false, "duplicateNode", "Cannot duplicate root node.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var clone = CloneSubtree(target);
        var nextSib = _arena.GetTopology(target).NextSibling;
        if (nextSib.IsNone) _arena.AppendChild(parent, clone);
        else _arena.InsertBefore(parent, clone, nextSib);

        StyleResolver.ResolveTree(_arena, clone);
        MarkNodeAndParentLayoutDirty(clone);
        Overlay.SelectedNode = clone;
        _pipeline.RequestFrame();

        return new DevToolsCommandResultDto(
            Success: true,
            Command: "duplicateNode",
            Message: $"Duplicated {target} -> {clone}.",
            RequestId: command.RequestId,
            SelectedNodeId: clone.RawValue,
            CreatedNodeId: clone.RawValue);
    }

    private NodeId CloneSubtree(NodeId source)
    {
        var tag = _arena.GetTag(source);
        var name = _arena.GetDebugName(source);
        var clone = _arena.CreateNode(tag, string.IsNullOrEmpty(name) ? null : name + "_Copy");
        var scope = StyleResolver.GetNodeScope(_arena, source);
        if (scope != 0) StyleResolver.SetNodeScope(_arena, clone, scope);

        var text = _arena.GetText(source);
        if (text is not null) _arena.SetText(clone, text);

        foreach (var atom in _arena.GetClassAtoms(source))
        {
            _arena.ToggleClass(clone, atom, true);
        }

        var attrs = new List<KeyValuePair<string, string>>(4);
        StyleResolver.CollectDataAttributes(_arena, source, attrs);
        for (var i = 0; i < attrs.Count; i++)
        {
            StyleResolver.SetDataAttribute(_arena, clone, attrs[i].Key, attrs[i].Value);
        }

        var inline = StyleResolver.GetInlineStyle(_arena, source);
        if (inline is not null) StyleResolver.SetInlineStyle(_arena, clone, inline.Clone());

        if (LayoutStyleTable.TryGetTable(_arena, out var extTable) && extTable is not null && extTable.HasStyle(_arena, source))
        {
            var ext = extTable.Get(_arena, source);
            LayoutStyleTable.SetStyle(_arena, clone, in ext);
        }

        var srcVisual = _arena.GetVisualStyle(source);
        if (MathF.Abs(srcVisual.Opacity - 1f) > 0.001f || MathF.Abs(srcVisual.TranslateX) > 0.01f || MathF.Abs(srcVisual.TranslateY) > 0.01f)
        {
            StyleResolver.SetInlineTransform(_arena, clone, srcVisual.TranslateX, srcVisual.TranslateY, srcVisual.Opacity);
        }

        var child = _arena.GetTopology(source).FirstChild;
        while (!child.IsNone)
        {
            if (_arena.IsAlive(child) && !IsNodeExcluded(child))
            {
                _arena.AppendChild(clone, CloneSubtree(child));
            }
            child = _arena.GetTopology(child).NextSibling;
        }

        return clone;
    }

    private DevToolsCommandResultDto HandleDeleteNode(DevToolsCommandDto command, NodeId root)
    {
        if (!TryResolveTargetNode(command, "deleteNode", out var target, out var err)) return err!;
        var top = _arena.GetTopology(target);
        if (target == root || top.Parent.IsNone || !_arena.IsAlive(top.Parent))
        {
            return new DevToolsCommandResultDto(false, "deleteNode", "Cannot delete root element.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var fallbackSelection = !top.NextSibling.IsNone && _arena.IsAlive(top.NextSibling) && !IsNodeExcluded(top.NextSibling)
            ? top.NextSibling
            : (!top.PrevSibling.IsNone && _arena.IsAlive(top.PrevSibling) && !IsNodeExcluded(top.PrevSibling)
                ? top.PrevSibling
                : top.Parent);

        var parent = top.Parent;
        _nodeEdits.Remove(target.RawValue);
        _arena.DestroySubtree(target);
        _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);

        if (Overlay.HoveredNode == target) Overlay.HoveredNode = NodeId.None;
        if (Overlay.SelectedNode == target) Overlay.SelectedNode = fallbackSelection;
        _pipeline.RequestFrame();

        return new DevToolsCommandResultDto(true, "deleteNode", $"Deleted {target}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleMoveNode(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "moveNode", out var target, out var err)) return err!;
        var top = _arena.GetTopology(target);
        var parent = top.Parent;
        if (parent.IsNone || !_arena.IsAlive(parent))
        {
            return new DevToolsCommandResultDto(false, "moveNode", "Cannot reorder root element.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var dir = (command.PositionMode ?? command.Value ?? "up").Trim().ToLowerInvariant();
        if (dir == "up")
        {
            var prev = top.PrevSibling;
            if (prev.IsNone || !_arena.IsAlive(prev))
            {
                return new DevToolsCommandResultDto(false, "moveNode", "Element is already the first sibling.", command.RequestId, Overlay.SelectedNode.RawValue);
            }
            _arena.MoveBefore(parent, target, prev);
            _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
            _pipeline.RequestFrame();

            RecordUndo("move node up",
                () =>
                {
                    if (_arena.IsAlive(parent) && _arena.IsAlive(target) && _arena.IsAlive(prev))
                    {
                        _arena.MoveBefore(parent, target, _arena.GetTopology(prev).NextSibling);
                        _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
                        _pipeline.RequestFrame();
                    }
                },
                () =>
                {
                    if (_arena.IsAlive(parent) && _arena.IsAlive(target) && _arena.IsAlive(prev))
                    {
                        _arena.MoveBefore(parent, target, prev);
                        _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
                        _pipeline.RequestFrame();
                    }
                });
            return new DevToolsCommandResultDto(true, "moveNode", $"Moved {target} up.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        if (dir == "down")
        {
            var next = top.NextSibling;
            if (next.IsNone || !_arena.IsAlive(next) || IsNodeExcluded(next))
            {
                return new DevToolsCommandResultDto(false, "moveNode", "Element is already the last sibling.", command.RequestId, Overlay.SelectedNode.RawValue);
            }
            _arena.MoveBefore(parent, target, _arena.GetTopology(next).NextSibling);
            _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
            _pipeline.RequestFrame();

            RecordUndo("move node down",
                () =>
                {
                    if (_arena.IsAlive(parent) && _arena.IsAlive(target) && _arena.IsAlive(next))
                    {
                        _arena.MoveBefore(parent, target, next);
                        _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
                        _pipeline.RequestFrame();
                    }
                },
                () =>
                {
                    if (_arena.IsAlive(parent) && _arena.IsAlive(target) && _arena.IsAlive(next))
                    {
                        _arena.MoveBefore(parent, target, _arena.GetTopology(next).NextSibling);
                        _arena.MarkDirty(parent, DirtyFlags.Layout | DirtyFlags.Paint);
                        _pipeline.RequestFrame();
                    }
                });
            return new DevToolsCommandResultDto(true, "moveNode", $"Moved {target} down.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        return new DevToolsCommandResultDto(false, "moveNode", $"Unknown move direction '{dir}'. Use 'up' or 'down'.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleExportCss(DevToolsCommandDto command)
    {
        var target = command.NodeId.HasValue && command.NodeId.Value != 0u
            ? new NodeId(command.NodeId.Value)
            : Overlay.SelectedNode;
        if (target.IsNone || !_arena.IsAlive(target) || IsNodeExcluded(target))
        {
            return new DevToolsCommandResultDto(false, "exportCss", "Select a live element to export CSS.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var css = BuildExportCssForNode(target);
        return new DevToolsCommandResultDto(
            Success: true,
            Command: "exportCss",
            Message: css.Length > 0 ? "Exported CSS snippet." : "No inline or rule modifications on selected element.",
            RequestId: command.RequestId,
            SelectedNodeId: Overlay.SelectedNode.RawValue,
            ExportedCss: css);
    }

    /// <summary>Generates a clean copy-pasteable CSS snippet for <paramref name="target"/>'s live inline overrides and modified rules.</summary>
    public string BuildExportCssForNode(NodeId target)
    {
        if (target.IsNone || !_arena.IsAlive(target)) return string.Empty;
        var sb = new StringBuilder(128);
        var overrides = CollectInlineOverrides(target);
        if (overrides is { Length: > 0 })
        {
            var hasEnabled = false;
            for (var i = 0; i < overrides.Length; i++)
            {
                if (overrides[i].Enabled) { hasEnabled = true; break; }
            }
            if (hasEnabled)
            {
                var atoms = _arena.GetClassAtoms(target);
                if (atoms.Count > 0)
                {
                    foreach (var atom in atoms)
                    {
                        sb.Append('.').Append(CssAtomRegistry.GetName(atom) ?? FormattableString.Invariant($"c{atom}"));
                    }
                }
                else
                {
                    sb.Append(FormatElementTag(_arena.GetTag(target)));
                }
                sb.AppendLine(" {");
                for (var i = 0; i < overrides.Length; i++)
                {
                    if (!overrides[i].Enabled) continue;
                    var k = DevToolsCssEngine.NormalizePropertyName(overrides[i].Property);
                    sb.Append("  ").Append(k).Append(": ").Append(overrides[i].Value).AppendLine(";");
                }
                sb.AppendLine("}");
            }
        }

        var matches = new List<StyleRuleMatch>(4);
        StyleResolver.CollectMatchedRules(_arena, target, matches);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var key = PackRuleKey(m.ScopeId, m.SheetIndex, m.RuleIndex);
            if (!_ruleEdits.ContainsKey(key)) continue;
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(FormatSelector(m.Rule.Selector)).AppendLine(" {");
            var decls = FormatDeclarations(m.Rule.Declarations);
            for (var d = 0; d < decls.Length; d++)
            {
                sb.Append("  ").Append(decls[d]).AppendLine(";");
            }
            sb.AppendLine("}");
        }

        return sb.ToString().TrimEnd();
    }

    private DevToolsCommandResultDto HandleUndo(DevToolsCommandDto command)
    {
        if (_undoStack.Count == 0)
        {
            return new DevToolsCommandResultDto(false, "undo", "Nothing to undo.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var entry = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        _isReplayingHistory = true;
        try { entry.UndoAction(); }
        finally { _isReplayingHistory = false; }
        _redoStack.Add(entry);
        return new DevToolsCommandResultDto(true, "undo", $"Undid {entry.Label}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleRedo(DevToolsCommandDto command)
    {
        if (_redoStack.Count == 0)
        {
            return new DevToolsCommandResultDto(false, "redo", "Nothing to redo.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var entry = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        _isReplayingHistory = true;
        try { entry.RedoAction(); }
        finally { _isReplayingHistory = false; }
        _undoStack.Add(entry);
        return new DevToolsCommandResultDto(true, "redo", $"Redid {entry.Label}.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private static ElementTag ParseElementTag(string? rawTag) => (rawTag ?? "div").Trim().ToLowerInvariant() switch
    {
        "text" or "p" or "label" => ElementTag.Text,
        "span" => ElementTag.Span,
        "button" or "btn" => ElementTag.Button,
        "input" => ElementTag.Input,
        "scroll-view" or "scrollview" => ElementTag.ScrollView,
        _ => ElementTag.Div
    };

    private AttributeDto[]? CollectNodeAttributes(NodeId node)
    {
        var list = new List<KeyValuePair<string, string>>(4);
        StyleResolver.CollectDataAttributes(_arena, node, list);
        if (list.Count == 0) return null;
        var dtos = new AttributeDto[list.Count];
        for (var i = 0; i < list.Count; i++)
        {
            dtos[i] = new AttributeDto(list[i].Key, list[i].Value);
        }
        return dtos;
    }

    private bool IsRuleModified(ushort scopeId, int sheetIndex, int ruleIndex)
        => _ruleEdits.ContainsKey(PackRuleKey(scopeId, sheetIndex, ruleIndex));

    private StyleOverrideDto[]? GetDisabledRuleDeclarations(ushort scopeId, int sheetIndex, int ruleIndex)
    {
        if (!_ruleEdits.TryGetValue(PackRuleKey(scopeId, sheetIndex, ruleIndex), out var st)
            || st.DisabledProps is null
            || st.DisabledProps.Count == 0)
        {
            return null;
        }
        var arr = new StyleOverrideDto[st.DisabledProps.Count];
        var idx = 0;
        foreach (var kv in st.DisabledProps)
        {
            arr[idx++] = new StyleOverrideDto(kv.Key, kv.Value, Enabled: false);
        }
        return arr;
    }

    private void AppendExtendedAndDisabledInlineOverrides(NodeId node, List<StyleOverrideDto> list)
    {
        if (!_nodeEdits.TryGetValue(node.RawValue, out var st)) return;
        if (st.ActiveExtProps is { Count: > 0 })
        {
            foreach (var kv in st.ActiveExtProps)
            {
                list.Add(new StyleOverrideDto(kv.Key, kv.Value, Enabled: true));
            }
        }
        if (st.DisabledInline is { Count: > 0 })
        {
            foreach (var kv in st.DisabledInline)
            {
                list.Add(kv.Value);
            }
        }
    }

    // ─── Stage 2 / Stage 3 Runtime Controls, Component Properties & Change Ledger ───────

    private readonly HashSet<string> _modifiedComponentProps = new(StringComparer.OrdinalIgnoreCase);

    private string FormatNodeTargetLabel(NodeId node)
    {
        if (node.IsNone || !_arena.IsAlive(node)) return "Element";
        var tag = _arena.GetTag(node).ToString();
        var dbg = _arena.GetDebugName(node);
        if (!string.IsNullOrEmpty(dbg) && !string.Equals(dbg, tag, StringComparison.OrdinalIgnoreCase))
        {
            return $"<{tag}>#{dbg}";
        }
        foreach (var atom in _arena.GetClassAtoms(node))
        {
            var cn = CssAtomRegistry.GetName(atom);
            if (!string.IsNullOrEmpty(cn)) return $"<{tag}>.{cn}";
        }
        return $"<{tag}> #{node.RawValue}";
    }

    private void RecordInlineStyleInLedger(NodeId target, string canonical, string oldValue, string newValue)
    {
        _changeLedger.RecordOrUpdate(
            $"inline:{target.RawValue}:{canonical}",
            "InlineStyle",
            target.RawValue,
            FormatNodeTargetLabel(target),
            canonical,
            oldValue,
            newValue,
            () =>
            {
                if (!_arena.IsAlive(target)) return;
                if (string.IsNullOrEmpty(oldValue))
                {
                    RemoveInlinePropertyCore(target, canonical);
                }
                else
                {
                    _ = ApplySingleInlineProperty(target, canonical, oldValue, new DevToolsCommandDto("setInlineStyle"), recordUndo: false);
                }
            });
    }

    private void LookupRuleOrigin(ushort scopeId, int sheetIndex, int ruleIndex, out string selector, out string? sourceFile, out int sourceLine)
    {
        selector = scopeId != 0 ? $"ScopedRule#{ruleIndex}" : $"Rule#{ruleIndex}";
        sourceFile = null;
        sourceLine = 0;

        var sel = Overlay.SelectedNode;
        if (sel.IsNone || !_arena.IsAlive(sel)) return;
        var matches = new List<StyleRuleMatch>(4);
        StyleResolver.CollectMatchedRules(_arena, sel, matches);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (m.ScopeId == scopeId && m.SheetIndex == sheetIndex && m.RuleIndex == ruleIndex)
            {
                selector = FormatSelector(m.Rule.Selector);
                sourceFile = m.Rule.SourceFile;
                sourceLine = m.Rule.SourceLine;
                return;
            }
        }
    }

    private DevToolsCommandResultDto HandleRevertChange(DevToolsCommandDto command)
    {
        if (!command.ChangeId.HasValue)
        {
            return new DevToolsCommandResultDto(false, "revertChange", "ChangeId is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        if (_changeLedger.TryRevert(command.ChangeId.Value, out var summary))
        {
            return new DevToolsCommandResultDto(true, "revertChange", summary ?? "Reverted change.", command.RequestId, Overlay.SelectedNode.RawValue);
        }
        return new DevToolsCommandResultDto(false, "revertChange", $"Change #{command.ChangeId.Value} not found.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleRevertAllChanges(DevToolsCommandDto command)
    {
        var count = _changeLedger.RevertAll();
        _modifiedComponentProps.Clear();
        return new DevToolsCommandResultDto(
            true,
            "revertAllChanges",
            count > 0 ? $"Reverted all {count} runtime change(s)." : "No active changes to revert.",
            command.RequestId,
            Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleSetPopupFreeze(DevToolsCommandDto command)
    {
        var mgr = OverlayManager;
        if (mgr is null)
        {
            return new DevToolsCommandResultDto(false, "setPopupFreeze", "No PortalOverlayManager attached to this arena.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        mgr.IsPopupFreezeEnabled = command.Enabled ?? !mgr.IsPopupFreezeEnabled;
        _pipeline.RequestFrame();
        return new DevToolsCommandResultDto(
            true,
            "setPopupFreeze",
            mgr.IsPopupFreezeEnabled ? "Popups frozen (outside click & Esc dismissal paused)." : "Popups unfrozen.",
            command.RequestId,
            Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleSetAnimationClock(DevToolsCommandDto command)
    {
        var clock = AnimationClock;
        if (clock is null)
        {
            return new DevToolsCommandResultDto(false, "setAnimationClock", "No AnimationController attached to this arena.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        if (command.TimeScale.HasValue)
        {
            clock.TimeScale = command.TimeScale.Value;
        }
        if (command.Enabled.HasValue)
        {
            clock.IsClockFrozen = command.Enabled.Value;
        }
        _pipeline.RequestFrame();
        return new DevToolsCommandResultDto(
            true,
            "setAnimationClock",
            FormattableString.Invariant($"Animation clock: {(clock.IsClockFrozen ? "Frozen" : "Running")} @ {clock.TimeScale:0.##}x."),
            command.RequestId,
            Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleStepAnimationClock(DevToolsCommandDto command)
    {
        var clock = AnimationClock;
        if (clock is null)
        {
            return new DevToolsCommandResultDto(false, "stepAnimationClock", "No AnimationController attached to this arena.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var stepMs = command.StepMs.HasValue && double.IsFinite(command.StepMs.Value) && command.StepMs.Value > 0
            ? command.StepMs.Value
            : 16.6667;
        var advanced = clock.StepClock(_arena, stepMs);
        _pipeline.RequestFrame();
        return new DevToolsCommandResultDto(
            true,
            "stepAnimationClock",
            FormattableString.Invariant($"Stepped animation clock +{stepMs:0.#} ms ({(advanced ? "active" : "idle")})."),
            command.RequestId,
            Overlay.SelectedNode.RawValue);
    }

    private DevToolsCommandResultDto HandleCyclePickLayer(DevToolsCommandDto command)
    {
        var dir = string.Equals(command.PositionMode, "up", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
        var next = CyclePickerHitLayer(dir);
        return new DevToolsCommandResultDto(
            true,
            "cyclePickLayer",
            FormattableString.Invariant($"Picker layer {Overlay.HitLayerIndex + 1}/{Math.Max(1, Overlay.HitLayerCount)} ({next})."),
            command.RequestId,
            Overlay.SelectedNode.RawValue);
    }

    private void ResolveComponentMetadata(
        NodeId node,
        Dictionary<uint, WowComponent>? compMap,
        out string? compName,
        out string? compSourceFile,
        out int compSourceLine,
        out ComponentPropertyDto[]? compProperties,
        out bool isComponentRoot)
    {
        compName = null;
        compSourceFile = null;
        compSourceLine = 0;
        compProperties = null;
        isComponentRoot = false;

        if (compMap is null || compMap.Count == 0) return;

        // Check if this node is directly a component root; if it is the currently selected node,
        // also walk ancestors so selecting an inner child node of <AntButton> still exposes <AntButton>'s @param properties!
        WowComponent? directComp = null;
        if (compMap.TryGetValue(node.RawValue, out directComp))
        {
            isComponentRoot = true;
        }

        var inspectComp = directComp;
        var compRootNodeId = node.RawValue;
        if (inspectComp is null && node == Overlay.SelectedNode)
        {
            var cur = _arena.GetTopology(node).Parent;
            while (!cur.IsNone && _arena.IsAlive(cur))
            {
                if (compMap.TryGetValue(cur.RawValue, out var ancestorComp))
                {
                    inspectComp = ancestorComp;
                    compRootNodeId = cur.RawValue;
                    break;
                }
                cur = _arena.GetTopology(cur).Parent;
            }
        }

        if (inspectComp is null) return;
        PopulateInspectableComponentDetails(inspectComp, compRootNodeId, isComponentRoot, ref compName, ref compSourceFile, ref compSourceLine, ref compProperties);
    }

    private void PopulateInspectableComponentDetails(
        WowComponent component,
        uint compRootNodeId,
        bool isDirectRoot,
        ref string? compName,
        ref string? compSourceFile,
        ref int compSourceLine,
        ref ComponentPropertyDto[]? compProperties)
    {
        _ = isDirectRoot;
        if (!WowDevToolsFeature.IsSupported || component is not IDevToolsInspectableComponent inspectable)
        {
            return;
        }

        compName = inspectable.DevToolsComponentName;
        compSourceFile = inspectable.DevToolsSourceFile;
        compSourceLine = inspectable.DevToolsSourceLine;

        var rawList = new List<DevToolsComponentProperty>(8);
        inspectable.CollectDevToolsProperties(rawList);
        if (rawList.Count == 0)
        {
            return;
        }

        var dtos = new ComponentPropertyDto[rawList.Count];
        for (var i = 0; i < rawList.Count; i++)
        {
            var p = rawList[i];
            var isMod = p.IsModified || _modifiedComponentProps.Contains($"{compRootNodeId}:{p.Name}");
            dtos[i] = new ComponentPropertyDto(
                Name: p.Name,
                TypeName: p.TypeName,
                Category: p.Category,
                EditorKind: p.EditorKind.ToString(),
                Value: p.Value,
                DefaultValue: p.DefaultValue,
                IsReadOnly: p.IsReadOnly,
                IsModified: isMod,
                EnumOptions: p.EnumOptions,
                SourceFile: !string.IsNullOrEmpty(p.SourceFile) ? p.SourceFile : compSourceFile,
                SourceLine: p.SourceLine > 0 ? p.SourceLine : compSourceLine);
        }
        compProperties = dtos;
    }

    private DevToolsCommandResultDto HandleSetComponentProperty(DevToolsCommandDto command)
    {
        if (!TryResolveTargetNode(command, "setComponentProperty", out var target, out var err)) return err!;
        var propName = (command.Property ?? string.Empty).Trim();
        if (propName.Length == 0)
        {
            return new DevToolsCommandResultDto(false, "setComponentProperty", "Property name is required.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        var compMap = BuildMountedComponentIndex();
        WowComponent? ownerComp = null;
        var ownerRootId = target.RawValue;
        if (compMap is not null)
        {
            var cur = target;
            while (!cur.IsNone && _arena.IsAlive(cur))
            {
                if (compMap.TryGetValue(cur.RawValue, out ownerComp))
                {
                    ownerRootId = cur.RawValue;
                    break;
                }
                cur = _arena.GetTopology(cur).Parent;
            }
        }

        if (ownerComp is null)
        {
            return new DevToolsCommandResultDto(false, "setComponentProperty", "No mounted component owns the selected node.", command.RequestId, Overlay.SelectedNode.RawValue);
        }

        DevToolsCommandResultDto? compRes = null;
        TryMutateInspectableComponent(ownerComp, ownerRootId, propName, command.Value ?? string.Empty, command.RequestId, ref compRes);
        return compRes ?? new DevToolsCommandResultDto(false, "setComponentProperty", "Selected component does not expose compile-time DevTools metadata.", command.RequestId, Overlay.SelectedNode.RawValue);
    }

    private void TryMutateInspectableComponent(
        WowComponent component,
        uint ownerRootId,
        string propertyName,
        string rawValue,
        string? requestId,
        ref DevToolsCommandResultDto? result)
    {
        if (!WowDevToolsFeature.IsSupported || component is not IDevToolsInspectableComponent inspectable)
        {
            return;
        }

        var beforeList = new List<DevToolsComponentProperty>(8);
        inspectable.CollectDevToolsProperties(beforeList);
        string oldValue = string.Empty;
        string? propSrcFile = inspectable.DevToolsSourceFile;
        int propSrcLine = inspectable.DevToolsSourceLine;
        for (var i = 0; i < beforeList.Count; i++)
        {
            if (string.Equals(beforeList[i].Name, propertyName, StringComparison.Ordinal))
            {
                oldValue = beforeList[i].Value;
                if (!string.IsNullOrEmpty(beforeList[i].SourceFile)) propSrcFile = beforeList[i].SourceFile;
                if (beforeList[i].SourceLine > 0) propSrcLine = beforeList[i].SourceLine;
                break;
            }
        }

        if (!inspectable.TrySetDevToolsProperty(propertyName, rawValue, out var setErr))
        {
            result = new DevToolsCommandResultDto(
                false,
                "setComponentProperty",
                setErr ?? $"Failed to set {inspectable.DevToolsComponentName}.{propertyName} = '{rawValue}'.",
                requestId,
                Overlay.SelectedNode.RawValue);
            return;
        }

        _reactive.FlushFrame();
        var afterList = new List<DevToolsComponentProperty>(8);
        inspectable.CollectDevToolsProperties(afterList);
        var newValue = rawValue;
        for (var i = 0; i < afterList.Count; i++)
        {
            if (string.Equals(afterList[i].Name, propertyName, StringComparison.Ordinal))
            {
                newValue = afterList[i].Value;
                break;
            }
        }

        var modKey = $"{ownerRootId}:{propertyName}";
        _modifiedComponentProps.Add(modKey);
        var ownerNode = new NodeId(ownerRootId);
        if (_arena.IsAlive(ownerNode))
        {
            StyleResolver.ResolveDirtyTree(_arena, !InspectedRoot.IsNone && _arena.IsAlive(InspectedRoot) ? InspectedRoot : ownerNode);
            _arena.MarkDirty(ownerNode, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
        }
        _pipeline.RequestFrame();

        void ApplyCompValueRaw(string val)
        {
            if (inspectable.TrySetDevToolsProperty(propertyName, val, out _))
            {
                _reactive.FlushFrame();
                if (_arena.IsAlive(ownerNode))
                {
                    StyleResolver.ResolveDirtyTree(_arena, !InspectedRoot.IsNone && _arena.IsAlive(InspectedRoot) ? InspectedRoot : ownerNode);
                    _arena.MarkDirty(ownerNode, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
                }
                _pipeline.RequestFrame();
            }
        }

        RecordUndo($"{inspectable.DevToolsComponentName}.{propertyName}",
            () => ApplyCompValueRaw(oldValue),
            () => ApplyCompValueRaw(newValue));

        _changeLedger.RecordOrUpdate(
            $"comp:{ownerRootId}:{propertyName}",
            "ComponentParam",
            ownerRootId,
            $"<{inspectable.DevToolsComponentName}>",
            propertyName,
            oldValue,
            newValue,
            () =>
            {
                _modifiedComponentProps.Remove(modKey);
                ApplyCompValueRaw(oldValue);
            },
            propSrcFile,
            propSrcLine);

        result = new DevToolsCommandResultDto(
            true,
            "setComponentProperty",
            $"Updated <{inspectable.DevToolsComponentName}>.{propertyName} = {newValue}.",
            requestId,
            Overlay.SelectedNode.RawValue);
    }

    // ─── Browser-Style Ephemeral Live Preview (As-You-Type & Option Hover) ──────────────

    private sealed class LivePreviewSession
    {
        public required string Key;
        public required Action RestoreBaseline;
    }

    private LivePreviewSession? _activePreview;

    /// <summary>True while an uncommitted temporary live preview (typing or option hover) is active.</summary>
    public bool HasActivePreview => _activePreview is not null;

    /// <summary>
    /// Cancels any active temporary property/style/text preview and restores the inspected element or rule
    /// to its exact pre-preview baseline without recording Undo or Change Ledger entries.
    /// </summary>
    public void CancelActivePreview()
    {
        var session = _activePreview;
        if (session is null) return;
        _activePreview = null;
        using (_reactive.EnterScope())
        {
            session.RestoreBaseline();
        }
    }

    /// <summary>
    /// Temporarily applies an inline CSS/layout property value onto <paramref name="target"/> for live browser-style
    /// previewing as the user types or hovers options, without adding Undo or Change Ledger entries.
    /// Returns <see langword="false"/> (keeping baseline clean) if <paramref name="rawValue"/> is incomplete/invalid CSS.
    /// </summary>
    public bool PreviewInlineProperty(NodeId target, string rawProp, string rawValue)
    {
        if (target.IsNone || !_arena.IsAlive(target) || IsNodeExcluded(target)) return false;
        var canonical = DevToolsCssEngine.NormalizePropertyName(rawProp);
        if (canonical.Length == 0) return false;

        using var scope = _reactive.EnterScope();
        var key = $"inline:{target.RawValue}:{canonical}";
        EnsureInlinePreviewSession(target, key);

        _activePreview!.RestoreBaseline();
        var trimmed = (rawValue ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        var dummy = new DevToolsCommandDto("setInlineStyle", NodeId: target.RawValue, Property: canonical, Value: trimmed);
        var res = ApplySingleInlineProperty(target, canonical, trimmed, dummy, recordUndo: false, recordLedger: false);
        if (!res.Success)
        {
            _activePreview.RestoreBaseline();
            return false;
        }
        return true;
    }

    /// <summary>
    /// Temporarily previews a batch CSS declaration block (for example <c>padding: 12px; background: #1677ff</c>) on <paramref name="target"/>.
    /// </summary>
    public bool PreviewInlineCssBlock(NodeId target, string cssBlock)
    {
        if (target.IsNone || !_arena.IsAlive(target) || IsNodeExcluded(target)) return false;
        var pairs = DevToolsCssEngine.ParseCssDeclarationBlock(cssBlock);
        if (pairs.Count == 0) return false;

        using var scope = _reactive.EnterScope();
        var key = $"inline-block:{target.RawValue}";
        EnsureInlinePreviewSession(target, key);
        _activePreview!.RestoreBaseline();

        var dummy = new DevToolsCommandDto("applyCssText", NodeId: target.RawValue, CssText: cssBlock);
        var anyOk = false;
        for (var i = 0; i < pairs.Count; i++)
        {
            if (ApplySingleInlineProperty(target, pairs[i].Property, pairs[i].Value, dummy, recordUndo: false, recordLedger: false).Success)
            {
                anyOk = true;
            }
        }
        if (!anyOk)
        {
            _activePreview.RestoreBaseline();
            return false;
        }
        return true;
    }

    private void EnsureInlinePreviewSession(NodeId target, string key)
    {
        if (_activePreview is not null && _activePreview.Key == key) return;
        CancelActivePreview();

        var savedDecl = StyleResolver.GetInlineStyle(_arena, target)?.Clone();
        var savedVisual = _arena.GetVisualStyle(target);
        var savedExt = LayoutStyleTable.GetStyle(_arena, target);
        var hadEditEntry = _nodeEdits.TryGetValue(target.RawValue, out var existingSt);
        var savedHasBaseline = hadEditEntry && existingSt!.HasBaseline;
        var savedBaseline = hadEditEntry ? existingSt!.Baseline : default;
        var savedActiveExt = hadEditEntry && existingSt!.ActiveExtProps is not null
            ? new Dictionary<string, string>(existingSt.ActiveExtProps, StringComparer.OrdinalIgnoreCase)
            : null;
        var savedDisabled = hadEditEntry && existingSt!.DisabledInline is not null
            ? new Dictionary<string, StyleOverrideDto>(existingSt.DisabledInline, StringComparer.OrdinalIgnoreCase)
            : null;

        _activePreview = new LivePreviewSession
        {
            Key = key,
            RestoreBaseline = () =>
            {
                if (!_arena.IsAlive(target)) return;
                if (!hadEditEntry)
                {
                    _nodeEdits.Remove(target.RawValue);
                }
                else
                {
                    var restored = new NodeEditState
                    {
                        HasBaseline = savedHasBaseline,
                        Baseline = savedBaseline,
                        ActiveExtProps = savedActiveExt is not null ? new Dictionary<string, string>(savedActiveExt, StringComparer.OrdinalIgnoreCase) : null,
                        DisabledInline = savedDisabled is not null ? new Dictionary<string, StyleOverrideDto>(savedDisabled, StringComparer.OrdinalIgnoreCase) : null
                    };
                    _nodeEdits[target.RawValue] = restored;
                }
                RestoreNodeVisualAndLayout(target, savedDecl, savedVisual, savedExt);
            }
        };
    }

    /// <summary>
    /// Temporarily applies a CSS property value onto a matched stylesheet rule for live previewing without recording Undo or Ledger entries.
    /// </summary>
    public bool PreviewRuleProperty(ushort scopeId, int sheetIndex, int ruleIndex, string rawProp, string rawValue)
    {
        var canonical = DevToolsCssEngine.NormalizePropertyName(rawProp);
        if (canonical.Length == 0 || ruleIndex < 0) return false;

        using var scope = _reactive.EnterScope();
        var ruleKey = PackRuleKey(scopeId, sheetIndex, ruleIndex);
        var key = $"rule:{ruleKey}:{canonical}";
        if (_activePreview is null || _activePreview.Key != key)
        {
            CancelActivePreview();
            var baselineDecl = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
            if (baselineDecl is null) return false;
            var root = InspectedRoot;
            _activePreview = new LivePreviewSession
            {
                Key = key,
                RestoreBaseline = () => ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, baselineDecl, root)
            };
        }

        _activePreview.RestoreBaseline();
        var trimmed = (rawValue ?? string.Empty).Trim();
        if (trimmed.Length == 0) return true;

        var current = StyleResolver.TryCloneStyleRuleDeclaration(_arena, scopeId, sheetIndex, ruleIndex);
        if (current is null) return false;
        var candidate = current.Clone();
        if (!DevToolsCssEngine.TryApplyToStyleDeclaration(candidate, canonical, trimmed, _arena, NodeId.None, out _))
        {
            return false;
        }
        ApplyRuleSnapshotAndResolve(scopeId, sheetIndex, ruleIndex, candidate, InspectedRoot);
        return true;
    }

    /// <summary>
    /// Temporarily mutates a zero-reflection <c>.wowui</c> component <c>@param</c> or <c>Signal&lt;T&gt;</c> property for live previewing.
    /// </summary>
    public bool PreviewComponentProperty(NodeId target, string propertyName, string rawValue)
    {
        if (!WowDevToolsFeature.IsSupported || target.IsNone || !_arena.IsAlive(target) || IsNodeExcluded(target)) return false;
        if (string.IsNullOrWhiteSpace(propertyName)) return false;

        using var scope = _reactive.EnterScope();
        var compMap = BuildMountedComponentIndex();
        WowComponent? ownerComp = null;
        var ownerRootId = target.RawValue;
        if (compMap is not null)
        {
            var cur = target;
            while (!cur.IsNone && _arena.IsAlive(cur))
            {
                if (compMap.TryGetValue(cur.RawValue, out ownerComp))
                {
                    ownerRootId = cur.RawValue;
                    break;
                }
                cur = _arena.GetTopology(cur).Parent;
            }
        }
        if (ownerComp is not IDevToolsInspectableComponent inspectable) return false;

        var key = $"comp:{ownerRootId}:{propertyName}";
        if (_activePreview is null || _activePreview.Key != key)
        {
            CancelActivePreview();
            var props = new List<DevToolsComponentProperty>(8);
            inspectable.CollectDevToolsProperties(props);
            string? origVal = null;
            for (var i = 0; i < props.Count; i++)
            {
                if (string.Equals(props[i].Name, propertyName, StringComparison.Ordinal))
                {
                    origVal = props[i].Value;
                    break;
                }
            }
            if (origVal is null) return false;

            var ownerNode = new NodeId(ownerRootId);
            var capturedOrig = origVal;
            _activePreview = new LivePreviewSession
            {
                Key = key,
                RestoreBaseline = () =>
                {
                    if (inspectable.TrySetDevToolsProperty(propertyName, capturedOrig, out _))
                    {
                        _reactive.FlushFrame();
                        if (_arena.IsAlive(ownerNode))
                        {
                            StyleResolver.ResolveDirtyTree(_arena, !InspectedRoot.IsNone && _arena.IsAlive(InspectedRoot) ? InspectedRoot : ownerNode);
                            _arena.MarkDirty(ownerNode, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
                        }
                        _pipeline.RequestFrame();
                    }
                }
            };
        }

        if (!inspectable.TrySetDevToolsProperty(propertyName, rawValue, out _))
        {
            _activePreview.RestoreBaseline();
            return false;
        }

        _reactive.FlushFrame();
        var rootNode = new NodeId(ownerRootId);
        if (_arena.IsAlive(rootNode))
        {
            StyleResolver.ResolveDirtyTree(_arena, !InspectedRoot.IsNone && _arena.IsAlive(InspectedRoot) ? InspectedRoot : rootNode);
            _arena.MarkDirty(rootNode, DirtyFlags.Style | DirtyFlags.Layout | DirtyFlags.Paint);
        }
        _pipeline.RequestFrame();
        return true;
    }

    /// <summary>Temporarily updates an element's text content as the user types in DevTools.</summary>
    public bool PreviewElementText(NodeId target, string nextText)
    {
        if (target.IsNone || !_arena.IsAlive(target) || IsNodeExcluded(target)) return false;

        using var scope = _reactive.EnterScope();
        var key = $"text:{target.RawValue}";
        if (_activePreview is null || _activePreview.Key != key)
        {
            CancelActivePreview();
            var origText = _arena.GetText(target);
            _activePreview = new LivePreviewSession
            {
                Key = key,
                RestoreBaseline = () =>
                {
                    if (_arena.IsAlive(target))
                    {
                        _arena.SetText(target, origText);
                        _arena.MarkDirty(target, DirtyFlags.Layout | DirtyFlags.Paint);
                        _pipeline.RequestFrame();
                    }
                }
            };
        }

        _arena.SetText(target, nextText);
        _arena.MarkDirty(target, DirtyFlags.Layout | DirtyFlags.Paint);
        _pipeline.RequestFrame();
        return true;
    }
}
