using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Identifiers;
using OokiGrader.Infrastructure.Persistence;

namespace OokiGrader.Host.Api;

public static partial class ReviewEndpoints
{
    private sealed record ReviewScope(string GroupBy, string GroupId, string? StudentId, string Action);
    private sealed record ReviewTarget(string Id, long Revision, string? RunId, long RunRevision, int Questions);
    private sealed record SkippedReason(string Reason, int Count);
    private sealed record ReviewSnapshot(ReviewScope Scope, int Matched, List<ReviewTarget> Targets, List<SkippedReason> Skipped);
    private sealed record GroupPreview(string Token, int Matched, int Eligible, int QuestionCount, List<SkippedReason> Skipped);
    private sealed record GroupActionRequest(string Token);

    private static ITimeLimitedDataProtector GroupProtector(IDataProtectionProvider protection, HttpContext context) =>
        protection.CreateProtector("review-group-actions-v1", ApiHelpers.StaffId(context.User)).ToTimeLimitedDataProtector();

    private static GroupPreview CreateGroupPreview(ReviewSnapshot snapshot, IDataProtectionProvider protection, HttpContext context)
    {
        var token = GroupProtector(protection, context).Protect(JsonSerializer.Serialize(snapshot), TimeSpan.FromMinutes(20));
        return new(token, snapshot.Matched, snapshot.Targets.Count, snapshot.Targets.Sum(t => t.Questions), snapshot.Skipped);
    }

    private static async Task<IResult> PreviewGroupAction(ReviewScope scope, HttpContext context,
        OokiGraderDbContext db, IDataProtectionProvider protection, CancellationToken cancellationToken)
    {
        if (scope.Action is not ("confirm" or "finalize" or "regrade") || scope.GroupBy is not ("template" or "student") ||
            !UlidId.IsCanonical(scope.GroupId) || (scope.StudentId != null && (scope.GroupBy != "template" || !UlidId.IsCanonical(scope.StudentId))))
            return Results.BadRequest();

        var rows = await SelectGroupSubmissions(db, scope.GroupBy, scope.GroupId, scope.StudentId)
            .AsNoTracking().OrderBy(s => s.Id)
            .Select(s => new {
                s.Id, s.Revision, s.AssignedStudentId, s.State, s.CurrentGradingRunId, s.PendingRegradeId,
                HasScan = s.ScanPayloadState == "scan_available" && s.PreprocessingCompletedAt != null
                    && s.PreprocessingManifestHash != null && s.Pages.Any(),
                Run = s.GradingRuns.Where(r => r.Id == s.CurrentGradingRunId)
                    .Select(r => new { r.ResultSourceRevision, Questions = r.QuestionResults.Count(q => q.ReviewRequired && q.ReviewStatus != "resolved") })
                    .FirstOrDefault()
            }).ToListAsync(cancellationToken);
        var targets = new List<ReviewTarget>();
        var skipped = new Dictionary<string, int>();
        foreach (var row in rows)
        {
            string? reason = null;
            if (row.AssignedStudentId == null || row.State == "needs_name_review") reason = "生徒の確認が必要";
            else if (row.PendingRegradeId != null) reason = "再採点中";
            else if (scope.Action == "confirm" && (row.State != "needs_grade_review" || row.Run?.Questions is not > 0)) reason = "確認待ちの設問なし";
            else if (scope.Action == "confirm" && row.Run!.Questions > ResultsEndpoints.MaximumBulkConfirmationItems) reason = "設問数が多いため個別に確認";
            else if (scope.Action == "finalize" && (row.State != "ready_to_finalize" || row.Run?.Questions != 0)) reason = "採点の確認が必要";
            else if (scope.Action == "regrade" && !row.HasScan) reason = "答案画像なし";
            if (reason != null) skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
            else targets.Add(new(row.Id, row.Revision, row.CurrentGradingRunId, row.Run?.ResultSourceRevision ?? 0, row.Run?.Questions ?? 0));
        }
        var snapshot = new ReviewSnapshot(scope, rows.Count, targets, skipped.Select(p => new SkippedReason(p.Key, p.Value)).ToList());
        return Results.Ok(CreateGroupPreview(snapshot, protection, context));
    }

    private static async Task<IResult> ExecuteGroupAction(GroupActionRequest request, HttpContext context,
        IServiceScopeFactory scopes, IDataProtectionProvider protection, IConfiguration configuration,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        ReviewSnapshot? snapshot;
        try
        {
            snapshot = string.IsNullOrWhiteSpace(request.Token) ? null : JsonSerializer.Deserialize<ReviewSnapshot>(
                GroupProtector(protection, context).Unprotect(request.Token));
        }
        catch (CryptographicException) { snapshot = null; }
        if (snapshot == null)
            return ApiHelpers.Problem(context, 409, "REVIEW_PREVIEW_EXPIRED", "対象を確認し直してください", "一覧から対象を選び直してください。");

        var skipped = snapshot.Skipped.ToDictionary(r => r.Reason, r => r.Count);
        var completed = 0;
        var questions = 0;
        var confirmedPapers = new List<ReviewTarget>();
        foreach (var target in snapshot.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OokiGraderDbContext>();
            var selection = snapshot.Scope;
            // Keep the final scope/revision check and the grade publication in the same transaction.
            await using var transaction = selection.Action == "finalize" ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
            // A run or student assignment can change while the confirmation dialog is open.
            var matches = await SelectGroupSubmissions(db, selection.GroupBy, selection.GroupId, selection.StudentId)
                .AnyAsync(s => s.Id == target.Id && s.Revision == target.Revision && s.AssignedStudentId != null
                    && (selection.Action != "finalize" || (s.State == "ready_to_finalize" && s.PendingRegradeId == null))
                    && s.CurrentGradingRunId == target.RunId && (target.RunId == null || s.GradingRuns.Any(r =>
                        r.Id == target.RunId && r.ResultSourceRevision == target.RunRevision)), cancellationToken);
            var reason = "確認後に答案が変更されました";
            if (matches)
            {
                try
                {
                    var result = selection.Action switch
                    {
                        "regrade" => await SubmissionsEndpoints.RegradeSubmission(target.Id, context, context.User, new(target.Revision),
                            db, configuration, clock, cancellationToken),
                        "finalize" => await ResultsEndpoints.FinalizeSubmission(target.Id, context, context.User, new(target.Revision),
                            db, clock, cancellationToken),
                        _ => await ResultsEndpoints.ConfirmGroupPaper(target.Id, target.Revision, target.RunId!, target.RunRevision,
                            target.Questions, context, db, clock, cancellationToken),
                    };
                    if (result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
                    {
                        if (transaction != null) await transaction.CommitAsync(cancellationToken);
                        completed++;
                        if (selection.Action == "confirm")
                        {
                            questions += target.Questions;
                            // Capture exactly the version we just confirmed, even if another teacher edits it immediately.
                            var paper = db.Submissions.Local.Single(s => s.Id == target.Id);
                            var run = db.GradingRuns.Local.Single(r => r.Id == target.RunId);
                            if (paper.State == "ready_to_finalize" && run.State == "ready_to_finalize")
                                confirmedPapers.Add(new(paper.Id, paper.Revision, run.Id, run.ResultSourceRevision, 0));
                        }
                        continue;
                    }
                    if (result is IValueHttpResult { Value: Microsoft.AspNetCore.Mvc.ProblemDetails problem } &&
                        !string.IsNullOrWhiteSpace(problem.Title)) reason = problem.Title;
                }
                catch (DbUpdateConcurrencyException) { /* Report the changed paper and continue with its siblings. */ }
            }
            skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
        }
        context.Response.Headers.Remove("ETag");
        var followUpFinalize = confirmedPapers.Count == 0 ? null : CreateGroupPreview(
            new(snapshot.Scope with { Action = "finalize" }, confirmedPapers.Count, confirmedPapers, []), protection, context);
        return Results.Ok(new { snapshot.Matched, completed, questionCount = questions, followUpFinalize,
            skipped = skipped.Select(p => new SkippedReason(p.Key, p.Value)).ToArray() });
    }
}
