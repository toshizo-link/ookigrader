using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Domain.Templates;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.IntegrationTests;

public sealed partial class TemplateGenerationUnitJobWorkerTests
{
    [Fact]
    public async Task ManualRetryReplaysPaidExtractionAndFirstReviewWhenSecondPatchWasInvalid()
    {
        await using var fixture = await WorkerFixture.CreateAsync(haikuFillBlank: true,
            ProviderAction.Embedded, ProviderAction.ReviewCorrect, ProviderAction.ReviewInvalid, ProviderAction.ReviewEmpty);
        await fixture.SetHaikuPassCountAsync(3);
        await AddReviewFixturePricingAsync(fixture);

        Assert.True(await fixture.Worker.ProcessNextAsync());
        await using (var firstRun = await fixture.CreateDbContextAsync())
        {
            var unit = await firstRun.TemplateGenerationUnits.SingleAsync();
            Assert.Equal(TemplateGenerationUnitStatus.Failed, unit.Status);
            var invalid = await firstRun.AiRequests.SingleAsync(item => item.AttemptNumber == 4);
            Assert.Equal("invalid_output", invalid.State);
            Assert.Equal("AI_STRUCTURED_OUTPUT_INVALID", invalid.ErrorCode);
            Assert.Null(invalid.ValidatedResponseJson);
            var billed = await firstRun.AiBudgetReservations.SingleAsync(item => item.AiRequestId == invalid.Id);
            Assert.Equal("settled", billed.State);
            Assert.True(billed.ActualUsdMicros > 0);
            Assert.Equal(billed.ActualUsdMicros,
                await firstRun.AiUsage.Where(item => item.AiRequestId == invalid.Id)
                    .Select(item => item.EstimatedUsdMicros).SingleAsync());
        }

        await fixture.RetryFailedAsync("retry-only-the-second-answer-review");
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(4, fixture.Provider.Requests.Count);
        await using var db = await fixture.CreateDbContextAsync();
        var requests = await db.AiRequests.OrderBy(item => item.AttemptNumber).ToListAsync();
        Assert.Collection(requests, a => Assert.Equal(1, a.AttemptNumber), a => Assert.Equal(3, a.AttemptNumber),
            a => Assert.Equal(4, a.AttemptNumber), a => Assert.Equal(4, a.AttemptNumber));
        Assert.All(requests.Where(item => item.AttemptNumber >= 3), item => Assert.Equal("template_answer_review", item.Purpose));
        Assert.Equal(4, await db.AiUsage.CountAsync());
        Assert.Equal(4, await db.AiBudgetReservations.CountAsync(item => item.State == "settled"));
        var result = await db.TemplateGenerationUnits.SingleAsync();
        Assert.Equal(TemplateGenerationUnitStatus.Extracted, result.Status);
        using var draft = JsonDocument.Parse(result.ExtractionDraftJson!);
        Assert.Equal("3", draft.RootElement.GetProperty("pages")[0].GetProperty("questions")[0]
            .GetProperty("expectedAnswer").GetString());
    }

    [Fact]
    public async Task ReviewRetryHonorsHardBudgetBeforeDispatchAndCanFinishWithOnePass()
    {
        await using var fixture = await WorkerFixture.CreateAsync(haikuFillBlank: true,
            ProviderAction.Embedded, ProviderAction.ReviewInvalid);
        await fixture.SetHaikuPassCountAsync(2);
        await AddReviewFixturePricingAsync(fixture);
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(2, fixture.Provider.Requests.Count);

        await using (var db = await fixture.CreateDbContextAsync())
        {
            var policy = await db.AiBudgetPolicies.SingleOrDefaultAsync(item => item.Id == "default");
            if (policy is null)
            {
                policy = new AiBudgetPolicyEntity { CreatedAt = DateTimeOffset.UnixEpoch };
                db.AiBudgetPolicies.Add(policy);
            }
            policy.Active = true;
            policy.DailyWarningUsdMicros = policy.MonthlyWarningUsdMicros = 0;
            policy.DailyHardUsdMicros = policy.MonthlyHardUsdMicros = 1;
            await db.SaveChangesAsync();
        }

        await fixture.RetryFailedAsync("retry-answer-review-hard-limit");
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(2, fixture.Provider.Requests.Count);
        await using (var db = await fixture.CreateDbContextAsync())
        {
            var unit = await db.TemplateGenerationUnits.SingleAsync();
            Assert.Equal(TemplateGenerationUnitStatus.Failed, unit.Status);
            Assert.Contains("COST_RESERVATION_FAILED", unit.WarningsJson, StringComparison.Ordinal);
            Assert.Equal(2, await db.AiRequests.CountAsync());
        }

        await fixture.SetHaikuPassCountAsync(1);
        await fixture.RetryFailedAsync("use-the-already-paid-initial-draft");
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(2, fixture.Provider.Requests.Count);
        await using var finished = await fixture.CreateDbContextAsync();
        Assert.Equal(TemplateGenerationUnitStatus.Extracted, (await finished.TemplateGenerationUnits.SingleAsync()).Status);
        Assert.Equal(2, await finished.AiBudgetReservations.CountAsync());
    }

    private static async Task AddReviewFixturePricingAsync(WorkerFixture fixture)
    {
        await using var db = await fixture.CreateDbContextAsync();
        db.PricingSnapshots.Add(new PricingSnapshotEntity
        {
            Id = "01J000000000000000000000A0",
            Provider = AiProviders.OpenRouter,
            ModelId = "anthropic/claude-haiku-5.5",
            InputUsdMicrosPerMillionTokens = 1_000_000,
            OutputUsdMicrosPerMillionTokens = 1_000_000,
            EffectiveAt = DateTimeOffset.UnixEpoch,
            CapturedAt = DateTimeOffset.UnixEpoch,
            SourceUrl = "https://example.test/prices",
        });
        await db.SaveChangesAsync();
    }
}
