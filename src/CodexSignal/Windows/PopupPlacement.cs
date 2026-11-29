using System.Windows;

namespace CodexSignal.Windows;

internal readonly record struct PopupPlacement(int Left, int Width, int Bottom, int MaximumHeight)
{
    internal const int DetailsWidthDip = 298;
    internal static int ClearancePixels(double scale) => (int)Math.Ceiling(8 * scale);

    internal static int DetailsAnchorX(Int32Rect strip, double? chevronLeft, double scale) =>
        strip.X + (chevronLeft is double offset ? (int)Math.Round(offset * scale) : strip.Width);

    internal static bool TryCalculate(Rect limits, double composerTop, double widthDip, double scale,
        Int32Rect strip, int? preferredLeft, out PopupPlacement placement)
    {
        placement = default;
        if (limits.IsEmpty) return false;

        int margin = ClearancePixels(scale);
        int leftLimit = (int)Math.Ceiling(limits.Left) + margin;
        int rightLimit = (int)Math.Floor(limits.Right) - margin;
        int width = Math.Min((int)Math.Ceiling(widthDip * scale), rightLimit - leftLimit);
        int bottom = (int)Math.Floor(Math.Min(composerTop, limits.Bottom)) - margin;
        int maximumHeight = bottom - (int)Math.Ceiling(limits.Top) - margin;
        if (width <= 0 || maximumHeight <= 0) return false;

        int left = Math.Clamp(preferredLeft ?? (strip.X + (strip.Width - width) / 2), leftLimit, rightLimit - width);
        placement = new PopupPlacement(left, width, bottom, maximumHeight);
        return true;
    }

    internal Int32Rect BoundsForHeight(int height) => new(Left, Bottom - height, Width, height);
}
