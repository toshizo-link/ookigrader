using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Abstractions;
using OokiGrader.Application.Identifiers;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Api;

internal static class ClassroomDeletion
{
    internal static Task<IResult> DeleteSubmission(
        string submissionId, HttpContext context, OokiGraderDbContext db,
        [FromServices] IWriteCoordinator coordinator, TimeProvider clock, CancellationToken cancellationToken) =>
        coordinator.ExecuteAsync(token => RemoveAsync(submissionId, false, context, db, clock, token), cancellationToken);

    internal static Task<IResult> DeleteStudent(
        string studentId, HttpContext context, OokiGraderDbContext db,
        [FromServices] IWriteCoordinator coordinator, TimeProvider clock, CancellationToken cancellationToken) =>
        coordinator.ExecuteAsync(token => RemoveAsync(studentId, true, context, db, clock, token), cancellationToken);

    private static async Task<IResult> RemoveAsync(string id, bool removeStudent, HttpContext context,
        OokiGraderDbContext db, TimeProvider clock, CancellationToken token)
    {
        if (!ApiHelpers.TryReadExpectedRevision(context.Request, null, out var revision))
            return ApiHelpers.Problem(context, 428, "ROW_VERSION_REQUIRED", "削除対象を開き直してください",
                "最新の内容を確認してから、もう一度削除してください。");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        StudentEntity? student = null;
        if (removeStudent)
        {
            student = await db.Students.SingleOrDefaultAsync(item => item.Id == id, token);
            if (student is null) return Results.NotFound();
        }
        var submissions = await db.Submissions
            .Where(item => removeStudent ? item.AssignedStudentId == id : item.Id == id).ToListAsync(token);
        if (!removeStudent && submissions.Count == 0) return Results.NotFound();
        if ((student?.Revision ?? submissions[0].Revision) != revision)
            return ApiHelpers.Problem(context, 412, "STALE_REVISION", "削除対象が更新されています",
                "画面を再読み込みし、削除する内容を確認してください。");

        var ids = submissions.Select(s => s.Id).ToArray();
        var deliveries = await db.GuardianDeliveries.Where(d =>
            ((removeStudent && d.StudentId == id) || (d.SubmissionId != null && ids.Contains(d.SubmissionId)))
            && (d.State == "pending" || d.State == "ready" || d.State == "sending")).ToListAsync(token);
        if (deliveries.Any(d => d.State == "sending"))
            return ApiHelpers.Problem(context, 409, "DELIVERY_IN_PROGRESS", "保護者への送信中です",
                "送信が完了してから、もう一度削除してください。");

        var resultIds = await db.QuestionResults.Where(q => ids.Contains(q.GradingRun.SubmissionId))
            .Select(q => q.Id).ToArrayAsync(token);
        var exports = await db.Set<ExportRecordEntity>().Where(e => ids.Contains(e.SubmissionId)).ToListAsync(token);
        var jobs = new List<BackgroundJobEntity>();
        if (ids.Length > 0)
        {
            var owners = ids.Concat(resultIds).Concat(exports.Select(e => e.Id)).ToHashSet(StringComparer.Ordinal);
            var active = await db.BackgroundJobs.Where(j => j.State == "queued" || j.State == "leased"
                || j.State == "retry_waiting" || j.State == "blocked").ToListAsync(token);
            foreach (var job in active)
            {
                var parts = job.DeduplicationKey.Split(':', 3);
                if (parts.Length == 3 && parts[0] is "submission" or "question-result" or "export" && owners.Contains(parts[1]))
                    jobs.Add(job);
            }
        }
        var requests = await db.AiRequests.Include(r => r.BatchRequest)
            .Where(r => ((r.EntityType == "submission" && ids.Contains(r.EntityId))
                || (r.EntityType == "questionResult" && resultIds.Contains(r.EntityId)))
                && (r.State == "prepared" || r.State == "dispatching" || r.State == "retry_waiting"
                    || r.State == "budget_blocked" || r.State == "response_ready")).ToListAsync(token);
        if (jobs.Any(j => j.State == "leased") || requests.Any(r => r.State == "dispatching"
            || r.BatchRequest is { AiBatchId: not null, State: "prepared" or "submitted" }))
            return ApiHelpers.Problem(context, 409, "ANSWER_PROCESSING_IN_PROGRESS", "答案を処理しています",
                "処理が完了してから、もう一度削除してください。");

        var now = clock.GetUtcNow();
        var staff = ApiHelpers.StaffId(context.User);
        foreach (var job in jobs)
        {
            job.State = "cancelled";
            job.ErrorCode = SubmissionEntity.TeacherDeletionReason;
            job.CompletedAt = now;
            job.LeaseOwner = null;
            job.LeaseExpiresAt = null;
        }
        foreach (var request in requests)
        {
            request.State = "cancelled";
            request.CompletedAt = now;
            if (request.BatchRequest is { } mapping)
            {
                mapping.State = "cancelled";
                mapping.ProviderRequestJson = null;
                mapping.ProviderRequestBytes = 0;
                mapping.CompletedAt = now;
            }
        }
        var requestIds = requests.Select(r => r.Id).ToArray();
        var reservations = await db.AiBudgetReservations.Where(r =>
            requestIds.Contains(r.AiRequestId) && r.State == "reserved").ToListAsync(token);
        foreach (var reservation in reservations)
        {
            reservation.State = "released";
            reservation.ActualUsdMicros = 0;
            reservation.SettledAt = now;
        }
        foreach (var delivery in deliveries)
        {
            if (delivery.Kind == "pass_fail_table" && delivery.FileReferenceId is null)
                db.GuardianDeliveries.Remove(delivery);
            else
                delivery.State = "canceled";
        }
        foreach (var export in exports)
        {
            export.State = "superseded";
            export.SupersededAt = now;
            export.SupersededReason = SubmissionEntity.TeacherDeletionReason;
        }
        var uploads = await db.UploadSessions.Where(u => u.DestinationId != null && ids.Contains(u.DestinationId)
            && ((u.DestinationType == "submission" && u.State == "completed")
                || (u.DestinationType == "duplicate_submission" && u.State == "duplicate_pending"))).ToListAsync(token);
        foreach (var upload in uploads) upload.State = "cancelled";

        foreach (var submission in submissions)
        {
            submission.State = "voided";
            submission.CanonicalForSession = false;
            submission.VoidedAt = now;
            submission.VoidedByStaffUserId = staff;
            submission.VoidReason = SubmissionEntity.TeacherDeletionReason;
            Audit("submission", submission.Id);
        }
        if (student is not null)
        {
            await db.SessionRosterMembers.Where(r => r.StudentId == id).ExecuteDeleteAsync(token);
            await db.StudentAliases.Where(a => a.StudentId == id).ExecuteDeleteAsync(token);
            // Keep stable foreign keys for immutable results and past deliveries, while releasing the
            // old number for normal registration/import and removing the student from teacher workflows.
            student.Status = "erasure_pending";
            student.StudentNumber = student.StudentNumberNormalized = "deleted:" + student.Id;
            student.GivenName = student.GivenNameNormalized = "";
            student.FamilyName = student.FamilyNameNormalized = student.DisplayName = "削除済み";
            student.FamilyNameKana = student.GivenNameKana = null;
            student.FamilyNameKanaNormalized = student.GivenNameKanaNormalized = null;
            student.SchoolClass = student.Course = student.GradeLabel = student.PrivateNotes = null;
            Audit("student", id);
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.NoContent();

        void Audit(string type, string objectId) => db.AuditEvents.Add(new AuditEventEntity
        {
            Id = UlidId.New(now), ActorStaffUserId = staff, OccurredAt = now,
            EventType = type + ".deleted", ObjectType = type, ObjectId = objectId,
            Outcome = "succeeded", CorrelationId = context.TraceIdentifier,
        });
    }
}
