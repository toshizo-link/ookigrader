using OokiGrader.Domain.Templates;
using OokiGrader.Host.Jobs;

namespace OokiGrader.IntegrationTests;

public sealed class TemplateExtractionInstructionBuilderTests
{
    [Theory]
    [InlineData(TestType.Hop, null, TemplatePromptSystem.Standard, "system-1-standard-v2")]
    [InlineData(TestType.Step, null, TemplatePromptSystem.Standard, "system-1-standard-v2")]
    [InlineData(TestType.ClassPlacement, null, TemplatePromptSystem.ClassPlacement, "system-2-class-placement-v1")]
    [InlineData(TestType.Other, AnswerStyle.Normal, TemplatePromptSystem.Standard, "system-1-standard-v2")]
    [InlineData(TestType.Other, AnswerStyle.FillBlank, TemplatePromptSystem.FillBlank, "system-3-fill-blank-v2")]
    public void SelectsOnlyServerRoutedPromptFragment(
        TestType testType,
        AnswerStyle? answerStyle,
        TemplatePromptSystem promptSystem,
        string expectedFragment)
    {
        var profile = Profile(testType, answerStyle, promptSystem);

        var built = TemplateExtractionInstructionBuilder.Build(
            "request-1",
            "unit-1",
            profile,
            rotationsWereApplied: false);

        Assert.Contains("orientation-with-extraction-v2", built.UserInstruction);
        Assert.Contains("common-extraction-core-v6", built.UserInstruction);
        Assert.Contains(expectedFragment, built.UserInstruction);
        Assert.Contains("paper-name-and-grade-v1", built.UserInstruction);
        Assert.Contains(
            "minor_question_label awards points",
            built.UserInstruction,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "the 中問 awards the points",
            built.UserInstruction,
            StringComparison.Ordinal);
        Assert.DoesNotContain("display_name", built.UserInstruction,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("current_metadata", built.UserInstruction,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("detect test type", built.UserInstruction,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(64, built.Fingerprint.Length);
        Assert.Contains("solve the printed question", built.UserInstruction);
        Assert.Contains("answer_provenance=ai_proposed, answer_source=null", built.UserInstruction);
        Assert.Contains("If the question itself is absent", built.UserInstruction);
    }

    [Fact]
    public void PlacementAnswerKeyPagesAndWrittenAnswersHaveDistinctInstructions()
    {
        var placement = Profile(TestType.ClassPlacement, null, TemplatePromptSystem.ClassPlacement);
        var standard = Profile(TestType.Other, AnswerStyle.Normal, TemplatePromptSystem.Standard);
        var answerSheet = TemplateExtractionInstructionBuilder.Build("k", "unit", placement, false);
        var written = TemplateExtractionInstructionBuilder.Build("k", "unit", standard, false);
        Assert.Contains("detected_answer_slot_count=0", answerSheet.UserInstruction);
        Assert.DoesNotContain("detected_answer_slot_count=0", written.UserInstruction);
        Assert.Contains("handwriting-style print", written.UserInstruction);
        Assert.Contains("Copy the printed question verbatim", written.UserInstruction);
    }

    [Fact]
    public void FullWordingAppliesOnlyToCurrentHaikuFillBlankExtraction()
    {
        var profile = Profile(TestType.Other, AnswerStyle.FillBlank, TemplatePromptSystem.FillBlank);
        const string haiku = "anthropic/claude-haiku-5.5";
        var baseline = TemplateExtractionInstructionBuilder.Build("request-1", "unit-1", profile, false);
        var tuned = TemplateExtractionInstructionBuilder.Build("request-1", "unit-1", profile, false, modelId: haiku);
        Assert.True(tuned.UsesSharedPassages);
        Assert.False(baseline.UsesSharedPassages);
        Assert.Contains("each physical answer field", tuned.UserInstruction);
        Assert.Contains("absolute 1-based answer_slot_ordinal", tuned.UserInstruction);
        Assert.Contains("callouts and margin notes", tuned.UserInstruction);
        Assert.Contains("keep the entire printed example bank together", tuned.UserInstruction);
        Assert.Contains("set filled_answer_removed=true, including when it is a standalone answer box", tuned.UserInstruction);
        Assert.DoesNotContain("Keep each question_text concise", tuned.UserInstruction);
        Assert.NotEqual(baseline.Fingerprint, tuned.Fingerprint);
        Assert.Equal(baseline.Fingerprint, TemplateExtractionInstructionBuilder.Build(
            "request-1", "unit-1", profile, false, modelId: "gemini-3.8-flash").Fingerprint);
        var standard = Profile(TestType.Other, AnswerStyle.Normal, TemplatePromptSystem.Standard);
        Assert.Equal(TemplateExtractionInstructionBuilder.Build("request-1", "unit-1", standard, false).Fingerprint,
            TemplateExtractionInstructionBuilder.Build("request-1", "unit-1", standard, false, modelId: haiku).Fingerprint);
        Assert.Equal(TemplateExtractionInstructionBuilder.Build("request-1", "unit-1", profile, false, true).Fingerprint,
            TemplateExtractionInstructionBuilder.Build("request-1", "unit-1", profile, false, true, haiku).Fingerprint);
    }

    [Fact]
    public void StepManifestContainsExactlyTwoLocalPagesAndOriginalRange()
    {
        var built = TemplateExtractionInstructionBuilder.Build(
            "request-1",
            "unit-1",
            Profile(TestType.Step, null, TemplatePromptSystem.Standard),
            rotationsWereApplied: true);

        Assert.Equal(2, built.Pages.Count);
        Assert.Equal([1, 2], built.Pages.Select(page => page.PageNumber));
        Assert.Contains("\"original_first_page\":3", built.UserInstruction);
        Assert.Contains("\"original_last_page\":4", built.UserInstruction);
        Assert.Contains("\"host_applied_requested_rotations\":true",
            built.UserInstruction);
    }

    private static TemplateGenerationProfile Profile(
        TestType testType,
        AnswerStyle? answerStyle,
        TemplatePromptSystem promptSystem) => new(
            1,
            testType,
            "算数",
            answerStyle,
            promptSystem,
            SourcePageCount: testType == TestType.Step ? 6 : 1,
            UnitSequence: 2,
            FirstPage: testType == TestType.Step ? 3 : 1,
            LastPage: testType == TestType.Step ? 4 : 1,
            StepSetIndex: testType == TestType.Step ? 1 : null,
            StepVariationIndex: testType == TestType.Step ? 2 : null,
            DeterministicSuffix: testType == TestType.Step ? "-2" : null,
            TemplateGenerationProfile.CurrentSplitPolicyVersion,
            TemplateGenerationProfile.CurrentNamingPolicyVersion,
            "template-extract-v2.1.0",
            "template_extract_v6");
}
