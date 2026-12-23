namespace Nitpick.Capture;

/// <summary>A mouse cursor as Desktop Duplication describes it.</summary>
/// <param name="Height">Visible height. A monochrome cursor has twice as many rows in <paramref name="Data"/>.</param>
/// <param name="Pitch">Bytes per row of <paramref name="Data"/>.</param>
internal sealed record CursorShape(CursorKind Kind, int Width, int Height, int Pitch, byte[] Data);

/// <summary>The values match <c>DXGI_OUTDUPL_POINTER_SHAPE_TYPE</c>.</summary>
internal enum CursorKind
{
    /// <summary>A 1-bit AND mask followed by a 1-bit XOR mask.</summary>
    Monochrome = 1,

    /// <summary>BGRA with colors already multiplied by alpha.</summary>
    Color = 2,

    /// <summary>BGRA where alpha 0 replaces the screen, and alpha 255 combines the color with it by XOR.</summary>
    MaskedColor = 4,
}
