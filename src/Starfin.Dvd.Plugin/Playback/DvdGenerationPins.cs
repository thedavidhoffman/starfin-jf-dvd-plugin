using Starfin.Dvd.Plugin.Library;
namespace Starfin.Dvd.Plugin.Playback;

/// <summary>Shared publication/cleanup lock; sessions retain immutable scanned generations.</summary>
internal static class DvdGenerationPins
{
    internal static readonly object Gate = new();
    private static readonly Dictionary<string, (DvdDisc Disc, int Count)> Pins = [];
    private static string Key(string id, string generation) => id + "/" + generation;
    internal static void Add(DvdDisc disc)
    {
        lock (Gate) { string key = Key(disc.DiscId, disc.Generation); Pins.TryGetValue(key, out var old); Pins[key] = (disc, old.Count + 1); }
    }
    internal static DvdDisc? Find(string id, string generation)
    { lock (Gate) return Pins.TryGetValue(Key(id, generation), out var pin) ? pin.Disc : null; }
    internal static bool ContainsDisc(Guid id)
    { lock (Gate) return Pins.Values.Any(p => Guid.TryParse(p.Disc.DiscId, out var discId) && discId == id); }
    internal static void Release(DvdDisc disc)
    {
        lock (Gate)
        {
            string key = Key(disc.DiscId, disc.Generation);
            if (!Pins.TryGetValue(key, out var old)) return;
            if (old.Count == 1) Pins.Remove(key); else Pins[key] = (old.Disc, old.Count - 1);
        }
    }
}
