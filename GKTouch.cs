using System;

namespace GKMD;

/// <summary>One contact on a touchscreen or touchpad, for
/// <see cref="GKController.SubmitTouch"/>. Every value follows the profile's
/// descriptor: <see cref="X"/> and <see cref="Y"/> are positions inside the
/// field's logical range (<see cref="GKTouchLayout.X"/> and
/// <see cref="GKTouchLayout.Y"/>), clamped to it, and so are
/// <see cref="Width"/>, <see cref="Height"/>, <see cref="Pressure"/> and
/// <see cref="Azimuth"/> where the descriptor has them.</summary>
public struct GKTouchContact
{
    /// <summary>The contact's identifier, the same from the report that puts
    /// it down to the one that lifts it, inside the descriptor's Contact
    /// Identifier range (<see cref="GKTouchLayout.MaxContactId"/>).</summary>
    public int Id;
    public int X;
    public int Y;
    /// <summary>In range without touching: Tip Switch off, In Range on, on a
    /// descriptor that declares In Range
    /// (<see cref="GKTouchLayout.HasInRange"/>).</summary>
    public bool Hover;
    /// <summary>A contact that is not a finger, such as a palm: Confidence
    /// off, on a descriptor that declares Confidence.</summary>
    public bool Palm;
    public int Width;
    public int Height;
    public int Pressure;
    public int Azimuth;
}

/// <summary>Touchpad buttons, for <see cref="GKController.SubmitTouch"/>.</summary>
[Flags]
public enum GKMouseButtons : byte
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
    Back = 1 << 3,
    Forward = 1 << 4,
}

/// <summary>Pen buttons and modes, for <see cref="GKPenState"/>.</summary>
[Flags]
public enum GKPenButtons : byte
{
    None = 0,
    /// <summary>Barrel Switch, the button on the pen's side.</summary>
    Barrel = 1 << 0,
    /// <summary>Eraser, the eraser end touching.</summary>
    Eraser = 1 << 1,
    /// <summary>Invert, the eraser end toward the surface.</summary>
    Invert = 1 << 2,
    /// <summary>Secondary Barrel Switch.</summary>
    SecondaryBarrel = 1 << 3,
}

/// <summary>One pen report's worth of input, for
/// <see cref="GKController.SubmitPen"/>. Values follow the profile's
/// descriptor and are clamped to each field's logical range
/// (<see cref="GKPenLayout"/>). A pen out of range reports nothing but that:
/// every switch off and pressure zero, at its last position.</summary>
public struct GKPenState
{
    public bool InRange;
    /// <summary>The tip touching the surface. A tip down is in range.</summary>
    public bool Tip;
    public GKPenButtons Buttons;
    public int X;
    public int Y;
    public int Pressure;
    public int TiltX;
    public int TiltY;
    public int Twist;
}

/// <summary>A field's logical range, minimum and maximum inclusive.</summary>
public readonly record struct GKRange(int Minimum, int Maximum);

/// <summary>What a profile's touchscreen or touchpad collection carries,
/// read from its descriptor.</summary>
public sealed class GKTouchLayout
{
    internal GKTouchLayout() { }

    /// <summary>True for a touchpad (Digitizer, Touch Pad), false for a
    /// touchscreen (Digitizer, Touch Screen).</summary>
    public bool IsTouchpad { get; internal init; }

    /// <summary>The contacts one report carries.</summary>
    public int ContactsPerReport { get; internal init; }

    /// <summary>The most contacts one submit can carry. GKMD's digitizer
    /// profiles carry this many, so one report holds every contact.</summary>
    public int MaxContacts { get; internal init; }

    /// <summary>The largest Contact Identifier the descriptor can carry.</summary>
    public int MaxContactId { get; internal init; }

    public GKRange X { get; internal init; }
    public GKRange Y { get; internal init; }
    public GKRange? Width { get; internal init; }
    public GKRange? Height { get; internal init; }
    public GKRange? Pressure { get; internal init; }
    public GKRange? Azimuth { get; internal init; }

    /// <summary>The touchpad buttons the report carries. None on a
    /// touchscreen.</summary>
    public GKMouseButtons Buttons { get; internal init; }

    /// <summary>True when every finger declares In Range.</summary>
    public bool HasInRange { get; internal init; }
}

/// <summary>What a profile's pen collection carries, read from its
/// descriptor.</summary>
public sealed class GKPenLayout
{
    internal GKPenLayout() { }

    public GKRange X { get; internal init; }
    public GKRange Y { get; internal init; }
    public GKRange? Pressure { get; internal init; }
    public GKRange? TiltX { get; internal init; }
    public GKRange? TiltY { get; internal init; }
    public GKRange? Twist { get; internal init; }

    /// <summary>The buttons and modes the report carries.</summary>
    public GKPenButtons Buttons { get; internal init; }

    /// <summary>True when the report declares In Range.</summary>
    public bool HasInRange { get; internal init; }
}
