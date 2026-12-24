using System.Globalization;

namespace Mfr.Core.V2;

public static class LauncherVersions
{
    public static bool IsStrictlyGreater(string? server, string? current)
    {
        // Суффикс допустим только у локальной сборки.
        const string snapshot = "-SNAPSHOT";
        if (current?.EndsWith(snapshot, StringComparison.Ordinal) == true)
            current = current[..^snapshot.Length];

        if (!TryParse(server, out var candidate) || !TryParse(current, out var installed))
            return false;

        // Отсутствующие октеты равны нулю, например 4.1 и 4.1.0.
        for (var i = 0; i < Math.Max(candidate.Length, installed.Length); i++)
        {
            var left = candidate.ElementAtOrDefault(i);
            var right = installed.ElementAtOrDefault(i);
            if (left != right) return left > right;
        }
        return false;
    }

    private static bool TryParse(string? version, out int[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(version)) return false;

        var fields = version.Split('.');
        if (fields.Length < 2) return false;

        parts = new int[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i]))
                return false;
        }
        return true;
    }
}
