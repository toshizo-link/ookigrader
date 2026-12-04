using Microsoft.EntityFrameworkCore;
using OokiGrader.Domain.Grading;
using OokiGrader.Domain.Templates;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Reports.Pdf;

namespace OokiGrader.Host.Reports;

internal static class ResultSeriesHistory
{
    private const int RoundsPerRow = 12;

    internal sealed record Snapshot(ResultReportHistory History, string Fingerprint);

    public static async Task<Snapshot?> LoadAsync(
        OokiGraderDbContext db, string? series, string studentId, DateTimeOffset finalizedAt,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(series))
            return null;

        var attempts = await db.GradingRuns.AsNoTracking()
            .Where(run => run.Submission.AssignedStudentId == studentId
                && run.Submission.TestSession.TemplateVersion.TestTemplate.TestSeriesName == series
                && run.Submission.State == "finalized" && run.Submission.VoidedAt == null
                && run.Submission.FinalizedAt <= finalizedAt
                && run.Id == run.Submission.CurrentGradingRunId && run.State == "finalized")
            .OrderBy(run => run.Submission.FinalizedAt)
            .ThenBy(run => run.Submission.AttemptNumber)
            .ThenBy(run => run.SubmissionId)
            .Select(run => new
            {
                TemplateId = run.Submission.TestSession.TemplateVersion.TestTemplateId,
                run.SubmissionId,
                run.ResultSourceRevision,
                run.Submission.TestSession.MaximumMistakesToPass,
                Mistakes = run.QuestionResults.Count(result => result.Revisions.Any(rev =>
                    rev.Id == result.CurrentRevisionId && rev.Outcome != "correct")),
            })
            .ToListAsync(cancellationToken);

        // Include unused published rounds as empty cells. An archived template still
        // contributes its past attempts; unpublished drafts stay out of family reports.
        var attemptedIds = attempts.Select(item => item.TemplateId).Distinct().ToArray();
        var storedTemplates = await db.TestTemplates.AsNoTracking()
            .Where(t => t.TestSeriesName == series
                && (attemptedIds.Contains(t.Id) || (t.State == "active" && t.ActiveVersionId != null)))
            .Select(t => new { t.Id, t.Title, t.SeriesTerm, t.SeriesRound })
            .OrderBy(t => t.Title).ThenBy(t => t.Id)
            .ToListAsync(cancellationToken);
        var templates = storedTemplates.Select(t =>
        {
            var position = TemplateSeriesPosition.Resolve(t.Title, series, t.SeriesTerm, t.SeriesRound);
            return new { t.Id, t.Title, SeriesTerm = position.Term, SeriesRound = position.Round, position.TitleIncludesTerm };
        }).ToArray();
        var byId = templates.ToDictionary(t => t.Id);
        var marks = attempts.Where(a => byId.ContainsKey(a.TemplateId)).ToLookup(a =>
        {
            var t = byId[a.TemplateId];
            return new RoundKey(t.SeriesTerm, t.SeriesRound, t.SeriesRound.HasValue ? null : t.Id);
        }, a => a.MaximumMistakesToPass.HasValue
            ? (bool?)(MistakePassCriteria.Evaluate(a.MaximumMistakesToPass, a.Mistakes) == "pass")
            : null);

        var rows = new List<ResultHistoryRow>();
        foreach (var group in templates.GroupBy(t => t.SeriesTerm)
                     .OrderBy(g => g.Key switch { "upper" => 0, "lower" => 1, _ => 2 }))
        {
            var term = group.Key;
            var prefix = term switch { "upper" => "上", "lower" => "下", _ => "第" };
            var blocks = group.Where(t => t.SeriesRound.HasValue)
                .Select(t => (t.SeriesRound!.Value - 1) / RoundsPerRow).Distinct().Order();
            foreach (var block in blocks)
            {
                int start = block * RoundsPerRow + 1;
                var cells = Enumerable.Range(start, Math.Min(RoundsPerRow, 1000 - start))
                    .Select(round => new ResultHistoryCell($"{prefix}{round}回",
                        marks[new RoundKey(term, round, null)].ToArray())).ToArray();
                rows.Add(new ResultHistoryRow(cells));
            }

            var unnumbered = group.Where(t => t.SeriesRound == null).Select(t =>
                new ResultHistoryCell(term is null || t.TitleIncludesTerm ? t.Title : $"{prefix}　{t.Title}",
                    marks[new RoundKey(term, null, t.Id)].ToArray())).ToArray();
            if (unnumbered.Length > 0)
                rows.Add(new ResultHistoryRow(unnumbered));
        }
        if (rows.Count == 0) return null;
        // A ready attachment freezes its titles and grading settings. Only changes to
        // the series layout or the actual attempts require replacing it before sending.
        var fingerprint = ResultReportSourceHasher.ComputeSnapshotFingerprint(new
        {
            Series = series,
            Templates = templates.OrderBy(t => t.Id, StringComparer.Ordinal)
                .Select(t => new { t.Id, t.SeriesTerm, t.SeriesRound }),
            Attempts = attempts.Select(a => new { a.SubmissionId, a.TemplateId, a.ResultSourceRevision, a.Mistakes }),
        });
        return new Snapshot(new ResultReportHistory(series, rows), fingerprint);
    }

    private readonly record struct RoundKey(string? Term, int? Round, string? TemplateId);
}
