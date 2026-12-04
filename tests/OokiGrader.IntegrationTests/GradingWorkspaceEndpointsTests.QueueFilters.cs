using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Identifiers;
using OokiGrader.Host.Jobs;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.IntegrationTests;

public sealed partial class GradingWorkspaceEndpointsTests
{
    private static async Task<JsonElement> ReadQueue(WorkspaceTestApplication app, string path)
    {
        using var response = await app.GetAsync("/api/v1/review/" + path);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string[] QueueIds(JsonElement body) =>
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public async Task GradingQuestionGroupsMatchTheirFilteredDetailsAndCounts()
    {
        await using var app = await WorkspaceTestApplication.CreateAsync();
        var graph = await app.SeedStepAsync();
        string first = "", second = "", other = "", templateId = "", firstStudent = "", secondStudent = "";
        await app.WithDatabaseAsync(async db =>
        {
            var paper = await db.Submissions.SingleAsync();
            var sourceStudent = await db.Students.SingleAsync();
            var sourceSession = await db.TestSessions.SingleAsync();
            var sourceVersion = await db.TemplateVersions.SingleAsync();
            var sourceTemplate = await db.TestTemplates.SingleAsync();
            var questions = await db.Questions.OrderBy(q => q.OrderIndex).ToArrayAsync();
            var sourceRun = await db.GradingRuns.SingleAsync();
            var result = await db.QuestionResults.SingleAsync(r => r.Id == graph.FirstResultId);
            first = questions[0].Id; second = questions[1].Id;
            templateId = sourceTemplate.Id; firstStudent = sourceStudent.Id;
            sourceTemplate.Title = "B 地理";
            sourceSession.TitleOverride = "校内地理";
            var student = (StudentEntity)db.Entry(sourceStudent).CurrentValues.ToObject();
            student.Id = secondStudent = UlidId.New();
            student.StudentNumber = student.StudentNumberNormalized = "S-002";
            student.DisplayName = "山口 次郎";
            db.Students.Add(student);
            var book = (TestTemplateEntity)db.Entry(sourceTemplate).CurrentValues.ToObject();
            book.Id = UlidId.New(); book.Title = "A 歴史"; book.ActiveVersionId = null;
            db.TestTemplates.Add(book);
            var version = (TemplateVersionEntity)db.Entry(sourceVersion).CurrentValues.ToObject();
            version.Id = UlidId.New(); version.TestTemplateId = book.Id;
            db.TemplateVersions.Add(version);
            var question = (QuestionEntity)db.Entry(questions[0]).CurrentValues.ToObject();
            question.Id = other = UlidId.New();
            question.TemplateVersionId = version.Id;
            question.OrderIndex = 3;
            db.Questions.Add(question);
            var session = (TestSessionEntity)db.Entry(sourceSession).CurrentValues.ToObject();
            session.Id = UlidId.New(); session.TemplateVersionId = version.Id;
            session.TitleOverride = session.TemplateTitleSnapshot = book.Title;
            db.TestSessions.Add(session);
            // The second student also attempted the identically numbered question in another test.
            foreach (var (test, templateVersion, q) in new[]
            {
                (sourceSession.Id, sourceVersion.Id, first), (session.Id, version.Id, other),
            })
            {
                var copy = (SubmissionEntity)db.Entry(paper).CurrentValues.ToObject();
                copy.Id = UlidId.New(); copy.TestSessionId = test; copy.AssignedStudentId = student.Id;
                copy.CurrentGradingRunId = null;
                db.Submissions.Add(copy);
                var run = (GradingRunEntity)db.Entry(sourceRun).CurrentValues.ToObject();
                run.Id = UlidId.New(); run.SubmissionId = copy.Id; run.TemplateVersionId = templateVersion;
                db.GradingRuns.Add(run);
                var answer = (QuestionResultEntity)db.Entry(result).CurrentValues.ToObject();
                answer.Id = UlidId.New(); answer.GradingRunId = run.Id; answer.QuestionId = q; answer.CurrentRevisionId = null;
                db.QuestionResults.Add(answer);
                await db.SaveChangesAsync();
                copy.CurrentGradingRunId = run.Id;
                await db.SaveChangesAsync();
            }
        });

        async Task<JsonElement> Groups(string filters) => await ReadQueue(app, "grading/groups?mode=question" + filters);
        var groups = await Groups("");
        Assert.Equal(3, QueueIds(groups).Distinct().Count());
        Assert.Equal(QueueIds(await Groups("&sort=question")), QueueIds(groups));
        Assert.Equal([other, first, second], QueueIds(await Groups("&sort=test")));
        Assert.Equal([first, second], QueueIds(await Groups($"&sort=question&templateId={templateId}")));
        Assert.Equal([second, first], QueueIds(await Groups($"&sort=-question&templateId={templateId}")));
        Assert.Equal(first, QueueIds(await Groups("&sort=-count"))[0]);
        Assert.Equal([first, second], QueueIds(await Groups($"&studentId={firstStudent}&sort=question")));
        Assert.Equal([first], QueueIds(await Groups($"&studentId={secondStudent}&templateId={templateId}")));

        foreach (var (search, ids) in new (string, string[])[]
        {
            ("問1", [first, other]), ("校内地理", [first, second]),
            ("山口", [first, other]), ("S-001", [first, second]), ("該当なし", []),
        })
        {
            var encoded = Uri.EscapeDataString(search);
            var filtered = await Groups("&q=" + encoded);
            Assert.Equal(ids.Order(), QueueIds(filtered).Order());
            foreach (var group in filtered.GetProperty("items").EnumerateArray())
            {
                var id = group.GetProperty("id").GetString();
                var detail = await ReadQueue(app, $"grading?q={encoded}&questionId={id}");
                Assert.Equal(group.GetProperty("count").GetInt32(), detail.GetProperty("totalApproximate").GetInt32());
            }
        }
    }

    [Fact]
    public async Task NameReviewSearchAndSortUseAllPagesAndBindTheCursorToItsFilters()
    {
        await using var app = await WorkspaceTestApplication.CreateAsync();
        await app.SeedStepAsync();
        var ids = Enumerable.Range(0, 3).Select(_ => UlidId.New()).Order().ToArray();
        string templateId = "";
        await app.WithDatabaseAsync(async db =>
        {
            var source = await db.Submissions.SingleAsync();
            var test = await db.TestSessions.SingleAsync();
            test.TitleOverride = "B 理科";
            var secondTest = (TestSessionEntity)db.Entry(test).CurrentValues.ToObject();
            secondTest.Id = UlidId.New(); secondTest.TitleOverride = "A 算数"; db.TestSessions.Add(secondTest);
            templateId = await db.TestTemplates.Select(t => t.Id).SingleAsync();
            string?[] names = ["新井", null, "山下"];
            for (var i = 0; i < ids.Length; i++)
            {
                var copy = (SubmissionEntity)db.Entry(source).CurrentValues.ToObject();
                copy.Id = ids[i]; copy.State = "needs_name_review"; copy.AssignedStudentId = null;
                copy.AssignmentMethod = "none"; copy.CurrentGradingRunId = null; copy.CanonicalForSession = false;
                copy.OriginalFileName = $"未確認-{i}.pdf";
                copy.TestSessionId = i == 1 ? secondTest.Id : test.Id;
                copy.UploadCompletedAt = i == 0 ? null : source.UploadCompletedAt;
                copy.AssignmentEvidenceJson = JsonSerializer.Serialize(new NameAssignmentEvidence
                {
                    PipelineVersion = AiNameTranscriptionJobWorker.PipelineVersion,
                    Transcription = new NameTranscriptionEvidence { VisibleName = names[i], VisibleStudentNumber = $"N-00{i}" },
                });
                db.Submissions.Add(copy);
            }
            await db.SaveChangesAsync();
        });
        async Task<JsonElement> Names(string query) => await ReadQueue(app, "name?" + query);
        Assert.Equal(ids, QueueIds(await Names("")));
        Assert.Equal(ids, QueueIds(await Names("sort=oldest")));
        Assert.Equal([ids[1], ids[2], ids[0]], QueueIds(await Names("sort=newest")));
        Assert.Equal([ids[1], ids[0], ids[2]], QueueIds(await Names("sort=test")));
        Assert.Equal([ids[1], ids[2], ids[0]], QueueIds(await Names("sort=name")));
        Assert.Equal(ids, QueueIds(await Names($"templateId={templateId}")));
        Assert.Empty(QueueIds(await Names($"templateId={UlidId.New()}")));
        foreach (var (search, index) in new[] { ("未確認-2", 2), ("算数", 1), ("N-001", 1), ("新井", 0) })
            Assert.Equal([ids[index]], QueueIds(await Names("q=" + Uri.EscapeDataString(search))));

        var prefix = $"templateId={templateId}&q={Uri.EscapeDataString("未確認")}&sort=newest&pageSize=1";
        var head = await Names(prefix);
        var cursor = Uri.EscapeDataString(head.GetProperty("nextCursor").GetString()!);
        var middle = await Names(prefix + "&cursor=" + cursor);
        var tail = await Names(prefix + "&cursor=" + Uri.EscapeDataString(middle.GetProperty("nextCursor").GetString()!));
        Assert.Equal([ids[1], ids[2], ids[0]], QueueIds(head).Concat(QueueIds(middle)).Concat(QueueIds(tail)));
        Assert.Equal(JsonValueKind.Null, tail.GetProperty("nextCursor").ValueKind);
        foreach (var otherFilters in new[] { prefix.Replace("newest", "test"), prefix.Replace(templateId, UlidId.New()),
                     prefix.Replace(Uri.EscapeDataString("未確認"), Uri.EscapeDataString("算数")) })
        {
            using var response = await app.GetAsync($"/api/v1/review/name?{otherFilters}&cursor={cursor}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }
}
