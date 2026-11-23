using System.Globalization;
using System.Text.Json;

namespace Starfin.Dvd.Plugin;

/// <summary>Deliberately small proof of cell commands that cannot branch within title video.</summary>
internal static class DvdTimelineCommands
{
    // Bit positions follow libdvdnav 7.0.0 vm/decoder.c, including its CallSS menu exits.
    private static ulong Bits(ulong value, int high, int count) => (value >> (high - count + 1)) & ((1UL << count) - 1);
    private static ulong Mask(int high, int count) => ((1UL << count) - 1) << (high - count + 1);
    private static bool Parse(JsonElement field, out ulong value)
    {
        value = 0;
        return field.ValueKind == JsonValueKind.String && field.GetString() is { Length: 16 } text &&
            ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
    private static bool Tail(ulong command) =>
        // Unconditional LinkSIns(LinkTailPGC), with optional highlight button only.
        (command & ~Mask(15, 6)) == 0x200100000000000dUL && Bits(command, 15, 6) <= 36;
    private static bool Assignment(ulong command) =>
        // Type 3, immediate Set (not arithmetic/swap), unconditional, without a linked instruction.
        (command & ~(Mask(35, 4) | Mask(31, 16))) == 0x7100000000000000UL;
    private static bool MenuExit(ulong command)
    {
        if (Bits(command, 63, 3) != 1 || Bits(command, 60, 1) != 1 || Bits(command, 54, 3) != 0) return false;
        ulong op = Bits(command, 51, 4), destination = Bits(command, 23, 2);
        if (op is not (6 or 8) || destination == 0) return false; // Never first-play/title jumps.
        ulong allowed = Mask(63, 4) | Mask(51, 4) | Mask(23, 2);
        if (destination is 1 or 2)
        {
            if (Bits(command, 19, 4) is < 2 or > 7) return false;
            allowed |= Mask(19, 4);
            if (op == 8 || destination == 2) allowed |= Mask(31, 8); // Call resume cell, or Jump VTS.
            if (op == 6 && destination == 2) allowed |= Mask(39, 8); // Jump VTS title.
        }
        else
        {
            if (Bits(command, 46, 15) == 0) return false;
            allowed |= Mask(46, 15); // VMGM PGC, always a menu domain.
            if (op == 8) allowed |= Mask(31, 8);
        }
        return (command & ~allowed) == 0;
    }

    private static bool TitleExit(ulong command, Func<int, bool>? distinctTitle)
    {
        // Unconditional JumpVTS_TT only. The caller proves the destination is a
        // unique different authored title/PGC, where native playback ends this unit.
        int destination = (int)Bits(command, 22, 7);
        return (command & ~Mask(22, 7)) == 0x3003000000000000UL && destination > 0 &&
            distinctTitle?.Invoke(destination) == true;
    }

    internal static bool Supported(JsonElement chain, JsonElement[] cells, out string detail, Func<int, bool>? distinctTitle = null)
    {
        detail = "cell-commands-supported";
        bool needsExit = false;
        foreach (var cell in cells)
        {
            int index = cell.GetProperty("commandNumber").GetInt32();
            if (index == 0) continue;
            if (index < 0 || !chain.TryGetProperty("cellCommands", out var commands) || commands.ValueKind != JsonValueKind.Array ||
                index > commands.GetArrayLength() || !Parse(commands[index - 1], out ulong command))
            { detail = $"invalid-cell-command-reference:{index}"; return false; }
            if (command == 0) continue;
            if (!Tail(command)) { detail = $"unsupported-cell-command:{index}"; return false; }
            needsExit = true;
        }
        if (!needsExit) return true;
        if (!chain.TryGetProperty("postCommands", out var post) || post.ValueKind != JsonValueKind.Array || post.GetArrayLength() == 0)
        { detail = "missing-terminal-exit"; return false; }
        bool titleExit = false;
        for (int i = 0; i < post.GetArrayLength(); i++)
        {
            if (!Parse(post[i], out ulong command))
            { detail = $"unsupported-post-command:{i + 1}"; return false; }
            bool terminal = i == post.GetArrayLength() - 1;
            if (terminal) titleExit = TitleExit(command, distinctTitle);
            if (terminal ? !MenuExit(command) && !titleExit : command != 0 && !Assignment(command))
            { detail = $"unsupported-post-command:{i + 1}"; return false; }
        }
        detail = titleExit ? "terminal-title-exit" : "terminal-menu-exit";
        return true;
    }
}
