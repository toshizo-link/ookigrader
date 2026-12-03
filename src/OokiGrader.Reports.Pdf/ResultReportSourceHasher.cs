using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;

namespace OokiGrader.Reports.Pdf;

public static class ResultReportSourceHasher
{
    public static string ComputeSnapshotFingerprint(object snapshot)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, snapshot);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static string Compute(ResultReportDocument report)
    {
        ArgumentNullException.ThrowIfNull(report);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, report.SchoolName);
        Append(hash, report.StudentDisplayName);
        Append(hash, report.StudentNumber);
        Append(hash, report.StudentGradeLabel);
        Append(hash, report.StudentClassLabel);
        Append(hash, report.OriginalScanSha256);
        Append(hash, report.TestTitle);
        Append(
            hash,
            report.TestDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Append(hash, report.GradedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Append(hash, report.TemplateVersionNumber);
        Append(hash, report.ResultRevision);
        Append(hash, report.EarnedPointsMilli);
        Append(hash, report.PossiblePointsMilli);
        Append(hash, report.IsCorrectedGrade);
        Append(hash, report.IncludeTeacherComments);
        if (report.CorrectnessOnly)
        {
            Append(hash, "correctnessOnly");
        }
        if (report.AlwaysShowQuestionPoints)
        {
            Append(hash, "alwaysShowQuestionPoints");
        }
        if (report.MaximumMistakesToPass is not null)
        {
            Append(hash, "maximumMistakesToPass");
            Append(hash, report.MaximumMistakesToPass);
        }
        if (report.History is { } history)
        {
            Append(hash, "seriesHistory");
            Append(hash, history.SeriesName);
            Append(hash, history.Rows.Count);
            foreach (var row in history.Rows)
            {
                Append(hash, row.Cells.Count);
                foreach (var cell in row.Cells)
                {
                    Append(hash, cell.Label);
                    Append(hash, cell.Attempts.Count);
                    foreach (var attempt in cell.Attempts)
                    {
                        Append(hash, attempt);
                    }
                }
            }
        }
        Append(hash, report.Questions.Count);
        foreach (var question in report.Questions)
        {
            Append(hash, question.DisplayLabel);
            Append(hash, question.MajorQuestionLabel);
            Append(hash, question.MiddleQuestionLabel);
            Append(hash, question.MinorQuestionLabel);
            Append(hash, question.QuestionText);
            Append(hash, question.RecognizedAnswer);
            Append(hash, question.AwardedPointsMilli);
            Append(hash, question.MaximumPointsMilli);
            Append(hash, question.Outcome);
            Append(hash, question.IsCorrected);
            Append(hash, question.ModelAnswers?.Count ?? 0);
            foreach (var modelAnswer in question.ModelAnswers ?? [])
            {
                Append(hash, modelAnswer);
            }
            Append(
                hash,
                report.IncludeTeacherComments ? question.TeacherComment : null);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Append(IncrementalHash hash, object? value)
    {
        var json = JsonSerializer.Serialize(value);
        var bytes = Encoding.UTF8.GetBytes(json);
        hash.AppendData(bytes);
        hash.AppendData([0]);
    }
}
