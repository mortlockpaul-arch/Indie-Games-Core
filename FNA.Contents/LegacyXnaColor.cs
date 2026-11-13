using Microsoft.Xna.Framework;

namespace IndieGames.Compatibility;

public static class LegacyXnaColor
{
    public static Color WithAlpha(Color color, float alpha)
    {
        color.A = (byte)System.MathF.Round(System.Math.Clamp(alpha, 0f, 1f) * 255f);
        return color;
    }
}
