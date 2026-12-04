using System.Text.Json;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Host.Jobs;

namespace OokiGrader.IntegrationTests;

public sealed class HaikuTemplateAnswerReviewTests
{
    private const string Haiku = "anthropic/claude-haiku-5.5";
    private static readonly AiMediaPart[] Media =
    [
        new("image/jpeg", new byte[] { 1 }, new string('a', 64)),
        new("image/jpeg", new byte[] { 2 }, new string('b', 64)),
    ];

    [Fact]
    public void VisionModelsReceiveUnambiguousAiProposalsAndOriginalMediaInOrder()
    {
        var proposed = Question("q1", "候補");
        var printed = Question("q2", "転記した解答") with { AnswerProvenance = "provided_model_answer" };
        var duplicate = Question("q3", "重複した識別子");
        var draft = Draft(proposed, printed, duplicate, duplicate);
        Assert.True(HaikuTemplateAnswerReview.IsEligible(AiProviders.OpenRouter, Haiku, draft));
        Assert.False(HaikuTemplateAnswerReview.IsEligible(AiProviders.GeminiDirect, Haiku, draft));
        Assert.True(HaikuTemplateAnswerReview.IsEligible(AiProviders.OpenRouter, "openai/gpt-6.1-terra", draft));
        Assert.False(HaikuTemplateAnswerReview.IsEligible(AiProviders.OpenRouter, "deepseek/deepseek-v4-flash", draft));
        Assert.False(HaikuTemplateAnswerReview.IsEligible(AiProviders.OpenRouter, Haiku, Draft(printed, duplicate, duplicate)));

        var request = HaikuTemplateAnswerReview.TryBuildRequest("attempt", draft, Media, 30_000, "MEDIA_RESOLUTION_HIGH");
        Assert.NotNull(request);
        Assert.Contains("一字も変えず", request.UserInstruction);
        Assert.Contains("候補", request.UserInstruction);
        Assert.DoesNotContain("転記した解答", request.UserInstruction);
        Assert.DoesNotContain("重複した識別子", request.UserInstruction);
        Assert.Same(Media, request.Media);
        Assert.Equal("MEDIUM", request.ThinkingLevel);
        Assert.Equal(9_500, request.MaxOutputTokens);
        Assert.False(request.RetryServiceFailures);
        var schema = request.ResponseJsonSchema;
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Collection(schema.GetProperty("required").EnumerateArray(), key => Assert.Equal("corrections", key.GetString()));
        Assert.Equal(128, HaikuTemplateAnswerReview.TryBuildRequest("another", draft, Media, 128, "medium")!.MaxOutputTokens);
        Assert.Throws<InvalidDataException>(() => HaikuTemplateAnswerReview.TryBuildRequest("blind", draft, [], 128, "medium"));
    }

    [Fact]
    public void ACorrectionReplacesOnlyTheProposedAnswerAndItsStaleVariants()
    {
        var first = Question("q1", "二倍");
        var printed = Question("q2", "一倍") with { AnswerProvenance = "provided_model_answer" };
        var draft = Draft(first, printed);
        var patch = Json("""{"corrections":[{"id":"q1","before":"二倍","after":"半分"}]}""");
        var updated = HaikuTemplateAnswerReview.Apply(draft, patch);
        var q = updated.Pages.Single().Questions[0];
        Assert.Equal("半分", q.ExpectedAnswer);
        Assert.Empty(q.AcceptedVariants);
        Assert.Equal(first, q with { ExpectedAnswer = first.ExpectedAnswer, AcceptedVariants = first.AcceptedVariants });
        Assert.Same(printed, updated.Pages.Single().Questions[1]);
        Assert.Same(draft.ReviewIssues, updated.ReviewIssues);
        Assert.Equal(draft.TotalPointsMilli, updated.TotalPointsMilli);
        Assert.Equal("二倍", first.ExpectedAnswer);
        Assert.NotEmpty(first.AcceptedVariants);
        Assert.Throws<InvalidDataException>(() => HaikuTemplateAnswerReview.Apply(updated, patch));
    }

    [Theory]
    [InlineData("""{"corrections":[]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":"二倍"}]}""")]
    public void EmptyOrUnchangedReviewSignalsEarlyStop(string patch)
    {
        var draft = Draft(Question("q1", "二倍"));
        Assert.Same(draft, HaikuTemplateAnswerReview.Apply(draft, Json(patch)));
    }

    [Theory]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":"半分"},{"id":"q2","before":"printed","after":"半分"}]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":"半分"},{"id":"q1","before":"二倍","after":"1/2"}]}""")]
    [InlineData("""{"corrections":[{"id":"missing","before":"元","after":"半分"}]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"古い答え","after":"半分"}]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":" " }]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":null}]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":"半分","suggested_points_milli":0}]}""")]
    [InlineData("""{"corrections":[],"corrections":[]}""")]
    [InlineData("""{"corrections":[{"id":"q1","before":"二倍","after":"半分","after":"1/2"}]}""")]
    [InlineData("""{"corrections":{}}""")]
    public void MalformedStaleOrPrintedChangesAreRejectedAtomically(string patch)
    {
        var draft = Draft(Question("q1", "二倍"), Question("q2", "printed") with { AnswerProvenance = "provided_model_answer" });
        Assert.Throws<InvalidDataException>(() => HaikuTemplateAnswerReview.Apply(draft, Json(patch)));
        Assert.Equal("二倍", draft.Pages.Single().Questions[0].ExpectedAnswer);
        Assert.NotEmpty(draft.Pages.Single().Questions[0].AcceptedVariants);
    }

    [Fact]
    public void LongRepeatedStemsCanBeLocatedByPageAndSlot()
    {
        var rows = Enumerable.Range(1, 8).Select(n => Question($"q{n}", "答え") with
        {
            QuestionText = new string('文', 17_000), AnswerSlotOrdinal = n,
        }).ToArray();
        var request = HaikuTemplateAnswerReview.TryBuildRequest("large", Draft(rows), Media, 8192, "high");
        Assert.NotNull(request);
        Assert.InRange(request.UserInstruction.Length, 1, 100_000);
        Assert.Contains("\"slot\":8", request.UserInstruction);
        Assert.DoesNotContain("\"stem\":", request.UserInstruction);
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public void OversizedAnswersKeepTheirDraftAndAnActionableTemplateReviewNote()
    {
        var rows = Enumerable.Range(1, 30).Select(n => Question($"q{n}", new string('文', 4_000))).ToArray();
        var extraction = Draft(rows);
        Assert.True(HaikuTemplateAnswerReview.IsEligible(AiProviders.OpenRouter, Haiku, extraction));
        Assert.Null(HaikuTemplateAnswerReview.TryBuildRequest("large", extraction, Media, 8192, "high"));
        var saved = TemplateGenerationDraftFactory.Create(HaikuTemplateAnswerReview.MarkReviewInputTooLarge(extraction));
        Assert.Equal(rows.Select(q => q.ExpectedAnswer), saved.Pages[0].Questions.Select(q => q.ExpectedAnswer));
        var issue = Assert.Single(saved.ReviewIssues, item => item.Code == "template.answer_review_input_too_large");
        Assert.False(issue.Blocking);
        Assert.Contains("原本と照合", issue.Message);
        Assert.DoesNotContain(extraction.ReviewIssues, item => item.Code == issue.Code);
    }

    private static ValidatedTemplateQuestion Question(string key, string answer) =>
        new(key, "worksheet", 1, key, "空欄を埋めなさい。", 1, 1, true, true, "semantic_short_text",
            answer, "ai_proposed", null, ["元の別解"], 1000, false, false, false, false,
            .8, ["要確認"], [new("answer.ai_proposed", "先生が確認してください。", true)]);

    private static ValidatedTemplateExtraction Draft(params ValidatedTemplateQuestion[] rows) =>
        new(new("題", "理科", null, null, null, 1, []), [new("worksheet", 1, rows.Length, rows)], [],
            [new("answer.ai_proposed", "確認", false)], 1000L * rows.Length);
}
