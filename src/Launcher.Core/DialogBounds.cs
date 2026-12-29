namespace Waypoint;

/// <summary>Computes safe maximum dimensions for modal dialogs so action buttons never fall below the taskbar.</summary>
public static class DialogBounds
{
    public const double FallbackMaxHeight = 720;
    public const double FallbackMaxWidth = 576;
    public const double MaxWorkAreaFraction = 0.85;
    public const double MinDialogHeight = 240;
    public const double MinDialogWidth = 400;

    /// <summary>Safe maximum height (~85% of the monitor work area height, or <see cref="FallbackMaxHeight"/> when unavailable).</summary>
    public static double MaxHeight(double? workAreaHeight)
    {
        if (workAreaHeight is not > 0 || double.IsInfinity(workAreaHeight.Value) || double.IsNaN(workAreaHeight.Value))
            return FallbackMaxHeight;
        double floorWork = Math.Floor(workAreaHeight.Value);
        return Math.Min(floorWork, Math.Max(MinDialogHeight, Math.Floor(workAreaHeight.Value * MaxWorkAreaFraction)));
    }

    /// <summary>Safe maximum width (~85% of the monitor work area width, capped at <paramref name="preferredMaxWidth"/>).</summary>
    public static double MaxWidth(double? workAreaWidth, double preferredMaxWidth = FallbackMaxWidth)
    {
        if (!double.IsFinite(preferredMaxWidth) || preferredMaxWidth <= 0)
            preferredMaxWidth = FallbackMaxWidth;
        if (workAreaWidth is not > 0 || double.IsInfinity(workAreaWidth.Value) || double.IsNaN(workAreaWidth.Value))
            return preferredMaxWidth;
        double floorWork = Math.Floor(workAreaWidth.Value);
        double safe = Math.Min(floorWork, Math.Max(MinDialogWidth, Math.Floor(workAreaWidth.Value * MaxWorkAreaFraction)));
        return Math.Min(preferredMaxWidth, safe);
    }
}
