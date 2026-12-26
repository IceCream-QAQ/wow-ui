using System.Globalization;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace WowUI.DevTools;

/// <summary>
/// Lightweight, AOT-lean editable <see cref="ElementTag.Input"/> controller for <see cref="InAppDevToolsPanel"/>.
/// Supports surrogate-pair-safe caret/selection navigation via <see cref="TextInputStateTable"/>, Undo/Redo,
/// clipboard shortcuts, browser-style live temporary preview as you type (<c>onLivePreview</c>), Escape-to-revert,
/// Commit-on-Blur, Enter-to-commit, <c>Tab</c>/<c>Shift+Tab</c> row cycling, cursor-aware multi-number <c>Up</c>/<c>Down</c>
/// nudging (<c>Shift</c> 10x, <c>Alt</c> 0.1x), and mouse drag scrubbing.
/// </summary>
internal sealed class DevToolsInlineInput
{
    private readonly List<string> _undo = new(8);
    private readonly List<string> _redo = new(8);
    private readonly string _placeholder;
    private readonly bool _enableNumericNudge;
    private readonly bool _commitOnBlur;
    private readonly ushort _placeholderClassAtom;
    private readonly ushort _focusedClassAtom;
    private readonly ushort _invalidClassAtom;
    private readonly IClipboard _clipboard;
    private readonly Action<string>? _onTextChanged;
    private readonly Action<string>? _onCommit;
    private readonly Action<string>? _onNudge;
    private readonly Action? _onCancel;
    private readonly Action<bool>? _onTabNavigate;
    private readonly Func<VirtualKey, KeyModifiers, bool>? _onInterceptKeyDown;
    private readonly Func<string, bool>? _onLivePreview;
    private readonly Func<string, bool>? _onTryCommit;
    private readonly RenderFramePipeline _pipeline;

    private NodeArena? _arena;
    private NodeId _node = NodeId.None;
    private string _text;
    private string _initialValue;
    private int _caret;
    private int _anchor;
    private bool _focused;
    private bool _isPreviewInvalid;
    private bool _isScrubbing;
    private float _scrubStartX;
    private string _scrubStartText = string.Empty;
    private int _scrubAppliedSteps;

    public DevToolsInlineInput(
        RenderFramePipeline pipeline,
        string? initialValue,
        string placeholder,
        ushort placeholderClassAtom,
        ushort focusedClassAtom,
        IClipboard clipboard,
        bool enableNumericNudge = false,
        Action<string>? onTextChanged = null,
        Action<string>? onCommit = null,
        Action<string>? onNudge = null,
        Action? onCancel = null,
        bool commitOnBlur = true,
        Action<bool>? onTabNavigate = null,
        Func<VirtualKey, KeyModifiers, bool>? onInterceptKeyDown = null,
        Func<string, bool>? onLivePreview = null,
        Func<string, bool>? onTryCommit = null,
        ushort invalidClassAtom = 0)
    {
        _pipeline = pipeline;
        _text = StripLineBreaks(initialValue ?? string.Empty);
        _initialValue = _text;
        _caret = _text.Length;
        _anchor = _caret;
        _placeholder = placeholder;
        _placeholderClassAtom = placeholderClassAtom;
        _focusedClassAtom = focusedClassAtom;
        _invalidClassAtom = invalidClassAtom;
        _clipboard = clipboard;
        _enableNumericNudge = enableNumericNudge;
        _commitOnBlur = commitOnBlur;
        _onTextChanged = onTextChanged;
        _onCommit = onCommit;
        _onNudge = onNudge;
        _onCancel = onCancel;
        _onTabNavigate = onTabNavigate;
        _onInterceptKeyDown = onInterceptKeyDown;
        _onLivePreview = onLivePreview;
        _onTryCommit = onTryCommit;
    }

    public NodeId Node => _node;
    public string Text => _text;
    public bool IsFocused => _focused;
    public bool IsActivelyEditing => _focused || _isScrubbing;

    private int SelectionStart => Math.Min(_anchor, _caret);
    private int SelectionEnd => Math.Max(_anchor, _caret);
    private bool HasSelection => _anchor != _caret;

    public void Attach(NodeArena arena, NodeId inputNode)
    {
        _arena = arena;
        _node = inputNode;
        arena.SetTabIndex(inputNode, 0);

        arena.AddEventListener(inputNode, EventKind.Focus, _ =>
        {
            _focused = true;
            _initialValue = _text;
            SetInvalidState(false);
            if (_arena is not null && _arena.IsAlive(inputNode))
            {
                _arena.ToggleClass(inputNode, _focusedClassAtom, true);
                StyleResolver.ResolveNode(_arena, inputNode);
                SyncVisual(forceActivityBump: true);
                _pipeline.RequestFrame();
            }
        });

        arena.AddEventListener(inputNode, EventKind.Blur, _ =>
        {
            var wasFocused = _focused;
            _focused = false;
            SetInvalidState(false);
            if (_arena is not null && _arena.IsAlive(inputNode))
            {
                _arena.ToggleClass(inputNode, _focusedClassAtom, false);
                StyleResolver.ResolveNode(_arena, inputNode);
                SyncVisual(forceActivityBump: false);
                _pipeline.RequestFrame();
            }

            if (wasFocused && !string.Equals(_text, _initialValue, StringComparison.Ordinal))
            {
                if (_commitOnBlur)
                {
                    CommitOrRevertOnBlur();
                }
                else
                {
                    _onCancel?.Invoke();
                }
            }
        });

        arena.AddEventListener(inputNode, EventKind.PointerDown, evt =>
        {
            if (_arena is null || !_arena.IsAlive(inputNode)) return;
            if (_enableNumericNudge && (evt.Modifiers & KeyModifiers.Alt) != 0)
            {
                BeginScrub(evt.PointerX);
                evt.StopPropagation();
                return;
            }
            var hitIdx = _text.Length == 0 ? 0 : _pipeline.HitTestTextCaret(inputNode, evt.PointerX, evt.PointerY);
            _caret = SnapBoundary(_text, hitIdx);
            _anchor = _caret;
            SyncVisual(forceActivityBump: true);
            _pipeline.RequestFrame();
        });

        arena.AddEventListener(inputNode, EventKind.PointerMove, evt =>
        {
            if (!_isScrubbing) return;
            UpdateScrub(evt.PointerX, evt.Modifiers);
            evt.StopPropagation();
        });

        arena.AddEventListener(inputNode, EventKind.PointerUp, evt =>
        {
            if (!_isScrubbing) return;
            EndScrub();
            evt.StopPropagation();
        });

        arena.AddEventListener(inputNode, EventKind.DoubleClick, _ =>
        {
            if (_arena is null || !_arena.IsAlive(inputNode)) return;
            _anchor = 0;
            _caret = _text.Length;
            SyncVisual(forceActivityBump: true);
            _pipeline.RequestFrame();
        });

        arena.AddEventListener(inputNode, EventKind.TextInput, evt =>
        {
            if (string.IsNullOrEmpty(evt.Text)) return;
            if (InsertText(evt.Text))
            {
                SyncVisual(forceActivityBump: true);
                NotifyLiveEditChanged();
                _pipeline.RequestFrame();
            }
            evt.StopPropagation();
        });

        arena.AddEventListener(inputNode, EventKind.KeyDown, evt =>
        {
            var vk = (VirtualKey)evt.KeyCode;
            var mods = evt.Modifiers;
            var ctrl = (mods & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
            var shift = (mods & KeyModifiers.Shift) != 0;
            var alt = (mods & KeyModifiers.Alt) != 0;

            if (_onInterceptKeyDown is not null && _onInterceptKeyDown(vk, mods))
            {
                evt.StopPropagation();
                return;
            }

            if (vk == VirtualKey.Tab && !ctrl && !alt)
            {
                if (!string.Equals(_text, _initialValue, StringComparison.Ordinal))
                {
                    CommitOrRevertOnBlur();
                }
                if (_onTabNavigate is not null)
                {
                    _onTabNavigate(shift);
                    evt.StopPropagation();
                    return;
                }
            }

            if (vk == VirtualKey.Enter)
            {
                SetInvalidState(false);
                if (_onTryCommit is not null)
                {
                    if (_onTryCommit(_text))
                    {
                        _initialValue = _text;
                    }
                    else
                    {
                        SetInvalidState(true);
                    }
                }
                else
                {
                    _initialValue = _text;
                    _onCommit?.Invoke(_text);
                }
                evt.StopPropagation();
                return;
            }

            if (vk == VirtualKey.Escape)
            {
                SetInvalidState(false);
                SetTextInternal(_initialValue, pushUndo: false);
                SyncVisual(forceActivityBump: true);
                _onCancel?.Invoke();
                _pipeline.RequestFrame();
                evt.StopPropagation();
                return;
            }

            if (_enableNumericNudge && !ctrl && (vk == VirtualKey.Up || vk == VirtualKey.Down))
            {
                var deltaDir = vk == VirtualKey.Up ? 1 : -1;
                var mult = shift ? 10.0 : (alt ? 0.1 : 1.0);
                if (TryNudgeNumericTokenAt(_text, _caret, deltaDir, mult, out var nudged, out var tokStart, out var tokEnd))
                {
                    PushUndo();
                    _text = nudged;
                    _anchor = tokStart;
                    _caret = tokEnd;
                    _initialValue = _text;
                    SetInvalidState(false);
                    SyncVisual(forceActivityBump: true);
                    _onTextChanged?.Invoke(_text);
                    if (_onNudge is not null) _onNudge(_text);
                    else if (_onTryCommit is not null) _ = _onTryCommit(_text);
                    else _onCommit?.Invoke(_text);
                    _pipeline.RequestFrame();
                    evt.StopPropagation();
                    return;
                }
            }

            var handled = false;
            var textModified = false;

            if (ctrl)
            {
                switch (vk)
                {
                    case VirtualKey.A:
                        _anchor = 0;
                        _caret = _text.Length;
                        handled = true;
                        break;
                    case VirtualKey.C:
                        if (HasSelection) _clipboard.SetText(_text.Substring(SelectionStart, SelectionEnd - SelectionStart));
                        else if (_text.Length > 0) _clipboard.SetText(_text);
                        handled = true;
                        break;
                    case VirtualKey.X:
                        if (HasSelection)
                        {
                            _clipboard.SetText(_text.Substring(SelectionStart, SelectionEnd - SelectionStart));
                            textModified = Backspace();
                        }
                        handled = true;
                        break;
                    case VirtualKey.V:
                        if (_clipboard.TryGetText(out var pasted) && !string.IsNullOrEmpty(pasted))
                        {
                            textModified = InsertText(pasted);
                        }
                        handled = true;
                        break;
                    case VirtualKey.Z:
                        textModified = shift ? Redo() : Undo();
                        handled = true;
                        break;
                    case VirtualKey.Y:
                        textModified = Redo();
                        handled = true;
                        break;
                }
            }
            else
            {
                switch (vk)
                {
                    case VirtualKey.Backspace:
                        textModified = Backspace();
                        handled = true;
                        break;
                    case VirtualKey.Delete:
                        textModified = DeleteForward();
                        handled = true;
                        break;
                    case VirtualKey.Left:
                        MoveCaret(PrevChar(_text, _caret), shift, collapseToStart: !shift && HasSelection);
                        handled = true;
                        break;
                    case VirtualKey.Right:
                        MoveCaret(NextChar(_text, _caret), shift, collapseToEnd: !shift && HasSelection);
                        handled = true;
                        break;
                    case VirtualKey.Home:
                        MoveCaret(0, shift);
                        handled = true;
                        break;
                    case VirtualKey.End:
                        MoveCaret(_text.Length, shift);
                        handled = true;
                        break;
                }
            }

            if (handled)
            {
                SyncVisual(forceActivityBump: true);
                if (textModified) NotifyLiveEditChanged();
                _pipeline.RequestFrame();
                evt.StopPropagation();
            }
        });

        SyncVisual(forceActivityBump: false);
    }

    private void NotifyLiveEditChanged()
    {
        _onTextChanged?.Invoke(_text);
        if (_onLivePreview is not null)
        {
            var ok = _onLivePreview(_text);
            SetInvalidState(!ok && _text.Trim().Length > 0);
        }
    }

    private void CommitOrRevertOnBlur()
    {
        if (_onTryCommit is not null)
        {
            if (_onTryCommit(_text))
            {
                _initialValue = _text;
            }
            else
            {
                // Revert invalid mid-typed value back to pre-focus value cleanly (browser F12 behavior)
                _onCancel?.Invoke();
                SetTextInternal(_initialValue, pushUndo: false);
                SyncVisual(forceActivityBump: false);
            }
            return;
        }

        _initialValue = _text;
        _onCommit?.Invoke(_text);
    }

    private void SetInvalidState(bool invalid)
    {
        if (_isPreviewInvalid == invalid) return;
        _isPreviewInvalid = invalid;
        if (_invalidClassAtom != 0 && _arena is not null && !_node.IsNone && _arena.IsAlive(_node))
        {
            _arena.ToggleClass(_node, _invalidClassAtom, invalid);
            StyleResolver.ResolveNode(_arena, _node);
        }
    }

    /// <summary>
    /// Attaches horizontal pointer-drag scrubbing to an external label node (e.g. a numeric property name)
    /// so dragging left/right smoothly previews the numeric token live and commits a single Undo step on release.
    /// </summary>
    public void AttachScrubHandle(NodeArena arena, NodeId labelNode)
    {
        if (!_enableNumericNudge || labelNode.IsNone || !arena.IsAlive(labelNode)) return;

        arena.AddEventListener(labelNode, EventKind.PointerDown, evt =>
        {
            BeginScrub(evt.PointerX);
            evt.StopPropagation();
        });
        arena.AddEventListener(labelNode, EventKind.PointerMove, evt =>
        {
            if (!_isScrubbing) return;
            UpdateScrub(evt.PointerX, evt.Modifiers);
            evt.StopPropagation();
        });
        arena.AddEventListener(labelNode, EventKind.PointerUp, evt =>
        {
            if (!_isScrubbing) return;
            EndScrub();
            evt.StopPropagation();
        });
    }

    private void BeginScrub(float pointerX)
    {
        _isScrubbing = true;
        _scrubStartX = pointerX;
        _scrubStartText = string.IsNullOrWhiteSpace(_text) ? "0px" : _text;
        _initialValue = _scrubStartText;
        _scrubAppliedSteps = 0;
    }

    private void UpdateScrub(float pointerX, KeyModifiers mods)
    {
        var steps = (int)MathF.Round((pointerX - _scrubStartX) / 5f);
        if (steps == _scrubAppliedSteps) return;
        _scrubAppliedSteps = steps;

        var mult = (mods & KeyModifiers.Shift) != 0 ? 10.0 : ((mods & KeyModifiers.Alt) != 0 ? 0.1 : 1.0);
        var dir = steps >= 0 ? 1 : -1;
        var absSteps = Math.Abs(steps);
        if (absSteps == 0)
        {
            SetTextInternal(_scrubStartText, pushUndo: false);
        }
        else if (TryNudgeNumericTokenAt(_scrubStartText, 0, dir, mult * absSteps, out var nudged, out _, out _))
        {
            SetTextInternal(nudged, pushUndo: false);
        }
        else
        {
            return;
        }

        SyncVisual(forceActivityBump: false);
        _onTextChanged?.Invoke(_text);
        if (_onLivePreview is not null)
        {
            _ = _onLivePreview(_text);
        }
        else if (_onNudge is not null)
        {
            _onNudge(_text);
        }
        _pipeline.RequestFrame();
    }

    private void EndScrub()
    {
        _isScrubbing = false;
        if (!string.Equals(_text, _scrubStartText, StringComparison.Ordinal))
        {
            _initialValue = _text;
            if (_onTryCommit is not null) _ = _onTryCommit(_text);
            else _onCommit?.Invoke(_text);
        }
        else
        {
            _onCancel?.Invoke();
        }
    }

    /// <summary>Updates text from external snapshots only when this input is NOT currently focused or being scrubbed.</summary>
    public void SyncExternalText(string? value)
    {
        if (IsActivelyEditing) return;
        var next = StripLineBreaks(value ?? string.Empty);
        if (string.Equals(_text, next, StringComparison.Ordinal) && string.Equals(_initialValue, next, StringComparison.Ordinal))
        {
            return;
        }
        SetTextSilently(next);
    }

    public void FocusProgrammatically(bool selectAll = true)
    {
        if (_arena is null || _node.IsNone || !_arena.IsAlive(_node)) return;
        if (selectAll)
        {
            _anchor = 0;
            _caret = _text.Length;
        }
        _arena.DispatchEvent(new RoutedEvent(EventKind.Focus, _node));
    }

    public void BlurProgrammatically()
    {
        if (!_focused) return;
        if (_arena is not null && !_node.IsNone && _arena.IsAlive(_node))
        {
            _arena.DispatchEvent(new RoutedEvent(EventKind.Blur, _node));
        }
        else
        {
            _focused = false;
        }
    }

    public void SetTextSilently(string? value)
    {
        var next = StripLineBreaks(value ?? string.Empty);
        _initialValue = next;
        _undo.Clear();
        _redo.Clear();
        _text = next;
        _caret = _text.Length;
        _anchor = _caret;
        SetInvalidState(false);
        SyncVisual(forceActivityBump: false);
    }

    private void SetTextInternal(string next, bool pushUndo)
    {
        if (string.Equals(_text, next, StringComparison.Ordinal)) return;
        if (pushUndo) PushUndo();
        _text = next;
        _caret = _text.Length;
        _anchor = _caret;
    }

    private void MoveCaret(int nextCaret, bool extend, bool collapseToStart = false, bool collapseToEnd = false)
    {
        if (collapseToStart) nextCaret = SelectionStart;
        else if (collapseToEnd) nextCaret = SelectionEnd;
        _caret = nextCaret;
        if (!extend) _anchor = _caret;
    }

    private bool InsertText(string raw)
    {
        var clean = StripLineBreaks(raw);
        if (clean.Length == 0) return false;
        PushUndo();
        var s = SelectionStart;
        var e = SelectionEnd;
        _text = string.Concat(_text.AsSpan(0, s), clean.AsSpan(), _text.AsSpan(e));
        _caret = s + clean.Length;
        _anchor = _caret;
        return true;
    }

    private bool Backspace()
    {
        if (HasSelection) return DeleteRange(SelectionStart, SelectionEnd);
        if (_caret <= 0) return false;
        return DeleteRange(PrevChar(_text, _caret), _caret);
    }

    private bool DeleteForward()
    {
        if (HasSelection) return DeleteRange(SelectionStart, SelectionEnd);
        if (_caret >= _text.Length) return false;
        return DeleteRange(_caret, NextChar(_text, _caret));
    }

    private bool DeleteRange(int start, int end)
    {
        if (start >= end) return false;
        PushUndo();
        _text = string.Concat(_text.AsSpan(0, start), _text.AsSpan(end));
        _caret = start;
        _anchor = start;
        return true;
    }

    private void PushUndo()
    {
        if (_undo.Count >= 32) _undo.RemoveAt(0);
        _undo.Add(_text);
        _redo.Clear();
    }

    private bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Add(_text);
        _text = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _caret = _text.Length;
        _anchor = _caret;
        return true;
    }

    private bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Add(_text);
        _text = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _caret = _text.Length;
        _anchor = _caret;
        return true;
    }

    private static string StripLineBreaks(string s)
    {
        if (!s.Contains('\r', StringComparison.Ordinal) && !s.Contains('\n', StringComparison.Ordinal)) return s;
        return s.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
    }

    private static int SnapBoundary(string s, int index)
    {
        var i = Math.Clamp(index, 0, s.Length);
        if (i > 0 && i < s.Length && char.IsLowSurrogate(s[i]) && char.IsHighSurrogate(s[i - 1])) i--;
        return i;
    }

    private static int PrevChar(string s, int index)
    {
        if (index <= 0) return 0;
        var prev = index - 1;
        if (prev > 0 && char.IsLowSurrogate(s[prev]) && char.IsHighSurrogate(s[prev - 1])) prev--;
        return prev;
    }

    private static int NextChar(string s, int index)
    {
        if (index >= s.Length) return s.Length;
        var next = index + 1;
        if (next < s.Length && char.IsHighSurrogate(s[index]) && char.IsLowSurrogate(s[next])) next++;
        return next;
    }

    private void SyncVisual(bool forceActivityBump)
    {
        if (_arena is null || _node.IsNone || !_arena.IsAlive(_node)) return;
        var hasText = _text.Length > 0;
        var display = hasText ? _text : _placeholder;
        _arena.SetText(_node, display);
        _arena.ToggleClass(_node, _placeholderClassAtom, !hasText);
        StyleResolver.ResolveNode(_arena, _node);

        TextInputStateTable.For(_arena).UpdateCaretAndSelection(
            _arena,
            _node,
            caretIndex: hasText ? _caret : 0,
            selectionStart: hasText ? SelectionStart : 0,
            selectionEnd: hasText ? SelectionEnd : 0,
            isShowingPlaceholder: !hasText,
            isReadOnly: false,
            hideCaret: !_focused,
            forceActivityBump: forceActivityBump);
    }

    /// <summary>
    /// Increments or decrements the first numeric token inside a CSS value string (backward-compatible helper).
    /// </summary>
    public static bool TryNudgeNumericToken(string raw, int direction, bool largeStep, out string result)
        => TryNudgeNumericTokenAt(raw, 0, direction, largeStep ? 10.0 : 1.0, out result, out _, out _);

    /// <summary>
    /// Increments or decrements the numeric token containing (or closest to) <paramref name="caretIndex"/> inside a CSS
    /// value string (e.g. nudging <c>24px</c> in <c>"12px 24px"</c> when the caret rests on the second number).
    /// </summary>
    public static bool TryNudgeNumericTokenAt(
        string raw,
        int caretIndex,
        int direction,
        double stepMultiplier,
        out string result,
        out int newTokenStart,
        out int newTokenEnd)
    {
        result = raw;
        newTokenStart = 0;
        newTokenEnd = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var clampedCaret = Math.Clamp(caretIndex, 0, raw.Length);
        var chosenStart = -1;
        var chosenEnd = -1;

        var i = 0;
        while (i < raw.Length)
        {
            var c = raw[i];
            var isSign = (c == '-' || c == '+') && i + 1 < raw.Length && (char.IsDigit(raw[i + 1]) || raw[i + 1] == '.');
            if (char.IsDigit(c) || isSign)
            {
                if (i > 0 && raw[i - 1] == '#')
                {
                    i++;
                    while (i < raw.Length && Uri.IsHexDigit(raw[i])) i++;
                    continue;
                }

                var tStart = i;
                var tEnd = i + 1;
                var seenDot = c == '.';
                while (tEnd < raw.Length)
                {
                    var nc = raw[tEnd];
                    if (char.IsDigit(nc)) { tEnd++; }
                    else if (nc == '.' && !seenDot) { seenDot = true; tEnd++; }
                    else break;
                }

                var unitEnd = tEnd;
                while (unitEnd < raw.Length && (char.IsLetter(raw[unitEnd]) || raw[unitEnd] == '%'))
                {
                    unitEnd++;
                }

                if (chosenStart < 0)
                {
                    chosenStart = tStart;
                    chosenEnd = tEnd;
                }
                if (clampedCaret >= tStart && clampedCaret <= unitEnd)
                {
                    chosenStart = tStart;
                    chosenEnd = tEnd;
                    break;
                }

                i = unitEnd;
                continue;
            }
            i++;
        }

        if (chosenStart < 0 || chosenEnd <= chosenStart) return false;
        var numSlice = raw.AsSpan(chosenStart, chosenEnd - chosenStart);
        if (!double.TryParse(numSlice, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed))
        {
            return false;
        }

        var hasDecimal = numSlice.Contains('.') || stepMultiplier < 1.0;
        var baseStep = numSlice.Contains('.') ? 0.05 : 1.0;
        var step = baseStep * stepMultiplier;
        var next = parsed + direction * step;
        var formatted = hasDecimal
            ? Math.Round(next, 2).ToString("0.##", CultureInfo.InvariantCulture)
            : Math.Round(next).ToString("0", CultureInfo.InvariantCulture);

        result = string.Concat(raw.AsSpan(0, chosenStart), formatted.AsSpan(), raw.AsSpan(chosenEnd));
        newTokenStart = chosenStart;
        newTokenEnd = chosenStart + formatted.Length;
        return true;
    }
}
