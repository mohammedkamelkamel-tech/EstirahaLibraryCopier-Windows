using System.Text;

namespace EstirahaLibraryCopier.Core.Utilities;

public static class PathSanitizer
{
    private static readonly HashSet<char> InvalidFileChars =
    [
        .. Path.GetInvalidFileNameChars(),
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    ];

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string SanitizeFileName(string? rawName, string fallback = "file.bin")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        var sb = new StringBuilder(rawName.Length);
        foreach (var ch in rawName.Trim())
        {
            if (InvalidFileChars.Contains(ch) || char.IsControl(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned))
            return fallback;

        var nameWithoutExt = Path.GetFileNameWithoutExtension(cleaned);
        if (ReservedWindowsNames.Contains(nameWithoutExt))
            cleaned = "_" + cleaned;

        if (cleaned.Length > 180)
        {
            var ext = Path.GetExtension(cleaned);
            var maxBase = Math.Max(1, 180 - ext.Length);
            cleaned = cleaned[..maxBase] + ext;
        }

        return cleaned;
    }

    public static string CombineSafeDestination(string baseDirectory, string? relativeSubfolder, string fileName)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            throw new ArgumentException("يجب تحديد مجلد الحفظ أولاً.", nameof(baseDirectory));

        var fullBase = Path.GetFullPath(baseDirectory);
        var safeFile = SanitizeFileName(fileName);

        var segments = new List<string>();
        if (!string.IsNullOrWhiteSpace(relativeSubfolder))
        {
            foreach (var part in relativeSubfolder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (trimmed is "." or "..")
                    continue;

                segments.Add(SanitizeFileName(trimmed, "folder"));
            }
        }

        var combinedDir = segments.Count == 0
            ? fullBase
            : Path.Combine([fullBase, .. segments]);

        var fullTarget = Path.GetFullPath(Path.Combine(combinedDir, safeFile));

        var normalizedBase = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;

        if (!fullTarget.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("مسار الحفظ الناتج يخرج عن المجلد المحدد.");

        return fullTarget;
    }
}
