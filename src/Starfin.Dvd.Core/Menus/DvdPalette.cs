namespace Starfin.Dvd;

/// <summary>DVD CLUT entries are 0x00YYCrCb, studio-range BT.601.</summary>
public static class DvdPalette
{
    public static string Format(ReadOnlySpan<uint> palette)
    {
        if (palette.Length != 16) throw new InvalidDataException("Invalid DVD subpicture palette.");
        var colors = new string[16];
        for (int i = 0; i < palette.Length; i++)
        {
            uint color = palette[i];
            double y = ((color >> 16) & 255) - 16.0;
            double cr = ((color >> 8) & 255) - 128.0, cb = (color & 255) - 128.0;
            static int Channel(double v) => Math.Clamp((int)Math.Round(v), 0, 255);
            colors[i] = $"{Channel(1.164383 * y + 1.596027 * cr):x2}{Channel(1.164383 * y - .812968 * cr - .391762 * cb):x2}{Channel(1.164383 * y + 2.017232 * cb):x2}";
        }
        return string.Join(',', colors);
    }
}
