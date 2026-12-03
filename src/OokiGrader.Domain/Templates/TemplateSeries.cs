using System.Text;

namespace OokiGrader.Domain.Templates;

public static class TemplateSeries
{
    public static string? NormalizeName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : name.Normalize(NormalizationForm.FormKC).Trim();

    public static string? Validate(string? name, string? term, int? round)
    {
        if (NormalizeName(name) is { } normalized && (normalized.Length > 200 || normalized.Any(char.IsControl)))
            return "テストタイプは改行を含まない200文字以内の名前にしてください。";
        if (term is not (null or "upper" or "lower"))
            return "巻は「上」「下」「指定なし」から選んでください。";
        if (round is < 1 or > 999)
            return "回は1から999の整数で入力してください。";
        if (string.IsNullOrWhiteSpace(name) && (term is not null || round.HasValue))
            return "巻や回を設定する場合は、テストタイプを入力してください。";
        return null;
    }
}
