namespace Starfin.Dvd;

public sealed record DvdFilterPreset(string Name, string Path, string Description, string? Parameters = null);

public static class DvdFilterCatalog
{
    public const string NoneDescription = "Plays the video without an added visual effect.";

    public static readonly DvdFilterPreset[] Presets =
    [
        new("grain", "presets/adjust/grain/grain.slangp", "Adds animated film grain, especially in darker areas."),
        new("mono", "presets/adjust/mono/mono.slangp", "Converts the picture to black and white."),
        new("saturation", "presets/adjust/saturation/saturation.slangp", "Boosts color intensity for a more vivid picture.", "saturation=1.4"),
        new("crt-tv", "presets/crt/crt-tv/crt-tv.slangp", "Recreates a classic television with curved edges, scanlines, color bleed, and static."),
        new("eink", "presets/crt/eink/eink.slangp", "Simulates a paper display with limited gray tones and refresh ghosting."),
        new("amber-terminal", "presets/crt/phosphor-terminal/amber-terminal.slangp", "An amber monochrome display with scanlines, glow, and lingering image trails."),
        new("green-terminal", "presets/crt/phosphor-terminal/green-terminal.slangp", "A green monochrome display with scanlines, glow, and lingering image trails."),
        new("paper-terminal", "presets/crt/phosphor-terminal/paper-terminal.slangp", "A crisp white monochrome display with scanlines and lighter glow and image trails."),
        new("pvm-grille", "presets/crt/pvm-grille/pvm-grille.slangp", "A sharp broadcast-monitor look with fine scanlines and subtle highlight glow."),
        new("soft-crt", "presets/crt/soft-crt/soft-crt.slangp", "Softens the picture with gentle glow, scanlines, and film grain."),
        new("chroma-shift", "presets/glitch/chroma-shift/chroma-shift.slangp", "Adds colored fringes near the edges of the picture."),
        new("newpixie", "newpixie/newpixie-crt.slangp", "Recreates an aged CRT display with curved edges, rolling scanlines, blur, and ghosting."),
        new("newpixie-mini", "presets/crt/newpixie-mini/newpixie-mini.slangp", "A lighter CRT look with curved edges and static scanlines, without motion trails."),
        new("gameboy", "presets/crt/gameboy/gameboy.slangp", "Recreates a green Game Boy LCD with 480 dots across, dithering, and motion trails.")
    ];
    public static bool Contains(string id) => id == "none" || Presets.Any(p => p.Name == id);
    public static DvdFilterPreset Get(string id) => Presets.FirstOrDefault(p => p.Name == id) ?? throw new ArgumentException("Unknown DVD filter: " + id);
}
