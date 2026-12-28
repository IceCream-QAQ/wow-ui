using WowUI.Platform.Abstractions;

namespace WowUI.Platform.Mobile.Ios;

/// <summary>
/// Observes iOS hardware safe-area insets (notch, Dynamic Island, home indicator, landscape cutouts)
/// and UIKit virtual keyboard notifications (<c>UIKeyboardWillShowNotification</c>,
/// <c>UIKeyboardWillHideNotification</c>, <c>UIKeyboardWillChangeFrameNotification</c>),
/// projecting merged <see cref="SafeAreaInsets"/> into <see cref="WindowMetrics.SafeArea"/>.
/// </summary>
public sealed class IosSafeAreaObserver
{
    public IosSafeAreaObserver(SafeAreaInsets? initialSafeArea = null, MobileDisplayPosture? initialDisplayPosture = null)
    {
        HardwareSafeArea = initialSafeArea ?? DynamicIslandPortrait;
        KeyboardHeight = MathF.Max(0f, HardwareSafeArea.KeyboardHeight);
        CurrentSafeArea = HardwareSafeArea with { KeyboardHeight = KeyboardHeight };
        CurrentDisplayPosture = NormalizeDisplayPosture(initialDisplayPosture ?? MobileDisplayPosture.Default);
    }

    /// <summary>Typical iPhone Dynamic Island portrait safe area (Top=59pt, Bottom=34pt home indicator).</summary>
    public static SafeAreaInsets DynamicIslandPortrait => new(Top: 59f, Right: 0f, Bottom: 34f, Left: 0f, KeyboardHeight: 0f);

    /// <summary>Typical iPhone notch portrait safe area (Top=47pt, Bottom=34pt home indicator).</summary>
    public static SafeAreaInsets NotchPortrait => new(Top: 47f, Right: 0f, Bottom: 34f, Left: 0f, KeyboardHeight: 0f);

    /// <summary>Typical iPhone Dynamic Island landscape safe area (Left=59pt, Right=59pt, Bottom=21pt).</summary>
    public static SafeAreaInsets DynamicIslandLandscape => new(Top: 0f, Right: 59f, Bottom: 21f, Left: 59f, KeyboardHeight: 0f);

    /// <summary>Latest merged safe-area insets including current <see cref="KeyboardHeight"/>.</summary>
    public SafeAreaInsets CurrentSafeArea { get; private set; }

    /// <summary>Latest hardware safe-area insets excluding virtual keyboard height.</summary>
    public SafeAreaInsets HardwareSafeArea { get; private set; }

    /// <summary>Current logical virtual keyboard height in UIKit points.</summary>
    public float KeyboardHeight { get; private set; }

    /// <summary>True while the virtual keyboard overlaps the window.</summary>
    public bool IsKeyboardVisible => KeyboardHeight > 0f;

    /// <summary>Animation duration (in milliseconds) reported by the most recent keyboard notification.</summary>
    public double LastKeyboardAnimationDurationMs { get; private set; }

    /// <summary>Latest display posture and Dynamic Type accessibility font scale reported on iOS.</summary>
    public MobileDisplayPosture CurrentDisplayPosture { get; private set; } = MobileDisplayPosture.Default;

    /// <summary>Latest Dynamic Type accessibility font scale reported on iOS (defaults to <c>1.0</c>).</summary>
    public float FontScale => CurrentDisplayPosture.FontScale;

    /// <summary>Raised whenever merged hardware + keyboard safe-area insets change.</summary>
    public event Action<SafeAreaInsets>? SafeAreaChanged;

    /// <summary>Raised whenever <see cref="KeyboardHeight"/> changes.</summary>
    public event Action<float>? KeyboardInsetChanged;

    /// <summary>Raised whenever <see cref="CurrentDisplayPosture"/> or Dynamic Type <see cref="FontScale"/> changes.</summary>
    public event Action<MobileDisplayPosture>? DisplayPostureChanged;

    /// <summary>Applies updated UIKit <c>UIView.safeAreaInsets</c> (in logical points).</summary>
    public void UpdateHardwareSafeArea(IosUiEdgeInsets edgeInsets)
        => UpdateHardwareSafeArea(new SafeAreaInsets(
            Top: MathF.Max(0f, (float)edgeInsets.Top),
            Right: MathF.Max(0f, (float)edgeInsets.Right),
            Bottom: MathF.Max(0f, (float)edgeInsets.Bottom),
            Left: MathF.Max(0f, (float)edgeInsets.Left),
            KeyboardHeight: KeyboardHeight));

    /// <summary>Applies updated hardware safe-area insets while preserving active keyboard height unless explicitly provided.</summary>
    public void UpdateHardwareSafeArea(SafeAreaInsets safeArea)
    {
        HardwareSafeArea = new SafeAreaInsets(
            MathF.Max(0f, safeArea.Top),
            MathF.Max(0f, safeArea.Right),
            MathF.Max(0f, safeArea.Bottom),
            MathF.Max(0f, safeArea.Left),
            KeyboardHeight: 0f);

        var keyboardChanged = false;
        if (safeArea.KeyboardHeight > 0f)
        {
            var nextKeyboard = MathF.Max(0f, safeArea.KeyboardHeight);
            keyboardChanged = MathF.Abs(KeyboardHeight - nextKeyboard) > 0.001f;
            KeyboardHeight = nextKeyboard;
        }

        PublishMerged(keyboardChanged: keyboardChanged);
    }

    /// <summary>Handles <c>UIKeyboardWillShowNotification</c> with end frame height (in UIKit logical points).</summary>
    /// <param name="keyboardHeightPoints">End-frame keyboard height in UIKit logical points.</param>
    /// <param name="animationDurationMs">Keyboard presentation animation duration in milliseconds.</param>
    /// <param name="subtractBottomSafeArea">When <see langword="true"/>, subtracts <see cref="HardwareSafeArea"/> bottom inset (e.g. Home Indicator) so <c>SafeArea.Bottom + SafeArea.KeyboardHeight</c> never double-counts it.</param>
    public void OnKeyboardWillShow(
        float keyboardHeightPoints,
        double animationDurationMs = 250.0,
        bool subtractBottomSafeArea = false)
    {
        LastKeyboardAnimationDurationMs = Math.Max(0.0, animationDurationMs);
        var raw = MathF.Max(0f, keyboardHeightPoints);
        var next = subtractBottomSafeArea ? MathF.Max(0f, raw - HardwareSafeArea.Bottom) : raw;
        var changed = MathF.Abs(KeyboardHeight - next) > 0.001f;
        KeyboardHeight = next;
        PublishMerged(keyboardChanged: changed);
    }

    /// <summary>Handles <c>UIKeyboardWillChangeFrameNotification</c> using the intersection of <paramref name="keyboardEndFrame"/> and window height.</summary>
    /// <param name="keyboardEndFrame">Keyboard end frame converted into the host window/view coordinate space (logical points).</param>
    /// <param name="windowLogicalHeight">Logical height of the host window/view in UIKit points.</param>
    /// <param name="animationDurationMs">Keyboard frame-change animation duration in milliseconds.</param>
    /// <param name="subtractBottomSafeArea">When <see langword="true"/>, subtracts <see cref="HardwareSafeArea"/> bottom inset (e.g. Home Indicator) so <c>SafeArea.Bottom + SafeArea.KeyboardHeight</c> never double-counts it.</param>
    public void OnKeyboardWillChangeFrame(
        IosCgRect keyboardEndFrame,
        double windowLogicalHeight,
        double animationDurationMs = 250.0,
        bool subtractBottomSafeArea = false)
    {
        LastKeyboardAnimationDurationMs = Math.Max(0.0, animationDurationMs);
        var overlap = Math.Max(0.0, windowLogicalHeight - keyboardEndFrame.Origin.Y);
        var overlapHeight = (float)Math.Min(overlap, Math.Max(0.0, keyboardEndFrame.Size.Height));
        var netHeight = subtractBottomSafeArea
            ? MathF.Max(0f, overlapHeight - HardwareSafeArea.Bottom)
            : overlapHeight;
        var changed = MathF.Abs(KeyboardHeight - netHeight) > 0.001f;
        KeyboardHeight = netHeight;
        PublishMerged(keyboardChanged: changed);
    }

    /// <summary>Handles <c>UIKeyboardWillHideNotification</c>.</summary>
    public void OnKeyboardWillHide(double animationDurationMs = 250.0)
    {
        LastKeyboardAnimationDurationMs = Math.Max(0.0, animationDurationMs);
        var changed = KeyboardHeight > 0.001f;
        KeyboardHeight = 0f;
        PublishMerged(keyboardChanged: changed);
    }

    /// <summary>Applies updated display posture and Dynamic Type font scale metadata.</summary>
    public void UpdateDisplayPosture(MobileDisplayPosture posture)
    {
        var normalized = NormalizeDisplayPosture(posture);
        if (CurrentDisplayPosture == normalized)
        {
            return;
        }

        CurrentDisplayPosture = normalized;
        DisplayPostureChanged?.Invoke(normalized);
    }

    /// <summary>Applies an updated iOS Dynamic Type font scale factor while preserving posture state.</summary>
    public void UpdateFontScale(float fontScale)
        => UpdateDisplayPosture(CurrentDisplayPosture with { FontScale = fontScale });

    private static MobileDisplayPosture NormalizeDisplayPosture(MobileDisplayPosture posture)
    {
        var scale = float.IsFinite(posture.FontScale) && posture.FontScale > 0f
            ? posture.FontScale
            : 1f;
        return posture with { FontScale = scale };
    }

    private void PublishMerged(bool keyboardChanged)
    {
        var merged = HardwareSafeArea with { KeyboardHeight = KeyboardHeight };
        var safeAreaChanged = merged != CurrentSafeArea;
        CurrentSafeArea = merged;

        if (safeAreaChanged)
        {
            SafeAreaChanged?.Invoke(merged);
        }

        if (keyboardChanged)
        {
            KeyboardInsetChanged?.Invoke(KeyboardHeight);
        }
    }
}
