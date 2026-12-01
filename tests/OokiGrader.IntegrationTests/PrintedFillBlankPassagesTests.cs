using System.Text.Json;
using OokiGrader.Host.Jobs;

namespace OokiGrader.IntegrationTests;

public sealed class PrintedFillBlankPassagesTests
{
    private const string Heading = "(1) 光の進み方";
    private const string Stem = Heading + "\n光源から光は進むので、スクリーンの①［　］を観察する。";
    private const string Printed = Heading + "\n光源から光はまっすぐ進むので、スクリーンの①          を観察する。";

    [Fact]
    public void RestoresAnInteriorWordWithoutDependingOnUnrelatedWording()
    {
        const string next = "(2) 音の性質";
        var input = Page(Question(1, Heading, Stem), Question(2, next, "聞こえ方と②［　］の関係を説明する。"));
        var result = Restore(input, Printed + "\n" + next + "\nこの実験で②          を測定する。");
        var rows = result.GetProperty("pages")[0].GetProperty("questions");
        Assert.Equal(Printed.Replace("          ", "［　］", StringComparison.Ordinal), rows[0].GetProperty("question_text").GetString());
        Assert.True(JsonElement.DeepEquals(input.GetProperty("pages")[0].GetProperty("questions")[1], rows[1]));
    }

    [Theory]
    [InlineData("◆")]
    [InlineData("●")]
    [InlineData("•")]
    public void RestoresAnOmittedMarkerFromTheSamePrintedList(string bullet)
    {
        var evidence = $"{Heading}\n{bullet}鏡を立てる。\n　{bullet}①          を観察する。";
        var stem = $"{Heading}\n{bullet}鏡を立てる。\n①［　］を観察する。";
        var row = Restore(Page(Question(1, Heading, stem)), evidence)
            .GetProperty("pages")[0].GetProperty("questions")[0];
        Assert.Equal(evidence.Replace("          ", "［　］", StringComparison.Ordinal), row.GetProperty("question_text").GetString());
    }

    [Theory]
    [InlineData("◆鏡を置き◆記録する。\n①          を観察する。", "◆鏡を置き記録する。\n①［　］を観察する。")]
    [InlineData("◆鏡を立てる。\n●①          を観察する。", "◆鏡を立てる。\n①［　］を観察する。")]
    [InlineData("鏡を立てる。\n◆①          を観察する。", "鏡を立てる。\n①［　］を観察する。")]
    [InlineData("＋鏡を立てる。\n＋①          を観察する。", "＋鏡を立てる。\n①［　］を観察する。")]
    public void LeavesInlineOrUnconfirmedSymbolsAlone(string printedBody, string modelBody)
    {
        var input = Page(Question(1, Heading, Heading + "\n" + modelBody));
        Assert.True(JsonElement.DeepEquals(input, Restore(input, Heading + "\n" + printedBody)));
    }

    [Fact]
    public void KeepsFollowingNamedMajorHeadingOutsideTheRestoredList()
    {
        const string next = "(1) 影";
        const string body = "●鏡を立てる。\n●①          の色を記録する。";
        var first = Question(1, Heading, Heading + "\n●鏡を立てる。\n①［　］の色を記録する。", major: "1 光");
        var second = Question(2, next, next + "\n②［　］を観察する。", major: "2 日光");
        var original = Heading + "\n" + body + "\n2 日光\n" + next + "\n②          を観察する。";
        var result = Restore(Page(first, second), original);
        Assert.Equal(Heading + "\n" + body.Replace("          ", "［　］", StringComparison.Ordinal),
            result.GetProperty("pages")[0].GetProperty("questions")[0].GetProperty("question_text").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoresWholeNamedSingletonBetweenBoundaries(bool previewIncludesHeading)
    {
        const string next = "(2) 明るさ";
        const string preview = "反射した光は①［　］へ向かって進む。";
        const string body = "はじめに鏡を立てて置く。反射した光は①          へ向かって進む。最後に鏡を片付ける。";
        const string after = "光源からの距離と②          の関係を調べる。";
        var input = Page(Question(1, Heading, previewIncludesHeading ? Heading + "\n" + preview : preview),
            Question(2, next, next + "\n" + after.Replace("          ", "［　］", StringComparison.Ordinal)));
        var result = Restore(input, Heading + "\n" + body + "\n" + next + "\n" + after);
        Assert.Equal(Heading + "\n" + body.Replace("          ", "［　］", StringComparison.Ordinal),
            result.GetProperty("pages")[0].GetProperty("questions")[0].GetProperty("question_text").GetString());
    }

    [Theory]
    [InlineData("光源から光はまっすぐ進むので、スクリーンの①［　］を観察する。")]
    [InlineData("光源から光は進むので、スクリーンの①［　］を観察する。")]
    public void UsesConfirmedHeadingWhenSingletonBodyAgrees(string body)
    {
        var input = Page(Question(1, Heading, body, "光", "ai_proposed"));
        var actual = Restore(input, Printed).GetProperty("pages")[0].GetProperty("questions")[0];
        Assert.Equal(Printed.Replace("          ", "［　］", StringComparison.Ordinal), actual.GetProperty("question_text").GetString());
        Assert.Equal("光", actual.GetProperty("expected_answer").GetString());
        Assert.Equal("ai_proposed", actual.GetProperty("answer_provenance").GetString());
    }

    [Theory]
    [InlineData("(1)", "ai_proposed", Printed)]
    [InlineData(Heading, "provided_model_answer", Printed)]
    [InlineData(Heading, "ai_proposed", "(1) 光の進み方\n光源から光は進むので、スクリーンの①          影を観察する。")]
    public void LeavesUnconfirmedOrAnswerBearingSingletonBodyAlone(string parent, string provenance, string printed)
    {
        var input = Page(Question(1, parent, Stem[(Heading.Length + 1)..], "光", provenance));
        Assert.True(JsonElement.DeepEquals(input, Restore(input, printed)));
    }

    [Theory]
    [InlineData("(1) 別の設問\n光源から光はまっすぐ進むので、スクリーンの①          を観察する。")]
    [InlineData("(1) 光の進み方\n光源から光はまっすぐ進むので、スクリーンの②          を観察する。")]
    [InlineData("(1) 光の進み方\n光源から光は進むので、スクリーンの①          影を観察する。")]
    [InlineData("(1) 光の進み方\n光源から光はまっすぐ進むので、スクリーンの①          を観察する。\n(1) 光の進み方\n①          を答える。")]
    [InlineData("(1) 光の進み方\n光源から光はまっすぐ進むので、スクリーンの①  を観察する。")]
    [InlineData("")]
    public void RejectsUnconfirmedHeadingsSlotsAndPossibleAnswers(string printed)
    {
        var input = Page(Question(1, Heading, Stem));
        Assert.True(JsonElement.DeepEquals(input, Restore(input, printed)));
    }

    [Fact]
    public void LeavesUnboundedTrailingTextAndOversizeReplacementAlone()
    {
        const string preview = "反射した光は①［　］へ向かって進む。";
        var input = Page(Question(1, Heading, preview));
        Assert.True(JsonElement.DeepEquals(input, Restore(input, Heading + "\n反射した光は①          へ向かって進む。\n校内配布資料。")));
        var missingWord = Page(Question(1, Heading, Stem));
        Assert.True(JsonElement.DeepEquals(missingWord, PrintedFillBlankPassages.Restore(missingWord, new Dictionary<int, string> { [1] = Printed }, 10)));
    }

    [Fact]
    public void RequiresAgreementOnRepeatedOccurrencesBeforeChangingEitherSibling()
    {
        const string template = Heading + "\n光はまっすぐ進むので、①          を観察し、再び①          を調べる。";
        const string preview = Heading + "\n光は進むので、①（　）を観察し、再び①［　］を調べる。";
        var input = Page(Question(1, Heading, preview), Question(2, Heading, preview));
        Assert.True(JsonElement.DeepEquals(input, Restore(input, template)));
    }

    private static JsonElement Restore(JsonElement input, string printed) =>
        PrintedFillBlankPassages.Restore(input, new Dictionary<int, string> { [1] = printed }, 1_000_000);

    private static JsonElement Page(params object[] questions) => JsonSerializer.SerializeToElement(new
    {
        pages = new[] { new { page_number = 1, detected_answer_slot_count = questions.Length, questions } },
    });

    private static object Question(int ordinal, string heading, string stem, string? answer = null, string? provenance = null, string major = "1") => new
    {
        major_question_label = major, middle_question_label = heading, is_embedded_fill_blank = true,
        answer_slot_count = 1, answer_slot_ordinal = ordinal, question_text = stem,
        expected_answer = answer, answer_provenance = provenance,
    };
}
