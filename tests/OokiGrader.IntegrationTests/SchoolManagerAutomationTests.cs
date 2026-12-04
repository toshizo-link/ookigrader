using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OokiGrader.Application.Abstractions;
using OokiGrader.Application.Identifiers;
using OokiGrader.Host.Jobs;
using OokiGrader.Host.SchoolManager;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;
using OokiGrader.Infrastructure.Security;
using OokiGrader.Infrastructure.Storage;
using OokiGrader.Reports.Pdf;
using OokiGrader.SchoolManager.Delivery;
using OokiGrader.SchoolManager.PassFail;
using PdfSharp.Pdf;

namespace OokiGrader.IntegrationTests;

public sealed partial class SchoolManagerAutomationTests
{
    [Fact]
    public async Task NewlyAssignedSeriesRefreshesReadyPdfBeforeTheSingleGuardianSend()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: false);
        await fixture.SeedFinalizedResultAsync();
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        await using var db = await fixture.CreateDbContextAsync();
        var first = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("ready", first.State);
        var template = await db.TestTemplates.SingleAsync();
        template.TestSeriesName = "5年社会予習シリーズ";
        template.SeriesRound = 3;
        await db.SaveChangesAsync();
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        var rebound = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("pending", rebound.State);
        Assert.NotEqual(first.ExportRecordId, rebound.ExportRecordId);
        Assert.Empty(fixture.Client.Requests);
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.Single(fixture.Client.Requests);
    }

    [Fact]
    public async Task FinalizedResultQueuesOneCombinedPdfAndOneDelivery()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: true);
        var submissionId = await fixture.SeedFinalizedResultAsync();

        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        var export = await db.ExportRecords.AsNoTracking().SingleAsync();
        var delivery = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal(submissionId, export.SubmissionId);
        Assert.Equal("queued", export.State);
        Assert.Equal("result_pdf", delivery.Kind);
        Assert.Equal("pending", delivery.State);
        Assert.Equal(export.Id, delivery.ExportRecordId);
        Assert.Single(await db.BackgroundJobs
            .Where(item => item.Type == "result_pdf.render")
            .ToArrayAsync());
    }

    [Fact]
    public async Task PlannerQueuesTheNextResultAfterFiftyEarlierDeliveries()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: true);
        var submissionIds = await fixture.SeedFinalizedResultsAsync(51);

        for (var index = 0; index < 50; index++)
        {
            Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        }

        await using var db = await fixture.CreateDbContextAsync();
        var lastId = submissionIds[^1];
        Assert.False(await db.GuardianDeliveries.AnyAsync(item => item.SubmissionId == lastId));
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());
        var queuedIds = await db.GuardianDeliveries.Select(item => item.SubmissionId).ToListAsync();
        Assert.Equal(submissionIds.Order(), queuedIds.Order());
        Assert.Equal(51, await db.ExportRecords.CountAsync());
        Assert.Equal(51, await db.BackgroundJobs.CountAsync(item => item.Type == "result_pdf.render"));
    }

    [Theory]
    [InlineData("sent")]
    [InlineData("sending")]
    [InlineData("unknown")]
    public async Task RegradeNeverAutomaticallySendsAnotherCopyToAPreviousRecipient(string deliveryState)
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: true);
        var submissionId = await fixture.SeedFinalizedResultAsync();
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        await using var db = await fixture.CreateDbContextAsync();
        var delivery = await db.GuardianDeliveries.SingleAsync(x => x.SubmissionId == submissionId);
        var run = await db.GradingRuns.SingleAsync(x => x.SubmissionId == submissionId);
        delivery.State = deliveryState == "unknown" ? "failed" : deliveryState;
        if (deliveryState == "sent")
        {
            delivery.SentAt = fixture.Now;
            delivery.SchoolManagerThreadId = "test-thread";
        }
        if (deliveryState == "unknown") delivery.LastErrorCode = "message_send_outcome_unknown";
        run.Reason = "teacher_regrade";
        run.ResultSourceRevision++;
        await db.SaveChangesAsync();
        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.Equal(1, await db.GuardianDeliveries.CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefinalizedResultWithCorrectedSourceQueuesOneNewDelivery(bool pollWhileOpen)
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: true);
        var submissionId = await fixture.SeedFinalizedResultAsync();
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        var submission = await db.Submissions.SingleAsync();
        var run = await db.GradingRuns.SingleAsync();
        submission.FinalizedAt = run.FinalizedAt = null;
        submission.State = run.State = "needs_grade_review";
        await db.SaveChangesAsync();
        if (pollWhileOpen)
        {
            Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
            Assert.False(await fixture.ResultPlanner.ProcessNextAsync());
        }

        run.ResultSourceRevision++;
        submission.FinalizedAt = run.FinalizedAt = fixture.Now;
        submission.State = run.State = "finalized";
        await db.SaveChangesAsync();
        if (!pollWhileOpen)
        {
            Assert.True(await fixture.ResultPlanner.ProcessNextAsync()); // Cancel the stale source.
        }

        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());
        var deliveries = await db.GuardianDeliveries.OrderBy(item => item.SourceKey).ToArrayAsync();
        Assert.Collection(deliveries,
            old =>
            {
                Assert.Equal($"{submissionId}:{run.Id}:1", old.SourceKey);
                Assert.Equal("canceled", old.State);
            },
            current =>
            {
                Assert.Equal($"{submissionId}:{run.Id}:2", current.SourceKey);
                Assert.Equal("pending", current.State);
            });
    }

    [Fact]
    public async Task ReassignedReadyResultIsCanceledAtClaimAndOnlyNewStudentReceivesPdf()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: false);
        var submissionId = await fixture.SeedFinalizedResultAsync();
        await fixture.SeedStudentAsync("new-student", "10000002", "小6", "A");
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync()); // Verified PDF becomes ready.

        await using var db = await fixture.CreateDbContextAsync();
        var submission = await db.Submissions.SingleAsync(item => item.Id == submissionId);
        var originalStudentId = submission.AssignedStudentId;
        submission.AssignedStudentId = "new-student";
        await db.SaveChangesAsync();

        // A teacher changed the assignment after the last planner pass.
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.Empty(fixture.Client.Requests);
        var obsolete = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal(originalStudentId, obsolete.StudentId);
        Assert.Equal("canceled", obsolete.State);
        Assert.Equal(0, obsolete.AttemptCount);

        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());
        var sent = await db.GuardianDeliveries.AsNoTracking().SingleAsync(item => item.State == "sent");
        Assert.Equal("new-student", sent.StudentId);
        Assert.NotEqual(obsolete.ExportRecordId, sent.ExportRecordId);
        Assert.Equal("10000002", Assert.Single(fixture.Client.Requests).StudentNumber);
    }

    [Theory]
    [InlineData("sent", null)]
    [InlineData("sending", null)]
    [InlineData("failed", "message_send_outcome_unknown")]
    public async Task RevisedResultPreservesEarlierSendOutcome(string state, string? errorCode)
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: false);
        await fixture.SeedFinalizedResultAsync();
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        await using var db = await fixture.CreateDbContextAsync();
        var earlier = await db.GuardianDeliveries.SingleAsync();
        earlier.State = state;
        earlier.LastErrorCode = errorCode;
        earlier.LastAttemptAt = fixture.Now;
        earlier.AttemptCount = 1;
        if (state == "sent")
        {
            earlier.SentAt = fixture.Now;
            earlier.SentLocalDate = GuardianDeliverySchedule.TokyoDate(fixture.Now);
            earlier.SchoolManagerThreadId = "confirmed-thread";
        }

        var run = await db.GradingRuns.SingleAsync();
        run.ResultSourceRevision++;
        await db.SaveChangesAsync();

        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());
        await db.Entry(earlier).ReloadAsync();
        Assert.Equal(state, earlier.State);
        Assert.Equal(errorCode, earlier.LastErrorCode);
        Assert.Equal(2, await db.GuardianDeliveries.CountAsync());
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("ready")]
    public async Task LayoutUpgradeReplacesUnsentAttachmentBeforeDelivery(string state)
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: false);
        await fixture.SeedFinalizedResultAsync();
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        await using var db = await fixture.CreateDbContextAsync();
        var original = await db.GuardianDeliveries.Include(item => item.ExportRecord).SingleAsync();
        var previousExport = original.ExportRecord!;
        previousExport.RendererVersion = "pdfsharp-6.2.4-layout-4";
        original.State = state;
        original.LastDryRunAt = fixture.Now;
        await db.SaveChangesAsync();

        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        var refreshed = await db.GuardianDeliveries.AsNoTracking().Include(item => item.ExportRecord).SingleAsync();
        Assert.Equal(original.Id, refreshed.Id);
        Assert.NotEqual(previousExport.Id, refreshed.ExportRecordId);
        Assert.Null(refreshed.LastDryRunAt);
        Assert.Equal("pending", refreshed.State);
        Assert.Equal(ResultPdfRenderer.CurrentRendererVersion, refreshed.ExportRecord!.RendererVersion);
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.False(await fixture.Worker.ProcessCycleAsync());
        Assert.Single(fixture.Client.Requests);
    }

    [Fact]
    public async Task FinalizedResultWithoutOriginalPdfIsNotQueued()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: true);
        await fixture.SeedFinalizedResultAsync(includeOriginalPdf: false);

        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        Assert.Empty(await db.ExportRecords.AsNoTracking().ToArrayAsync());
        Assert.Empty(await db.GuardianDeliveries.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task ImportCreatesOnePrivacySafeDeliveryPerMatchedStudent()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedStudentAsync("student-b", "10000002", "小6", "B");
        await fixture.SeedStudentAsync(
            "student-unmatched",
            "99999999",
            "小6",
            "A");
        await fixture.ConfigureAsync(dryRun: true);
        var workbookPath = Path.Combine(fixture.InputRoot, "合否表.xlsx");
        CreateWorkbook(
            workbookPath,
            [
                ["小６ 社会暗記テスト合格表"],
                [],
                ["四谷大塚ＩＤ", "氏名", "クラス", "第1回"],
                ["10000001", "山田太郎", "A", "○"],
                ["10000002", "佐藤花子", "B", "●"],
            ]);
        File.SetLastWriteTimeUtc(workbookPath, fixture.Now.AddMinutes(-1).UtcDateTime);

        Assert.True(await fixture.Importer.ProcessNextAsync());
        Assert.False(await fixture.Importer.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        var imported = await db.PassFailImports.AsNoTracking().SingleAsync();
        var deliveries = await db.GuardianDeliveries
            .AsNoTracking()
            .OrderBy(item => item.StudentId)
            .ToArrayAsync();
        Assert.Equal("processed", imported.State);
        Assert.Equal(2, imported.DeliveryCount);
        Assert.Equal(2, deliveries.Length);
        Assert.All(deliveries, delivery =>
        {
            Assert.Equal("pass_fail_table", delivery.Kind);
            Assert.Equal("ready", delivery.State);
            Assert.NotNull(delivery.FileReferenceId);
        });
        Assert.DoesNotContain(deliveries, delivery =>
            delivery.StudentId == "student-unmatched");
        Assert.Equal(2, await db.FileReferences.CountAsync());
    }

    [Fact]
    public async Task InvalidWorkbookIsRecordedAndDoesNotBlockNextWorkbook()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.ConfigureAsync(dryRun: true);
        var invalidPath = Path.Combine(fixture.InputRoot, "01-invalid.xlsx");
        await File.WriteAllBytesAsync(
            invalidPath,
            [0x50, 0x4b, 0x03, 0x04, 0x00, 0x00, 0x00]);
        File.SetLastWriteTimeUtc(invalidPath, fixture.Now.AddSeconds(-50).UtcDateTime);
        var validPath = Path.Combine(fixture.InputRoot, "02-valid.xlsx");
        CreateWorkbook(
            validPath,
            [
                ["小６ 合否表"],
                ["四谷大塚ID", "氏名", "クラス", "第1回"],
                ["10000001", "山田太郎", "A", "○"],
            ]);
        File.SetLastWriteTimeUtc(validPath, fixture.Now.AddSeconds(-40).UtcDateTime);

        Assert.True(await fixture.Importer.ProcessNextAsync());
        Assert.True(await fixture.Importer.ProcessNextAsync());
        Assert.False(await fixture.Importer.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        var imports = await db.PassFailImports
            .AsNoTracking()
            .OrderBy(item => item.SourceFileName)
            .ToArrayAsync();
        Assert.Equal(["failed", "processed"], imports.Select(item => item.State));
        Assert.Equal("pass_fail_workbook_invalid", imports[0].ErrorCode);
        Assert.Single(await db.GuardianDeliveries.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task ActivationBoundaryExcludesHistoricalFinalizedResults()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(
            dryRun: true,
            activationStartedAt: fixture.Now.AddMinutes(1));
        await fixture.SeedFinalizedResultAsync();

        Assert.False(await fixture.ResultPlanner.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        Assert.Empty(await db.GuardianDeliveries.AsNoTracking().ToArrayAsync());
        Assert.Empty(await db.ExportRecords.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task LiveDeliveryDefersWhenDryRunIsEnabledWhileReadingAttachment()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedReadyPassFailDeliveryAsync("student-a");
        await fixture.ConfigureAsync(dryRun: false);
        var processor = fixture.CreateDeliveryProcessorWithReadCallback(async () =>
        {
            await using var db = await fixture.CreateDbContextAsync();
            var settings = await db.SchoolManagerSettings.SingleAsync();
            settings.DryRun = true;
            await db.SaveChangesAsync();
        });

        Assert.True(await processor.ProcessNextAsync());
        Assert.Empty(fixture.Client.Requests);
        await using var verificationDb = await fixture.CreateDbContextAsync();
        var deferred = await verificationDb.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("ready", deferred.State);
        Assert.Equal(0, deferred.AttemptCount);
        Assert.Null(deferred.LastErrorCode);

        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.True(Assert.Single(fixture.Client.Requests).DryRun);
        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());
    }

    [Fact]
    public async Task DryRunValidatesOnceWithoutMarkingDeliverySent()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedReadyPassFailDeliveryAsync("student-a");
        await fixture.ConfigureAsync(dryRun: true);

        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        var delivery = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("ready", delivery.State);
        Assert.NotNull(delivery.LastDryRunAt);
        Assert.Null(delivery.SentAt);
        var settings = await db.SchoolManagerSettings.AsNoTracking().SingleAsync();
        Assert.NotNull(settings.LastCredentialTestedAt);
        var request = Assert.Single(fixture.Client.Requests);
        Assert.True(request.DryRun);
        Assert.Equal("10000001", request.StudentNumber);
        Assert.Equal("https://fsm.flens.jp/", request.BaseUri.AbsoluteUri);
    }

    [Fact]
    public async Task BrowserFailureRecordsOnlyASafeStageAndDoesNotRetry()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedReadyPassFailDeliveryAsync("student-a");
        await fixture.ConfigureAsync(dryRun: false);
        fixture.Client.FailAtLogin = true;

        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());
        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());
        await using var db = await fixture.CreateDbContextAsync();
        var row = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("failed", row.State);
        Assert.Equal("school_manager_login_failed", row.LastErrorCode);
        Assert.Equal("スクマネのログインを完了できませんでした。", row.SafeErrorDetail);
        Assert.Null(row.SentAt);
        Assert.Single(fixture.Client.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedSendKeepsThreadAndIsNeverRetriedAfterStatusCheck(bool resolved)
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.ConfigureAsync(dryRun: false);
        await fixture.SeedFinalizedResultAsync();
        Assert.True(await fixture.ResultPlanner.ProcessNextAsync());
        Assert.True(await fixture.PdfWorker.ProcessNextAsync());
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());

        using var shutdown = new CancellationTokenSource();
        fixture.Client.ResolutionConfirmed = resolved;
        fixture.Client.AfterSend = shutdown.Cancel;
        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync(shutdown.Token));

        Assert.False(await fixture.Worker.ProcessCycleAsync());
        Assert.Single(fixture.Client.Requests);
        await using var db = await fixture.CreateDbContextAsync();
        var delivery = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("sent", delivery.State);
        Assert.Equal("thread-1", delivery.SchoolManagerThreadId);
        Assert.Equal(fixture.Now, delivery.SentAt);
        Assert.Equal(GuardianDeliverySchedule.TokyoDate(fixture.Now), delivery.SentLocalDate);
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(resolved ? null : "school_manager_resolution_unconfirmed", delivery.LastErrorCode);
        if (resolved)
        {
            Assert.Null(delivery.SafeErrorDetail);
        }
        else
        {
            Assert.Contains("メッセージは送信済みです。", delivery.SafeErrorDetail);
            Assert.Contains("「解決済」に変更", delivery.SafeErrorDetail);
        }
        var audit = await db.AuditEvents.SingleAsync(item =>
            item.ObjectId == delivery.Id && item.EventType == "guardian_delivery.sent");
        Assert.Equal(resolved ? "school_manager_confirmed" : "school_manager_resolution_unconfirmed", audit.ReasonCode);
    }

    [Fact]
    public async Task UnknownPassFailSendReservesDailyLimit()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedReadyPassFailDeliveryAsync("student-a");
        await fixture.ConfigureAsync(dryRun: false);
        fixture.Client.FailWithUnknownOutcome = true;

        Assert.True(await fixture.DeliveryProcessor.ProcessNextAsync());

        var workbookPath = Path.Combine(fixture.InputRoot, "合否表.xlsx");
        CreateWorkbook(
            workbookPath,
            [
                ["小６ 合否表"],
                ["四谷大塚ID", "氏名", "クラス", "第1回"],
                ["10000001", "山田太郎", "A", "○"],
            ]);
        File.SetLastWriteTimeUtc(workbookPath, fixture.Now.AddSeconds(-10).UtcDateTime);
        Assert.True(await fixture.Importer.ProcessNextAsync());
        Assert.False(await fixture.DeliveryProcessor.ProcessNextAsync());

        await using var db = await fixture.CreateDbContextAsync();
        var deliveries = await db.GuardianDeliveries
            .AsNoTracking()
            .ToArrayAsync();
        Assert.Equal(2, deliveries.Length);
        var unknown = Assert.Single(deliveries, item => item.State == "failed");
        var next = Assert.Single(deliveries, item => item.State == "ready");
        Assert.Equal("message_send_outcome_unknown", unknown.LastErrorCode);
        Assert.Equal(GuardianDeliverySchedule.TokyoDate(fixture.Now), unknown.SentLocalDate);
        Assert.Equal(
            GuardianDeliverySchedule.NextPassFailNotBefore(fixture.Now, fixture.Now),
            next.NotBeforeAt);
        Assert.Single(fixture.Client.Requests);
    }

    [Fact]
    public async Task AbortedClientCallIsReconciledOnTheNextCycleWithoutRestartOrRetry()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedReadyPassFailDeliveryAsync("student-a");
        await fixture.ConfigureAsync(dryRun: false);
        fixture.Client.InterruptAttempt = true;

        await Assert.ThrowsAsync<IOException>(() => fixture.Worker.ProcessCycleAsync());
        Assert.True(await fixture.Worker.ProcessCycleAsync());
        Assert.False(await fixture.Worker.ProcessCycleAsync());
        Assert.Single(fixture.Client.Requests);
        await using var db = await fixture.CreateDbContextAsync();
        var delivery = await db.GuardianDeliveries.AsNoTracking().SingleAsync();
        Assert.Equal("failed", delivery.State);
        Assert.Equal("message_send_outcome_unknown", delivery.LastErrorCode);
        Assert.Null(delivery.SentAt);
    }

    [Fact]
    public async Task RestartRecoversInterruptedSendOnceWithoutResendingAndKeepsDailyLimit()
    {
        await using var fixture = await AutomationFixture.CreateAsync();
        await fixture.SeedStudentAsync("student-a", "10000001", "小6", "A");
        await fixture.SeedReadyPassFailDeliveryAsync("student-a");
        await fixture.ConfigureAsync(dryRun: false);
        await using (var db = await fixture.CreateDbContextAsync())
        {
            var interrupted = await db.GuardianDeliveries.SingleAsync();
            interrupted.State = "sending";
            interrupted.AttemptCount = 1;
            interrupted.LastAttemptAt = fixture.Now;
            interrupted.SentLocalDate = GuardianDeliverySchedule.TokyoDate(fixture.Now);
            await db.SaveChangesAsync();
        }

        var workbookPath = Path.Combine(fixture.InputRoot, "合否表.xlsx");
        CreateWorkbook(
            workbookPath,
            [
                ["小６ 合否表"],
                ["四谷大塚ID", "氏名", "クラス", "第1回"],
                ["10000001", "山田太郎", "A", "○"],
            ]);
        File.SetLastWriteTimeUtc(workbookPath, fixture.Now.AddSeconds(-10).UtcDateTime);

        Assert.True(await fixture.Worker.ProcessCycleAsync());
        Assert.False(await fixture.Worker.ProcessCycleAsync());
        Assert.Empty(fixture.Client.Requests);

        await using var verificationDb = await fixture.CreateDbContextAsync();
        var deliveries = await verificationDb.GuardianDeliveries
            .AsNoTracking()
            .ToArrayAsync();
        var recovered = Assert.Single(deliveries, item => item.State == "failed");
        Assert.Equal("message_send_outcome_unknown", recovered.LastErrorCode);
        Assert.Null(recovered.SentAt);
        Assert.Null(recovered.SchoolManagerThreadId);
        Assert.Equal(1, recovered.AttemptCount);
        Assert.Equal(GuardianDeliverySchedule.TokyoDate(fixture.Now), recovered.SentLocalDate);
        Assert.Single(await verificationDb.AuditEvents.Where(item => item.ObjectId == recovered.Id
            && item.ReasonCode == "message_send_outcome_unknown").ToArrayAsync());
        var next = Assert.Single(deliveries, item => item.State == "ready");
        Assert.Equal(
            GuardianDeliverySchedule.NextPassFailNotBefore(fixture.Now, fixture.Now),
            next.NotBeforeAt);
    }

    private static void CreateWorkbook(string path, IReadOnlyList<string[]> rows)
    {
        using var archive = new ZipArchive(
            File.Create(path),
            ZipArchiveMode.Create);
        Write(archive, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            </Types>
            """);
        Write(archive, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);
        Write(archive, "xl/workbook.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="合否表" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);
        Write(archive, "xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """);
        var sheet = new StringBuilder("""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
            """);
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            sheet.Append("<row r=\"").Append(rowIndex + 1).Append("\">");
            for (var columnIndex = 0; columnIndex < rows[rowIndex].Length; columnIndex++)
            {
                sheet.Append("<c r=\"")
                    .Append(ColumnName(columnIndex)).Append(rowIndex + 1)
                    .Append("\" t=\"inlineStr\"><is><t>")
                    .Append(System.Security.SecurityElement.Escape(rows[rowIndex][columnIndex]))
                    .Append("</t></is></c>");
            }

            sheet.Append("</row>");
        }

        sheet.Append("</sheetData></worksheet>");
        Write(archive, "xl/worksheets/sheet1.xml", sheet.ToString());
    }

    private static void Write(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var writer = new StreamWriter(
            entry.Open(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private static string ColumnName(int index)
    {
        var value = index + 1;
        var result = string.Empty;
        while (value > 0)
        {
            value--;
            result = (char)('A' + (value % 26)) + result;
            value /= 26;
        }

        return result;
    }

    private sealed class AutomationFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly string _root;

        private AutomationFixture(
            ServiceProvider services,
            string root,
            DateTimeOffset now)
        {
            _services = services;
            _root = root;
            Now = now;
            InputRoot = Path.Combine(root, "incoming");
            Importer = services.GetRequiredService<PassFailImportProcessor>();
            DeliveryProcessor = services.GetRequiredService<GuardianDeliveryProcessor>();
            ResultPlanner = services.GetRequiredService<AutomaticResultDeliveryPlanner>();
            Client = services.GetRequiredService<FakeSchoolManagerClient>();
        }

        public DateTimeOffset Now { get; }
        public string InputRoot { get; }
        public PassFailImportProcessor Importer { get; }
        public GuardianDeliveryProcessor DeliveryProcessor { get; }
        public SchoolManagerAutomationWorker Worker => _services.GetRequiredService<SchoolManagerAutomationWorker>();
        public AutomaticResultDeliveryPlanner ResultPlanner { get; }
        public ResultPdfJobWorker PdfWorker => _services.GetRequiredService<ResultPdfJobWorker>();
        public FakeSchoolManagerClient Client { get; }

        public static async Task<AutomationFixture> CreateAsync(ISchoolManagerClient? browserClient = null)
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "ooki-school-manager-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "incoming"));
            var database = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root, "test.db"),
                Pooling = false,
            };
            var now = new DateTimeOffset(2026, 9, 15, 6, 0, 0, TimeSpan.Zero);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
            services.AddSingleton<IClock>(new FixedClock(now));
            services.AddSingleton<IWriteCoordinator, SemaphoreWriteCoordinator>();
            services.AddDbContextFactory<OokiGraderDbContext>(options =>
                options.UseSqlite(database.ToString()));
            services.AddSingleton<IContentStore>(new NtfsContentStore(
                new ContentStoreOptions
                {
                    RootPath = Path.Combine(root, "objects"),
                }));
            services.AddSingleton<IAiSecretStore, InMemoryAiSecretStore>();
            services.AddSingleton(Options.Create(new SchoolManagerAutomationOptions
            {
                PassFailInputDirectory = Path.Combine(root, "incoming"),
                StableFileAge = TimeSpan.FromSeconds(5),
            }));
            services.AddSingleton<FakeSchoolManagerClient>();
            services.AddSingleton<ISchoolManagerClient>(provider =>
                browserClient ?? provider.GetRequiredService<FakeSchoolManagerClient>());
            services.AddSingleton<IResultPdfRenderer, ResultPdfRenderer>();
            services.AddSingleton<ResultPdfJobWorker>();
            services.AddSingleton<PassFailImportProcessor>();
            services.AddSingleton<GuardianDeliveryProcessor>();
            services.AddSingleton<SchoolManagerAutomationWorker>();
            services.AddSingleton<AutomaticResultDeliveryPlanner>();
            var provider = services.BuildServiceProvider();
            await using var db = await provider
                .GetRequiredService<IDbContextFactory<OokiGraderDbContext>>()
                .CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            return new AutomationFixture(provider, root, now);
        }

        public Task<OokiGraderDbContext> CreateDbContextAsync() => _services
            .GetRequiredService<IDbContextFactory<OokiGraderDbContext>>()
            .CreateDbContextAsync();

        public GuardianDeliveryProcessor CreateDeliveryProcessorWithReadCallback(Func<Task> beforeRead) =>
            ActivatorUtilities.CreateInstance<GuardianDeliveryProcessor>(_services,
                new CallbackContentStore(_services.GetRequiredService<IContentStore>(), beforeRead));

        public async Task SeedStudentAsync(
            string id,
            string number,
            string gradeLabel,
            string classLabel)
        {
            await using var db = await CreateDbContextAsync();
            db.Students.Add(new StudentEntity
            {
                Id = id,
                StudentNumber = number,
                StudentNumberNormalized = number,
                FamilyName = "テスト",
                GivenName = id,
                FamilyNameNormalized = "テスト",
                GivenNameNormalized = id,
                DisplayName = $"テスト {id}",
                GradeLabel = gradeLabel,
                SchoolClass = classLabel,
                Status = "active",
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        public async Task<string> SeedFinalizedResultAsync(bool includeOriginalPdf = true) =>
            (await SeedFinalizedResultsAsync(1, includeOriginalPdf)).Single();

        public async Task<List<string>> SeedFinalizedResultsAsync(int count, bool includeOriginalPdf = true)
        {
            var staffId = UlidId.New(Now);
            var templateId = UlidId.New(Now.AddMilliseconds(2));
            var versionId = UlidId.New(Now.AddMilliseconds(3));
            var questionId = UlidId.New(Now.AddMilliseconds(4));
            var sessionId = UlidId.New(Now.AddMilliseconds(5));
            var originalObjectId = UlidId.New(Now.AddMilliseconds(10));
            await using var db = await CreateDbContextAsync();
            db.SiteSettings.Add(new SiteSettingsEntity
            {
                Id = "site",
                SchoolName = "テスト校",
                DataRoot = _root,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            db.StaffUsers.Add(new StaffUserEntity
            {
                Id = staffId,
                Username = "teacher",
                UsernameNormalized = "teacher",
                DisplayName = "先生",
                PasswordHash = "test",
                PasswordAlgorithm = "test",
                PasswordAlgorithmVersion = 1,
                Status = "active",
                CredentialChangedAt = Now,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            db.TestTemplates.Add(new TestTemplateEntity
            {
                Id = templateId,
                Title = "社会テスト",
                State = "active",
                CreatedByStaffUserId = staffId,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            db.TemplateVersions.Add(new TemplateVersionEntity
            {
                Id = versionId,
                TestTemplateId = templateId,
                VersionNumber = 1,
                State = "published",
                PipelineVersion = "test",
                PublishedByStaffUserId = staffId,
                PublishedAt = Now,
                ContentHash = new string('b', 64),
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            db.Questions.Add(new QuestionEntity
            {
                Id = questionId,
                TemplateVersionId = versionId,
                LogicalQuestionId = UlidId.New(Now.AddMilliseconds(11)),
                OrderIndex = 0,
                DisplayLabel = "1",
                MiddleQuestionLabel = "1",
                HierarchyPathKey = "\u001f1\u001f",
                QuestionText = "首都を答えなさい。",
                QuestionType = "exact_short_text",
                GradingMode = "deterministic",
                MaxPointsMilli = 1_000,
                TeacherVerified = true,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            db.TestSessions.Add(new TestSessionEntity
            {
                Id = sessionId,
                TemplateVersionId = versionId,
                TestDate = new DateOnly(2026, 9, 15),
                State = "closed",
                CreatedByStaffUserId = staffId,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            if (includeOriginalPdf)
            {
                var store = _services.GetRequiredService<IContentStore>();
                using var document = new PdfDocument();
                document.AddPage();
                document.AddPage();
                await using var original = new MemoryStream();
                document.Save(original, closeStream: false);
                original.Position = 0;
                var stored = await store.PutAsync(
                    original,
                    ContentStorageClass.ManagedScanOriginal,
                    "pdf");
                db.FileObjects.Add(new FileObjectEntity
                {
                    Id = originalObjectId,
                    Sha256 = stored.Locator.Sha256,
                    Bytes = stored.Locator.Bytes,
                    VerifiedMime = "application/pdf",
                    Extension = "pdf",
                    RelativeObjectPath = stored.RelativePath,
                    StorageClass = ContentStorageClass.ManagedScanOriginal.ToString(),
                    RetentionClass = "submission_scan",
                    ManagedScanBytes = true,
                    State = "available",
                    CreatedAt = Now,
                    VerifiedAt = Now,
                    ReferenceCountCache = 1,
                });
            }

            var submissionIds = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var studentNumber = (10_000_001 + index).ToString(CultureInfo.InvariantCulture);
                var finalizedAt = Now.AddMilliseconds(index + 1 - count);
                submissionIds.Add(await AddFinalizedSubmissionAsync(
                    db, studentNumber, staffId, sessionId, versionId, questionId,
                    includeOriginalPdf ? originalObjectId : null, finalizedAt));
            }

            return submissionIds;
        }

        private async Task<string> AddFinalizedSubmissionAsync(
            OokiGraderDbContext db,
            string studentNumber,
            string staffId,
            string sessionId,
            string versionId,
            string questionId,
            string? originalObjectId,
            DateTimeOffset finalizedAt)
        {
            var studentId = UlidId.New(Now.AddMilliseconds(1));
            var submissionId = UlidId.New(Now.AddMilliseconds(6));
            var runId = UlidId.New(Now.AddMilliseconds(7));
            var resultId = UlidId.New(Now.AddMilliseconds(8));
            var revisionId = UlidId.New(Now.AddMilliseconds(9));
            db.Students.Add(new StudentEntity
            {
                Id = studentId,
                StudentNumber = studentNumber,
                StudentNumberNormalized = studentNumber,
                FamilyName = "山田",
                GivenName = "太郎",
                FamilyNameNormalized = "山田",
                GivenNameNormalized = "太郎",
                DisplayName = "山田 太郎",
                GradeLabel = "小6",
                SchoolClass = "A",
                Status = "active",
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            var submission = new SubmissionEntity
            {
                Id = submissionId,
                TestSessionId = sessionId,
                State = "finalized",
                ScanPayloadState = originalObjectId != null
                    ? "scan_available"
                    : "scan_deleted",
                AssignedStudentId = studentId,
                AssignmentMethod = "teacher",
                CanonicalForSession = true,
                UploadedByStaffUserId = staffId,
                OriginalFileObjectId = originalObjectId,
                CurrentGradingRunId = null,
                FinalizedByStaffUserId = staffId,
                FinalizedAt = finalizedAt,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.Submissions.Add(submission);
            await db.SaveChangesAsync();
            submission.CurrentGradingRunId = runId;
            db.GradingRuns.Add(new GradingRunEntity
            {
                Id = runId,
                SubmissionId = submissionId,
                RunNumber = 1,
                TemplateVersionId = versionId,
                Reason = "initial",
                State = "finalized",
                PipelineVersion = "test",
                CanonicalInputManifestHash = new string('c', 64),
                EarnedPointsMilli = 1_000,
                PossiblePointsMilli = 1_000,
                ResultSourceRevision = 1,
                FinalizedAt = finalizedAt,
                FinalizedByStaffUserId = staffId,
                CreatedAt = Now,
            });
            var questionResult = new QuestionResultEntity
            {
                Id = resultId,
                GradingRunId = runId,
                QuestionId = questionId,
                TranscribedAnswer = "東京",
                NormalizedAnswer = "東京",
                ProposedPointsMilli = 1_000,
                MaximumPointsMilli = 1_000,
                Outcome = "correct",
                Method = "deterministic",
                ConfidenceBasisPoints = 10_000,
                ReviewStatus = "resolved",
                CurrentRevisionId = null,
                CreatedAt = Now,
            };
            db.QuestionResults.Add(questionResult);
            await db.SaveChangesAsync();
            questionResult.CurrentRevisionId = revisionId;
            db.ResultRevisions.Add(new ResultRevisionEntity
            {
                Id = revisionId,
                QuestionResultId = resultId,
                RevisionNumber = 1,
                AwardedPointsMilli = 1_000,
                Outcome = "correct",
                Source = "initial",
                CreatedAt = Now,
            });
            await db.SaveChangesAsync();
            return submissionId;
        }

        public async Task ConfigureAsync(
            bool dryRun,
            DateTimeOffset? activationStartedAt = null)
        {
            var secretStore = _services.GetRequiredService<IAiSecretStore>();
            var reference = await secretStore.WriteAsync(
                "00000000000000000000000001",
                1,
                "test-password".AsMemory());
            await using var db = await CreateDbContextAsync();
            db.SchoolManagerSettings.Add(new SchoolManagerSettingsEntity
            {
                Id = "school-manager",
                BaseUrl = "https://fsm.flens.jp/",
                Username = "test-user",
                ActivationStartedAt = activationStartedAt ?? Now.AddMinutes(-1),
                PasswordSecretReference = reference.Value,
                CredentialRevision = 1,
                Enabled = true,
                DryRun = dryRun,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedReadyPassFailDeliveryAsync(string studentId)
        {
            var projection = new PassFailProjection(
                "合否表",
                "小6",
                "A",
                ["第1回"],
                [new PassFailProjectionRow("本人", ["○"])],
                "safe");
            var pdf = PassFailPdfRenderer.Render(projection, Now);
            var store = _services.GetRequiredService<IContentStore>();
            await using var stream = new MemoryStream(pdf.Bytes, writable: false);
            var stored = await store.PutAsync(
                stream,
                ContentStorageClass.ResultReport,
                "pdf");
            await using var db = await CreateDbContextAsync();
            var importId = UlidId.New(Now);
            var deliveryId = UlidId.New(Now.AddMilliseconds(1));
            var objectId = UlidId.New(Now.AddMilliseconds(2));
            var referenceId = UlidId.New(Now.AddMilliseconds(3));
            db.PassFailImports.Add(new PassFailImportEntity
            {
                Id = importId,
                SourceSha256 = new string('a', 64),
                SourceFileName = "合否表.xlsx",
                SourceLastWriteAt = Now,
                State = "processed",
                RowCount = 1,
                DeliveryCount = 1,
                ProcessedAt = Now,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            db.FileObjects.Add(new FileObjectEntity
            {
                Id = objectId,
                Sha256 = stored.Locator.Sha256,
                Bytes = stored.Locator.Bytes,
                VerifiedMime = "application/pdf",
                Extension = "pdf",
                RelativeObjectPath = stored.RelativePath,
                StorageClass = ContentStorageClass.ResultReport.ToString(),
                RetentionClass = "result_report",
                State = "available",
                CreatedAt = Now,
                VerifiedAt = Now,
                ReferenceCountCache = 1,
            });
            db.FileReferences.Add(new FileReferenceEntity
            {
                Id = referenceId,
                FileObjectId = objectId,
                OwnerType = "guardian_delivery",
                OwnerId = deliveryId,
                Purpose = "pass_fail_table_pdf",
                RetentionAnchorAt = Now,
                CreatedAt = Now,
            });
            db.GuardianDeliveries.Add(new GuardianDeliveryEntity
            {
                Id = deliveryId,
                Kind = "pass_fail_table",
                StudentId = studentId,
                PassFailImportId = importId,
                FileReferenceId = referenceId,
                SourceKey = $"{new string('a', 64)}:{studentId}",
                AttachmentName = "合否表_20260915.pdf",
                State = "ready",
                NotBeforeAt = Now,
                MaxAttempts = 5,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private sealed class CallbackContentStore(IContentStore inner, Func<Task> beforeRead) : IContentStore
    {
        public async Task<Stream> OpenReadAsync(ContentObjectLocator locator, CancellationToken cancellationToken)
        {
            await beforeRead();
            return await inner.OpenReadAsync(locator, cancellationToken);
        }

        public Task<ContentWriteResult> PutAsync(Stream source, ContentStorageClass storageClass,
            string verifiedExtension, CancellationToken cancellationToken) =>
            inner.PutAsync(source, storageClass, verifiedExtension, cancellationToken);

        public Task<bool> ExistsAsync(ContentObjectLocator locator, CancellationToken cancellationToken) =>
            inner.ExistsAsync(locator, cancellationToken);

        public Task DeleteAsync(ContentObjectLocator locator, CancellationToken cancellationToken) =>
            inner.DeleteAsync(locator, cancellationToken);
    }

    private sealed class FakeSchoolManagerClient : ISchoolManagerClient
    {
        public List<SchoolManagerDeliveryRequest> Requests { get; } = [];
        public bool FailWithUnknownOutcome { get; set; }
        public bool InterruptAttempt { get; set; }
        public bool FailAtLogin { get; set; }
        public bool ResolutionConfirmed { get; set; } = true;
        public Action? AfterSend { get; set; }

        public Task<SchoolManagerDeliveryResult> DeliverAsync(
            SchoolManagerDeliveryRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Capture the bytes at send time; the caller clears its buffer on return.
            Requests.Add(request with { AttachmentBytes = request.AttachmentBytes.ToArray() });
            if (FailAtLogin)
            {
                throw new SchoolManagerClientException("school_manager_login_failed", "private browser detail");
            }

            if (InterruptAttempt)
            {
                throw new IOException("Connection interrupted.");
            }

            if (FailWithUnknownOutcome)
            {
                throw new SchoolManagerClientException(
                    "message_send_response_invalid",
                    "Test send outcome is unknown.",
                    outcomeUnknown: true);
            }

            AfterSend?.Invoke();
            return Task.FromResult(new SchoolManagerDeliveryResult(
                request.DryRun,
                request.DryRun ? null : "thread-1", ResolutionConfirmed));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }
}
