using OokiGrader.Domain.Templates;

namespace OokiGrader.Domain.Tests;

public sealed class TemplateSeriesPositionTests
{
    [Theory]
    [InlineData("上巻 第４回　てこ", "5年理科", null, null, "upper", 4)]
    [InlineData("下4回 資源", "5年社会", "upper", null, "lower", 4)]
    [InlineData("5年下　第2回", "理科", null, null, "lower", 2)]
    [InlineData("第4回", "5年理科予習シリーズ 上巻", null, null, "upper", 4)]
    [InlineData("STEP 第4回", "6年算数 下巻", null, 5, "lower", 5)]
    [InlineData("下巻 第2回", "6年理科 上巻", "upper", null, "lower", 2)]
    [InlineData("資源・エネルギー", "6年社会", "upper", 4, "upper", 4)]
    [InlineData("向上 第4回", "成績向上", null, null, null, 4)]
    [InlineData("上杉謙信・下関", "国語・上下巻", null, null, null, null)]
    [InlineData("【下】第4回〜第6回", "理科", null, null, "lower", null)]
    [InlineData("第1000回", "5年理科", null, null, null, null)]
    public void UsesRecognizableVolumeAndRoundNamesAndPreservesExplicitRounds(
        string title, string series, string? oldTerm, int? configuredRound, string? expectedTerm, int? expectedRound)
    {
        var position = TemplateSeriesPosition.Resolve(title, series, oldTerm, configuredRound);
        Assert.Equal(expectedTerm, position.Term);
        Assert.Equal(expectedRound, position.Round);
    }
}
