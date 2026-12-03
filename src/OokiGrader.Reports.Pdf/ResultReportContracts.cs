namespace OokiGrader.Reports.Pdf;

public sealed record ResultReportDocument(
    string ReportId,
    string SchoolName,
    string StudentDisplayName,
    string? StudentNumber,
    string TestTitle,
    DateOnly? TestDate,
    DateOnly GradedDate,
    int TemplateVersionNumber,
    long ResultRevision,
    long EarnedPointsMilli,
    long PossiblePointsMilli,
    IReadOnlyList<ResultReportQuestion> Questions,
    DateTimeOffset GeneratedAt,
    bool IsCorrectedGrade,
    bool IncludeTeacherComments = true,
    string? StudentGradeLabel = null,
    string? StudentClassLabel = null,
    string? OriginalScanSha256 = null,
    int? MaximumMistakesToPass = null,
    bool AlwaysShowQuestionPoints = false,
    bool CorrectnessOnly = false,
    ResultReportHistory? History = null)
{
    public bool ShowQuestionPoints => !CorrectnessOnly && (AlwaysShowQuestionPoints || Questions.Any(question =>
        question.MaximumPointsMilli != Questions[0].MaximumPointsMilli
        || question.Outcome == "partial"
        || question.AwardedPointsMilli != (question.Outcome == "correct" ? question.MaximumPointsMilli : 0)));
}

public sealed record ResultReportHistory(string SeriesName, IReadOnlyList<ResultHistoryRow> Rows);
public sealed record ResultHistoryRow(IReadOnlyList<ResultHistoryCell> Cells);
public sealed record ResultHistoryCell(string Label, IReadOnlyList<bool?> Attempts);

public sealed record ResultReportQuestion(
    string DisplayLabel,
    string QuestionText,
    string? RecognizedAnswer,
    long AwardedPointsMilli,
    long MaximumPointsMilli,
    string Outcome,
    bool IsCorrected,
    string? TeacherComment,
    IReadOnlyList<string>? ModelAnswers = null,
    string? MajorQuestionLabel = null,
    string? MiddleQuestionLabel = null,
    string? MinorQuestionLabel = null);

public sealed record ResultPdfRenderResult(
    byte[] PdfBytes,
    string Sha256,
    int PageCount,
    string RendererVersion);

public interface IResultPdfRenderer
{
    ResultPdfRenderResult Render(ResultReportDocument report);
}
