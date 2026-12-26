using System.Globalization;

namespace EstirahaLibraryCopier.Core.Utilities;

public static class FormattingHelper
{
    public static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0)
            return "غير معروف";

        return FormatBytes(bytes.Value);
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["بايت", "ك.ب", "م.ب", "ج.ب", "ت.ب"];
        double value = bytes;
        int unitIndex = 0;

        while (value >= 1024.0 && unitIndex < units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        var formatted = unitIndex == 0
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

        return $"{formatted} {units[unitIndex]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
            return "0 ك.ب/ث";

        return $"{FormatBytes((long)bytesPerSecond)}/ث";
    }

    public static string FormatDuration(TimeSpan? duration)
    {
        if (!duration.HasValue)
            return "—";

        var ts = duration.Value;
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";

        return $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}
