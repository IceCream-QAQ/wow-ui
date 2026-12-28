using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using WowUI.Core;
using WowUI.Rendering.Abstractions;

namespace WowUI.Platform.Abstractions;

/// <summary>
/// Semantic virtual soft-keyboard layout hints mapped natively to Android <c>EditorInfo.inputType</c>
/// and iOS <c>UITextInputTraits.keyboardType</c> / <c>secureTextEntry</c>.
/// </summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Decimal matches HTML inputmode='decimal' and mobile DecimalPad keyboards.")]
public enum TextInputKeyboardType : byte
{
    /// <summary>Platform default text keyboard.</summary>
    Default = 0,

    /// <summary>Standard single-line plain text keyboard.</summary>
    Text = 1,

    /// <summary>Unsigned integer numeric keypad (<c>0-9</c>).</summary>
    Number = 2,

    /// <summary>Signed decimal numeric keypad (<c>0-9</c>, decimal separator, sign).</summary>
    Decimal = 3,

    /// <summary>Telephone dialer keypad (<c>0-9</c>, <c>+</c>, <c>*</c>, <c>#</c>).</summary>
    Phone = 4,

    /// <summary>Email address keyboard prioritizing <c>@</c> and <c>.</c>.</summary>
    Email = 5,

    /// <summary>URL keyboard prioritizing <c>/</c>, <c>.</c>, and domain suffixes.</summary>
    Url = 6,

    /// <summary>Search query keyboard paired with a Search action key.</summary>
    Search = 7,

    /// <summary>Masked password input disabling IME personalized learning, suggestions, and clipboard copy.</summary>
    Password = 8,

    /// <summary>Unmasked password input disabling IME personalized learning and auto-correction.</summary>
    VisiblePassword = 9,

    /// <summary>Multi-line text editor keyboard allowing newline insertion.</summary>
    Multiline = 10
}

/// <summary>
/// Semantic soft-keyboard return / action key label and behavior mapped to Android <c>ImeAction</c>
/// and iOS <c>UIReturnKeyType</c>.
/// </summary>
public enum TextInputActionKind : byte
{
    /// <summary>Platform default action key inferred from <see cref="TextInputKeyboardType"/>.</summary>
    Default = 0,

    /// <summary>Completes editing and dismisses the soft keyboard (<c>Done</c>).</summary>
    Done = 1,

    /// <summary>Navigates to the target resource or URL (<c>Go</c>).</summary>
    Go = 2,

    /// <summary>Executes a search query (<c>Search</c>).</summary>
    Search = 3,

    /// <summary>Sends a message or form payload (<c>Send</c>).</summary>
    Send = 4,

    /// <summary>Advances focus to the next editable field (<c>Next</c>).</summary>
    Next = 5,

    /// <summary>Inserts a line break inside a multi-line editor (<c>Enter</c> / <c>Return</c>).</summary>
    NewLine = 6
}

/// <summary>
/// Immutable platform-neutral soft-keyboard and IME configuration associated with a focused text input control.
/// </summary>
public readonly record struct TextInputOptions(
    TextInputKeyboardType KeyboardType = TextInputKeyboardType.Default,
    TextInputActionKind Action = TextInputActionKind.Default,
    bool AutoCapitalize = true,
    bool AutoCorrect = true,
    bool IsReadOnly = false)
{
    /// <summary>Initializes default text input options with sentence auto-capitalization and auto-correction enabled.</summary>
    public TextInputOptions()
        : this(TextInputKeyboardType.Default, TextInputActionKind.Default, AutoCapitalize: true, AutoCorrect: true, IsReadOnly: false)
    {
    }

    /// <summary>Standard single-line text options (<c>AutoCapitalize = true</c>, <c>AutoCorrect = true</c>).</summary>
    public static TextInputOptions Default => new(
        TextInputKeyboardType.Default,
        TextInputActionKind.Default,
        AutoCapitalize: true,
        AutoCorrect: true,
        IsReadOnly: false);

    /// <summary>Masked password options (<c>KeyboardType.Password</c>, <c>Done</c>, no auto-capitalize, no auto-correct).</summary>
    public static TextInputOptions Password => new(
        TextInputKeyboardType.Password,
        TextInputActionKind.Done,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>Visible (unmasked) password options (<c>KeyboardType.VisiblePassword</c>, <c>Done</c>, no auto-capitalize, no auto-correct).</summary>
    public static TextInputOptions VisiblePassword => new(
        TextInputKeyboardType.VisiblePassword,
        TextInputActionKind.Done,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>Integer numeric keypad options (<c>KeyboardType.Number</c>, <c>Done</c>, no auto-capitalize, no auto-correct).</summary>
    public static TextInputOptions Number => new(
        TextInputKeyboardType.Number,
        TextInputActionKind.Done,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>Signed decimal keypad options (<c>KeyboardType.Decimal</c>, <c>Done</c>, no auto-capitalize, no auto-correct).</summary>
    [SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Decimal matches HTML inputmode='decimal' and mobile DecimalPad keyboards.")]
    public static TextInputOptions Decimal => new(
        TextInputKeyboardType.Decimal,
        TextInputActionKind.Done,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>Search box options (<c>KeyboardType.Search</c>, <c>Action.Search</c>, no auto-capitalize, auto-correct enabled).</summary>
    public static TextInputOptions Search => new(
        TextInputKeyboardType.Search,
        TextInputActionKind.Search,
        AutoCapitalize: false,
        AutoCorrect: true,
        IsReadOnly: false);

    /// <summary>Email address options (<c>KeyboardType.Email</c>, <c>Done</c>, no auto-capitalize, no auto-correct).</summary>
    public static TextInputOptions Email => new(
        TextInputKeyboardType.Email,
        TextInputActionKind.Done,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>Telephone keypad options (<c>KeyboardType.Phone</c>, <c>Done</c>, no auto-capitalize, no auto-correct).</summary>
    public static TextInputOptions Phone => new(
        TextInputKeyboardType.Phone,
        TextInputActionKind.Done,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>URL input options (<c>KeyboardType.Url</c>, <c>Action.Go</c>, no auto-capitalize, no auto-correct).</summary>
    public static TextInputOptions Url => new(
        TextInputKeyboardType.Url,
        TextInputActionKind.Go,
        AutoCapitalize: false,
        AutoCorrect: false,
        IsReadOnly: false);

    /// <summary>Multi-line text area options (<c>KeyboardType.Multiline</c>, <c>Action.NewLine</c>, auto-capitalize and auto-correct enabled).</summary>
    public static TextInputOptions Multiline => new(
        TextInputKeyboardType.Multiline,
        TextInputActionKind.NewLine,
        AutoCapitalize: true,
        AutoCorrect: true,
        IsReadOnly: false);

    /// <summary>True when <see cref="KeyboardType"/> represents either a masked or visible password field.</summary>
    public bool IsPassword => KeyboardType is TextInputKeyboardType.Password or TextInputKeyboardType.VisiblePassword;

    /// <summary>True when <see cref="KeyboardType"/> masks characters visually (<see cref="TextInputKeyboardType.Password"/>).</summary>
    public bool IsMaskedPassword => KeyboardType == TextInputKeyboardType.Password;

    /// <summary>Resolves the effective action kind when <see cref="Action"/> is <see cref="TextInputActionKind.Default"/>.</summary>
    public TextInputActionKind EffectiveAction => Action != TextInputActionKind.Default
        ? Action
        : KeyboardType switch
        {
            TextInputKeyboardType.Search => TextInputActionKind.Search,
            TextInputKeyboardType.Url => TextInputActionKind.Go,
            TextInputKeyboardType.Multiline => TextInputActionKind.NewLine,
            _ => TextInputActionKind.Done
        };
}

/// <summary>
/// Zero-reflection per-<see cref="NodeArena"/> generational table allowing declarative input controls
/// (such as <c>AdmInput</c> and <c>AdmTextArea</c>) to associate <see cref="TextInputOptions"/> with any
/// <see cref="ElementTag.Input"/> node so platform sessions automatically configure the OS soft keyboard on focus.
/// </summary>
public sealed class NodeTextInputOptionsTable
{
    private static readonly ConditionalWeakTable<NodeArena, NodeTextInputOptionsTable> Tables = [];

    private readonly Dictionary<int, (byte Generation, TextInputOptions Options)> _entries = [];

    private NodeTextInputOptionsTable(NodeArena arena)
    {
        arena.NodeDestroyed += OnNodeDestroyed;
    }

    /// <summary>Gets or creates the <see cref="NodeTextInputOptionsTable"/> bound to <paramref name="arena"/>.</summary>
    public static NodeTextInputOptionsTable For(NodeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        return Tables.GetValue(arena, static a => new NodeTextInputOptionsTable(a));
    }

    /// <summary>Returns the existing <see cref="NodeTextInputOptionsTable"/> for <paramref name="arena"/> without allocating on miss.</summary>
    public static NodeTextInputOptionsTable? TryGetFor(NodeArena? arena)
        => arena is not null && Tables.TryGetValue(arena, out var table) ? table : null;

    /// <summary>Convenience static helper associating <paramref name="options"/> with <paramref name="node"/> in <paramref name="arena"/>.</summary>
    public static void SetOptions(NodeArena arena, NodeId node, in TextInputOptions options)
        => For(arena).Set(arena, node, in options);

    /// <summary>Convenience static helper reading <see cref="TextInputOptions"/> for <paramref name="node"/> without allocating on miss.</summary>
    public static bool TryGetOptions(NodeArena? arena, NodeId node, out TextInputOptions options)
    {
        if (arena is not null && TryGetFor(arena) is { } table)
        {
            return table.TryGet(arena, node, out options);
        }

        options = TextInputOptions.Default;
        return false;
    }

    /// <summary>
    /// Resolves <see cref="TextInputOptions"/> declared on <paramref name="node"/> (or its nearest ancestor wrapper),
    /// returning <see cref="TextInputOptions.Default"/> when none is registered.
    /// </summary>
    public static TextInputOptions ResolveOrDefault(NodeArena? arena, NodeId node)
    {
        if (arena is not null && !node.IsNone && arena.IsAlive(node) && TryGetFor(arena) is { } table)
        {
            var cur = node;
            for (var depth = 0; depth < 3 && !cur.IsNone && arena.IsAlive(cur); depth++)
            {
                if (table.TryGet(arena, cur, out var options))
                {
                    return options;
                }
                cur = arena.GetTopology(cur).Parent;
            }
        }

        return TextInputOptions.Default;
    }

    /// <summary>Removes any <see cref="TextInputOptions"/> entry stored for <paramref name="node"/> without allocating on miss.</summary>
    public static void ClearOptions(NodeArena? arena, NodeId node)
        => TryGetFor(arena)?.Clear(node);

    /// <summary>Number of active node entries currently stored in this table.</summary>
    public int Count => _entries.Count;

    /// <summary>Stores or updates <paramref name="options"/> for <paramref name="node"/>.</summary>
    public void Set(NodeArena arena, NodeId node, in TextInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (node.IsNone || !arena.IsAlive(node))
        {
            return;
        }

        _entries[node.Index] = (node.Generation, options);
    }

    /// <summary>Attempts to read the <see cref="TextInputOptions"/> stored for <paramref name="node"/>.</summary>
    public bool TryGet(NodeArena arena, NodeId node, out TextInputOptions options)
    {
        ArgumentNullException.ThrowIfNull(arena);
        if (!node.IsNone
            && arena.IsAlive(node)
            && _entries.TryGetValue(node.Index, out var entry)
            && entry.Generation == node.Generation)
        {
            options = entry.Options;
            return true;
        }

        options = TextInputOptions.Default;
        return false;
    }

    /// <summary>Returns the stored <see cref="TextInputOptions"/> for <paramref name="node"/>, or <see cref="TextInputOptions.Default"/>.</summary>
    public TextInputOptions GetOrDefault(NodeArena arena, NodeId node)
        => TryGet(arena, node, out var options) ? options : TextInputOptions.Default;

    /// <summary>Removes any entry matching <paramref name="node"/>'s index and generation.</summary>
    public bool Clear(NodeId node)
    {
        if (node.IsNone)
        {
            return false;
        }

        return _entries.TryGetValue(node.Index, out var existing)
            && existing.Generation == node.Generation
            && _entries.Remove(node.Index);
    }

    private void OnNodeDestroyed(NodeId destroyedNode) => _ = Clear(destroyedNode);
}

/// <summary>
/// Per-<see cref="NodeArena"/> ambient <see cref="ITextCaretMeasurer"/> registry allowing render backends and
/// mobile sessions to expose shaped-paragraph caret and selection hit-testing to controls without reflection.
/// </summary>
public static class TextCaretMeasurerAmbient
{
    private sealed class Slot
    {
        public ITextCaretMeasurer? CaretMeasurer;
    }

    private static readonly ConditionalWeakTable<NodeArena, Slot> Slots = [];

    /// <summary>Associates <paramref name="caretMeasurer"/> with <paramref name="arena"/> until the returned handle is disposed.</summary>
    public static IDisposable Register(NodeArena arena, ITextCaretMeasurer? caretMeasurer)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var slot = Slots.GetOrCreateValue(arena);
        slot.CaretMeasurer = caretMeasurer;
        return new ActionDisposable(() =>
        {
            if (ReferenceEquals(slot.CaretMeasurer, caretMeasurer))
            {
                slot.CaretMeasurer = null;
            }
        });
    }

    /// <summary>Returns the ambient <see cref="ITextCaretMeasurer"/> registered for <paramref name="arena"/>, or <see langword="null"/>.</summary>
    public static ITextCaretMeasurer? TryGet(NodeArena? arena)
    {
        if (arena is null)
        {
            return null;
        }

        if (Slots.TryGetValue(arena, out var slot) && slot.CaretMeasurer is not null)
        {
            return slot.CaretMeasurer;
        }

        return InputServicesAmbient.TryGetTextMeasurer(arena) as ITextCaretMeasurer;
    }
}
