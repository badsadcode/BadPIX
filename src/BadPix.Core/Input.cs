namespace BadPix.Core;

/// <summary>What kind of thing produced a sample.</summary>
public enum PointerKind { Mouse, Pen, Eraser, Touch }

/// <summary>Which values a device really reports. A finger has no pressure; many cheap pens have no tilt.</summary>
[Flags]
public enum InputCaps
{
    None = 0,
    Pressure = 1,
    Tilt = 2,
    Rotation = 4,
    Hover = 8,
}

/// <summary>Where the samples come from (shown in the pen diagnostics).</summary>
public enum InputBackend { Mouse, WindowsInk, WinTab, Companion }

/// <summary>
/// One input sample, independent of where it came from (Windows Ink, WinTab, mouse, the Android companion later).
/// Position is in canvas-window pixels (sub-pixel precision when the device has it); the canvas converts to document
/// space. Pressure is 0..1 (1 when the device has none); tilt in degrees (-90..90) and rotation in degrees (0..360) are
/// only meaningful when <see cref="Caps"/> says so.
/// </summary>
public readonly record struct InputSample(
    double X, double Y,
    float Pressure,
    float TiltX, float TiltY, float Rotation,
    PointerKind Kind, InputCaps Caps, InputBackend Backend,
    long TimestampTicks)
{
    public bool HasPressure => (Caps & InputCaps.Pressure) != 0;
    public InputSample WithPosition(double x, double y) => this with { X = x, Y = y };
}
