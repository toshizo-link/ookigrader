using System.Text.Json;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Ai.Gemini;
using OokiGrader.Host.Jobs;

namespace OokiGrader.IntegrationTests;

public sealed class HaikuFillBlankPassagesTests
{
    [Fact]
    public void WireSchemaRequiresPassagesAndPreservesTheApprovedQuestionsSchema()
    {
        using var catalog = new ApprovedPromptBundleCatalog();
        var approved = catalog.GetRequired(AiTaskTypes.TemplateExtraction).ResponseJsonSchema;
        var originalPage = PageSchema(approved);
        var originalProperties = originalPage.GetProperty("properties");
        var wirePage = PageSchema(HaikuFillBlankPassages.Schema(approved));
        var wireProperties = wirePage.GetProperty("properties");

        Assert.False(originalProperties.TryGetProperty("shared_passages", out _));
        Assert.Contains(wirePage.GetProperty("required").EnumerateArray(), key => key.GetString() == "shared_passages");
        var passages = wireProperties.GetProperty("shared_passages");
        Assert.Equal("array", passages.GetProperty("type").GetString());
        var passage = passages.GetProperty("items");
        Assert.Equal("string", passage.GetProperty("properties").GetProperty("text").GetProperty("type").GetString());
        Assert.Contains(passage.GetProperty("required").EnumerateArray(), key => key.GetString() == "text");
        Assert.False(passage.GetProperty("additionalProperties").GetBoolean());
        Assert.True(JsonElement.DeepEquals(originalProperties.GetProperty("questions"), wireProperties.GetProperty("questions")));
    }

    [Fact]
    public void ExpandsOnlyTheCoveredRowsAndRestartsOrdinalsOnEachPage()
    {
        var first = Page(1, ["最初の①{{2}}。次にもう一度①{{3}}。末尾まで。"],
            Question(1, "(1)", "1", "森の役割を説明しなさい。", false),
            Question(2, "(2)", "1"),
            Question(3, "(2)", "2"),
            Question(4, "(3)", "1", "気体を［　］に入れる。"));
        var second = Page(2, ["左{{1}}、中{{2}}、右{{3}}。"],
            Question(1, "(4)", "1"), Question(2, "(4)", "2"), Question(3, "(4)", "3"));
        var original = Envelope(first, second);
        var expanded = HaikuFillBlankPassages.Expand(original, 200_000);
        var pages = expanded.GetProperty("pages");
        var questions = pages[0].GetProperty("questions");

        Assert.False(pages[0].TryGetProperty("shared_passages", out _));
        Assert.False(pages[1].TryGetProperty("shared_passages", out _));
        Assert.True(JsonElement.DeepEquals(original.GetProperty("pages")[0].GetProperty("questions")[0], questions[0]));
        Assert.True(JsonElement.DeepEquals(original.GetProperty("pages")[0].GetProperty("questions")[3], questions[3]));
        Assert.Equal("最初の①［　］。次にもう一度①（　）。末尾まで。", questions[1].GetProperty("question_text").GetString());
        Assert.Equal("最初の①（　）。次にもう一度①［　］。末尾まで。", questions[2].GetProperty("question_text").GetString());
        Assert.Equal("(2)", questions[2].GetProperty("middle_question_label").GetString());
        Assert.Equal("2", questions[2].GetProperty("minor_question_label").GetString());
        var next = pages[1].GetProperty("questions");
        Assert.Equal("左［　］、中（　）、右（　）。", next[0].GetProperty("question_text").GetString());
        Assert.Equal("左（　）、中［　］、右（　）。", next[1].GetProperty("question_text").GetString());
        Assert.Equal("左（　）、中（　）、右［　］。", next[2].GetProperty("question_text").GetString());
    }

    [Theory]
    [InlineData("{{1}} {{2}} {{4}}")]  // No row owns ordinal 4.
    [InlineData("{{1}} {{2}}")]        // Ordinal 3 in the same printed parent is missing.
    [InlineData("{{1}} {{3}} {{2}}")]  // References out of printed order.
    [InlineData("{{1}} {{1}} {{3}}")]  // Reuses a physical slot.
    [InlineData("{{1}} {{2}} {{3")]    // Unterminated marker.
    [InlineData("{{1}} ［　］ {{2}} {{3}}")]
    public void RefusesInvalidOrIncompleteReferencesInsteadOfKeepingThePreview(string passage)
    {
        var page = Page(1, [passage], Question(1, "(1)", "1"), Question(2, "(1)", "2"), Question(3, "(1)", "3"));
        Assert.Throws<InvalidDataException>(() => HaikuFillBlankPassages.Expand(Envelope(page), 100_000));
    }

    [Fact]
    public void RejectsOverlappingPassagesEvenIfBothCoverTheWholeParent()
    {
        var page = Page(1, ["甲{{1}}乙{{2}}", "前{{1}}後{{2}}"], Question(1, "(1)", "1"), Question(2, "(1)", "2"));
        Assert.Throws<InvalidDataException>(() => HaikuFillBlankPassages.Expand(Envelope(page), 100_000));
    }

    [Fact]
    public void RejectsDuplicatePassagePropertiesAsInvalidProviderOutput()
    {
        using var response = JsonDocument.Parse("""
            {"pages":[{"shared_passages":[],"shared_passages":[],"questions":[]}]}
            """);
        Assert.Throws<InvalidDataException>(() => HaikuFillBlankPassages.Expand(response.RootElement, 100_000));
    }

    [Fact]
    public void ExpandsAnEntireSingleSlotParentWithoutBorrowingTextFromAdjacentGroups()
    {
        var page = Page(1, ["最後の大問。いくつかの輪を一つの軸につける。①{{2}}。つり合って静止する。"],
            Question(1, "(1)", "1", "前の設問。"), Question(2, "(2)", "①"));
        var questions = HaikuFillBlankPassages.Expand(Envelope(page), 100_000)
            .GetProperty("pages")[0].GetProperty("questions");

        Assert.Equal("前の設問。", questions[0].GetProperty("question_text").GetString());
        Assert.Equal("最後の大問。いくつかの輪を一つの軸につける。①［　］。つり合って静止する。",
            questions[1].GetProperty("question_text").GetString());
        Assert.Equal("①", questions[1].GetProperty("minor_question_label").GetString());
    }

    [Fact]
    public void PreventsOversizedIndividualStems()
    {
        var page = Page(1, [new string('x', 20_001) + "{{1}}{{2}}"], Question(1, "(1)", "1"), Question(2, "(1)", "2"));
        Assert.Throws<InvalidDataException>(() => HaikuFillBlankPassages.Expand(Envelope(page), 100_000));
    }

    [Fact]
    public void RefusesExpansionBeyondTheAggregateLimitEvenWhenWireFits()
    {
        var page = Page(1, [new string('x', 1_900) + "{{1}}{{2}}{{3}}"],
            Question(1, "(1)", "1"), Question(2, "(1)", "2"), Question(3, "(1)", "3"));
        var input = Envelope(page);
        Assert.True(input.GetRawText().Length < 5_000);
        Assert.Throws<InvalidDataException>(() => HaikuFillBlankPassages.Expand(input, 5_000));
    }

    [Fact]
    public void IncludesUnchangedQuestionTextInTheFinalResponseSizeLimit()
    {
        var page = Page(1, [new string('x', 1_300) + "{{1}}{{2}}{{3}}"],
            Question(1, "(1)", "1"), Question(2, "(1)", "2"), Question(3, "(1)", "3"),
            Question(4, "(2)", "1", new string('y', 1_400), false));
        var input = Envelope(page);
        Assert.True(input.GetRawText().Length < 5_000);
        Assert.Throws<InvalidDataException>(() => HaikuFillBlankPassages.Expand(input, 5_000));
    }

    private static JsonElement PageSchema(JsonElement schema) =>
        schema.GetProperty("properties").GetProperty("pages").GetProperty("items");

    private static JsonElement Envelope(params object[] pages) =>
        JsonSerializer.SerializeToElement(new { action = "extract", pages });

    private static object Page(int number, string[] passages, params object[] questions) => new
    {
        source_id = "sheet",
        page_id = $"sheet:page:{number}",
        page_number = number,
        detected_answer_slot_count = questions.Length,
        shared_passages = passages.Select(text => new { text }).ToArray(),
        questions,
    };

    private static object Question(int ordinal, string middle, string minor, string text = "short ［　］", bool embedded = true) => new
    {
        source_key = $"slot-{middle}-{minor}",
        major_question_label = "1",
        middle_question_label = middle,
        minor_question_label = minor,
        answer_slot_ordinal = ordinal,
        answer_slot_count = 1,
        is_embedded_fill_blank = embedded,
        question_type = embedded ? "exact_short_text" : "subjective",
        question_text = text,
    };
}
