using System.Net;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Identifiers;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.IntegrationTests;

public sealed partial class DuplicateSubmissionWorkflowTests
{
    [Fact]
    public async Task DeleteAnswerCancelsOpenJobsAndPreservesOtherAnswersSharingTheScan()
    {
        await using var app = await DuplicateTestApplication.CreateAsync();
        var graph = await app.SeedAsync(includeMatchingPageFingerprints: true);
        var staged = await app.StageCombinedRunAsync(graph.PendingSubmissionId);
        var path = $"/api/v1/submissions/{graph.PendingSubmissionId}";
        var conflict = await app.PostAsync(path + ":assignStudent", new
        {
            studentId = graph.StudentId, sourceRevision = 1, reasonCode = "teacher_confirmed_handwriting",
        });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(app, path, 1, "scanOperator")).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await DeleteAsync(app, path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await DeleteAsync(app, path, 99)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(app, path, 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await DeleteAsync(app, path, 1)).StatusCode);
        await app.WithDatabaseAsync(async db =>
        {
            Assert.True(await db.Submissions.AnyAsync(s => s.Id == graph.ExistingSubmissionId));
            Assert.Equal("available", (await db.FileObjects.SingleAsync()).State);
            Assert.Empty(await db.VisualDuplicates.ToListAsync());
            Assert.Single(await db.VisualDuplicates.IgnoreQueryFilters().ToListAsync());
            Assert.Equal("cancelled", (await db.BackgroundJobs.SingleAsync(j => j.Id == staged.AdjudicationJobId)).State);
            Assert.Single(await db.AuditEvents.Where(e => e.EventType == "submission.deleted").ToArrayAsync());
            var removed = await db.Submissions.IgnoreQueryFilters().SingleAsync(s => s.Id == graph.PendingSubmissionId);
            Assert.False(removed.CanonicalForSession);
            Assert.Equal(SubmissionEntity.TeacherDeletionReason, removed.VoidReason);
        });
    }

    [Fact]
    public async Task DeleteStudentCancelsOnlyTheirWorkAndReleasesTheirStudentNumber()
    {
        await using var app = await DuplicateTestApplication.CreateAsync();
        var graph = await app.SeedAsync();
        var path = $"/api/v1/students/{graph.StudentId}";
        var now = DateTimeOffset.UtcNow;
        await app.WithDatabaseAsync(async db =>
        {
            var submission = await db.Submissions.SingleAsync(s => s.Id == graph.ExistingSubmissionId);
            submission.State = "finalized";
            submission.FinalizedAt = now;
            db.SessionRosterMembers.Add(new SessionRosterMemberEntity { TestSessionId = submission.TestSessionId, StudentId = graph.StudentId });
            var import = new PassFailImportEntity { Id = UlidId.New(now), SourceSha256 = new string('a', 64), SourceFileName = "test.xlsx", SourceLastWriteAt = now };
            db.PassFailImports.Add(import);
            db.GuardianDeliveries.Add(new GuardianDeliveryEntity
            {
                Id = UlidId.New(now), StudentId = graph.StudentId, Kind = "pass_fail_table", SourceKey = "test",
                PassFailImportId = import.Id, FileReferenceId = (await db.FileReferences.FirstAsync()).Id,
                State = "sending", NotBeforeAt = now, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await DeleteAsync(app, path, 1)).StatusCode);
        await app.WithDatabaseAsync(async db =>
        {
            Assert.True(await db.Students.AnyAsync(s => s.Id == graph.StudentId));
            Assert.True(await db.Submissions.AnyAsync(s => s.Id == graph.ExistingSubmissionId));
            (await db.GuardianDeliveries.SingleAsync()).State = "ready";
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(app, path, 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetAsync(path)).StatusCode);
        await app.WithDatabaseAsync(async db =>
        {
            Assert.False(await db.Submissions.AnyAsync(s => s.Id == graph.ExistingSubmissionId));
            Assert.True(await db.Submissions.AnyAsync(s => s.Id == graph.PendingSubmissionId));
            Assert.Empty(await db.SessionRosterMembers.ToArrayAsync());
            Assert.Equal("canceled", (await db.GuardianDeliveries.SingleAsync()).State);
            db.Students.Add(new StudentEntity { Id = UlidId.New(now), StudentNumber = "S-001", StudentNumberNormalized = "S-001",
                FamilyName = "新規", GivenName = "太郎", DisplayName = "新規 太郎", FamilyNameNormalized = "新規", GivenNameNormalized = "太郎" });
            await db.SaveChangesAsync();
        });
    }

    private static async Task<HttpResponseMessage> DeleteAsync(DuplicateTestApplication app, string path, int? revision, string role = "teacher")
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Add(TestAuthenticationHandler.RoleHeader, role);
        if (revision.HasValue) request.Headers.TryAddWithoutValidation("If-Match", $"\"rev-{revision}\"");
        return await app.Client.SendAsync(request);
    }
}
