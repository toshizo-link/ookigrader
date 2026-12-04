using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OokiGrader.Domain.Templates;

public readonly partial record struct TemplateSeriesPosition(string? Term, int? Round, bool TitleIncludesTerm)
{
    public static TemplateSeriesPosition Resolve(string title, string series, string? legacyTerm, int? configuredRound)
    {
        var name = title.Normalize(NormalizationForm.FormKC);
        var titleTerm = ReadTerm(name);
        var term = titleTerm ?? ReadTerm(series.Normalize(NormalizationForm.FormKC)) ?? legacyTerm;
        return new TemplateSeriesPosition(term, configuredRound ?? ReadRound(name), titleTerm != null);
    }

    // The separate volume control in 0.9.29 could store 上 or 下 even when neither
    // appeared in the title. New names can express it as 上巻, （下）, 5年下 or 上4回.
    [GeneratedRegex(@"(?<![上下])(?<term>[上下])巻(?![きく])|(?:(?<![\p{L}\p{N}])|(?<=[0-9]年)|(?<=[0-9]年生))(?<term>[上下])(?=$|[\s\p{P}]|第?\s*[0-9]{1,3}\s*回)", RegexOptions.CultureInvariant)]
    private static partial Regex VolumeExpression();

    [GeneratedRegex(@"(?:第\s*|[上下]\s*)(?<round>[0-9]{1,3})\s*回(?!答|転|収|復|送|線|路)", RegexOptions.CultureInvariant)]
    private static partial Regex RoundExpression();

    private static string? ReadTerm(string name)
    {
        string? found = null;
        foreach (Match match in VolumeExpression().Matches(name))
        {
            var term = match.Groups["term"].Value == "上" ? "upper" : "lower";
            if (found != null && found != term) return null;
            found = term;
        }
        return found;
    }

    private static int? ReadRound(string name)
    {
        int? found = null;
        foreach (Match match in RoundExpression().Matches(name))
        {
            var number = int.Parse(match.Groups["round"].ValueSpan, CultureInfo.InvariantCulture);
            if (number == 0 || (found.HasValue && found.Value != number)) return null;
            found = number;
        }
        return found;
    }
}
