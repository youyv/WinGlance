namespace WinGlance.App.Services;

internal readonly record struct WorkArea(int X, int Y, int Width, int Height);
internal static class OverlayPlacement
{
    internal static (int X, int Y) Snap(int x, int y, int width, int height, WorkArea area, double dpi)
    {
        var position = Recover(x, y, width, height, [area]);
        double distance = 8 * (double.IsFinite(dpi) && dpi > 0 ? dpi : 96) / 96;
        int right = area.X + Math.Max(0, area.Width - width), bottom = area.Y + Math.Max(0, area.Height - height);
        int px = position.X, py = position.Y;
        if (px - area.X <= distance && px - area.X <= right - px) px = area.X;
        else if (right - px <= distance) px = right;
        if (py - area.Y <= distance && py - area.Y <= bottom - py) py = area.Y;
        else if (bottom - py <= distance) py = bottom;
        return (px, py);
    }
    // XAML dimensions are DIPs; AppWindow.Resize accepts physical pixels.
    internal static (int Width, int Height) SizeForScale(double scale, double widthDip = 510, double heightDip = 58)
    {
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        scale = Math.Clamp(scale, .5, 8);
        return (PixelCeiling(widthDip * scale), PixelCeiling(heightDip * scale));
    }

    private static int PixelCeiling(double pixels)
    {
        // A work-area pixel size divided by DPI and multiplied back can land one ULP
        // above its original integer (900 / 1.75 * 1.75). Absorb only that rounding
        // noise; real fractional pixels must still round upward.
        double integer = Math.Round(pixels);
        if (pixels > integer && pixels <= Math.BitIncrement(integer)) pixels = integer;
        return (int)Math.Ceiling(pixels);
    }

    internal static (int X, int Y) Recover(int x, int y, int width, int height, IReadOnlyList<WorkArea> areas)
    {
        if (areas.Count == 0) return (x, y);
        // Choose the monitor with the closest usable position, including negative desktop coordinates.
        var best = areas.Select(a =>
        {
            int cx = Math.Clamp(x, a.X, a.X + Math.Max(0, a.Width - width));
            int cy = Math.Clamp(y, a.Y, a.Y + Math.Max(0, a.Height - height));
            double distance = Math.Pow((double)cx - x, 2) + Math.Pow((double)cy - y, 2);
            return (X: cx, Y: cy, Distance: distance);
        }).MinBy(p => p.Distance);
        return (best.X, best.Y);
    }
}
