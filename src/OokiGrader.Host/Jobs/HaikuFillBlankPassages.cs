using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OokiGrader.Host.Jobs;

internal static partial class HaikuFillBlankPassages
{
    private const string Field = "shared_passages";
    private const string Target = "［　］";
    private const string Neighbor = "（　）";
    private const int MaximumQuestionCharacters = 20_000;
    private static readonly JsonSerializerOptions WireJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonElement Schema(JsonElement approvedSchema)
    {
        var schema = JsonObject.Create(approvedSchema)!;
        var page = schema["properties"]!["pages"]!["items"]!;
        var properties = page["properties"]!.AsObject();
        properties.Insert(properties.IndexOf("questions"), Field, JsonNode.Parse(
            """
            {"type":"array","items":{"type":"object","additionalProperties":false,"properties":{"text":{"type":"string"}},"required":["text"]}}
            """));
        var required = page["required"]!.AsArray();
        var questionIndex = Enumerable.Range(0, required.Count)
            .First(index => required[index]!.GetValue<string>() == "questions");
        required.Insert(questionIndex, Field);
        return JsonSerializer.SerializeToElement(schema, WireJson);
    }

    // The ordinary extraction validator still checks the expanded questions, their source,
    // answer evidence and labels. This step only binds each shared text to its printed slots.
    public static JsonElement Expand(JsonElement response, int maximumCharacters)
    {
        if (response.ValueKind != JsonValueKind.Object || response.GetRawText().Length > maximumCharacters)
        {
            throw Invalid();
        }
        try
        {
            var root = JsonObject.Create(response)!;
            if (root["pages"] is not JsonArray pages) throw Invalid();
            var remaining = maximumCharacters;
            foreach (var node in pages)
            {
                if (node is not JsonObject page || page[Field] is not JsonArray passages
                    || page["questions"] is not JsonArray questions)
                {
                    throw Invalid();
                }
                page.Remove(Field);
                if (passages.Count != 0) ExpandPage(passages, questions, ref remaining);
            }
            var expanded = JsonSerializer.SerializeToElement(root, WireJson);
            if (expanded.GetRawText().Length > maximumCharacters) throw Invalid();
            return expanded;
        }
        catch (ArgumentException exception)
        {
            // JsonObject materializes keys lazily and rejects duplicate properties on access.
            throw new InvalidDataException("template_extract_shared_passage_invalid", exception);
        }
    }

    private static void ExpandPage(JsonArray passages, JsonArray questions, ref int remaining)
    {
        var byOrdinal = new Dictionary<int, JsonObject>();
        var groupSizes = new Dictionary<(string?, string), int>();
        foreach (var item in questions)
        {
            if (item is not JsonObject row || !byOrdinal.TryAdd(Read<int>(row["answer_slot_ordinal"]), row))
            {
                throw Invalid();
            }
            var parent = Group(row);
            groupSizes[parent] = groupSizes.GetValueOrDefault(parent) + 1;
        }

        var used = new HashSet<int>();
        foreach (var item in passages)
        {
            if (item is not JsonObject { Count: 1 } passage) throw Invalid();
            var text = Read<string>(passage["text"]);
            var markers = SlotMarker().Matches(text);
            if (markers.Count == 0 || markers.Count > byOrdinal.Count) throw Invalid();
            var neutral = SlotMarker().Replace(text, Neighbor);
            if (neutral.Length > MaximumQuestionCharacters
                || neutral.Length > remaining / markers.Count
                || neutral.Contains("{{", StringComparison.Ordinal)
                || neutral.Contains("}}", StringComparison.Ordinal)
                || ExtraTarget().IsMatch(neutral))
            {
                throw Invalid();
            }
            remaining -= neutral.Length * markers.Count;

            (string?, string)? parent = null;
            var previous = 0;
            var removedCharacters = 0;
            foreach (Match marker in markers)
            {
                if (!int.TryParse(marker.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal)
                    || ordinal <= previous || !used.Add(ordinal) || !byOrdinal.TryGetValue(ordinal, out var row)
                    || Read<int>(row["answer_slot_count"]) != 1 || !Read<bool>(row["is_embedded_fill_blank"]))
                {
                    throw Invalid();
                }
                var group = Group(row);
                parent ??= group;
                if (parent != group || groupSizes[group] != markers.Count) throw Invalid();
                previous = ordinal;

                // Replace only this occurrence. Two boxes can carry the same printed number or answer.
                var start = marker.Index - removedCharacters;
                row["question_text"] = string.Concat(neutral.AsSpan(0, start), Target, neutral.AsSpan(start + Neighbor.Length));
                removedCharacters += marker.Length - Neighbor.Length;
            }
        }
    }

    private static (string?, string) Group(JsonObject question) =>
        (question["major_question_label"] is { } major ? Read<string>(major) : null,
            Read<string>(question["middle_question_label"]));

    private static T Read<T>(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<T>(out var result) ? result : throw Invalid();

    private static InvalidDataException Invalid() => new("template_extract_shared_passage_invalid");

    [GeneratedRegex(@"\{\{([1-9][0-9]*)\}\}")]
    private static partial Regex SlotMarker();

    [GeneratedRegex(@"[［\[]\s*[］\]]")]
    private static partial Regex ExtraTarget();
}
