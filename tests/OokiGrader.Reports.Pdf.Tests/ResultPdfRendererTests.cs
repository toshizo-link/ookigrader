using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using OokiGrader.Reports.Pdf;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using PdfSharp.Pdf;

namespace OokiGrader.Reports.Pdf.Tests;

public sealed class ResultPdfRendererTests
{
    [Fact]
    public void UniformQuizUsesVerdictsAndRetainsPointsForWeightedPartialOrOverriddenScores()
    {
        var questions = new[]
        {
            Answer("1", "徳川家康", "徳川家康", "correct", 1_000),
            Answer("2", "大阪", "江戸", "incorrect", 0),
            Answer("3", "参勤交代", "参勤交代", "correct", 1_000) with { IsCorrected = true },
            Answer("4", null, "出島", "blank", 0),
            Answer("5", null, "蘭学", "unreadable", 0),
        };
        var report = CreateReport(questionCount: 0, longQuestions: false) with
        {
            SchoolName = "採点結果サンプル",
            StudentDisplayName = "見本 太郎",
            StudentNumber = null,
            TestTitle = "社会 暗記テスト（江戸時代）",
            StudentGradeLabel = "小6",
            GradedDate = new DateOnly(2026, 11, 24),
            GeneratedAt = new DateTimeOffset(2026, 11, 24, 8, 15, 0, TimeSpan.Zero),
            Questions = questions, PossiblePointsMilli = 5_000, EarnedPointsMilli = 2_000,
            IsCorrectedGrade = true, MaximumMistakesToPass = 2,
        };
        Assert.False(report.ShowQuestionPoints);
        var renderer = new ResultPdfRenderer();
        var marked = renderer.Render(report);
        WriteDiagnosticPdf("uniform-verdicts.pdf", marked.PdfBytes);
        Assert.Equal(1, marked.PageCount);
        var marks = UsedFontMappings(marked.PdfBytes);
        Assert.Contains("<25CB>", marks, StringComparison.Ordinal); // ○
        Assert.Contains("<00D7>", marks, StringComparison.Ordinal); // ×
        Assert.Contains("<FF1F>", marks, StringComparison.Ordinal); // ？

        var weighted = report with
        {
            Questions = [.. questions, Answer("6", "米", "米・塩", "partial", 500) with { MaximumPointsMilli = 2_000 }],
            EarnedPointsMilli = 2_500, PossiblePointsMilli = 7_000,
        };
        Assert.True(weighted.ShowQuestionPoints);
        var scored = renderer.Render(weighted);
        WriteDiagnosticPdf("weighted-verdicts.pdf", scored.PdfBytes);
        Assert.Equal(1, scored.PageCount);
        Assert.Contains("<25B3>", UsedFontMappings(scored.PdfBytes), StringComparison.Ordinal); // △
        Assert.True((report with { Questions = [questions[0], questions[1] with { MaximumPointsMilli = 2_000 }] }).ShowQuestionPoints);
        Assert.True((report with { Questions = [questions[0] with { Outcome = "partial", AwardedPointsMilli = 500 }] }).ShowQuestionPoints);
        Assert.True((report with { Questions = [questions[0] with { Outcome = "incorrect" }] }).ShowQuestionPoints);
        var pointsRequired = report with { AlwaysShowQuestionPoints = true };
        Assert.True(pointsRequired.ShowQuestionPoints);
        Assert.NotEqual(ResultReportSourceHasher.Compute(report), ResultReportSourceHasher.Compute(pointsRequired));
        var binary = pointsRequired with { CorrectnessOnly = true };
        Assert.False(binary.ShowQuestionPoints);
        Assert.NotEqual(ResultReportSourceHasher.Compute(binary), ResultReportSourceHasher.Compute(pointsRequired));
        var binaryPdf = renderer.Render(binary);
        WriteDiagnosticPdf("correctness-only.pdf", binaryPdf.PdfBytes);
        Assert.Equal(1, binaryPdf.PageCount);
        Assert.Contains("<25CB>", UsedFontMappings(binaryPdf.PdfBytes), StringComparison.Ordinal);

        static ResultReportQuestion Answer(string label, string? answer, string model, string outcome, long points) =>
            new(label, $"設問{label}", answer, points, 1_000, outcome, false, null, [model]);

        static string UsedFontMappings(byte[] bytes)
        {
            using var pdf = PdfReader.Open(new MemoryStream(bytes, writable: false));
            return string.Join('\n', pdf.Internals.GetAllObjects().OfType<PdfDictionary>()
                .Select(dict => dict.Elements.GetDictionary("/ToUnicode")?.Stream)
                .OfType<PdfDictionary.PdfStream>()
                .Select(stream => Encoding.ASCII.GetString(stream.UnfilteredValue)));
        }
    }

    [Fact]
    public void PassCriteriaChangesReportIdentityAndRendersInSummary()
    {
        var report = CreateReport(questionCount: 6, longQuestions: false);
        var configured = report with { MaximumMistakesToPass = 4 };
        Assert.NotEqual(ResultReportSourceHasher.Compute(report), ResultReportSourceHasher.Compute(configured));
        Assert.NotEqual(ResultReportSourceHasher.Compute(configured),
            ResultReportSourceHasher.Compute(configured with { MaximumMistakesToPass = 3 }));
        var rendered = new ResultPdfRenderer().Render(configured);
        WriteDiagnosticPdf("pass-criteria-report.pdf", rendered.PdfBytes);
        Assert.Equal(1, rendered.PageCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FamilyReportShowsVerdictAttemptsAndReadableQuestionNumbers(bool passed)
    {
        var answers = new[] { "電磁石", "鉄", "コイル", "乾電池", "直列", "方位磁針" };
        var questions = answers.Select((model, i) =>
        {
            var wrong = i == 1 || (!passed && i == 4);
            return new ResultReportQuestion((i + 1).ToString(CultureInfo.InvariantCulture), "用語を答えなさい。",
                wrong ? (i == 1 ? "銅" : "並列") : model, wrong ? 0 : 1_000, 1_000,
                wrong ? "incorrect" : "correct", i == 0, null, [model], i < 3 ? "1" : "2",
                i < 3 ? "(1)" : "(2)", (i % 3 + 1).ToString(CultureInfo.InvariantCulture));
        }).ToArray();
        var history = new ResultReportHistory("5年理科予習シリーズ", "上下".Select(term =>
            new ResultHistoryRow(Enumerable.Range(1, 12).Select(round =>
                new ResultHistoryCell($"{term}{round}回", (term, round) switch
                {
                    ('上', 4) => [false, false, true],
                    ('下', 4) => [passed],
                    ('上', 2) => [false],
                    (_, 1) or (_, 3) or ('上', 7) => [true],
                    _ => [],
                })).ToArray())).ToArray());
        var report = CreateReport(0, false) with
        {
            SchoolName = "大木スクール", StudentDisplayName = "見本 花子", StudentNumber = null,
            TestTitle = "下第4回　電流と電磁石", StudentGradeLabel = "5年生",
            GradedDate = new DateOnly(2026, 12, 3), MaximumMistakesToPass = 1, IsCorrectedGrade = true,
            EarnedPointsMilli = questions.Sum(q => q.AwardedPointsMilli), PossiblePointsMilli = 6_000,
            Questions = questions, History = history,
        };
        var pdf = new ResultPdfRenderer().Render(report);
        WriteDiagnosticPdf(passed ? "family-pass.pdf" : "family-fail.pdf", pdf.PdfBytes);
        Assert.Equal(1, pdf.PageCount);
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(pdf.PdfBytes);
        var letters = parsed.GetPage(1).Letters;
        var text = string.Concat(letters.Select(l => l.Value)).Replace(" ", "", StringComparison.Ordinal);
        Assert.Contains(passed ? "合格1ミス" : "不合格2ミス", text, StringComparison.Ordinal);
        Assert.Contains("1ミスまで合格", text, StringComparison.Ordinal);
        Assert.Contains("5年理科予習シリーズ", text, StringComparison.Ordinal);
        Assert.Contains("合否表", text, StringComparison.Ordinal);
        Assert.DoesNotContain("合否の記録", text, StringComparison.Ordinal);
        Assert.Contains("上12回", text, StringComparison.Ordinal);
        Assert.Contains("下12回", text, StringComparison.Ordinal);
        Assert.Contains("××○", text, StringComparison.Ordinal);
        Assert.DoesNotContain("再テストは受けた順", text, StringComparison.Ordinal);
        Assert.DoesNotContain("空欄：記録なし", text, StringComparison.Ordinal);
        Assert.Contains("2/(2)/1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("帳票ID", text, StringComparison.Ordinal);
        Assert.DoesNotContain("採点基準", text, StringComparison.Ordinal);
        Assert.DoesNotContain("得点率", text, StringComparison.Ordinal);
        Assert.DoesNotContain("訂正済", text, StringComparison.Ordinal);
        Assert.DoesNotContain(letters, l => l.Value.Any(char.IsControl));
        var revisedHistory = history with { Rows = [new ResultHistoryRow([new ResultHistoryCell("上4回", [false, true])])] };
        Assert.NotEqual(ResultReportSourceHasher.Compute(report),
            ResultReportSourceHasher.Compute(report with {History = revisedHistory}));
    }

    [Fact]
    public void ManyRetakesInOneRoundContinueOntoAnotherPageWithoutDroppingAttempts()
    {
        var history = new ResultReportHistory("読解練習", [new ResultHistoryRow(Enumerable.Range(1, 12)
            .Select(n => new ResultHistoryCell($"第{n}回", n == 1 ? Enumerable.Repeat<bool?>(false, 190).Append(null).ToArray() : []))
            .ToArray())]);
        var pdf = new ResultPdfRenderer().Render(CreateReport(0, false) with {History = history});
        Assert.True(pdf.PageCount >= 2);
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(pdf.PdfBytes);
        var text = string.Concat(parsed.GetPages().SelectMany(page => page.Letters).Select(l => l.Value))
            .Replace(" ", "", StringComparison.Ordinal);
        Assert.Equal(190, text.Count(c => c == '×'));
        Assert.Contains("判定なし", text, StringComparison.Ordinal);
    }

    [Fact]
    public void JapaneseLongReportRendersEmbeddedFontAndMultiplePages()
    {
        var report = CreateReport(questionCount: 45, longQuestions: true);

        var rendered = new ResultPdfRenderer().Render(report);
        WriteDiagnosticPdf("japanese-result-report-sample.pdf", rendered.PdfBytes);

        Assert.True(rendered.PageCount >= 3);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(rendered.PdfBytes))
                .ToLowerInvariant(),
            rendered.Sha256);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(rendered.PdfBytes, 0, 5));
        using var parsed = PdfReader.Open(
            new MemoryStream(rendered.PdfBytes, writable: false));
        Assert.Equal(rendered.PageCount, parsed.PageCount);

        var pdfSyntax = Encoding.Latin1.GetString(rendered.PdfBytes);
        Assert.Contains("/FontFile2", pdfSyntax, StringComparison.Ordinal);
        Assert.Contains("/ToUnicode", pdfSyntax, StringComparison.Ordinal);
    }

    [Fact]
    public void SameReportProducesSameVerifiedBytes()
    {
        var report = CreateReport(questionCount: 3, longQuestions: false);
        var renderer = new ResultPdfRenderer();

        var first = renderer.Render(report);
        var second = renderer.Render(report);
        WriteDiagnosticPdf("deterministic-first.pdf", first.PdfBytes);
        WriteDiagnosticPdf("deterministic-second.pdf", second.PdfBytes);

        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal(first.PdfBytes, second.PdfBytes);
    }

    [Fact]
    public void ZeroQuestionReportRendersOnePage()
    {
        var report = CreateReport(questionCount: 0, longQuestions: false);

        var rendered = new ResultPdfRenderer().Render(report);

        Assert.Equal(1, rendered.PageCount);
    }

    [Fact]
    public void AllTranscriptPagesPrecedeTheOriginalAnswerPagesInScanOrder()
    {
        var report = CreateReport(questionCount: 45, longQuestions: true) with
        {
            OriginalScanSha256 = new string('a', 64),
        };
        var transcript = new ResultPdfRenderer().Render(report);
        using var originalDocument = new PdfDocument();
        originalDocument.AddPage().Width = XUnit.FromPoint(280);
        originalDocument.AddPage().Width = XUnit.FromPoint(310);
        using var originalBytes = new MemoryStream();
        originalDocument.Save(originalBytes, closeStream: false);
        originalBytes.Position = 0;

        var combined = ResultPdfComposer.AppendOriginal(
            originalBytes,
            transcript,
            report);

        Assert.Equal(transcript.PageCount + 2, combined.PageCount);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(combined.PdfBytes))
                .ToLowerInvariant(),
            combined.Sha256);
        using var parsed = PdfReader.Open(
            new MemoryStream(combined.PdfBytes, writable: false));
        using var parsedTranscript = PdfReader.Open(
            new MemoryStream(transcript.PdfBytes, writable: false));
        Assert.True(parsedTranscript.PageCount > 1);
        for (var page = 0; page < parsedTranscript.PageCount; page++)
        {
            Assert.Equal(parsedTranscript.Pages[page].Contents.CreateSingleContent().Stream.Value,
                parsed.Pages[page].Contents.CreateSingleContent().Stream.Value);
        }
        Assert.Equal(280, parsed.Pages[transcript.PageCount].Width.Point);
        Assert.Equal(310, parsed.Pages[transcript.PageCount + 1].Width.Point);
        WriteDiagnosticPdf("transcript-before-originals.pdf", combined.PdfBytes);
    }

    [Fact]
    public void SourceHashChangesForCorrectionButNotReportIdentifier()
    {
        var report = CreateReport(questionCount: 1, longQuestions: false);
        var sameSourceNewExport = report with { ReportId = "01NEWEXPORT" };
        var correction = report with
        {
            EarnedPointsMilli = 500,
            IsCorrectedGrade = true,
            Questions =
            [
                report.Questions[0] with
                {
                    AwardedPointsMilli = 500,
                    Outcome = "partial",
                    IsCorrected = true,
                },
            ],
        };

        Assert.Equal(
            ResultReportSourceHasher.Compute(report),
            ResultReportSourceHasher.Compute(sameSourceNewExport));
        Assert.NotEqual(
            ResultReportSourceHasher.Compute(report),
            ResultReportSourceHasher.Compute(correction));
        Assert.NotEqual(ResultReportSourceHasher.Compute(report),
            ResultReportSourceHasher.Compute(report with { GradedDate = report.GradedDate.AddDays(1) }));
        Assert.NotEqual(
            ResultReportSourceHasher.Compute(report),
            ResultReportSourceHasher.Compute(report with
            {
                StudentClassLabel = "6年A組",
            }));
        Assert.NotEqual(
            ResultReportSourceHasher.Compute(report),
            ResultReportSourceHasher.Compute(report with
            {
                Questions =
                [
                    report.Questions[0] with
                    {
                        ModelAnswers = ["おおき", "たいぼく"],
                    },
                ],
            }));
    }

    [Fact]
    public void RendererRejectsTotalsThatDoNotMatchQuestions()
    {
        var report = CreateReport(questionCount: 1, longQuestions: false) with
        {
            EarnedPointsMilli = 0,
        };

        var error = Assert.Throws<ArgumentException>(
            () => new ResultPdfRenderer().Render(report));

        Assert.Contains("totals", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static ResultReportDocument CreateReport(
        int questionCount,
        bool longQuestions)
    {
        var questions = Enumerable.Range(1, questionCount)
            .Select(index => new ResultReportQuestion(
                index.ToString(CultureInfo.InvariantCulture),
                longQuestions
                    ? "次の文章を読んで、登場人物の気持ちの変化を本文中の表現に即して説明しなさい。" +
                        string.Concat(Enumerable.Repeat(
                            "これは日本語の長い設問が列幅に合わせて正しく折り返されることを確認する文章です。",
                            2))
                    : $"漢字「大木」の読みを答えなさい（{index}）。",
                index % 7 == 0
                    ? null
                    : "おおき。理由を含む少し長い手書き解答の認識結果です。",
                1_000,
                1_000,
                index % 7 == 0 ? "blank" : "correct",
                index == 2,
                index == 2 ? "教師が表記を確認し、現在の得点へ訂正しました。" : null))
            .ToArray();
        return new ResultReportDocument(
            "01JREPORT000000000000000001",
            "大木学習塾",
            "大木 花子",
            "S-0042",
            "国語・漢字確認テスト 第4回",
            new DateOnly(2026, 7, 27),
            new DateOnly(2026, 7, 30),
            3,
            7,
            questions.Sum(item => item.AwardedPointsMilli),
            questions.Sum(item => item.MaximumPointsMilli),
            questions,
            new DateTimeOffset(2026, 8, 5, 8, 15, 0, TimeSpan.Zero),
            IsCorrectedGrade: questions.Any(item => item.IsCorrected));
    }

    private static void WriteDiagnosticPdf(string filename, byte[] bytes)
    {
        var output = Environment.GetEnvironmentVariable("OOKI_REPORT_TEST_OUTPUT");
        if (string.IsNullOrWhiteSpace(output))
        {
            return;
        }

        Directory.CreateDirectory(output);
        File.WriteAllBytes(Path.Combine(output, filename), bytes);
    }

    [Fact]
    public void MatrixPdfRepeatsOnlyStudentNumbersTitlesAndDecisionsOnEveryPage()
    {
        var titles = Enumerable.Range(1, 7).Select(i => $"第{i}回テスト").ToArray();
        var rows = Enumerable.Range(1, 30).Select(i => new PassFailMatrixPdfRow($"S{i:000}",
            new Dictionary<int, bool?> { [0] = true, [1] = false, [2] = null, [6] = i % 2 == 0 })).ToArray();
        var bytes = PassFailMatrixPdfRenderer.Render(titles, rows);
        WriteDiagnosticPdf("school-pass-fail-matrix.pdf", bytes);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
        Assert.True(pdf.NumberOfPages >= 4);
        var pages = pdf.GetPages().Select(page => string.Concat(page.Letters.Select(letter => letter.Value))).ToArray();
        Assert.All(pages, page => Assert.StartsWith("生徒番号", page, StringComparison.Ordinal));
        Assert.Contains(pages, page => page.Contains("第1回テスト", StringComparison.Ordinal)
            && page.Contains("S001合格不合格判定なし--", StringComparison.Ordinal));
        Assert.Contains(pages, page => page.Contains("第6回テスト第7回テスト", StringComparison.Ordinal)
            && page.Contains("S030-合格", StringComparison.Ordinal));
        using var structure = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
        Assert.All(structure.Pages.Cast<PdfSharp.Pdf.PdfPage>(), page => Assert.False(page.Elements.ContainsKey("/Annots")));
    }
}
