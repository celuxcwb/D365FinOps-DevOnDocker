using System;
using System.Drawing;

namespace D365FinOpsOnDockerTools.Tray;

/// <summary>Scales fixed pixel sizes to the screen DPI (the app is DPI aware through app.manifest).</summary>
internal static class Ui
{
    private static readonly float Factor = ReadFactor();

    public static int S(int pixels) => (int)Math.Round(pixels * Factor);

    public static Size S(int width, int height) => new(S(width), S(height));

    private static float ReadFactor()
    {
        using var graphics = Graphics.FromHwnd(IntPtr.Zero);
        return graphics.DpiX / 96f;
    }
}
