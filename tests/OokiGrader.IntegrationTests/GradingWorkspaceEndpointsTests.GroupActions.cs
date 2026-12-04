using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Ai.Gemini;
using OokiGrader.Application.Identifiers;
using OokiGrader.Host.Api;
using OokiGrader.Host.Jobs;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.IntegrationTests;

public sealed partial class GradingWorkspaceEndpointsTests
{
    [Fact]
    public async Task GroupFinalizationPublishesOnlyTheConfirmedSnapshotAndNeverDuplicatesItsEvents()
    {
        await using var app = await WorkspaceTestApplication.CreateAsync();
        var first = await app.SeedStepAsync("S-001");
        var second = await app.SeedStepAsync("S-002");
        var alreadyReady = await app.SeedStepAsync("S-003");
        var regrading = await app.SeedStepAsync("S-004");
        var reassigned = await app.SeedStepAsync("S-005");
        var changedRun = await app.SeedStepAsync("S-006");
        var otherStudent = await app.SeedStepAsync("S-007");
        var unassigned = await app.SeedStepAsync("S-008");
        SeededWorkspaceGraph[] group = [first, second, alreadyReady, regrading, reassigned, changedRun, otherStudent, unassigned];
        string templateId = "", studentId = "", otherStudentId = "";
        await app.WithDatabaseAsync(async db =>
        {
            var papers = await db.Submissions.Include(s => s.TestSession.TemplateVersion).ToDictionaryAsync(s => s.Id);
            templateId = papers[first.SubmissionId].TestSession.TemplateVersion.TestTemplateId;
            studentId = papers[first.SubmissionId].AssignedStudentId!;
            otherStudentId = papers[otherStudent.SubmissionId].AssignedStudentId!;
            for (int i = 0; i < group.Length; i++)
            {
                var paper = papers[group[i].SubmissionId];
                paper.TestSession.TemplateVersion.TestTemplateId = templateId;
                paper.TestSession.TemplateVersion.VersionNumber = i + 1;
                if (group[i] != otherStudent) paper.AssignedStudentId = studentId;
            }
            var unnamed = papers[unassigned.SubmissionId];
            unnamed.AssignedStudentId = null;
            unnamed.State = "needs_name_review";
            await db.SaveChangesAsync();
        });

        const string actions = "/api/v1/review/group-actions";
        Task<JsonElement> Preview(string action) =>
            app.PostJsonAsync(actions + "/preview", new { groupBy = "template", groupId = templateId, studentId, action });
        Task<JsonElement> Execute(JsonElement preview, string? key = null) =>
            app.PostJsonAsync(actions, new { token = preview.GetProperty("token").GetString() }, key);
        async Task ExpectPublished(SeededWorkspaceGraph paper, bool published)
        {
            using var response = await app.GetAsync($"/api/v1/results/{paper.SubmissionId}");
            Assert.Equal(published ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
        }

        var workspace = await app.ReadWorkspaceAsync(alreadyReady.SubmissionId);
        await app.PostJsonAsync($"/api/v1/submissions/{alreadyReady.SubmissionId}/results:confirm-unresolved", ConfirmationBody(workspace.Body));
        Assert.Equal(1, (await Preview("finalize")).GetProperty("eligible").GetInt32());
        var confirm = await Preview("confirm");
        Assert.Equal(6, confirm.GetProperty("matched").GetInt32());
        Assert.Equal(5, confirm.GetProperty("eligible").GetInt32());
        var confirmed = await Execute(confirm);
        Assert.Equal(5, confirmed.GetProperty("completed").GetInt32());
        var followUp = confirmed.GetProperty("followUpFinalize");
        Assert.Equal(5, followUp.GetProperty("eligible").GetInt32());
        foreach (var paper in group) await ExpectPublished(paper, false);

        await app.WithDatabaseAsync(async db =>
        {
            var queued = await db.Submissions.FindAsync(regrading.SubmissionId);
            queued!.PendingRegradeId = UlidId.New();
            var moved = await db.Submissions.FindAsync(reassigned.SubmissionId);
            moved!.AssignedStudentId = otherStudentId;
            var run = await db.GradingRuns.FindAsync(changedRun.GradingRunId);
            run!.ResultSourceRevision++;
            await db.SaveChangesAsync();
        });
        var key = Guid.NewGuid().ToString();
        var published = await Execute(followUp, key);
        Assert.Equal(2, published.GetProperty("completed").GetInt32());
        Assert.Equal(3, published.GetProperty("skipped").EnumerateArray().Sum(row => row.GetProperty("count").GetInt32()));
        Assert.Equal(2, (await Execute(followUp, key)).GetProperty("completed").GetInt32());
        Assert.Equal(0, (await Execute(followUp)).GetProperty("completed").GetInt32());
        foreach (var paper in group) await ExpectPublished(paper, paper == first || paper == second);
        await app.WithDatabaseAsync(async db =>
        {
            var publicationEvents = await db.OutboxEvents.Where(e => e.EventType == "result.finalized")
                .Select(e => e.AggregateId).ToListAsync();
            Assert.Equal(new[] { first.SubmissionId, second.SubmissionId }.Order(), publicationEvents.Order());
        });

        var ready = await Preview("finalize");
        Assert.Equal(2, ready.GetProperty("eligible").GetInt32());
        Assert.Equal(2, (await Execute(ready)).GetProperty("completed").GetInt32());
        foreach (var paper in group) await ExpectPublished(paper,
            paper == first || paper == second || paper == alreadyReady || paper == changedRun);
    }

    [Fact]
    public async Task TeacherCanFinalizeGroupConfirmedPaperThenCorrectAndRefinalizeIt()
    {
        await using var app = await WorkspaceTestApplication.CreateAsync();
        var paper = await app.SeedStepAsync();
        var groups = await ReadQueue(app, "groups?groupBy=template");
        var templateId = groups.GetProperty("items").EnumerateArray().Single().GetProperty("groupId").GetString();
        var other = await app.SeedStepAsync("S-002");
        var otherBefore = await app.ReadWorkspaceAsync(other.SubmissionId);
        var submissionPath = $"/api/v1/submissions/{paper.SubmissionId}";
        var resultPath = $"/api/v1/results/{paper.SubmissionId}";
        const string groupPath = "/api/v1/review/group-actions";

        Task<JsonElement> Post(string path, object body) => app.PostJsonAsync(path, body);

        async Task<JsonElement> FinalizeAndRead()
        {
            var (workspace, _) = await app.ReadWorkspaceAsync(paper.SubmissionId);
            var submission = workspace.GetProperty("submission");
            Assert.Equal("ready_to_finalize", submission.GetProperty("state").GetString());
            await Post(submissionPath + ":finalize", new { sourceRevision = submission.GetProperty("revision").GetInt64() });
            using var result = await app.GetAsync(resultPath);
            result.EnsureSuccessStatusCode();
            return await result.Content.ReadFromJsonAsync<JsonElement>();
        }

        var preview = await Post(groupPath + "/preview", new { groupBy = "template", groupId = templateId, action = "confirm" });
        Assert.Equal(1, preview.GetProperty("eligible").GetInt32());
        Assert.Equal(2, preview.GetProperty("questionCount").GetInt32());
        var confirmed = await Post(groupPath, new { token = preview.GetProperty("token").GetString() });
        Assert.Equal(1, confirmed.GetProperty("completed").GetInt32());
        using var beforeFinalize = await app.GetAsync(resultPath);
        Assert.Equal(HttpStatusCode.NotFound, beforeFinalize.StatusCode);

        var first = await FinalizeAndRead();
        Assert.Equal(1_000L, first.GetProperty("earnedPointsMilli").GetInt64());
        Assert.Equal(2_000L, first.GetProperty("possiblePointsMilli").GetInt64());
        var originalAnswer = first.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("id").GetString() == paper.SecondResultId);
        Assert.Equal(0L, originalAnswer.GetProperty("awardedPointsMilli").GetInt64());
        Assert.Equal("incorrect", originalAnswer.GetProperty("outcome").GetString());
        Assert.True(originalAnswer.GetProperty("kanjiRequired").GetBoolean());
        await Post(submissionPath + ":reopen", new { sourceRevision = first.GetProperty("submissionRevision").GetInt64() });
        using var whileEditing = await app.GetAsync(resultPath);
        Assert.Equal(HttpStatusCode.NotFound, whileEditing.StatusCode);

        var reopened = await app.ReadWorkspaceAsync(paper.SubmissionId);
        Assert.Equal(2, reopened.Body.GetProperty("unresolvedSnapshot").GetArrayLength());
        var question = reopened.Body.GetProperty("results").EnumerateArray()
            .Single(q => q.GetProperty("resultId").GetString() == paper.SecondResultId);
        await Post($"{submissionPath}/results/{paper.SecondResultId}:override", new
        {
            sourceResultRevision = question.GetProperty("sourceResultRevision").GetInt32(),
            awardedPointsMilli = 1_000, outcome = "correct", transcriptionCorrection = "大阪",
        });
        var edited = await app.ReadWorkspaceAsync(paper.SubmissionId);
        Assert.Equal(1, edited.Body.GetProperty("unresolvedSnapshot").GetArrayLength());
        await Post(submissionPath + "/results:confirm-unresolved", ConfirmationBody(edited.Body));
        var final = await FinalizeAndRead();
        Assert.Equal(2_000L, final.GetProperty("earnedPointsMilli").GetInt64());
        Assert.Equal(2_000L, final.GetProperty("possiblePointsMilli").GetInt64());
        var corrected = final.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("id").GetString() == paper.SecondResultId);
        Assert.Equal(1_000L, corrected.GetProperty("awardedPointsMilli").GetInt64());
        Assert.Equal("correct", corrected.GetProperty("outcome").GetString());
        Assert.Equal("大阪", corrected.GetProperty("transcription").GetString());
        await app.WithDatabaseAsync(async db =>
        {
            Assert.True(await db.AuditEvents.AnyAsync(row => row.EventType == "submission.reopened"
                && row.ObjectId == paper.SubmissionId && row.ReasonCode == "teacher_correction"));
            Assert.True(await db.AuditEvents.AnyAsync(row => row.EventType == "result.overridden"
                && row.ObjectId == paper.SecondResultId && row.ReasonCode == "teacher_correction"));
        });
        Assert.True(final.GetProperty("submissionRevision").GetInt64() > first.GetProperty("submissionRevision").GetInt64());

        using var otherResult = await app.GetAsync($"/api/v1/results/{other.SubmissionId}");
        Assert.Equal(HttpStatusCode.NotFound, otherResult.StatusCode);
        var otherAfter = await app.ReadWorkspaceAsync(other.SubmissionId);
        Assert.Equal(otherBefore.ETag, otherAfter.ETag);
        Assert.Equal(2, otherAfter.Body.GetProperty("unresolvedSnapshot").GetArrayLength());
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("regrade")]
    public async Task GroupActionRequiresFreshTeacherSnapshotAndCannotRepeatWork(string action)
    {
        await using var app = await WorkspaceTestApplication.CreateAsync(routerGrading: true);
        var paper = await app.SeedStepAsync();
        string template = "", student = "";
        await app.WithDatabaseAsync(async db =>
        {
            template = (await db.TestTemplates.SingleAsync()).Id;
            student = (await db.Students.SingleAsync()).Id;
            var router = new AiConnectionEntity
            {
                Id = UlidId.New(), Provider = AiProviders.OpenRouter,
                ModelId = "sample/multimodal", EndpointProfile = AiProviderCatalog.OpenRouterEndpointProfile,
                State = "active", LastCapabilityProbeState = "passed", SecretReference = "fixture",
                KeyFingerprint = "fixture", CreatedByStaffUserId = TestAuthenticationHandler.StaffId,
            };
            db.AiConnections.Add(router);
            await db.SaveChangesAsync();
            await AiAdminEndpoints.EnsureCurrentProfilesAsync(db, new ApprovedPromptBundleCatalog(), TimeProvider.System,
                new AiProviderFeaturePolicy(false, true));
        });
        const string endpoint = "/api/v1/review/group-actions";
        async Task<HttpResponseMessage> Post(string route, object body, string role = "teacher", string? operation = null)
        {
            using var request = WorkspaceTestApplication.Request(HttpMethod.Post, route, role);
            request.Headers.Add("Idempotency-Key", operation ?? Guid.NewGuid().ToString());
            request.Content = JsonContent.Create(body);
            return await app.Client.SendAsync(request);
        }
        async Task<JsonElement> Preview(string studentId)
        {
            var response = await Post(endpoint + "/preview", new { groupBy = "template", groupId = template, studentId, action });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        Assert.Equal(0, (await Preview(UlidId.New())).GetProperty("eligible").GetInt32());
        var first = await Preview(student);
        Assert.Equal(1, first.GetProperty("eligible").GetInt32());
        var token = first.GetProperty("token").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(endpoint, new { token }, role: "scanOperator")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(endpoint, new { token = "invalid" })).StatusCode);
        await app.WithDatabaseAsync(async db =>
        {
            var run = await db.GradingRuns.SingleAsync();
            run.ResultSourceRevision++;
            await db.SaveChangesAsync();
        });
        var outdated = await Post(endpoint, new { token });
        outdated.EnsureSuccessStatusCode();
        Assert.Equal(0, (await outdated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("completed").GetInt32());

        var current = await Preview(student);
        token = current.GetProperty("token").GetString();
        var operation = Guid.NewGuid().ToString();
        var executed = await Post(endpoint, new { token }, operation: operation);
        executed.EnsureSuccessStatusCode();
        var result = await executed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(result.GetProperty("completed").GetInt32() == 1, result.ToString());
        var replay = await Post(endpoint, new { token }, operation: operation);
        replay.EnsureSuccessStatusCode();
        Assert.Equal("true", replay.Headers.GetValues("Idempotency-Replayed").Single());
        var stale = await Post(endpoint, new { token });
        stale.EnsureSuccessStatusCode();
        Assert.Equal(0, (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("completed").GetInt32());
        await app.WithDatabaseAsync(async db =>
        {
            var submission = await db.Submissions.SingleAsync(s => s.Id == paper.SubmissionId);
            if (action == "confirm")
            {
                Assert.All(await db.QuestionResults.ToListAsync(), q => Assert.Equal("resolved", q.ReviewStatus));
            }
            else
            {
                Assert.NotNull(submission.PendingRegradeId);
                Assert.Equal(paper.GradingRunId, submission.CurrentGradingRunId);
                Assert.Single(await db.BackgroundJobs.Where(j => j.Type == AiInitialGradingJobWorker.JobType).ToListAsync());
            }
        });
    }
}
