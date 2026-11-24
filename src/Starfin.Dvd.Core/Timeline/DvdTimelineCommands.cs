using System.Globalization;

namespace Starfin.Dvd;

/// <summary>Deliberately small proof of cell commands that cannot branch within title video.</summary>
public static class DvdTimelineCommands
{
    // Bit positions follow libdvdnav 7.0.0 vm/decoder.c, including its CallSS menu exits.
    private static ulong Bits(ulong value, int high, int count) => (value >> (high - count + 1)) & ((1UL << count) - 1);
    private static ulong Mask(int high, int count) => ((1UL << count) - 1) << (high - count + 1);
    private static bool Parse(string? text, out ulong value)
    {
        value = 0;
        return text is { Length: 16 } && ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
    public enum CellAction { Continue, Tail }
    public sealed record Analysis(IReadOnlyDictionary<int, CellAction> Cells, string Detail, bool Supported);
    private static Analysis Reject(string detail) => new(new Dictionary<int, CellAction>(), detail, false);
    private static bool Tail(ulong command) =>
        // Unconditional LinkSIns(LinkTailPGC), with optional highlight button only.
        (command & ~Mask(15, 6)) == 0x200100000000000dUL && Bits(command, 15, 6) <= 36;
    private static bool Assignment(ulong command) =>
        // Type 3 Set (immediate or register source), unconditional, without a linked instruction.
        (command & ~(Mask(35, 4) | Mask(31, 16))) == 0x7100000000000000UL ||
        (command & ~(Mask(35, 4) | Mask(23, 8))) == 0x6100000000000000UL;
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

    public static Analysis Analyze(Pgc chain, Func<int, bool>? distinctTitle = null)
    {
        var actions = new Dictionary<int, CellAction>();
        bool needsExit = false;
        foreach (var cell in chain.Cells)
        {
            int index = cell.CommandNumber;
            ulong command = 0;
            if (index != 0 && (index < 0 || chain.CellCommands is null || index > chain.CellCommands.Count ||
                !Parse(chain.CellCommands[index - 1], out command))) return Reject($"invalid-cell-command-reference:{index}");
            if (command != 0 && !Tail(command)) return Reject($"unsupported-cell-command:{index}");
            if (!actions.TryAdd(cell.Number, command == 0 ? CellAction.Continue : CellAction.Tail)) return Reject("duplicate-cell-number");
            needsExit |= command != 0;
        }
        var post = chain.PostCommands ?? [];
        bool naturalCompletion = !needsExit && chain.Next == 0;
        for (int i = 0; i < post.Count; i++)
        {
            if (!Parse(post[i], out ulong command)) return Reject($"unsupported-post-command:{i + 1}");
            bool terminal = i == post.Count - 1;
            bool titleExit = TitleExit(command, distinctTitle);
            if (terminal && (MenuExit(command) || titleExit))
                return new(actions, titleExit ? "terminal-title-exit" : "terminal-menu-exit", true);
            bool harmless = command == 0 || Assignment(command);
            ulong unconditional = command & ~(Mask(54, 3) | Mask(15, 16));
            bool conditionalExit = Bits(command, 54, 3) is >= 1 and <= 7 &&
                (TitleExit(unconditional, distinctTitle) || MenuExit(unconditional));
            if (terminal ? !naturalCompletion || !harmless && !conditionalExit : !harmless && !conditionalExit)
                return Reject($"unsupported-post-command:{i + 1}");
        }
        return naturalCompletion ? new(actions, "natural-completion", true) : Reject("missing-terminal-exit");
    }
}
