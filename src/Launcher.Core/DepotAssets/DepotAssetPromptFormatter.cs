using System.Globalization;

namespace Launcher.Core.DepotAssets;

/// <summary>
/// Formats human-readable byte sizes and Steam depot/manifest summary lines so WPF and Avalonia
/// consent prompts display identical, testable details.
/// </summary>
public static class DepotAssetPromptFormatter
{
    public static long SumBytes(IEnumerable<long> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        long total = 0;
        foreach (long value in values)
        {
            if (value <= 0)
                continue;
            total = total > long.MaxValue - value ? long.MaxValue : total + value;
        }
        return total;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        var inv = CultureInfo.InvariantCulture;
        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;

        if (bytes < 1024)
            return string.Create(inv, $"{bytes} B");
        if (bytes < 1024L * 1024)
            return string.Create(inv, $"{bytes / kb:0.0} KB");
        if (bytes < 1024L * 1024 * 1024)
            return string.Create(inv, $"{bytes / mb:0.0} MB");

        return string.Create(inv, $"{bytes / gb:0.00} GB");
    }

    public static string FormatEstimatedSize(long estimatedBytes) =>
        estimatedBytes > 0 ? FormatBytes(estimatedBytes) : L.Text("Unknown");

    public static string FormatManifestLine(DepotManifestGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"App {group.AppId} / Depot {group.DepotId} / Manifest {group.ManifestId}");
    }

    public static IReadOnlyList<string> FormatManifestLines(DepotAssetPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Groups
            .OrderBy(g => g.AppId)
            .ThenBy(g => g.DepotId)
            .ThenBy(g => g.ManifestId)
            .Select(FormatManifestLine)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static IReadOnlyList<string> FormatManifestLines(IEnumerable<DepotAssetPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        return plans
            .SelectMany(p => p.Groups)
            .OrderBy(g => g.AppId)
            .ThenBy(g => g.DepotId)
            .ThenBy(g => g.ManifestId)
            .Select(FormatManifestLine)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
