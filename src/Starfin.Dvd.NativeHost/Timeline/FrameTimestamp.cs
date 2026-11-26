using System.Globalization;

/// <summary>Exact FFmpeg timestamp comparison across encoder and muxer time bases.</summary>
readonly record struct FrameTimestamp(long Pts, int Numerator, int Denominator)
{
    internal double Seconds => Pts * ((double)Numerator / Denominator);

    internal static bool TryParse(string ptsText, string timeBase, out FrameTimestamp value)
    {
        value = default;
        var parts = timeBase.Split('/');
        if (parts.Length != 2 || !long.TryParse(ptsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pts) ||
            pts == long.MinValue || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) || n <= 0 || d <= 0) return false;
        value = new(pts, n, d); return true;
    }

    internal bool IsAfter(FrameTimestamp other) =>
        (Int128)Pts * Numerator * other.Denominator > (Int128)other.Pts * other.Numerator * Denominator;

    // FFmpeg rescales packet timestamps with AV_ROUND_NEAR_INF: nearest tick,
    // ties away from zero. Int128 fits an int64 PTS times two positive int32s.
    // Do not use a floating-point tolerance or choose the nearest source frame.
    internal bool Matches(FrameTimestamp packet)
    {
        Int128 value = (Int128)Pts * Numerator * packet.Denominator;
        Int128 divisor = (Int128)Denominator * packet.Numerator;
        Int128 magnitude = Int128.Abs(value);
        Int128 rounded = magnitude / divisor + (magnitude % divisor >= (divisor + 1) / 2 ? 1 : 0);
        return (value < 0 ? -rounded : rounded) == packet.Pts;
    }
}
