using System.Globalization;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace WowUI.AntDesign.Mobile;

/// <summary>
/// Ant Design Mobile v5 multi-line TextArea backed by multiline <see cref="TextEditModel"/>,
/// configurable visible row count, <see cref="MaxLength"/> truncation, and character counter.
/// </summary>
public sealed class AdmTextArea : AdmComponentBase
{
    /// <summary>Scoped style key for <see cref="AdmTextArea"/>.</summary>
    public static readonly ComponentStyleKey ComponentKey = ComponentStyleKey.Register("WowUI.AntDesign.Mobile.AdmTextArea");
    private string _value = string.Empty;
    private Signal<string>? _valueSig;

    private string? _placeholder;
    private Signal<string?>? _placeholderSig;

    private int _rows = 2;
    private Signal<int>? _rowsSig;

    private int? _maxLength;
    private Signal<int?>? _maxLengthSig;

    private bool _showCount;
    private Signal<bool>? _showCountSig;

    private bool _readOnly;
    private Signal<bool>? _readOnlySig;

    private bool _disabled;
    private Signal<bool>? _disabledSig;

    private TextInputKeyboardType _keyboardType = TextInputKeyboardType.Multiline;
    private Signal<TextInputKeyboardType>? _keyboardTypeSig;

    private TextInputActionKind _imeAction = TextInputActionKind.NewLine;
    private Signal<TextInputActionKind>? _imeActionSig;

    private bool _syncingModel;

    /// <inheritdoc />
    public override ComponentStyleKey StyleKey => ComponentKey;

    /// <summary>Underlying multiline <see cref="TextEditModel"/>.</summary>
    public TextEditModel EditModel { get; } = new(isMultiline: true);

    /// <summary>Underlying <c>&lt;input&gt;</c> node handle when mounted.</summary>
    public NodeId InputNode { get; private set; } = NodeId.None;

    /// <summary>Mobile touch selection and floating edit menu controller attached to <see cref="InputNode"/> while mounted.</summary>
    public MobileTouchSelectionController? SelectionController { get; private set; }

    /// <summary>Soft-keyboard type published to <see cref="NodeTextInputOptionsTable"/> (defaults to <see cref="TextInputKeyboardType.Multiline"/>).</summary>
    public TextInputKeyboardType KeyboardType
    {
        get => _keyboardTypeSig is not null ? _keyboardTypeSig.Value : _keyboardType;
        set
        {
            if (_keyboardTypeSig is not null) _keyboardTypeSig.Value = value;
            _keyboardType = value;
        }
    }

    /// <summary>Soft-keyboard return action published to <see cref="NodeTextInputOptionsTable"/> (defaults to <see cref="TextInputActionKind.NewLine"/>).</summary>
    public TextInputActionKind ImeAction
    {
        get => _imeActionSig is not null ? _imeActionSig.Value : _imeAction;
        set
        {
            if (_imeActionSig is not null) _imeActionSig.Value = value;
            _imeAction = value;
        }
    }

    /// <summary>Resolved <see cref="TextInputOptions"/> published to <see cref="NodeTextInputOptionsTable"/> for <see cref="InputNode"/>.</summary>
    public TextInputOptions EffectiveTextInputOptions => new(
        KeyboardType: KeyboardType,
        Action: ImeAction,
        AutoCapitalize: true,
        AutoCorrect: true,
        IsReadOnly: ReadOnly || Disabled);

    /// <summary>Current multiline text value.</summary>
    public string Value
    {
        get => _valueSig is not null ? _valueSig.Value : _value;
        set
        {
            _syncingModel = true;
            try
            {
                EditModel.MaxLength = MaxLength;
                EditModel.SetText(value ?? string.Empty);
                var normalized = EditModel.Text;
                if (_valueSig is not null) _valueSig.Value = normalized;
                _value = normalized;
            }
            finally
            {
                _syncingModel = false;
            }
        }
    }

    /// <summary>Placeholder hint displayed when empty.</summary>
    public string? Placeholder
    {
        get => _placeholderSig is not null ? _placeholderSig.Value : _placeholder;
        set
        {
            if (_placeholderSig is not null) _placeholderSig.Value = value;
            _placeholder = value;
        }
    }

    /// <summary>Visible row height multiplier (default <c>2</c>).</summary>
    public int Rows
    {
        get => _rowsSig is not null ? _rowsSig.Value : _rows;
        set
        {
            var clamped = Math.Max(1, value);
            if (_rowsSig is not null) _rowsSig.Value = clamped;
            _rows = clamped;
        }
    }

    /// <summary>Optional maximum UTF-16 length enforced on grapheme boundaries.</summary>
    public int? MaxLength
    {
        get => _maxLengthSig is not null ? _maxLengthSig.Value : _maxLength;
        set
        {
            if (_maxLengthSig is not null) _maxLengthSig.Value = value;
            _maxLength = value;
            EditModel.MaxLength = value;
        }
    }

    /// <summary>Displays a character counter beneath the input when true.</summary>
    public bool ShowCount
    {
        get => _showCountSig is not null ? _showCountSig.Value : _showCount;
        set
        {
            if (_showCountSig is not null) _showCountSig.Value = value;
            _showCount = value;
        }
    }

    /// <summary>Prevents interactive editing.</summary>
    public bool ReadOnly
    {
        get => _readOnlySig is not null ? _readOnlySig.Value : _readOnly;
        set
        {
            if (_readOnlySig is not null) _readOnlySig.Value = value;
            _readOnly = value;
            EditModel.IsReadOnly = value || Disabled;
        }
    }

    /// <summary>Disables interaction and dims content.</summary>
    public bool Disabled
    {
        get => _disabledSig is not null ? _disabledSig.Value : _disabled;
        set
        {
            if (_disabledSig is not null) _disabledSig.Value = value;
            _disabled = value;
            EditModel.IsReadOnly = value || ReadOnly;
        }
    }

    /// <summary>Raised whenever text changes interactively.</summary>
    public Action<string>? OnChange { get; set; }

    /// <summary>Formatted character counter label (e.g. <c>"12/100"</c> or <c>"12"</c>).</summary>
    public string CountText => MaxLength is int max
        ? string.Create(CultureInfo.InvariantCulture, $"{Value.Length}/{max}")
        : Value.Length.ToString(CultureInfo.InvariantCulture);

    /// <summary>Interactively updates text, respecting <see cref="ReadOnly"/>, <see cref="Disabled"/>, and <see cref="MaxLength"/>.</summary>
    public void SetText(string text)
    {
        if (Disabled || ReadOnly) return;
        var prev = Value;
        Value = text;
        if (!string.Equals(prev, Value, StringComparison.Ordinal))
        {
            OnChange?.Invoke(Value);
        }
    }

    /// <inheritdoc />
    protected override void BuildAdmStyles(StyleSheetBuilder css, in AdmThemeToken token)
    {
        css.Rule(".adm-text-area")
           .FlexColumn()
           .Width(CssLength.Percent(100f))
           .Gap(4f);

        css.Rule(".adm-text-area-disabled")
           .Opacity(0.4f);

        css.Rule(".adm-text-area-element")
           .Width(CssLength.Percent(100f))
           .Background(new ColorRgba(0, 0, 0, 0))
           .BorderWidth(0f)
           .Color(token.ColorText)
           .FontSize(token.FontSizeLG)
           .LineHeight(1.5f);

        css.Rule(".adm-text-area-placeholder")
           .Color(token.ColorLight)
           .FontSize(token.FontSizeLG);

        css.Rule(".adm-text-area-count")
           .FlexRow()
           .JustifyContent(2)
           .Color(token.ColorWeak)
           .FontSize(token.FontSizeMD);
    }

    /// <inheritdoc />
    protected override UiNode Render()
    {
        var scheduler = ReactiveScheduler.Current;
        EditModel.MaxLength = _maxLength;
        EditModel.IsReadOnly = _readOnly || _disabled;
        EditModel.SetText(_value);

        _valueSig = new Signal<string>(EditModel.Text, scheduler);
        _placeholderSig = new Signal<string?>(_placeholder, scheduler);
        _rowsSig = new Signal<int>(Math.Max(1, _rows), scheduler);
        _maxLengthSig = new Signal<int?>(_maxLength, scheduler);
        _showCountSig = new Signal<bool>(_showCount, scheduler);
        _readOnlySig = new Signal<bool>(_readOnly, scheduler);
        _disabledSig = new Signal<bool>(_disabled, scheduler);
        _keyboardTypeSig = new Signal<TextInputKeyboardType>(_keyboardType, scheduler);
        _imeActionSig = new Signal<TextInputActionKind>(_imeAction, scheduler);

        var root = Ui.Div("adm-text-area")
            .ClassWhen("adm-text-area-disabled", () => Disabled)
            .StateWhen(ElementStateFlags.Disabled, () => Disabled)
            .Children(b =>
            {
                b.Input(() => Value, SetText)
                 .Class("adm-text-area-element")
                 .StateWhen(ElementStateFlags.Disabled, () => Disabled)
                 .StyleWhen(s => s.Height(Math.Max(1, Rows) * 26f))
                 .Ref(id => InputNode = id)
                 .On(EventKind.KeyDown, evt =>
                 {
                     if (Disabled || ReadOnly) return;
                     if ((VirtualKey)evt.KeyCode == VirtualKey.Enter)
                     {
                         _ = EditModel.InsertText("\n");
                         evt.PreventDefault();
                     }
                 });

                b.If(
                    () => string.IsNullOrEmpty(Value) && !string.IsNullOrEmpty(Placeholder),
                    () => Ui.Text(() => Placeholder).Class("adm-text-area-placeholder"));

                b.If(
                    () => ShowCount,
                    () => Ui.Div("adm-text-area-count", c => c.Text(() => CountText)));
            });

        return ConfigureRoot(
            root,
            defaultRole: SemanticsRole.TextBox,
            defaultNameGetter: () => Placeholder ?? "TextArea",
            valueGetter: () => Value,
            enabledGetter: () => !Disabled);
    }

    /// <inheritdoc />
    protected override void OnRootMounted(NodeArena arena, NodeId rootNode, ref DisposableBag disposables)
    {
        var node = InputNode;
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }

        var mountScheduler = ReactiveScheduler.Current;

        void SyncOptions()
        {
            if (!arena.IsAlive(node)) return;
            var opts = EffectiveTextInputOptions;
            NodeTextInputOptionsTable.SetOptions(arena, node, in opts);
            if ((arena.GetState(node) & ElementStateFlags.Focus) != 0)
            {
                InputServicesAmbient.TryGetImeBridge(arena)?.UpdateOptions(opts);
            }
        }

        SyncOptions();
        disposables.Add(new ReactiveEffect(SyncOptions, mountScheduler));

        void OnModelTextChanged()
        {
            if (_syncingModel) return;
            var next = EditModel.Text;
            var prev = _value;
            _value = next;
            if (_valueSig is not null) _valueSig.Value = next;
            if (arena.IsAlive(node))
            {
                arena.SetText(node, next);
            }
            if (!string.Equals(prev, next, StringComparison.Ordinal))
            {
                OnChange?.Invoke(next);
            }
        }

        void OnModelSelectionChanged()
        {
            if (!arena.IsAlive(node)) return;
            TextInputStateTable.For(arena).UpdateCaretAndSelection(
                arena,
                node,
                EditModel.CaretIndex,
                EditModel.SelectionStart,
                EditModel.SelectionEnd,
                isShowingPlaceholder: false,
                isReadOnly: ReadOnly || Disabled,
                hideCaret: Disabled);
        }

        EditModel.TextChanged += OnModelTextChanged;
        EditModel.SelectionChanged += OnModelSelectionChanged;

        var selectionCtrl = new MobileTouchSelectionController(arena, node, EditModel, triggerRootNode: rootNode);
        SelectionController = selectionCtrl;

        disposables.Add(new ActionDisposable(() =>
        {
            EditModel.TextChanged -= OnModelTextChanged;
            EditModel.SelectionChanged -= OnModelSelectionChanged;
            selectionCtrl.Dispose();
            if (ReferenceEquals(SelectionController, selectionCtrl))
            {
                SelectionController = null;
            }
            NodeTextInputOptionsTable.ClearOptions(arena, node);
            TextInputStateTable.TryGetFor(arena)?.Clear(arena, node);
            if (InputNode == node)
            {
                InputNode = NodeId.None;
            }
        }));
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        base.OnUnmounting();
        _valueSig = null;
        _placeholderSig = null;
        _rowsSig = null;
        _maxLengthSig = null;
        _showCountSig = null;
        _readOnlySig = null;
        _disabledSig = null;
        _keyboardTypeSig = null;
        _imeActionSig = null;
        SelectionController = null;
        InputNode = NodeId.None;
    }
}
