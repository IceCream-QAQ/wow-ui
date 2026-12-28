using WowUI.Controls;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.AntDesign.Mobile;

/// <summary>Input keyboard / masking hint for <see cref="AdmInput"/>.</summary>
public enum AdmInputType : byte
{
    /// <summary>Plain single-line text.</summary>
    Text = 0,

    /// <summary>Masked password text.</summary>
    Password = 1,

    /// <summary>Numeric keypad hint.</summary>
    Number = 2,

    /// <summary>Telephone keypad hint.</summary>
    Tel = 3,

    /// <summary>Email address hint.</summary>
    Email = 4
}

/// <summary>
/// Ant Design Mobile v5 single-line Input component (C+D <c>@component</c>) backed by <see cref="TextEditModel"/>,
/// two-way reactive value binding, clear button, <see cref="MaxLength"/> enforcement, and Enter-key submission.
/// </summary>
public partial class AdmInput
{
    private bool _syncing;

    /// <summary>Reactive two-way text value mirrored to the underlying <c>input</c> element.</summary>
    public Signal<string> BoundValue { get; } = new(string.Empty);

    /// <summary>Live IME composing (preedit) string displayed inline while the OS input method is composing.</summary>
    public Signal<string> ComposingPreview { get; } = new(string.Empty);

    /// <summary>Underlying <c>&lt;input&gt;</c> node handle.</summary>
    public NodeId InputNode { get; private set; } = NodeId.None;

    /// <summary>Underlying grapheme-safe <see cref="TextEditModel"/> supporting selection, Undo/Redo, and IME.</summary>
    public TextEditModel EditModel { get; } = new(isMultiline: false);

    /// <summary>Mobile touch selection and floating edit menu controller attached to <see cref="InputNode"/> while mounted.</summary>
    public MobileTouchSelectionController? SelectionController { get; private set; }

    /// <summary>True when visual input glyphs are masked as <c>•</c> bullets (via <c>Password = true</c>, <c>Type = Password</c>, or <c>KeyboardType = Password</c>).</summary>
    public bool IsPasswordMasked
        => (Password && KeyboardType != TextInputKeyboardType.VisiblePassword)
            || Type == AdmInputType.Password
            || KeyboardType == TextInputKeyboardType.Password;

    /// <summary>Resolved <see cref="TextInputOptions"/> published to <see cref="NodeTextInputOptionsTable"/> for <see cref="InputNode"/>.</summary>
    public TextInputOptions EffectiveTextInputOptions => ResolveTextInputOptions();

    /// <inheritdoc />
    public override ComponentStyleKey EffectiveStyleKey => StyleKey;

    /// <summary>Programmatically updates the input text, respecting <see cref="MaxLength"/>, <see cref="ReadOnly"/>, and <see cref="Disabled"/>.</summary>
    public void SetInputValue(string? nextValue)
    {
        if (Disabled || ReadOnly) return;
        ApplyNormalizedValue(nextValue ?? string.Empty, fireChange: true);
    }

    /// <summary>Clears the input text and invokes <see cref="OnClear"/> and <see cref="OnChange"/>.</summary>
    public void Clear()
    {
        if (Disabled || ReadOnly) return;
        ApplyNormalizedValue(string.Empty, fireChange: true);
        OnClear?.Invoke();
    }

    /// <summary>Triggers Enter-key submission when enabled.</summary>
    public void SubmitEnter()
    {
        if (Disabled) return;
        OnEnterPress?.Invoke();
    }

    /// <inheritdoc />
    public override void ApplyTheme(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cache);

        var token = ResolveThemeToken(in theme, out var patchHash);
        var sheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
        if (sheet is not null)
        {
            ActiveStyleSheet = sheet;
            var root = ActiveRootNode;
            if (!root.IsNone && arena.IsAlive(root))
            {
                StyleResolver.ResolveTree(arena, root);
            }
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        var arena = ctx.Arena;
        EditModel.IsReadOnly = ReadOnly || Disabled;
        EditModel.MaxLength = MaxLength;
        EditModel.SetText(Value ?? string.Empty);
        BoundValue.Value = EditModel.Text;

        var scheduler = ReactiveScheduler.Current;
        var inputNode = InputNode;

        void SyncInputVisualText()
        {
            if (inputNode.IsNone || !arena.IsAlive(inputNode)) return;
            var raw = BoundValue.Peek() ?? string.Empty;
            var preedit = ComposingPreview.Peek() ?? string.Empty;
            var combined = preedit.Length > 0 ? raw + preedit : raw;
            var masked = IsPasswordMasked;
            var display = masked ? BuildMaskedDisplay(combined) : combined;
            arena.SetText(inputNode, display);

            if (preedit.Length == 0 && EditModel.HasSelection)
            {
                var caret = masked ? CountGraphemes(EditModel.Text, EditModel.CaretIndex) : EditModel.CaretIndex;
                var selStart = masked ? CountGraphemes(EditModel.Text, EditModel.SelectionStart) : EditModel.SelectionStart;
                var selEnd = masked ? CountGraphemes(EditModel.Text, EditModel.SelectionEnd) : EditModel.SelectionEnd;
                TextInputStateTable.For(arena).UpdateCaretAndSelection(
                    arena,
                    inputNode,
                    caret,
                    selStart,
                    selEnd,
                    isShowingPlaceholder: false,
                    isReadOnly: ReadOnly || Disabled,
                    hideCaret: Disabled);
            }
        }

        void SyncNodeTextInputOptions()
        {
            if (inputNode.IsNone || !arena.IsAlive(inputNode)) return;
            var opts = ResolveTextInputOptions();
            NodeTextInputOptionsTable.SetOptions(arena, inputNode, in opts);
            if ((arena.GetState(inputNode) & ElementStateFlags.Focus) != 0)
            {
                InputServicesAmbient.TryGetImeBridge(arena)?.UpdateOptions(opts);
            }
        }

        // Effect 1: External Value / Type / Password / KeyboardType / ImeAction / MaxLength / ReadOnly / Disabled prop changes -> sync model, options & visual text.
        // Uses BoundValue.Peek() so internal typing updates to BoundValue never loop back and overwrite with stale Value.
        disposables.Add(new ReactiveEffect(() =>
        {
            EditModel.IsReadOnly = ReadOnly || Disabled;
            EditModel.MaxLength = MaxLength;
            var extVal = Value ?? string.Empty;
            _ = Type;
            _ = Password;
            _ = KeyboardType;
            _ = ImeAction;
            SyncNodeTextInputOptions();
            if (!_syncing && !string.Equals(extVal, BoundValue.Peek(), StringComparison.Ordinal))
            {
                ApplyNormalizedValue(extVal, fireChange: false);
            }
            SyncInputVisualText();
        }, scheduler));

        // Effect 2: Direct BoundValue signal updates -> sync model, Value prop, visual text & OnChange.
        disposables.Add(new ReactiveEffect(() =>
        {
            var current = BoundValue.Value ?? string.Empty;
            if (_syncing)
            {
                SyncInputVisualText();
                return;
            }
            if (Disabled || ReadOnly)
            {
                _syncing = true;
                try { BoundValue.Value = EditModel.Text; }
                finally { _syncing = false; }
                SyncInputVisualText();
                return;
            }

            if (!string.Equals(current, EditModel.Text, StringComparison.Ordinal))
            {
                ApplyNormalizedValue(current, fireChange: true);
            }
            SyncInputVisualText();
        }, scheduler));

        if (!inputNode.IsNone && arena.IsAlive(inputNode))
        {
            SyncNodeTextInputOptions();

            void OnEditModelTextChanged()
            {
                if (_syncing) return;
                _syncing = true;
                try
                {
                    var normalized = EditModel.Text;
                    BoundValue.Value = normalized;
                    Value = normalized;
                }
                finally
                {
                    _syncing = false;
                }
                SyncInputVisualText();
                OnChange?.Invoke(EditModel.Text);
            }

            void OnEditModelSelectionChanged()
            {
                if (inputNode.IsNone || !arena.IsAlive(inputNode)) return;
                if (ComposingPreview.Peek().Length > 0) return;
                var masked = IsPasswordMasked;
                var caret = masked ? CountGraphemes(EditModel.Text, EditModel.CaretIndex) : EditModel.CaretIndex;
                var selStart = masked ? CountGraphemes(EditModel.Text, EditModel.SelectionStart) : EditModel.SelectionStart;
                var selEnd = masked ? CountGraphemes(EditModel.Text, EditModel.SelectionEnd) : EditModel.SelectionEnd;
                TextInputStateTable.For(arena).UpdateCaretAndSelection(
                    arena,
                    inputNode,
                    caret,
                    selStart,
                    selEnd,
                    isShowingPlaceholder: false,
                    isReadOnly: ReadOnly || Disabled,
                    hideCaret: Disabled);
            }

            EditModel.TextChanged += OnEditModelTextChanged;
            EditModel.SelectionChanged += OnEditModelSelectionChanged;

            var selectionCtrl = new MobileTouchSelectionController(
                arena,
                inputNode,
                EditModel,
                triggerRootNode: rootNode)
            {
                IsPasswordProvider = () => ResolveTextInputOptions().IsPassword
            };
            SelectionController = selectionCtrl;

            void OnTextInput(RoutedEvent evt)
            {
                if (Disabled || ReadOnly) return;
                var incoming = evt.Text ?? string.Empty;
                if (evt.IsIncrementalTextInput)
                {
                    if (incoming.Length > 0)
                    {
                        _ = EditModel.InsertText(incoming);
                    }
                }
                else
                {
                    ApplyNormalizedValue(incoming, fireChange: true);
                }
                SyncInputVisualText();
                TextInputStateTable.For(arena).NotifyCaretActivity(arena, inputNode);
                evt.PreventDefault();
            }

            void OnKeyDown(RoutedEvent evt)
            {
                if (Disabled) return;
                var key = (VirtualKey)evt.KeyCode;
                if (key == VirtualKey.Enter)
                {
                    SubmitEnter();
                    evt.PreventDefault();
                    return;
                }

                if (key == VirtualKey.Backspace && !ReadOnly)
                {
                    if (EditModel.Backspace())
                    {
                        SyncInputVisualText();
                        TextInputStateTable.For(arena).NotifyCaretActivity(arena, inputNode);
                    }
                    evt.PreventDefault();
                }
            }

            arena.AddEventListener(inputNode, EventKind.TextInput, OnTextInput);
            arena.AddEventListener(inputNode, EventKind.KeyDown, OnKeyDown);

            IImeBridge? imeBridge = InputServicesAmbient.TryGetImeBridge(arena);
            Action<ImeCompositionUpdate>? onImeUpdate = null;
            Action? onImeEnd = null;
            if (imeBridge is not null)
            {
                onImeUpdate = update =>
                {
                    if (Disabled || ReadOnly || inputNode.IsNone || !arena.IsAlive(inputNode)) return;
                    if ((arena.GetState(inputNode) & ElementStateFlags.Focus) == 0) return;
                    ComposingPreview.Value = update.Text ?? string.Empty;
                    SyncInputVisualText();
                    TextInputStateTable.For(arena).NotifyCaretActivity(arena, inputNode);
                };
                onImeEnd = () =>
                {
                    if (ComposingPreview.Peek().Length == 0) return;
                    ComposingPreview.Value = string.Empty;
                    SyncInputVisualText();
                };
                imeBridge.CompositionUpdated += onImeUpdate;
                imeBridge.CompositionEnded += onImeEnd;
            }

            disposables.Add(new ActionDisposable(() =>
            {
                EditModel.TextChanged -= OnEditModelTextChanged;
                EditModel.SelectionChanged -= OnEditModelSelectionChanged;
                selectionCtrl.Dispose();
                if (ReferenceEquals(SelectionController, selectionCtrl))
                {
                    SelectionController = null;
                }
                NodeTextInputOptionsTable.ClearOptions(arena, inputNode);
                TextInputStateTable.TryGetFor(arena)?.Clear(arena, inputNode);

                if (imeBridge is not null)
                {
                    if (onImeUpdate is not null) imeBridge.CompositionUpdated -= onImeUpdate;
                    if (onImeEnd is not null) imeBridge.CompositionEnded -= onImeEnd;
                }
                ComposingPreview.Value = string.Empty;
                if (arena.IsAlive(inputNode))
                {
                    arena.RemoveEventListener(inputNode, EventKind.TextInput, OnTextInput);
                    arena.RemoveEventListener(inputNode, EventKind.KeyDown, OnKeyDown);
                }
                InputNode = NodeId.None;
            }));
        }

        InitializeAdmRoot(
            arena,
            rootNode,
            ref disposables,
            defaultRole: SemanticsRole.TextBox,
            defaultNameGetter: () => Placeholder,
            valueGetter: () => IsPasswordMasked ? BuildMaskedDisplay(BoundValue.Value) : BoundValue.Value,
            enabledGetter: () => !Disabled);
    }

    private TextInputOptions ResolveTextInputOptions()
    {
        TextInputKeyboardType effectiveKeyboard;
        if (KeyboardType != TextInputKeyboardType.Default)
        {
            effectiveKeyboard = KeyboardType;
        }
        else if (Password)
        {
            effectiveKeyboard = TextInputKeyboardType.Password;
        }
        else
        {
            effectiveKeyboard = Type switch
            {
                AdmInputType.Password => TextInputKeyboardType.Password,
                AdmInputType.Number => TextInputKeyboardType.Number,
                AdmInputType.Tel => TextInputKeyboardType.Phone,
                AdmInputType.Email => TextInputKeyboardType.Email,
                _ => TextInputKeyboardType.Default
            };
        }

        var effectiveAction = ImeAction != TextInputActionKind.Default
            ? ImeAction
            : effectiveKeyboard switch
            {
                TextInputKeyboardType.Search => TextInputActionKind.Search,
                TextInputKeyboardType.Url => TextInputActionKind.Go,
                TextInputKeyboardType.Multiline => TextInputActionKind.NewLine,
                _ => TextInputActionKind.Done
            };

        var disableAutoText = effectiveKeyboard is TextInputKeyboardType.Password
            or TextInputKeyboardType.VisiblePassword
            or TextInputKeyboardType.Number
            or TextInputKeyboardType.Decimal
            or TextInputKeyboardType.Phone
            or TextInputKeyboardType.Email
            or TextInputKeyboardType.Url;

        var autoCap = !disableAutoText && effectiveKeyboard != TextInputKeyboardType.Search;
        var autoCorrect = !disableAutoText;

        return new TextInputOptions(
            KeyboardType: effectiveKeyboard,
            Action: effectiveAction,
            AutoCapitalize: autoCap,
            AutoCorrect: autoCorrect,
            IsReadOnly: ReadOnly || Disabled);
    }

    private static string BuildMaskedDisplay(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : new string('\u2022', CountGraphemes(text, text.Length));

    private static int CountGraphemes(string text, int utf16Limit)
    {
        if (string.IsNullOrEmpty(text) || utf16Limit <= 0) return 0;
        var limit = Math.Min(utf16Limit, text.Length);
        var count = 0;
        var idx = 0;
        while (idx < limit)
        {
            var len = Math.Max(1, System.Globalization.StringInfo.GetNextTextElementLength(text.AsSpan(idx)));
            if (idx + len > limit) break;
            idx += len;
            count++;
        }
        return count;
    }

    private void ApplyNormalizedValue(string raw, bool fireChange)
    {
        _syncing = true;
        try
        {
            EditModel.MaxLength = MaxLength;
            EditModel.SetText(raw);
            var normalized = EditModel.Text;
            BoundValue.Value = normalized;
            Value = normalized;
        }
        finally
        {
            _syncing = false;
        }

        if (fireChange)
        {
            OnChange?.Invoke(EditModel.Text);
        }
    }
}
