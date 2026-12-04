using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Domain.Templates;
using OokiGrader.Host.Services;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.IntegrationTests;

public sealed partial class TemplateGenerationUnitJobWorkerTests
{
    [Theory]
    [InlineData(true, 1_000_000, 1_000_000, null)]
    [InlineData(true, 1, 1_000_000, "AI_DAILY_BUDGET_LIMIT")]
    [InlineData(true, 1_000_000, 1, "AI_MONTHLY_BUDGET_LIMIT")]
    [InlineData(false, 1_000_000, 1_000_000, "AI_PRICING_UNAVAILABLE")]
    public async Task MissingTemplatePriceUsesPublicCatalogAndHonorsLimitsBeforeAnyDispatch(
        bool available, long dailyLimit, long monthlyLimit, string? expectedError)
    {
        using var handler = new TemplatePriceHandler(available);
        using var http = new HttpClient(handler);
        await using var fixture = await WorkerFixture.CreateWithCatalogAsync(new OpenRouterPricingCatalog(http),
            true, ProviderAction.Embedded, ProviderAction.ReviewCorrect);
        await fixture.SetHaikuPassCountAsync(2);
        await using (var setup = await fixture.CreateDbContextAsync())
        {
            var policy = await setup.AiBudgetPolicies.SingleOrDefaultAsync();
            if (policy is null)
            {
                policy = new AiBudgetPolicyEntity { CreatedAt = DateTimeOffset.UnixEpoch };
                setup.Add(policy);
            }
            policy.Active = true;
            policy.DailyWarningUsdMicros = policy.MonthlyWarningUsdMicros = 0;
            policy.DailyHardUsdMicros = dailyLimit;
            policy.MonthlyHardUsdMicros = monthlyLimit;
            await setup.SaveChangesAsync();
        }
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(1, handler.Calls);
        await using var db = await fixture.CreateDbContextAsync();
        var unit = await db.TemplateGenerationUnits.SingleAsync();
        if (expectedError is not null)
        {
            Assert.Contains(expectedError, unit.WarningsJson, StringComparison.Ordinal);
            Assert.Equal(TemplateGenerationUnitStatus.Failed, unit.Status);
            Assert.Empty(fixture.Provider.Requests);
            Assert.False(await db.AiBudgetReservations.AnyAsync());
            return;
        }
        Assert.Equal(TemplateGenerationUnitStatus.Extracted, unit.Status);
        Assert.Equal(2, fixture.Provider.Requests.Count);
        var price = await db.PricingSnapshots.SingleAsync(item => item.Provider == AiProviders.OpenRouter);
        Assert.Equal(500_000, price.InputUsdMicrosPerMillionTokens);
        Assert.Equal(2, await db.AiBudgetReservations.CountAsync(item => item.ReservedUsdMicros > 0));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task LargePdfReservationUsesOnlyAVerifiedNativeModelContextLimit(bool nativePdf, bool previouslyCached)
    {
        using var handler = new TemplatePriceHandler(true, nativePdf);
        using var http = new HttpClient(handler);
        await using var fixture = await WorkerFixture.CreateWithCatalogAsync(new OpenRouterPricingCatalog(http),
            true, ProviderAction.Embedded);
        await fixture.SetHaikuPassCountAsync(1);
        fixture.PageExtractor.ProviderPdfBytes = 8 * 1024 * 1024;
        if (previouslyCached) await AddReviewFixturePricingAsync(fixture);
        await using (var setup = await fixture.CreateDbContextAsync())
        {
            if (previouslyCached)
            {
                var legacy = await setup.PricingSnapshots.SingleAsync(p => p.Provider == AiProviders.OpenRouter);
                legacy.InputUsdMicrosPerMillionTokens = 500_000;
            }
            var budget = await setup.AiBudgetPolicies.SingleOrDefaultAsync();
            if (budget is null)
            {
                budget = new AiBudgetPolicyEntity { CreatedAt = DateTimeOffset.UnixEpoch };
                setup.Add(budget);
            }
            budget.Active = true;
            budget.DailyWarningUsdMicros = budget.MonthlyWarningUsdMicros = 0;
            budget.DailyHardUsdMicros = budget.MonthlyHardUsdMicros = 1_000_000;
            await setup.SaveChangesAsync();
        }
        Assert.True(await fixture.Worker.ProcessNextAsync());
        Assert.Equal(1, handler.Calls);
        await using var db = await fixture.CreateDbContextAsync();
        if (!nativePdf)
        {
            Assert.Empty(fixture.Provider.Requests);
            Assert.False(await db.AiBudgetReservations.AnyAsync());
            Assert.Contains("AI_DAILY_BUDGET_LIMIT", (await db.TemplateGenerationUnits.SingleAsync()).WarningsJson, StringComparison.Ordinal);
            return;
        }
        Assert.Single(fixture.Provider.Requests);
        var cached = await db.PricingSnapshots.SingleAsync(p => p.Provider == AiProviders.OpenRouter);
        Assert.Equal(1_000_000, cached.NativePdfContextTokens);
        Assert.InRange((await db.AiBudgetReservations.SingleAsync()).ReservedUsdMicros, 500_001L, 1_000_000L);
        if (previouslyCached) Assert.Equal(1_000_000, cached.OutputUsdMicrosPerMillionTokens);
    }

    private sealed class TemplatePriceHandler(bool available, bool nativePdf = true) : HttpMessageHandler
    {
        private static readonly string[] NativeInputs = ["text", "image", "file"];
        private static readonly string[] ParsedInputs = ["text", "image"];
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Null(request.Headers.Authorization);
            Assert.EndsWith("/model/anthropic/claude-haiku-5.5", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(available ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
            {
                Content = JsonContent.Create(new { data = new { id = "anthropic/claude-haiku-5.5", context_length = 1_000_000,
                    architecture = new { input_modalities = nativePdf ? NativeInputs : ParsedInputs },
                    pricing = new { prompt = "0.0000005", completion = "0.000002" } } }),
            });
        }
    }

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
            Assert.Contains("AI_DAILY_BUDGET_LIMIT", unit.WarningsJson, StringComparison.Ordinal);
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
