using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Api;

public static partial class TemplatesEndpoints
{
    private sealed record ConfirmExtractionFindingRequest(long Revision, string Code, string Message);

    private static async Task<IResult> ConfirmExtractionFinding(
        string templateId, string versionId, HttpContext context, ClaimsPrincipal principal,
        [FromBody] ConfirmExtractionFindingRequest request, OokiGraderDbContext db,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        const string inventoryCode = "template.answer_slot_inventory_mismatch";
        const string totalCode = "template.target_total_mismatch";
        if (!ApiHelpers.TryReadExpectedRevision(context.Request, request.Revision, out var expected))
        {
            return RevisionRequired(context);
        }

        var version = await FindVersionAsync(db, templateId, versionId, tracking: true, cancellationToken);
        if (version is null) return Results.NotFound();
        if (version.Revision != expected) return Stale(context, version.Revision);
        if (version.TestTemplate.State == "archived") return Archived(context);
        if (version.State != "draft") return Immutable(context);

        if (request.Code is not (inventoryCode or totalCode)
            || !BuildExtractionConsistencyIssues(version).Any(issue =>
                issue.Code == request.Code && issue.QuestionId is null && issue.Message == request.Message))
        {
            return Conflict(context, "TEMPLATE_FINDING_CHANGED", "確認項目が変更されています",
                "最新版を読み込み、原本と照合してください。");
        }

        var now = timeProvider.GetUtcNow();
        var previousTarget = version.TargetTotalPointsMilli;
        if (request.Code == totalCode)
        {
            version.TargetTotalPointsMilli = SumPoints(version.Questions);
        }
        else
        {
            foreach (var question in version.Questions)
            {
                RemoveConfirmedInventoryNote(question, request.Message);
            }
        }

        TouchVersion(db, version, now);
        AddAudit(db, now, principal, context, "template.extraction_finding_confirmed", "template_version", version.Id,
            new { request.Code, request.Message, previousTarget, version.TargetTotalPointsMilli, previousRevision = expected });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            var revision = await db.TemplateVersions.AsNoTracking().Where(item => item.Id == version.Id)
                .Select(item => (long?)item.Revision).SingleOrDefaultAsync(cancellationToken);
            return Stale(context, revision ?? version.Revision);
        }

        ApiHelpers.SetRevisionEtag(context.Response, version.Revision);
        return Results.Ok(await BuildValidationReportAsync(version, db, cancellationToken));
    }

    private static void RemoveConfirmedInventoryNote(QuestionEntity question, string message)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal)
        {
            $"[AI確認] [template.answer_slot_inventory_mismatch] {message}",
            $"[AI確認] [question.answer_slot_inventory_mismatch] {message}",
        };
        var lines = ExtractionReviewLines(question).ToArray();
        if (lines.Any(matches.Contains))
        {
            var remaining = lines.Where(line => !matches.Contains(line)).ToArray();
            question.ExtractionReviewJson = remaining.Length > 0 ? JsonSerializer.Serialize(remaining) : null;
        }
        if (question.TeacherNote is not null)
        {
            var teacherLines = question.TeacherNote.Split('\n');
            if (teacherLines.Any(line => matches.Contains(line.Trim())))
            {
                var retained = string.Join('\n', teacherLines.Where(line => !matches.Contains(line.Trim())));
                question.TeacherNote = string.IsNullOrWhiteSpace(retained) ? null : retained;
            }
        }
    }
}
