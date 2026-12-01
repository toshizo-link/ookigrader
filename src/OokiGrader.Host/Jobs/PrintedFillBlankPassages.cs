using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OokiGrader.Host.Jobs;

internal static partial class PrintedFillBlankPassages
{
    private const string Target = "［　］";
    private const string Neighbor = "（　）";
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonElement Restore(JsonElement expandedResponse, IReadOnlyDictionary<int, string> pageTexts, int maximumCharacters)
    {
        if (pageTexts.Count == 0 || JsonObject.Create(expandedResponse) is not { } root || root["pages"] is not JsonArray pages)
            return expandedResponse;

        var remaining = maximumCharacters;
        foreach (var page in pages.OfType<JsonObject>())
        {
            if (!pageTexts.TryGetValue(Value<int>(page["page_number"]), out var text) || text.Length is 0 or > 65_536
                || page["questions"] is not JsonArray { Count: > 0 and <= 300 } questions
                || questions.Count != Value<int>(page["detected_answer_slot_count"]))
                continue;

            var edits = MatchPage(text, questions, remaining);
            foreach (var (row, stem) in edits)
            {
                row["question_text"] = stem;
                remaining -= stem.Length;
            }
        }

        if (remaining == maximumCharacters) return expandedResponse;
        var restored = JsonSerializer.SerializeToElement(root, WireJson);
        return restored.GetRawText().Length <= maximumCharacters ? restored : expandedResponse;
    }

    // Establish the entire page's slot order first. Wording evidence is assessed
    // independently for each group, but a structural mismatch invalidates the page.
    private static List<(JsonObject, string)> MatchPage(string text, JsonArray questions, int remaining)
    {
        var edits = new List<(JsonObject, string)>();
        var headings = Heading().Matches(text);
        if (headings.Count == 0 || PrintedField().IsMatch(text[..headings[0].Index])) return [];
        var seenHeadings = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        for (var section = 0; section < headings.Count; section++)
        {
            var heading = headings[section];
            var title = Comparable(heading.Value);
            if (!seenHeadings.Add(title)) return [];
            var hasNext = section + 1 < headings.Count;
            var end = hasNext ? headings[section + 1].Index : text.Length;
            var printed = text[heading.Index..end];
            var fields = PrintedField().Matches(printed);
            if (fields.Count == 0 || fields[0].Index < heading.Length || index + fields.Count > questions.Count
                || questions[index] is not JsonObject firstRow) return [];

            var majorLabel = Value<string>(firstRow["major_question_label"]);
            var middleLabel = Value<string>(firstRow["middle_question_label"]);
            var middle = Comparable(middleLabel ?? "");
            if (middle != title && middle != Comparable(heading.Groups["number"].Value)) return [];
            if (hasNext && index + fields.Count < questions.Count && questions[index + fields.Count] is JsonObject nextRow)
            {
                var major = NextMajor().Match(printed);
                var nextMajor = Value<string>(nextRow["major_question_label"]);
                if (major.Success && nextMajor is not null && majorLabel != nextMajor &&
                    (Comparable(major.Groups["number"].Value) == Comparable(nextMajor) ||
                     Comparable(major.Value) == Comparable(nextMajor)))
                    printed = printed[..major.Index];
            }

            var rows = new List<JsonObject>(fields.Count);
            for (var slot = 0; slot < fields.Count; slot++, index++)
            {
                if (questions[index] is not JsonObject row || Value<int>(row["answer_slot_ordinal"]) != index + 1
                    || Value<int>(row["answer_slot_count"]) != 1 || !Value<bool>(row["is_embedded_fill_blank"])
                    || Value<string>(row["major_question_label"]) != majorLabel || Value<string>(row["middle_question_label"]) != middleLabel)
                    return [];
                rows.Add(row);
            }
            var groupEdits = MatchGroup(printed, rows, title, middle == title, hasNext, remaining);
            foreach (var edit in groupEdits)
            {
                edits.Add(edit);
                remaining -= edit.Stem.Length;
            }
        }
        return index == questions.Count ? edits : [];
    }

    private static List<(JsonObject Row, string Stem)> MatchGroup(
        string printed, List<JsonObject> rows, string title, bool titleConfirmed, bool hasNext, int remaining)
    {
        if (printed.Contains(Target, StringComparison.Ordinal) || printed.Contains(Neighbor, StringComparison.Ordinal)) return [];
        var neutral = PrintedField().Replace(printed, "${label}" + Neighbor).Trim();
        if (neutral.Length > 20_000) return [];
        var slots = ModelField().Matches(neutral);
        if (slots.Count != rows.Count) return [];
        var printedKey = Comparable(neutral);
        string[]? printedLines = null;
        var edits = new List<(JsonObject, string)>();
        for (var slot = 0; slot < rows.Count; slot++)
        {
            var row = rows[slot];
            if (Value<string>(row["question_text"]) is not { } stem
                || !SlotsAgree(stem, slots, slot)) return [];
            // A provider may include the preceding major heading above the subsection.
            var newline = stem.IndexOf('\n');
            if (newline >= 0 && NextMajor().IsMatch(stem[..newline])
                && Comparable(stem[(newline + 1)..]).StartsWith(title, StringComparison.Ordinal))
                stem = stem[(newline + 1)..];
            var modelKey = Comparable(stem.Replace(Target, Neighbor, StringComparison.Ordinal));
            if (modelKey == printedKey) continue;
            var includesTitle = modelKey.StartsWith(title, StringComparison.Ordinal);
            var matches = includesTitle && OnlyOmittedWords(printedKey, modelKey);
            if (includesTitle && !matches && printedKey.Length > modelKey.Length)
            {
                printedLines ??= neutral.Split('\n').Select(Comparable).ToArray();
                matches = OnlyOmittedListMarkers(printedLines, modelKey);
            }
            var printedBody = printedKey[title.Length..];
            if (!includesTitle && titleConfirmed && rows.Count == 1
                && (row["expected_answer"] is null || Value<string>(row["answer_provenance"]) == "ai_proposed"))
            {
                // The singleton's metadata supplies the printed heading. Its entire body
                // must still match independently, including the slot and both ends.
                matches = modelKey == printedBody || OnlyOmittedWords(printedBody, modelKey);
            }
            if (!matches && rows.Count == 1 && (titleConfirmed || includesTitle) && row["expected_answer"] is null)
            {
                var sentence = includesTitle ? modelKey[title.Length..] : modelKey;
                matches = MatchesCompleteSentence(printedBody, sentence, hasNext);
            }
            if (!matches || neutral.Length > remaining) return [];
            var box = slots[slot].Groups["box"];
            edits.Add((row, string.Concat(neutral.AsSpan(0, box.Index), Target, neutral.AsSpan(box.Index + box.Length))));
            remaining -= neutral.Length;
        }
        return edits;
    }

    private static bool SlotsAgree(string stem, MatchCollection printed, int target)
    {
        var slots = ModelField().Matches(stem);
        if (slots.Count != printed.Count || stem.Count(c => c == '［') != 1) return false;
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].Groups["label"].Value != printed[i].Groups["label"].Value
                || (slots[i].Groups["box"].Value == Target) != (i == target)) return false;
        }
        return true;
    }

    // Only restore omitted letters surrounded by matching text. Added content
    // beside a box could itself be an answer, so leave that group to the model.
    private static bool OnlyOmittedWords(string printed, string model)
    {
        var missing = printed.Length - model.Length;
        if (missing <= 0 || missing > Math.Min(12, model.Length / 6) || model.Length < 16
            || !printed.AsSpan(0, 4).SequenceEqual(model.AsSpan(0, 4))
            || !printed.AsSpan(^4).SequenceEqual(model.AsSpan(^4))) return false;
        var i = 0;
        var run = 0;
        foreach (var ch in printed)
        {
            if (i < model.Length && model[i] == ch)
            {
                i++;
                run = 0;
                continue;
            }
            if (++run > 8 || !char.IsLetter(ch) || i == 0 || i == model.Length
                || model[i - 1] == ')' || model[i] == '(') return false;
        }
        return i == model.Length;
    }

    // Restore a missing bullet only when another native line retains the same
    // bullet in both texts. Every other character, including inline symbols, must match.
    private static bool OnlyOmittedListMarkers(string[] printedLines, string model)
    {
        var omitted = new HashSet<char>();
        var retained = new HashSet<char>();
        var remaining = model.AsSpan();
        foreach (var line in printedLines)
        {
            var text = line.AsSpan();
            if (line.Length > 1 && line[0] is '◆' or '●' or '•')
            {
                if (!remaining.IsEmpty && remaining[0] == line[0])
                {
                    retained.Add(line[0]);
                }
                else
                {
                    omitted.Add(line[0]);
                    text = text[1..];
                }
            }
            if (!remaining.StartsWith(text, StringComparison.Ordinal)) return false;
            remaining = remaining[text.Length..];
        }
        return remaining.IsEmpty && omitted.Count > 0 && omitted.IsSubsetOf(retained);
    }

    private static bool MatchesCompleteSentence(string body, string model, bool hasNextHeading)
    {
        // A singleton preview can be one complete sentence inside its named
        // subsection. At the end of a page there is no heading to exclude a footer.
        if (model.Length < 16 || !model.EndsWith('.')) return false;
        var start = body.IndexOf(model, StringComparison.Ordinal);
        if (start < 0 || (start > 0 && body[start - 1] != '.')) return false;
        var end = start + model.Length;
        return IsSingleContextSentence(body[..start])
            && (end == body.Length || (hasNextHeading && IsSingleContextSentence(body[end..])));
    }

    private static bool IsSingleContextSentence(string text) =>
        text.Length == 0 || (text.IndexOf('.') == text.Length - 1 && !NonQuestionHeading().IsMatch(text));

    private static string Comparable(string text) =>
        Whitespace().Replace(text.Normalize(NormalizationForm.FormKC), "").Replace('、', ',').Replace('。', '.');

    private static T? Value<T>(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<T>(out var result) ? result : default;

    [GeneratedRegex(@"(?m)^[ \t　]*(?<number>[（(][0-9０-９]+[)）])[ \t　]+[^\s][^\r\n]*")]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?m)^[ \t　]*(?<number>[0-9０-９]+)[ \t　]+[^\s][^\r\n]*\s*\z")]
    private static partial Regex NextMajor();

    [GeneratedRegex(@"(?<label>[①-⑳]★?)[ \t　]{6,}")]
    private static partial Regex PrintedField();

    [GeneratedRegex(@"(?<label>[①-⑳]★?)\s*(?<box>［　］|（　）)")]
    private static partial Regex ModelField();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"(?:解答|解説|正答|採点基準|ページ|【|■|□|\{\{|\}\})")]
    private static partial Regex NonQuestionHeading();
}
