using WowUI.Core;

namespace WowUI.Platform.Abstractions;

/// <summary>
/// Physical hinge/fold posture reported by foldable mobile devices (Android API 30+ hinge sensor / WindowLayoutInfo).
/// </summary>
public enum MobilePostureKind : byte
{
    /// <summary>Standard flat slab phone/tablet or fully opened foldable screen (default).</summary>
    Flat = 0,

    /// <summary>Half-opened vertical hinge posture (book mode, left/right dual panes).</summary>
    HalfOpenedBook = 1,

    /// <summary>Half-opened horizontal hinge posture (tabletop / laptop mode, top/bottom dual panes).</summary>
    HalfOpenedTabletop = 2
}

/// <summary>
/// Axis orientation of a foldable display crease or hinge region.
/// </summary>
public enum MobileFoldOrientation : byte
{
    /// <summary>No active fold or hinge seam present.</summary>
    None = 0,

    /// <summary>Vertical fold seam splitting the viewport into left and right regions.</summary>
    Vertical = 1,

    /// <summary>Horizontal fold seam splitting the viewport into top and bottom regions.</summary>
    Horizontal = 2
}

/// <summary>
/// Immutable snapshot of a mobile device's physical foldable posture, crease bounds in logical coordinates,
/// and OS accessibility font scale factor.
/// </summary>
public readonly record struct MobileDisplayPosture(
    MobilePostureKind Posture,
    MobileFoldOrientation FoldOrientation,
    LayoutRect FoldBoundsLogical,
    float FontScale = 1f)
{
    /// <summary>Initializes the default flat posture with <c>FontScale = 1.0</c>.</summary>
    public MobileDisplayPosture()
        : this(MobilePostureKind.Flat, MobileFoldOrientation.None, default, 1f)
    {
    }

    /// <summary>Default flat display posture with unscaled (<c>1.0x</c>) typography.</summary>
    public static MobileDisplayPosture Default => new(
        MobilePostureKind.Flat,
        MobileFoldOrientation.None,
        default,
        1f);

    /// <summary>True when the device is in a half-opened book or tabletop foldable posture.</summary>
    public bool IsHalfOpened => Posture is MobilePostureKind.HalfOpenedBook or MobilePostureKind.HalfOpenedTabletop;

    /// <summary>True when a vertical or horizontal fold/hinge axis is reported.</summary>
    public bool HasFold => FoldOrientation != MobileFoldOrientation.None;
}
