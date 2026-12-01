using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Domain.Templates;

namespace OokiGrader.IntegrationTests;

public sealed partial class TemplateGenerationUnitJobWorkerTests
{
    [Fact]
    public async Task RepairsInconsistentSlotsWithLiteAndRejectsTruncatedReplacement()
    {
        await using var fixture = await WorkerFixture.CreateAsync(
            ProviderAction.InventoryMismatch, ProviderAction.FiftyQuestions, ProviderAction.SeventyTwoQuestions);
        await using (var db = await fixture.CreateDbContextAsync())
        {
            (await db.AiConnections.SingleAsync()).ModelId = AiProviderCatalog.GeminiDefaultModelId;
            (await db.AiTaskProfiles.SingleAsync()).ModelId = AiProviderCatalog.GeminiDefaultModelId;
            await db.SaveChangesAsync();
        }
        Assert.True(await fixture.Worker.ProcessNextAsync());
        await using var after = await fixture.CreateDbContextAsync();
        var requests = await after.AiRequests.OrderBy(row => row.AttemptNumber).ToListAsync();
        Assert.Equal(new[] { AiProviderCatalog.GeminiDefaultModelId, AiProviderCatalog.GeminiLightModelId,
            AiProviderCatalog.GeminiLightModelId }, requests.Select(request => request.ActualModel));
        Assert.Equal(3, await after.AiUsage.CountAsync());
        var unit = await after.TemplateGenerationUnits.SingleAsync();
        Assert.Equal(TemplateGenerationUnitStatus.Extracted, unit.Status);
        using var draft = JsonDocument.Parse(unit.ExtractionDraftJson!);
        Assert.Equal(72, draft.RootElement.GetProperty("pages")[0].GetProperty("questions").GetArrayLength());
        Assert.Equal(requests[^1].Id, draft.RootElement.GetProperty("extractionRequestId").GetString());
        Assert.DoesNotContain("answer_slot_inventory_mismatch", unit.ExtractionDraftJson);
        Assert.Contains("67 slots, 72 scoring rows covering 71 slots", fixture.Provider.Requests[1].UserInstruction);
    }

    [Fact]
    public async Task RecoveryReplaysCompletedLiteAttemptWithoutAnotherPaidCall()
    {
        await using var fixture = await WorkerFixture.CreateAsync(ProviderAction.InventoryMismatch, ProviderAction.SeventyTwoQuestions);
        Assert.True(await fixture.Worker.ProcessNextAsync());
        await using var db = await fixture.CreateDbContextAsync();
        var unit = await db.TemplateGenerationUnits.Include(item => item.Batch).SingleAsync();
        var job = await db.BackgroundJobs.SingleAsync();
        var hash = unit.ExtractionDraftHash;
        unit.ExtractionDraftJson = null;
        unit.ExtractionDraftHash = null;
        unit.Status = TemplateGenerationUnitStatus.Generating;
        unit.Batch.Status = TemplateGenerationBatchStatus.Generating;
        unit.Batch.CompletedUnitCount = 0;
        job.State = "leased";
        job.AttemptCount = job.MaxAttempts;
        job.LeaseOwner = "interrupted-worker";
        job.LeaseExpiresAt = job.CreatedAt.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(2, fixture.Provider.Requests.Count);
        Assert.Equal(hash, (await db.TemplateGenerationUnits.AsNoTracking().SingleAsync()).ExtractionDraftHash);
    }

    [Fact]
    public async Task KeepsOriginalEditableDraftAfterFiveInsufficientRepairs()
    {
        await using var fixture = await WorkerFixture.CreateAsync(
            [ProviderAction.InventoryMismatch, .. Enumerable.Repeat(ProviderAction.FiftyQuestions, 5)]);
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.False(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(6, fixture.Provider.Requests.Count);
        await using var db = await fixture.CreateDbContextAsync();
        var unit = await db.TemplateGenerationUnits.SingleAsync();
        Assert.Equal(TemplateGenerationUnitStatus.Extracted, unit.Status);
        using var draft = JsonDocument.Parse(unit.ExtractionDraftJson!);
        Assert.Equal(72, draft.RootElement.GetProperty("pages")[0].GetProperty("questions").GetArrayLength());
        Assert.Contains("template.answer_slot_inventory_mismatch", unit.ExtractionDraftJson);
        Assert.Equal(6, await db.AiBudgetReservations.CountAsync(reservation => reservation.State == "settled"));
    }

    [Fact]
    public async Task RepairStopsOnRateLimitAndKeepsOriginal()
    {
        await using var fixture = await WorkerFixture.CreateAsync(ProviderAction.InventoryMismatch, ProviderAction.Fail);
        fixture.Provider.Failure = new AiProviderException(AiFailureKind.RateLimited, "gemini_rate_limited", true);
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(2, fixture.Provider.Requests.Count);
        await using var db = await fixture.CreateDbContextAsync();
        Assert.Contains("template.answer_slot_inventory_mismatch", (await db.TemplateGenerationUnits.SingleAsync()).ExtractionDraftJson);
        Assert.Equal("failed", (await db.AiRequests.SingleAsync(row => row.Purpose == "template_slot_repair")).State);
    }
}
