using System.Windows.Input;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Style;

namespace WowUI.AntDesign;

/// <summary>Visual variant of an <see cref="AntButton"/> aligned with Ant Design v5.</summary>
public enum AntButtonType : byte
{
    Default = 0,
    Primary = 1,
    Dashed = 2,
    Text = 3,
    Link = 4
}

/// <summary>Size preset of an <see cref="AntButton"/> aligned with Ant Design v5.</summary>
public enum AntButtonSize : byte
{
    Middle = 0,
    Small = 1,
    Large = 2
}

/// <summary>Corner geometry preset of an <see cref="AntButton"/> aligned with Ant Design v5.</summary>
public enum AntButtonShape : byte
{
    Default = 0,
    Circle = 1,
    Round = 2
}

/// <summary>Placement of <see cref="AntButton.Icon"/> relative to the button label.</summary>
public enum AntButtonIconPosition : byte
{
    Start = 0,
    End = 1
}

/// <summary>Semantic HTML button type metadata for <see cref="AntButton"/>.</summary>
public enum AntButtonHtmlType : byte
{
    Button = 0,
    Submit = 1,
    Reset = 2
}

/// <summary>
/// Ant Design v5 Button component (<c>AntButton.wowui</c> + <c>AntButton.wowui.cs</c>) supporting all types,
/// sizes, shapes, <see cref="Icon"/> / <see cref="IconPosition"/>, <see cref="Danger"/>, <see cref="Ghost"/>,
/// <see cref="Block"/>, <see cref="Disabled"/>, <see cref="Loading"/>, <see cref="OnClick"/>, MVVM <see cref="Command"/>,
/// keyboard activation (Enter/Space), and <see cref="AntWaveEffect"/> click ripple animation.
/// </summary>
public sealed partial class AntButton
{
    public AntWaveEffect Wave { get; } = new();
    public AnimationController? Animations { get; set; }
    public NodeId LabelNode { get; private set; } = NodeId.None;

    public string Text { get; set
        {
            var next = value ?? string.Empty;
            if (string.Equals(field, next, StringComparison.Ordinal)) return;
            field = next;
            SyncLabelText();
        } } = string.Empty;

    public AntButtonType Type { get; set { if (field == value) return; field = value; SyncVisualClasses(); } } = AntButtonType.Default;

    public AntButtonSize Size { get; set { if (field == value) return; field = value; SyncVisualClasses(); } } = AntButtonSize.Middle;

    public AntButtonShape Shape { get; set { if (field == value) return; field = value; SyncVisualClasses(); } } = AntButtonShape.Default;

    /// <summary>Optional built-in Ant Design vector icon rendered beside the label.</summary>
    public AntIconName Icon { get; set; } = AntIconName.None;

    /// <summary>Position of <see cref="Icon"/> (<c>Start</c> or <c>End</c>).</summary>
    public AntButtonIconPosition IconPosition { get; set; } = AntButtonIconPosition.Start;

    /// <summary>Semantic button role (<c>Button</c>, <c>Submit</c>, or <c>Reset</c>).</summary>
    public AntButtonHtmlType HtmlType { get; set; } = AntButtonHtmlType.Button;

    /// <summary>Optional link URL when rendered as a link button.</summary>
    public string? Href { get; set; }

    public bool Danger { get; set { if (field == value) return; field = value; SyncVisualClasses(); } }

    public bool Ghost { get; set { if (field == value) return; field = value; SyncVisualClasses(); } }

    public bool Block { get; set { if (field == value) return; field = value; SyncVisualClasses(); SyncLayout(); } }

    public bool Disabled { get; set { if (field == value) return; field = value; SyncInteractionStates(); } }

    public bool Loading { get; set { if (field == value) return; field = value; SyncInteractionStates(); SyncLabelText(); } }

    public bool WaveDisabled { get; set
        {
            field = value;
            Wave.Disabled = value;
        } }

    public Action? OnClick { get; set; }
    public Action<RoutedEvent>? OnClickRouted { get; set; }

    public ICommand? Command { get; set; }

    public object? CommandParameter { get; set; }

    public void ApplyTheme(
        NodeArena arena,
        in ResolvedTheme theme,
        in ButtonToken token,
        StyleSheetCache cache,
        uint componentTokenHash = 0u)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cache);
        if (RootNode.IsNone || !arena.IsAlive(RootNode)) return;

        RecordTheme(in theme);
        var handle = cache.GetOrCreate(in theme, ButtonStyles.StyleKey, in token, componentTokenHash, ButtonStyles.Generate);
        if (cache.TryGetSheet(handle, out var sheet) && sheet is not null)
        {
            ActiveStyleSheet = sheet;
            StyleResolver.RegisterScopedStyleSheet(arena, sheet);
            StyleResolver.ResolveTree(arena, RootNode);
        }
    }

    public bool TriggerWave(AnimationController? controller = null)
    {
        if (!IsMountedAlive || MountedArena is null) return false;
        if (WaveDisabled || Type is AntButtonType.Text or AntButtonType.Link) return false;

        var theme = CurrentTheme;
        var waveColor = Danger ? theme.Alias.ColorError : theme.Alias.ColorPrimary;
        return Wave.Trigger(
            MountedArena,
            RootNode,
            in theme,
            waveColor: waveColor,
            controller: controller ?? Animations,
            isDisabled: Disabled,
            isLoading: Loading);
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) => AttachArena(ctx.Arena);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        var buttonNode = rootNode;
        var arena = ctx.Arena;
        if (Icon != AntIconName.None && IconPosition == AntButtonIconPosition.Start)
        {
            ctx.MountChild(new AntIcon { Name = Icon, Size = 14f }, buttonNode, ref disposables);
        }

        if (DefaultSlot is not null)
        {
            LabelNode = NodeId.None;
            var childCtx = ctx.ForChildContainer();
            MountSlot(ref childCtx, buttonNode, ref disposables);
        }
        else
        {
            LabelNode = ctx.CreateText(buttonNode, FormatLabelText(), "ant-btn-label");
            StyleResolver.SetNodeScope(arena, LabelNode, ButtonStyles.StyleKey.ScopeId);
        }

        if (Icon != AntIconName.None && IconPosition == AntButtonIconPosition.End)
        {
            ctx.MountChild(new AntIcon { Name = Icon, Size = 14f }, buttonNode, ref disposables);
        }

        ApplyVisualClasses(arena, buttonNode);
        ApplyInteractionStates(arena, buttonNode);
        ApplyLayout(arena, buttonNode);

        void HandleClick(RoutedEvent evt)
        {
            if (!arena.IsAlive(buttonNode)) return;
            var state = arena.GetState(buttonNode);
            if (Disabled || Loading || (state & (ElementStateFlags.Disabled | ElementStateFlags.Loading)) != 0)
            {
                evt.StopImmediatePropagation();
                return;
            }

            if (!WaveDisabled && Type is not (AntButtonType.Text or AntButtonType.Link))
            {
                var theme = CurrentTheme;
                var waveColor = Danger ? theme.Alias.ColorError : theme.Alias.ColorPrimary;
                _ = Wave.Trigger(arena, buttonNode, in theme, waveColor, Animations, Disabled, Loading);
            }

            OnClick?.Invoke();
            OnClickRouted?.Invoke(evt);
        }

        void HandleKeyDown(RoutedEvent evt)
        {
            if (!arena.IsAlive(buttonNode)) return;
            var key = (VirtualKey)evt.KeyCode;
            if (key is VirtualKey.Enter or VirtualKey.Space)
            {
                var state = arena.GetState(buttonNode);
                if (Disabled || Loading || (state & (ElementStateFlags.Disabled | ElementStateFlags.Loading)) != 0)
                    return;

                evt.PreventDefault();
                var clickEvt = new RoutedEvent(EventKind.Click, buttonNode);
                _ = arena.DispatchEvent(clickEvt);
            }
        }

        arena.AddEventListener(buttonNode, EventKind.Click, HandleClick);
        arena.AddEventListener(buttonNode, EventKind.KeyDown, HandleKeyDown);
        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(buttonNode))
            {
                arena.RemoveEventListener(buttonNode, EventKind.Click, HandleClick);
                arena.RemoveEventListener(buttonNode, EventKind.KeyDown, HandleKeyDown);
            }
        }));

        if (Command is not null)
        {
            ReactiveSlotBindings.BindCommand(arena, buttonNode, ref disposables, Command, CommandParameter);
            if (Disabled) arena.SetStateFlag(buttonNode, ElementStateFlags.Disabled, true);
            if (Loading) arena.SetStateFlag(buttonNode, ElementStateFlags.Loading, true);
        }

        BindConfigThemeIfPresent(arena, buttonNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ConfigProvider? config)
    {
        var patch = config?.ButtonOverride ?? default;
        var token = ButtonToken.FromAlias(theme.Alias, in patch);
        var handle = cache.GetOrCreate(in theme, ButtonStyles.StyleKey, in token, patch.GetHash(), ButtonStyles.Generate);
        if (cache.TryGetSheet(handle, out var sheet) && sheet is not null)
        {
            ActiveStyleSheet = sheet;
            StyleResolver.RegisterScopedStyleSheet(arena, sheet);
        }
    }

    protected override void OnUnmounting()
    {
        if (MountedArena is not null)
        {
            Wave.Cancel(MountedArena, Animations);
        }
        Wave.Detach();
        LabelNode = NodeId.None;
        base.OnUnmounting();
    }

    private string FormatLabelText() => Loading
        ? (string.IsNullOrEmpty(Text) ? "..." : $"... {Text}")
        : Text;

    private void SyncLabelText()
    {
        if (MountedArena is { } arena && !LabelNode.IsNone && arena.IsAlive(LabelNode))
        {
            arena.SetText(LabelNode, FormatLabelText());
        }
    }

    private void SyncVisualClasses()
    {
        if (!IsMountedAlive || MountedArena is null) return;
        ApplyVisualClasses(MountedArena, RootNode);
        StyleResolver.ResolveNode(MountedArena, RootNode);
    }

    private void SyncInteractionStates()
    {
        if (!IsMountedAlive || MountedArena is null) return;
        ApplyInteractionStates(MountedArena, RootNode);
        StyleResolver.ResolveNode(MountedArena, RootNode);
    }

    private void SyncLayout()
    {
        if (!IsMountedAlive || MountedArena is null) return;
        ApplyLayout(MountedArena, RootNode);
    }

    private void ApplyVisualClasses(NodeArena arena, NodeId node)
    {
        arena.ToggleClass(node, ButtonStyles.ClassDefault, Type == AntButtonType.Default);
        arena.ToggleClass(node, ButtonStyles.ClassPrimary, Type == AntButtonType.Primary);
        arena.ToggleClass(node, ButtonStyles.ClassDashed, Type == AntButtonType.Dashed);
        arena.ToggleClass(node, ButtonStyles.ClassText, Type == AntButtonType.Text);
        arena.ToggleClass(node, ButtonStyles.ClassLink, Type == AntButtonType.Link);

        arena.ToggleClass(node, ButtonStyles.ClassSm, Size == AntButtonSize.Small);
        arena.ToggleClass(node, ButtonStyles.ClassLg, Size == AntButtonSize.Large);

        arena.ToggleClass(node, ButtonStyles.ClassCircle, Shape == AntButtonShape.Circle);
        arena.ToggleClass(node, ButtonStyles.ClassRound, Shape == AntButtonShape.Round);

        arena.ToggleClass(node, ButtonStyles.ClassDanger, Danger);
        arena.ToggleClass(node, ButtonStyles.ClassGhost, Ghost);
        arena.ToggleClass(node, ButtonStyles.ClassBlock, Block);

        StyleResolver.SetDataAttribute(arena, node, "data-border-style", Type == AntButtonType.Dashed ? "dashed" : "solid");
    }

    private void ApplyInteractionStates(NodeArena arena, NodeId node)
    {
        arena.SetStateFlag(node, ElementStateFlags.Disabled, Disabled);
        arena.SetStateFlag(node, ElementStateFlags.Loading, Loading);
        arena.ToggleClass(node, ButtonStyles.ClassLoading, Loading);
    }

    private void ApplyLayout(NodeArena arena, NodeId node)
    {
        var table = LayoutStyleTable.For(arena);
        ref var ext = ref table.GetMut(arena, node);
        ext.Width = Block ? LayoutLength.Percent(100f) : LayoutLength.Auto;
    }
}
