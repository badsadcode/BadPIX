using System.Diagnostics;
using System.IO;

namespace BadPix.Canvas;

/// <summary>
/// Debug aid: with the environment variable BADPIX_TRACE_INPUT=1, every input-related window message is written to
/// %TEMP%\badpix-input.log (message, pointer type and flags, who has the mouse capture, which window is in front).
/// Off by default; costs nothing when off.
/// </summary>
public static class InputTrace
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("BADPIX_TRACE_INPUT") == "1";
    public static readonly string LogPath = Path.Combine(Path.GetTempPath(), "badpix-input.log");
    private static readonly StreamWriter? Writer = Enabled ? new StreamWriter(LogPath, append: false) { AutoFlush = true } : null;
    private static readonly long Start = Stopwatch.GetTimestamp();

    public static void Write(string where, string text)
    {
        if (Writer == null) return;
        double ms = (Stopwatch.GetTimestamp() - Start) * 1000.0 / Stopwatch.Frequency;
        lock (Writer) Writer.WriteLine($"{ms,10:0.0} {where,-7} {text}  [capture={Native.GetCapture():X} fg={Native.GetForegroundWindow():X} focus={Native.GetFocus():X}]");
    }

    public static string Name(int msg) => msg switch
    {
        0x0021 => "WM_MOUSEACTIVATE", 0x024B => "WM_POINTERACTIVATE", 0x0215 => "WM_CAPTURECHANGED",
        0x0200 => "WM_MOUSEMOVE", 0x0201 => "WM_LBUTTONDOWN", 0x0202 => "WM_LBUTTONUP", 0x0204 => "WM_RBUTTONDOWN", 0x0205 => "WM_RBUTTONUP",
        0x0207 => "WM_MBUTTONDOWN", 0x0208 => "WM_MBUTTONUP", 0x02A3 => "WM_MOUSELEAVE", 0x0084 => "WM_NCHITTEST",
        0x00A0 => "WM_NCMOUSEMOVE", 0x00A1 => "WM_NCLBUTTONDOWN", 0x00A2 => "WM_NCLBUTTONUP",
        0x0245 => "WM_POINTERUPDATE", 0x0246 => "WM_POINTERDOWN", 0x0247 => "WM_POINTERUP", 0x0249 => "WM_POINTERENTER",
        0x024A => "WM_POINTERLEAVE", 0x024C => "WM_POINTERCAPTURECHANGED", 0x0006 => "WM_ACTIVATE", 0x001C => "WM_ACTIVATEAPP",
        0x0007 => "WM_SETFOCUS", 0x0008 => "WM_KILLFOCUS", 0x0020 => "WM_SETCURSOR",
        _ => $"0x{msg:X4}",
    };

    public static bool Interesting(int msg) =>
        msg is 0x0021 or 0x024B or 0x0215 or 0x0201 or 0x0202 or 0x0204 or 0x0205 or 0x0207 or 0x0208 or 0x02A3
            or 0x00A1 or 0x00A2 or 0x0246 or 0x0247 or 0x0249 or 0x024A or 0x024C or 0x0006 or 0x001C or 0x0007 or 0x0008;

    /// <summary>Pointer type and flags for a WM_POINTER* message.</summary>
    public static string Pointer(nint wParam)
    {
        uint id = (uint)(wParam & 0xFFFF);
        string type = Native.GetPointerType(id, out var t) ? t switch { 2 => "touch", 3 => "pen", 4 => "mouse", _ => t.ToString() } : "?";
        string flags = Native.GetPointerInfo(id, out var info) ? $"0x{info.pointerFlags:X}" : "?";
        return $"id={id} type={type} flags={flags}";
    }
}
