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
    private static bool RegisterWrite(ulong command)
    {
        if (Bits(command, 63, 3) != 3) return false;
        ulong operation = Bits(command, 59, 4);
        // Set, arithmetic and bitwise operations write only the destination GPRM.
        // Swap writes a second register; Random changes the VM's random state.
        if (operation is not (1 or >= 3 and <= 7 or >= 9 and <= 11)) return false;
        bool immediate = Bits(command, 60, 1) != 0;
        ulong allowed = Mask(63, 8) | Mask(35, 4) | (immediate ? Mask(31, 16) : Mask(23, 8));
        return (command & ~allowed) == 0 && (immediate || Register(Bits(command, 23, 8)));
    }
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

    private static bool Register(ulong value) => value <= 15 || value is >= 0x80 and <= 0x97;

    private static bool ForwardGoto(ulong command, int index, int count, out int target)
    {
        target = (int)Bits(command, 7, 8) - 1; // DVD command lines are one-based.
        if (target <= index || target >= count || Bits(command, 51, 4) != 1) return false;
        ulong allowed = Mask(51, 4) | Mask(7, 8);
        if (Bits(command, 54, 3) != 0)
        {
            bool immediate = Bits(command, 55, 1) != 0;
            if (!Register(Bits(command, 39, 8)) || !immediate && !Register(Bits(command, 23, 8))) return false;
            allowed |= Mask(55, 4) | Mask(39, 8) | (immediate ? Mask(31, 16) : Mask(23, 8));
        }
        return (command & ~allowed) == 0;
    }

    private static (string Detail, bool Supported) AnalyzePostCommands(
        IReadOnlyList<string> post, bool naturalCompletion, Func<int, bool>? distinctTitle)
    {
        // All admitted branches advance. Work backward so each reachable path
        // must prove a safe exit before it can establish title duration.
        var outcomes = new (string Detail, bool Supported)[post.Count + 1];
        outcomes[post.Count] = naturalCompletion ? ("natural-completion", true) : ("missing-terminal-exit", false);
        for (int i = post.Count - 1; i >= 0; i--)
        {
            var rejected = ($"unsupported-post-command:{i + 1}", false);
            outcomes[i] = rejected;
            if (!Parse(post[i], out ulong command)) continue;
            var next = outcomes[i + 1];
            bool conditional = Bits(command, 54, 3) != 0;
            if (ForwardGoto(command, i, post.Count, out int target))
            {
                outcomes[i] = conditional ? RequireBoth(next, outcomes[target]) : outcomes[target];
            }
            else if (command == 0 || RegisterWrite(command))
            {
                outcomes[i] = next;
            }
            else
            {
                ulong jump = conditional ? command & ~(Mask(54, 3) | Mask(15, 16)) : command;
                if (conditional && (!Register(Bits(command, 15, 8)) || !Register(Bits(command, 7, 8)))) continue;
                bool titleExit = TitleExit(jump, distinctTitle);
                if (!titleExit && !MenuExit(jump)) continue;
                var exit = (titleExit ? "terminal-title-exit" : "terminal-menu-exit", true);
                outcomes[i] = conditional ? RequireBoth(next, exit) : exit;
            }
        }
        return outcomes[0];
    }

    private static (string Detail, bool Supported) RequireBoth(
        (string Detail, bool Supported) first, (string Detail, bool Supported) second)
    {
        if (!first.Supported) return first;
        if (!second.Supported) return second;
        return first.Detail == second.Detail ? first : ("terminal-post-branches", true);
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
        var post = AnalyzePostCommands(chain.PostCommands ?? [], !needsExit && chain.Next == 0, distinctTitle);
        return post.Supported ? new(actions, post.Detail, true) : Reject(post.Detail);
    }
}
