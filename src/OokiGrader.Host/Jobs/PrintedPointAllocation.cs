using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OokiGrader.Host.Jobs;

internal static class PrintedPointAllocation
{
    // Accept only a single marking label, never a calculation, range or total.
    private static readonly Regex Mark = new(
        @"^(?:(?:各(?:問)?|配点|1問(?:につき)?|each|worth)\s*[:：]?\s*)?(?<number>[0-9]{1,6}(?:\.[0-9]{1,3})?)\s*(?:点(?:ずつ)?|pts?\.?|points?|marks?)?(?:\s+each)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static long? ReadMilli(string? label)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > 100) return null;
        var text = label.Normalize(NormalizationForm.FormKC).Trim().Trim('(', ')', '[', ']', '【', '】').Trim();
        var match = Mark.Match(text);
        if (!match.Success) return null;
        var points = decimal.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
        return points is > 0 and <= 100_000 ? (long)(points * 1_000) : null;
    }
}
