namespace WDidUDo.Core;

/// <summary>
/// Pure deterministic fighting-game SOCD (Simultaneous Opposing Cardinal Directions) resolver
/// producing standard numpad notation directions 1..9:
///   7 8 9
///   4 5 6
///   1 2 3
/// </summary>
public static class SocdResolver
{
    public static int Resolve(
        bool left,
        bool right,
        bool down,
        bool up,
        long leftTs,
        long rightTs,
        long downTs,
        long upTs,
        SocdMode mode)
    {
        int x = ResolveAxis(left, right, leftTs, rightTs, mode, preferPositive: false);
        int y = ResolveAxis(down, up, downTs, upTs, mode, preferPositive: mode == SocdMode.UpPriority);

        // Numpad layout:
        // y = -1 (Down):  1, 2, 3  -> base = 2 + x
        // y =  0 (Mid):   4, 5, 6  -> base = 5 + x
        // y = +1 (Up):    7, 8, 9  -> base = 8 + x
        return 5 + x + (y * 3);
    }

    private static int ResolveAxis(
        bool neg,
        bool pos,
        long negTs,
        long posTs,
        SocdMode mode,
        bool preferPositive)
    {
        if (neg && !pos) return -1;
        if (!neg && pos) return 1;
        if (!neg && !pos) return 0;

        // Both opposing cardinals are held simultaneously
        if (preferPositive) return 1;

        return mode switch
        {
            SocdMode.Neutral => 0,
            SocdMode.UpPriority => 0, // Horizontal L+R is still Neutral in UpPriority mode
            SocdMode.LastInput => posTs >= negTs ? 1 : -1,
            _ => 0
        };
    }
}
