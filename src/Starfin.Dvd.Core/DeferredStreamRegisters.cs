namespace Starfin.Dvd;

/// <summary>Finds incoming general registers used by title-entry stream settings.
/// These are deferred playback intents, not ordinary menu-only assignments.</summary>
internal static class DeferredStreamRegisters
{
    public static (int Audio, int SubtitleAngle) Find(DiscManifest disc)
    {
        int[] result = new int[3];
        foreach (var pgc in disc.TitleSets.SelectMany(t => t.ProgramChains))
        {
            int[] dependencies = Enumerable.Range(0, 16).Select(i => 1 << i).ToArray();
            foreach (string hex in pgc.PreCommands)
            {
                byte[] b = Convert.FromHexString(hex);
                if (b.Length != 8) { Array.Fill(result, 65535); continue; }
                int type = b[0] >> 5, operation = b[0] & 15;
                bool immediate = (b[0] & 16) != 0;
                int Read(int code) => (code & 128) == 0 ? dependencies[code & 15] : 0;
                if (type == 3)
                {
                    int register = b[3] & 15, input = immediate ? 0 : Read(b[5]);
                    if (operation != 1) input |= dependencies[register];
                    if ((b[1] & 112) != 0) input |= dependencies[register];
                    dependencies[register] = input;
                    if (operation == 2) dependencies[b[5] & 15] |= input;
                }
                else if (type == 2 && operation == 1 && !immediate)
                {
                    for (int stream = 1; stream <= 3; stream++)
                        if ((b[stream + 2] & 128) != 0) result[stream - 1] |= dependencies[b[stream + 2] & 15];
                }
                else if (type >= 4)
                {
                    // Unknown assignment formats cannot prove an input irrelevant.
                    Array.Fill(dependencies, 65535);
                }
            }
        }
        return (result[0], result[1] | result[2]);
    }
}
