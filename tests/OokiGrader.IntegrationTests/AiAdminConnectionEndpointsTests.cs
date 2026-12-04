using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Application.Abstractions;
using OokiGrader.Application.Identifiers;
using OokiGrader.Host.Api;
using OokiGrader.Host.Jobs;
using OokiGrader.Host.Services;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;
using OokiGrader.Infrastructure.Security;

namespace OokiGrader.IntegrationTests;

public sealed class AiAdminConnectionEndpointsTests
{
    private const string GeminiModel = AiProviderCatalog.GeminiDefaultModelId;
    private const string OpenRouterModel = "google/gemini-3.1-flash-lite";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitBatchProbeBindsCapabilityToCredentialAndPreservesStandardProfiles(bool retainedOutput)
    {
        var provider = new GeminiBatchCapabilityProbeTests.ProbeBatchProvider();
        if (retainedOutput)
        {
            provider.CompleteWithProviderManagedOutput();
        }
        else
        {
            provider.Statuses.Enqueue(provider.Status(AiBatchRemoteState.Pending));
            provider.Statuses.Enqueue(provider.Status(AiBatchRemoteState.Cancelled));
        }
        await using var application = await AiAdminTestApplication.CreateAsync(batchProvider: provider);
        var created = await application.PostAsync("/api/v1/admin/ai-connections",
            ConnectionBody("AIza-batch-test-key-123456789012", AiProviders.GeminiDirect, GeminiModel, testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var path = $"/api/v1/admin/ai-connections/{createdDocument.RootElement.GetProperty("id").GetString()}";
        Assert.Equal(0, provider.CreateCalls);

        var tested = await application.PostAsync(path + ":test-batch");
        Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
        using var result = await ReadJsonAsync(tested);
        Assert.Equal("passed", result.RootElement.GetProperty("state").GetString());
        Assert.Equal(!retainedOutput, result.RootElement.GetProperty("cleanupSucceeded").GetBoolean());
        string? warning = retainedOutput ? "gemini_batch_probe_provider_managed_output" : null;
        Assert.Equal(warning, result.RootElement.GetProperty("safeErrorCode").GetString());
        Assert.Equal(1, provider.CreateCalls);
        Assert.Equal(1, provider.DeleteBatchCalls);
        Assert.Equal(HttpStatusCode.OK, (await application.PostAsync(path + ":test")).StatusCode);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections.SingleAsync();
            Assert.Equal("passed", connection.LastBatchCapabilityProbeState);
            Assert.Equal(warning, connection.LastBatchCapabilityProbeErrorCode);
            Assert.Equal(connection.CredentialRevision, connection.LastBatchCapabilityProbeCredentialRevision);
            Assert.All(await db.AiTaskProfiles.Where(item => item.Active).ToListAsync(),
                profile => Assert.NotEqual("gemini_batch", profile.ProcessingStrategy));
        });
    }

    [Fact]
    public async Task UsageGroupsFallbackByActualModelAndRetainsLegacyUnknownModelUsage()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync("/api/v1/admin/ai-connections",
            ConnectionBody("AIza-usage-only-test-key-1234567890", AiProviders.GeminiDirect,
                GeminiModel, testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await application.WithDatabaseAsync(async db =>
        {
            var profile = await db.AiTaskProfiles.FirstAsync();
            var now = AiAdminTestApplication.UtcNow;
            foreach (var (provider, actual, measuredAt) in new (string, string?, DateTimeOffset)[]
            {
                (AiProviders.GeminiDirect, "gemini-3.5-flash-lite", now),
                (AiProviders.GeminiDirect, null, now.AddDays(-29).UtcDateTime.Date),
                (AiProviders.OpenRouter, GeminiModel, now),
                (AiProviders.GeminiDirect, null, now.AddDays(-30)),
            })
            {
                var requestId = UlidId.New(now);
                db.AiRequests.Add(new AiRequestEntity
                {
                    Id = requestId, RequestKey = requestId, AiTaskProfileId = profile.Id,
                    TaskProfileRevision = profile.Revision, Purpose = profile.TaskType,
                    EntityType = "test", EntityId = requestId, EntityRevision = 1,
                    InputManifestHash = new string('a', 64), CreatedAt = now, UpdatedAt = now,
                });
                db.AiUsage.Add(new AiUsageEntity
                {
                    Id = UlidId.New(now), AiRequestId = requestId,
                    RequestedProvider = provider, RequestedModel = GeminiModel,
                    ActualModel = actual, TotalTokens = 100, EstimatedUsdMicros = 20,
                    EstimatedJpyMicros = 3000, MeasuredAt = measuredAt,
                });
            }
            await db.SaveChangesAsync();
        });
        var response = await application.GetAsync("/api/v1/admin/usage");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = await ReadJsonAsync(response);
        Assert.Equal("2026-07-08", doc.RootElement.GetProperty("from").GetString());
        Assert.Equal("2026-08-06", doc.RootElement.GetProperty("to").GetString());
        Assert.Equal(3, doc.RootElement.GetProperty("requestCount").GetInt32());
        Assert.Equal(60, doc.RootElement.GetProperty("estimatedUsdMicros").GetInt64());
        var groups = doc.RootElement.GetProperty("byModel").EnumerateArray().ToArray();
        Assert.Equal(3, groups.Length);
        Assert.Contains(groups, group => group.GetProperty("model").GetString() == "gemini-3.5-flash-lite"
            && group.GetProperty("requestCount").GetInt32() == 1);
        Assert.Contains(groups, group => group.GetProperty("model").GetString() == GeminiModel
            && group.GetProperty("provider").GetString() == AiProviders.GeminiDirect
            && group.GetProperty("requestCount").GetInt32() == 1);
        Assert.Contains(groups, group => group.GetProperty("model").GetString() == GeminiModel
            && group.GetProperty("provider").GetString() == AiProviders.OpenRouter
            && group.GetProperty("requestCount").GetInt32() == 1);
    }

    [Fact]
    public async Task NewInstallationEnablesOpenRouterImageTasksWithOnlyKeyAndConfirmation()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var response = await application.PostAsync("/api/v1/admin/ai-connections",
            new { apiKey = "sk-or-v1-synthetic-setup-key-1234567", testAndEnable = true });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, application.OpenRouterClient.ProbeCount);
        Assert.Equal(0, application.GeminiClient.ProbeCount);
        Assert.Equal(0, await application.EnsureCurrentProfilesAsync());
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections.AsNoTracking().SingleAsync();
            Assert.Equal(AiProviders.OpenRouter, connection.Provider);
            Assert.Equal("anthropic/claude-haiku-5.5", connection.ModelId);
            Assert.Equal(300, connection.TimeoutSeconds);
            var profiles = await db.AiTaskProfiles.AsNoTracking().Where(item => item.Active).ToArrayAsync();
            Assert.Equal(4, profiles.Length);
            Assert.All(profiles, profile => Assert.Equal(connection.Id, profile.AiConnectionId));
            Assert.Contains(profiles, p => p.TaskType == AiTaskTypes.TemplateExtraction && p.ThinkingLevel == "medium");
            Assert.Contains(profiles, p => p.TaskType == AiTaskTypes.InitialGrading
                && p.ThinkingLevel == "low" && p.ProcessingStrategy == "queued_standard");
        });
    }

    [Theory]
    [InlineData("AIza-example-settings-test-key-1234567")]
    [InlineData("AQ.example-settings-test-key-1234567")]
    public async Task LegacyKeyOnlySetupKeepsGoogleCredentialsOnGemini(string key)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var response = await application.PostAsync("/api/v1/admin/ai-connections",
            new { apiKey = key, testAndEnable = true });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(0, application.OpenRouterClient.ProbeCount);
        Assert.Equal(1, application.GeminiClient.ProbeCount);
    }

    [Theory]
    [InlineData("AIza-example-settings-test-key-1234567", AiProviders.OpenRouter)]
    [InlineData("AQ.example-settings-test-key-1234567", AiProviders.OpenRouter)]
    [InlineData("sk-or-v1-example-settings-test-key-1234567", AiProviders.GeminiDirect)]
    public async Task NeverProbesAnotherProvidersRecognizableCredential(string key, string provider)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var response = await application.PostAsync("/api/v1/admin/ai-connections",
            new { apiKey = key, provider, testAndEnable = true });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, application.OpenRouterClient.ProbeCount);
        Assert.Equal(0, application.GeminiClient.ProbeCount);
    }

    [Fact]
    public async Task GeminiAndOpenRouterCanCoexistButDuplicateProviderIsRejected()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();

        var gemini = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-test-gemini-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel));
        var openRouter = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-openrouter-key-1234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        var duplicate = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-replacement-key-123456789",
                AiProviders.OpenRouter,
                "google/gemini-3.1-pro-preview"));

        Assert.Equal(HttpStatusCode.Created, gemini.StatusCode);
        Assert.Equal(HttpStatusCode.Created, openRouter.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("AI_CONNECTION_EXISTS", await ProblemCodeAsync(duplicate));

        var list = await application.GetAsync("/api/v1/admin/ai-connections");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var document = await ReadJsonAsync(list);
        var items = document.RootElement.GetProperty("items").EnumerateArray()
            .ToArray();
        Assert.Equal(2, items.Length);
        Assert.Contains(
            items,
            item => item.GetProperty("provider").GetString()
                == AiProviders.GeminiDirect
                && item.GetProperty("modelId").GetString() == GeminiModel);
        Assert.Contains(
            items,
            item => item.GetProperty("provider").GetString()
                == AiProviders.OpenRouter
                && item.GetProperty("modelId").GetString() == OpenRouterModel);
    }

    [Theory]
    [InlineData(GeminiModel)]
    [InlineData("gemini-3.7-flash")]
    [InlineData("gemini-3.8-flash-preview")]
    public async Task AutomaticGeminiSetupProbesBeforeSavingAndEnablesAllProfiles(
        string modelId)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        const string apiKey = "AIza-auto-enable-gemini-key-1234567890";

        var response = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                apiKey,
                AiProviders.GeminiDirect,
                modelId,
                testAndEnable: true));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var document = await ReadJsonAsync(response);
        Assert.Equal(
            "active",
            document.RootElement.GetProperty("state").GetString());
        Assert.Equal(
            "passed",
            document.RootElement.GetProperty("lastCapabilityProbe")
                .GetProperty("state")
                .GetString());
        Assert.Equal(1, application.GeminiClient.ProbeCount);
        Assert.Equal(1, application.StoredSecretCount);

        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections.AsNoTracking().SingleAsync();
            Assert.Equal(apiKey, await application.ReadStoredSecretAsync(
                connection.SecretReference));
            var probe = await db.AiCapabilityProbes.AsNoTracking().SingleAsync();
            Assert.Equal(connection.CredentialRevision, probe.ConnectionRevision);
            var profiles = await db.AiTaskProfiles
                .AsNoTracking()
                .OrderBy(profile => profile.TaskType)
                .ToArrayAsync();
            Assert.Equal(4, profiles.Length);
            Assert.All(profiles, profile =>
            {
                Assert.True(profile.Active);
                Assert.Equal(profile.TaskType == AiTaskTypes.InitialGrading ? "medium" : "high", profile.MediaResolution);
                Assert.Equal("capability_passed", profile.ApprovalState);
                Assert.Equal(connection.CredentialRevision, profile.ConnectionRevision);
                Assert.Equal("test-prompt-v1", profile.PromptVersion);
                Assert.Equal("test-schema-v1", profile.SchemaVersion);
                Assert.Equal(new string('a', 64), profile.PromptContentHash);
                Assert.Equal(profile.TaskType == AiTaskTypes.TemplateExtraction ? "medium" : "low", profile.ThinkingLevel);
            });
        });
    }

    [Theory]
    [InlineData("gemini-3.7-flash-preview")]
    [InlineData("gemini-3.8-flash")]
    public async Task GeminiModelCanChangeWithoutReplacingStoredApiKey(
        string updatedModel)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        const string apiKey = "AIza-model-change-gemini-key-1234567890";
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                apiKey,
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id").GetString());
        var revision = createdDocument.RootElement.GetProperty("revision")
            .GetInt64();
        string originalSecretReference = string.Empty;
        string originalFingerprint = string.Empty;
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections.AsNoTracking().SingleAsync();
            originalSecretReference = connection.SecretReference;
            originalFingerprint = connection.KeyFingerprint;
        });

        var updated = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            new
            {
                provider = AiProviders.GeminiDirect,
                modelId = updatedModel,
                timeoutSeconds = 90,
                concurrencyLimit = 3,
                revision,
                testAndEnable = true,
            });

        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using var updatedDocument = await ReadJsonAsync(updated);
        Assert.Equal(
            updatedModel,
            updatedDocument.RootElement.GetProperty("modelId").GetString());
        Assert.Equal(
            "active",
            updatedDocument.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, application.GeminiClient.ProbeCount);
        Assert.Equal(updatedModel, application.GeminiClient.LastConnection?.ModelId);
        Assert.Equal(1, application.StoredSecretCount);

        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections.AsNoTracking().SingleAsync();
            Assert.Equal(1, connection.CredentialRevision);
            Assert.Equal(originalSecretReference, connection.SecretReference);
            Assert.Equal(originalFingerprint, connection.KeyFingerprint);
            Assert.Equal(apiKey, await application.ReadStoredSecretAsync(
                connection.SecretReference));
            var activeProfiles = await db.AiTaskProfiles
                .AsNoTracking()
                .Where(profile => profile.Active)
                .ToArrayAsync();
            Assert.Equal(4, activeProfiles.Length);
            Assert.All(activeProfiles, profile =>
            {
                Assert.Equal(updatedModel, profile.ModelId);
                Assert.Equal(profile.TaskType == AiTaskTypes.TemplateExtraction ? "medium" : "low", profile.ThinkingLevel);
            });
        });
    }

    [Theory]
    [InlineData(false, "pending_probe", 1)]
    [InlineData(true, "active", 2)]
    public async Task ActiveRemoteBatchDoesNotBlockModelOnlySwitch(
        bool testAndEnable,
        string expectedState,
        int expectedProbeCount)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var (connectionId, revision) =
            await CreateGeminiConnectionWithActiveBatchAsync(application);
        const string updatedModel = "gemini-3.7-flash-preview";

        var response = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            new
            {
                provider = AiProviders.GeminiDirect,
                modelId = updatedModel,
                timeoutSeconds = 90,
                concurrencyLimit = 3,
                revision,
                testAndEnable,
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var responseDocument = await ReadJsonAsync(response);
        Assert.Equal(
            updatedModel,
            responseDocument.RootElement.GetProperty("modelId").GetString());
        Assert.Equal(
            expectedState,
            responseDocument.RootElement.GetProperty("state").GetString());
        Assert.Equal(expectedProbeCount, application.GeminiClient.ProbeCount);
        Assert.Equal(1, application.StoredSecretCount);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(updatedModel, connection.ModelId);
            Assert.Equal(1, connection.CredentialRevision);
            var batch = await db.AiBatches.AsNoTracking().SingleAsync();
            Assert.Equal(GeminiModel, batch.ModelId);
            Assert.Equal(1, batch.ConnectionRevision);
            Assert.Equal("running", batch.State);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveRemoteBatchStillBlocksCredentialReplacement(
        bool testAndEnable)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var (connectionId, revision) =
            await CreateGeminiConnectionWithActiveBatchAsync(application);

        var response = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                "AIza-replacement-gemini-key-1234567890",
                AiProviders.GeminiDirect,
                "gemini-3.7-flash-preview",
                revision,
                testAndEnable));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "AI_KEY_ROTATION_BATCH_IN_PROGRESS",
            await ProblemCodeAsync(response));
        Assert.Equal(1, application.GeminiClient.ProbeCount);
        Assert.Equal(1, application.StoredSecretCount);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(GeminiModel, connection.ModelId);
            Assert.Equal(1, connection.CredentialRevision);
        });
    }

    [Fact]
    public async Task FailedAutomaticGeminiSetupPersistsNothing()
    {
        var failedProbe = new AiCapabilityProbeResult(
            Authentication: false,
            ModelAvailable: true,
            ImageInput: false,
            StructuredOutput: false,
            UsageMetadata: false,
            State: "failed",
            SafeErrorCode: "gemini_authentication_failed",
            Latency: null);
        await using var application = await AiAdminTestApplication.CreateAsync(
            geminiProbe: failedProbe);

        var response = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-invalid-gemini-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("AI_CONNECTION_TEST_FAILED", await ProblemCodeAsync(response));
        Assert.Equal(1, application.GeminiClient.ProbeCount);
        Assert.Equal(0, application.StoredSecretCount);
        await application.WithDatabaseAsync(async db =>
        {
            Assert.Equal(0, await db.AiConnections.CountAsync());
            Assert.Equal(0, await db.AiCapabilityProbes.CountAsync());
            Assert.Equal(0, await db.AiTaskProfiles.CountAsync());
        });
    }

    [Fact]
    public async Task FailedAutomaticGeminiReplacementKeepsOldKeyAndProfilesActive()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        const string originalKey = "AIza-original-gemini-key-1234567890";
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                originalKey,
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id").GetString());
        var revision = createdDocument.RootElement.GetProperty("revision").GetInt64();

        application.GeminiClient.Result = new AiCapabilityProbeResult(
            Authentication: false,
            ModelAvailable: true,
            ImageInput: false,
            StructuredOutput: false,
            UsageMetadata: false,
            State: "failed",
            SafeErrorCode: "gemini_authentication_failed",
            Latency: null);
        var replaced = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                "AIza-bad-replacement-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                revision,
                testAndEnable: true));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, replaced.StatusCode);
        Assert.Equal(1, application.StoredSecretCount);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(1, connection.CredentialRevision);
            Assert.Equal(revision, connection.Revision);
            Assert.Equal("active", connection.State);
            Assert.Equal(originalKey, await application.ReadStoredSecretAsync(
                connection.SecretReference));
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync(
                profile => profile.Active));
        });
    }

    [Fact]
    public async Task AutomaticReplacementRechecksRevisionAfterSlowProbe()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        const string originalKey = "AIza-race-original-key-1234567890";
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                originalKey,
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id").GetString());
        var revision = createdDocument.RootElement.GetProperty("revision").GetInt64();

        application.GeminiClient.BeforeProbeReturnsAsync = async () =>
        {
            application.GeminiClient.BeforeProbeReturnsAsync = null;
            await application.WithDatabaseAsync(async db =>
            {
                var connection = await db.AiConnections.SingleAsync(item =>
                    item.Id == connectionId);
                connection.TimeoutSeconds = 76;
                await db.SaveChangesAsync();
            });
        };
        var replaced = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                "AIza-race-next-key-0987654321",
                AiProviders.GeminiDirect,
                GeminiModel,
                revision,
                testAndEnable: true));

        Assert.Equal(HttpStatusCode.PreconditionFailed, replaced.StatusCode);
        Assert.Equal("REVISION_MISMATCH", await ProblemCodeAsync(replaced));
        Assert.Equal(1, application.StoredSecretCount);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(1, connection.CredentialRevision);
            Assert.Equal(76, connection.TimeoutSeconds);
            Assert.Equal(originalKey, await application.ReadStoredSecretAsync(
                connection.SecretReference));
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync(
                profile => profile.Active));
        });
    }

    [Fact]
    public async Task SuccessfulAutomaticGeminiReplacementAtomicallySwitchesProfilesAndKey()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-first-gemini-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id").GetString());
        var revision = createdDocument.RootElement.GetProperty("revision").GetInt64();

        const string replacementKey =
            "AIza-second-gemini-key-0987654321";
        var replaced = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                replacementKey,
                AiProviders.GeminiDirect,
                GeminiModel,
                revision,
                testAndEnable: true));

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal(1, application.StoredSecretCount);
        Assert.Equal(2, application.GeminiClient.ProbeCount);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(2, connection.CredentialRevision);
            Assert.Equal("active", connection.State);
            Assert.Equal(replacementKey, await application.ReadStoredSecretAsync(
                connection.SecretReference));
            Assert.Equal(2, await db.AiCapabilityProbes.CountAsync());
            Assert.Equal(8, await db.AiTaskProfiles.CountAsync());
            var active = await db.AiTaskProfiles
                .AsNoTracking()
                .Where(profile => profile.Active)
                .ToArrayAsync();
            Assert.Equal(4, active.Length);
            Assert.All(active, profile => Assert.Equal(
                connection.CredentialRevision,
                profile.ConnectionRevision));
        });
    }

    [Fact]
    public async Task SupersededSecretCleanupFailureDoesNotUndoSuccessfulReplacement()
    {
        var secretStore = new ThrowingDeleteSecretStore();
        await using var application = await AiAdminTestApplication.CreateAsync(
            secretStore: secretStore);
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-cleanup-first-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id").GetString());
        var revision = createdDocument.RootElement.GetProperty("revision").GetInt64();

        secretStore.ThrowOnDelete = true;
        const string replacementKey = "AIza-cleanup-next-key-0987654321";
        var replaced = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                replacementKey,
                AiProviders.GeminiDirect,
                GeminiModel,
                revision,
                testAndEnable: true));

        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(2, connection.CredentialRevision);
            Assert.Equal(replacementKey, await application.ReadStoredSecretAsync(
                connection.SecretReference));
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync(
                profile => profile.Active
                    && profile.ConnectionRevision == 2));
        });
    }

    [Fact]
    public async Task RepeatedGeminiConnectionTestSelfHealsWithoutDuplicateProfiles()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-manual-probe-gemini-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = createdDocument.RootElement.GetProperty("id").GetString();

        var first = await application.PostAsync(
            $"/api/v1/admin/ai-connections/{connectionId}:test");
        var second = await application.PostAsync(
            $"/api/v1/admin/ai-connections/{connectionId}:test");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await application.WithDatabaseAsync(async db =>
        {
            Assert.Equal(2, await db.AiCapabilityProbes.CountAsync());
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync());
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync(
                profile => profile.Active
                    && profile.ApprovalState == "capability_passed"));
        });
    }

    [Fact]
    public async Task TransientRecheckReportsFailureButRetainsVerifiedGeminiProfiles()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync("/api/v1/admin/ai-connections",
            ConnectionBody("synthetic-recheck-credential-1234567890", AiProviders.GeminiDirect, GeminiModel, testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = createdDocument.RootElement.GetProperty("id").GetString();
        application.GeminiClient.Result = application.GeminiClient.Result with
        {
            State = "failed", SafeErrorCode = "gemini_provider_unavailable", HttpStatusCode = 503,
            ImageInput = false, StructuredOutput = false,
        };
        var recheck = await application.PostAsync($"/api/v1/admin/ai-connections/{connectionId}:test");
        Assert.Equal(HttpStatusCode.OK, recheck.StatusCode);
        using var result = await ReadJsonAsync(recheck);
        Assert.Equal("failed", result.RootElement.GetProperty("state").GetString());
        Assert.True(result.RootElement.GetProperty("previousConfigurationRetained").GetBoolean());
        using var list = await ReadJsonAsync(await application.GetAsync("/api/v1/admin/ai-connections"));
        var effective = list.RootElement.GetProperty("items")[0].GetProperty("lastCapabilityProbe");
        Assert.Equal("passed", effective.GetProperty("state").GetString());
        Assert.True(effective.GetProperty("imageInput").GetBoolean());
        Assert.True(effective.GetProperty("structuredOutput").GetBoolean());
        await application.WithDatabaseAsync(async db =>
        {
            var stored = await db.AiConnections.AsNoTracking().SingleAsync();
            Assert.Equal("active", stored.State);
            Assert.Equal("passed", stored.LastCapabilityProbeState);
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync(p => p.Active));
            Assert.Equal(1, await db.AiCapabilityProbes.CountAsync(p => p.SafeErrorCode == "gemini_provider_unavailable"));
        });
    }

    [Fact]
    public async Task FailedRecheckMarksExistingProfilesStaleForClients()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-recheck-failure-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id")
            .GetString());

        application.GeminiClient.Result = new AiCapabilityProbeResult(
            Authentication: true,
            ModelAvailable: true,
            ImageInput: true,
            StructuredOutput: true,
            UsageMetadata: false,
            State: "passed",
            SafeErrorCode: "gemini_usage_metadata_missing",
            Latency: null);
        var recheck = await application.PostAsync(
            $"/api/v1/admin/ai-connections/{connectionId}:test");
        Assert.Equal(HttpStatusCode.OK, recheck.StatusCode);

        var profilesResponse = await application.GetAsync(
            "/api/v1/admin/ai-task-profiles");
        Assert.Equal(HttpStatusCode.OK, profilesResponse.StatusCode);
        using var profilesDocument = await ReadJsonAsync(profilesResponse);
        var profiles = profilesDocument.RootElement
            .GetProperty("items")
            .EnumerateArray()
            .ToArray();
        Assert.Equal(4, profiles.Length);
        Assert.All(profiles, profile => Assert.True(
            profile.GetProperty("stale").GetBoolean()));

        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal("blocked", connection.State);
            Assert.Equal(4, await db.AiTaskProfiles.CountAsync(
                profile => profile.Active));
        });
    }

    [Theory]
    [InlineData(AiTaskTypes.TemplateExtraction, false)]
    [InlineData(AiTaskTypes.TemplateExtraction, true)]
    [InlineData(AiTaskTypes.InitialGrading, true)]
    public async Task StartupReconcileReplacesOnlyStaleGeminiProfiles(string task, bool previousThinkingLevel)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-startup-reconcile-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        await application.WithDatabaseAsync(async db =>
        {
            var stale = await db.AiTaskProfiles.SingleAsync(profile =>
                profile.TaskType == task
                && profile.Active);
            if (previousThinkingLevel) stale.ThinkingLevel = task == AiTaskTypes.InitialGrading ? "medium" : "low";
            else
            {
                stale.PromptVersion = "old-prompt";
                stale.PromptContentHash = new string('b', 64);
            }
            await db.SaveChangesAsync();
        });

        Assert.Equal(1, await application.EnsureCurrentProfilesAsync());
        Assert.Equal(0, await application.EnsureCurrentProfilesAsync());
        Assert.Equal(1, application.GeminiClient.ProbeCount);
        await application.WithDatabaseAsync(async db =>
        {
            Assert.Equal(5, await db.AiTaskProfiles.CountAsync());
            var original = await db.AiTaskProfiles.SingleAsync(profile => !profile.Active);
            Assert.Equal(previousThinkingLevel && task == AiTaskTypes.TemplateExtraction ? "low" : "medium", original.ThinkingLevel);
            var active = await db.AiTaskProfiles
                .AsNoTracking()
                .Where(profile => profile.Active)
                .ToArrayAsync();
            Assert.Equal(4, active.Length);
            Assert.All(active, profile =>
            {
                Assert.Equal(profile.TaskType == AiTaskTypes.TemplateExtraction ? "medium" : "low", profile.ThinkingLevel);
                Assert.Equal("test-prompt-v1", profile.PromptVersion);
                Assert.Equal("test-schema-v1", profile.SchemaVersion);
                Assert.Equal(new string('a', 64), profile.PromptContentHash);
            });
        });
    }

    [Theory]
    [InlineData(false, 8192, "low", 32768)]
    [InlineData(true, 8192, "low", 8192)]
    [InlineData(true, 16384, "low", 16384)]
    [InlineData(true, 16384, "medium", 16384)]
    [InlineData(false, 8192, "medium", 8192)]
    public async Task StartupPreservesCustomGradingCeilingsAndUpgradesTheManagedCeiling(
        bool custom, int oldLimit, string oldLevel, int expectedLimit)
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var response = await application.PostAsync("/api/v1/admin/ai-connections",
            ConnectionBody("AIza-local-test-budget-1234567890",
                AiProviders.GeminiDirect, GeminiModel, testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await application.WithDatabaseAsync(async db =>
        {
            var grading = await db.AiTaskProfiles.SingleAsync(p => p.TaskType == AiTaskTypes.InitialGrading);
            Assert.Equal(32_768, grading.MaxOutputTokens);
            if (custom) grading.Name = "Custom grading";
            if (!custom && expectedLimit == oldLimit) grading.AccuracyEvaluationId = "teacher-approved-cap";
            grading.MaxOutputTokens = oldLimit;
            grading.ThinkingLevel = oldLevel;
            await db.SaveChangesAsync();
        });
        var replaced = !custom || oldLevel != "low";
        Assert.Equal(replaced ? 1 : 0, await application.EnsureCurrentProfilesAsync());
        Assert.Equal(0, await application.EnsureCurrentProfilesAsync());
        Assert.Equal(1, application.GeminiClient.ProbeCount);
        await application.WithDatabaseAsync(async db =>
        {
            var profiles = await db.AiTaskProfiles.Where(p => p.TaskType == AiTaskTypes.InitialGrading).ToListAsync();
            var active = Assert.Single(profiles, p => p.Active);
            Assert.Equal("low", active.ThinkingLevel);
            Assert.Equal(expectedLimit, active.MaxOutputTokens);
            if (replaced)
            {
                var historical = Assert.Single(profiles, p => !p.Active);
                Assert.Equal(oldLimit, historical.MaxOutputTokens);
                Assert.Equal(oldLevel, historical.ThinkingLevel);
            }
        });
    }

    [Fact]
    public async Task MediumGradingResolutionSurvivesRecheckAndPromptUpgrade()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync("/api/v1/admin/ai-connections",
            ConnectionBody("synthetic-resolution-test-key-12345", AiProviders.GeminiDirect, GeminiModel,
                testAndEnable: true, initialGradingMediaResolution: "high"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connection = createdDocument.RootElement;
        var path = $"/api/v1/admin/ai-connections/{connection.GetProperty("id").GetString()}";
        var revision = connection.GetProperty("revision").GetInt64();
        var invalid = await application.PutAsync(path, new
        {
            provider = AiProviders.GeminiDirect, modelId = GeminiModel, revision,
            initialGradingMediaResolution = "low", testAndEnable = true,
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(1, application.GeminiClient.ProbeCount);
        var updated = await application.PutAsync(path, new
        {
            provider = AiProviders.GeminiDirect, modelId = GeminiModel, revision,
            initialGradingMediaResolution = "medium", testAndEnable = true,
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        using var saved = await ReadJsonAsync(updated);
        Assert.Equal("medium", saved.RootElement.GetProperty("initialGradingMediaResolution").GetString());
        var rechecked = await application.PostAsync(path + ":test", new { });
        Assert.Equal(HttpStatusCode.OK, rechecked.StatusCode);
        await application.WithDatabaseAsync(async db =>
        {
            var historical = await db.AiTaskProfiles.SingleAsync(profile => !profile.Active);
            Assert.Equal(AiTaskTypes.InitialGrading, historical.TaskType);
            Assert.Equal("high", historical.MediaResolution);
            var current = await db.AiTaskProfiles.SingleAsync(profile =>
                profile.Active && profile.TaskType == AiTaskTypes.InitialGrading);
            Assert.Equal("medium", current.MediaResolution);
            current.PromptVersion = "previous-grading-prompt";
            await db.SaveChangesAsync();
        });
        Assert.Equal(1, await application.EnsureCurrentProfilesAsync());
        await application.WithDatabaseAsync(async db =>
        {
            var active = await db.AiTaskProfiles.Where(profile => profile.Active).ToListAsync();
            Assert.Equal(4, active.Count);
            Assert.All(active, profile => Assert.Equal(
                profile.TaskType == AiTaskTypes.InitialGrading ? "medium" : "high", profile.MediaResolution));
        });
    }

    [Theory]
    [InlineData(null, "medium")]
    [InlineData("high", "high")]
    public async Task OpenRouterTerraActivatesGradingWithChosenResolution(string? selected, string expected)
    {
        await using var app = await AiAdminTestApplication.CreateAsync();
        var created = await app.PostAsync("/api/v1/admin/ai-connections", ConnectionBody(
            "synthetic-terra-resolution-12345", AiProviders.OpenRouter, AiProviderCatalog.OpenRouterTerraModelId,
            testAndEnable: true, initialGradingMediaResolution: selected));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var saved = await ReadJsonAsync(created);
        Assert.Equal(expected, saved.RootElement.GetProperty("initialGradingMediaResolution").GetString());
        await app.WithDatabaseAsync(async db =>
        {
            var profile = await db.AiTaskProfiles.SingleAsync(row => row.Active && row.TaskType == AiTaskTypes.InitialGrading);
            Assert.Equal(expected, profile.MediaResolution);
            Assert.Equal("low", profile.ThinkingLevel);
        });
    }

    [Fact]
    public async Task StartupReconcileDoesNotReplaceManuallyActiveOpenRouterProfile()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var gemini = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-gemini-startup-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, gemini.StatusCode);
        var openRouter = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-startup-key-12345678901234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        Assert.Equal(HttpStatusCode.Created, openRouter.StatusCode);
        using var openRouterDocument = await ReadJsonAsync(openRouter);
        var openRouterConnectionId = Assert.IsType<string>(
            openRouterDocument.RootElement.GetProperty("id").GetString());
        var probe = await application.PostAsync(
            $"/api/v1/admin/ai-connections/{openRouterConnectionId}:test");
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);

        string openRouterProfileId = string.Empty;
        await application.WithDatabaseAsync(async db =>
        {
            var geminiProfile = await db.AiTaskProfiles.SingleAsync(profile =>
                profile.TaskType == AiTaskTypes.TemplateExtraction
                && profile.Active);
            var openRouterProfile = await db.AiTaskProfiles.SingleAsync(profile =>
                profile.TaskType == AiTaskTypes.TemplateExtraction
                && profile.AiConnectionId == openRouterConnectionId);
            geminiProfile.Active = false;
            await db.SaveChangesAsync();
            Assert.Equal("medium", openRouterProfile.ThinkingLevel);
            openRouterProfile.ThinkingLevel = "low";
            openRouterProfile.Active = true;
            openRouterProfile.ActivatedAt = DateTimeOffset.UtcNow;
            openRouterProfile.ActivatedByStaffUserId =
                "01J00000000000000000000000";
            await db.SaveChangesAsync();
            openRouterProfileId = openRouterProfile.Id;
        });

        Assert.Equal(0, await application.EnsureCurrentProfilesAsync());
        await application.WithDatabaseAsync(async db =>
        {
            var activeTemplate = await db.AiTaskProfiles
                .AsNoTracking()
                .SingleAsync(profile =>
                    profile.TaskType == AiTaskTypes.TemplateExtraction
                    && profile.Active);
            Assert.Equal(openRouterProfileId, activeTemplate.Id);
            Assert.Equal(openRouterConnectionId, activeTemplate.AiConnectionId);
            Assert.Equal("low", activeTemplate.ThinkingLevel);
            var usable = await TemplateExtractionAiProfilePolicy.FindCurrentUsableAsync(
                db, new StubPromptBundleCatalog(), AiProviderFeaturePolicy.AllowAll, default);
            Assert.Equal(openRouterProfileId, usable?.Profile.Id);
        });
    }

    [Fact]
    public async Task ReplacingAConnectionKeepsProviderButAllowsModelUpdate()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-openrouter-key-1234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var createdRoot = createdDocument.RootElement;
        var connectionId = createdRoot.GetProperty("id").GetString();
        var revision = createdRoot.GetProperty("revision").GetInt64();
        Assert.False(string.IsNullOrWhiteSpace(connectionId));

        var providerChange = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                "AIza-test-gemini-key-0987654321",
                AiProviders.GeminiDirect,
                GeminiModel,
                revision));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            providerChange.StatusCode);
        Assert.Equal(
            "AI_CONNECTION_PROVIDER_IMMUTABLE",
            await ProblemCodeAsync(providerChange));

        const string updatedModel = "google/gemini-3.1-pro-preview";
        var modelChange = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                "sk-or-test-new-openrouter-key-0987654321",
                AiProviders.OpenRouter,
                updatedModel,
                revision));
        Assert.Equal(HttpStatusCode.OK, modelChange.StatusCode);
        using var updatedDocument = await ReadJsonAsync(modelChange);
        Assert.Equal(
            AiProviders.OpenRouter,
            updatedDocument.RootElement.GetProperty("provider").GetString());
        Assert.Equal(
            updatedModel,
            updatedDocument.RootElement.GetProperty("modelId").GetString());
        Assert.Equal(
            "pending_probe",
            updatedDocument.RootElement.GetProperty("state").GetString());
        Assert.True(
            updatedDocument.RootElement.GetProperty("revision").GetInt64()
                > revision);
    }

    [Fact]
    public async Task ReplacingLegacyMemoryReferenceMigratesWithoutCleanupFailure()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"ooki-ai-endpoint-migration-{Guid.NewGuid():N}");
        var keyRingRoot = Path.Combine(root, "key-ring");
        Directory.CreateDirectory(keyRingRoot);
        var provider = DataProtectionProvider.Create(
            new DirectoryInfo(keyRingRoot),
            configuration => configuration.SetApplicationName(
                "OokiGrader.IntegrationTests.LegacyMigration"));
        var secretStore = new DataProtectionFileAiSecretStore(
            new DataProtectionFileAiSecretStoreOptions
            {
                RootPath = Path.Combine(root, "secrets"),
            },
            provider);

        try
        {
            await using var application = await AiAdminTestApplication.CreateAsync(
                secretStore: secretStore);
            var created = await application.PostAsync(
                "/api/v1/admin/ai-connections",
                ConnectionBody(
                    "sk-or-test-openrouter-key-1234567890",
                    AiProviders.OpenRouter,
                    OpenRouterModel));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using var createdDocument = await ReadJsonAsync(created);
            var connectionId = Assert.IsType<string>(createdDocument.RootElement
                .GetProperty("id")
                .GetString());
            var revision = createdDocument.RootElement
                .GetProperty("revision")
                .GetInt64();

            await application.WithDatabaseAsync(async db =>
            {
                var connection = await db.AiConnections.SingleAsync(
                    item => item.Id == connectionId);
                connection.SecretReference =
                    $"memory-v1/{connectionId}/" +
                    "00000000000000000001.secret";
                await db.SaveChangesAsync();
                revision = connection.Revision;
            });

            const string replacementKey =
                "sk-or-test-persisted-replacement-key-0987654321";
            var replaced = await application.PutAsync(
                $"/api/v1/admin/ai-connections/{connectionId}",
                ConnectionBody(
                    replacementKey,
                    AiProviders.OpenRouter,
                    OpenRouterModel,
                    revision));

            Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
            string? migratedReference = null;
            await application.WithDatabaseAsync(async db =>
            {
                var connection = await db.AiConnections
                    .AsNoTracking()
                    .SingleAsync(item => item.Id == connectionId);
                Assert.Equal(2, connection.CredentialRevision);
                Assert.StartsWith(
                    $"devfile-v1/{connectionId}/",
                    connection.SecretReference,
                    StringComparison.Ordinal);
                migratedReference = connection.SecretReference;
            });
            using var lease = await secretStore.ReadAsync(
                new AiSecretReference(Assert.IsType<string>(migratedReference)));
            Assert.Equal(
                replacementKey,
                Encoding.UTF8.GetString(lease.Utf8Bytes.Span));
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReplacingOpenRouterConnectionIsRejectedWhenFeatureIsDisabled()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-openrouter-key-1234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = createdDocument.RootElement
            .GetProperty("id")
            .GetString();
        var revision = createdDocument.RootElement
            .GetProperty("revision")
            .GetInt64();
        application.DisableOpenRouter();

        var response = await application.PutAsync(
            $"/api/v1/admin/ai-connections/{connectionId}",
            ConnectionBody(
                "sk-or-test-new-openrouter-key-0987654321",
                AiProviders.OpenRouter,
                "google/gemini-3.1-pro-preview",
                revision));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "AI_PROVIDER_FEATURE_DISABLED",
            await ProblemCodeAsync(response));
        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(OpenRouterModel, connection.ModelId);
            Assert.Equal(revision, connection.Revision);
            Assert.Equal(1, connection.CredentialRevision);
        });
    }

    [Fact]
    public async Task OpenRouterPricingUsesSelectedConnectionAndOfficialHost()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-openrouter-key-1234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var invalidSource = await application.PostAsync(
            "/api/v1/admin/pricing-snapshots",
            PricingBody("https://ai.google.dev/gemini-api/docs/pricing"));
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            invalidSource.StatusCode);
        Assert.Equal(
            "AI_PRICING_SNAPSHOT_INVALID",
            await ProblemCodeAsync(invalidSource));

        var saved = await application.PostAsync(
            "/api/v1/admin/pricing-snapshots",
            PricingBody("https://openrouter.ai/models"));
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        using var savedDocument = await ReadJsonAsync(saved);
        Assert.Equal(
            AiProviders.OpenRouter,
            savedDocument.RootElement.GetProperty("provider").GetString());
        Assert.Equal(
            OpenRouterModel,
            savedDocument.RootElement.GetProperty("modelId").GetString());

        var list = await application.GetAsync(
            "/api/v1/admin/pricing-snapshots");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var listDocument = await ReadJsonAsync(list);
        var snapshot = Assert.Single(
            listDocument.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(
            AiProviders.OpenRouter,
            snapshot.GetProperty("provider").GetString());
        Assert.Equal(OpenRouterModel, snapshot.GetProperty("modelId").GetString());
    }

    [Fact]
    public async Task OpenRouterProbeWithoutImageSupportBlocksConnectionAndCreatesNoProfiles()
    {
        var openRouterProbe = new AiCapabilityProbeResult(
            Authentication: true,
            ModelAvailable: true,
            ImageInput: false,
            StructuredOutput: true,
            UsageMetadata: true,
            State: "passed",
            SafeErrorCode: null,
            Latency: TimeSpan.FromMilliseconds(25));
        await using var application = await AiAdminTestApplication.CreateAsync(
            openRouterProbe);
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-openrouter-key-1234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = createdDocument.RootElement
            .GetProperty("id")
            .GetString();

        var probe = await application.PostAsync(
            $"/api/v1/admin/ai-connections/{connectionId}:test");

        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        using var probeDocument = await ReadJsonAsync(probe);
        Assert.Equal(
            "passed",
            probeDocument.RootElement.GetProperty("state").GetString());
        Assert.False(
            probeDocument.RootElement.GetProperty("imageInput").GetBoolean());
        Assert.Equal(1, application.OpenRouterClient.ProbeCount);
        Assert.Equal(
            AiProviderCatalog.OpenRouterBaseAddress,
            application.OpenRouterClient.LastConnection?.BaseAddress);

        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal(AiProviders.OpenRouter, connection.Provider);
            Assert.Equal("blocked", connection.State);
            Assert.Equal("passed", connection.LastCapabilityProbeState);
            Assert.Equal(1, await db.AiCapabilityProbes.CountAsync());
            Assert.Equal(0, await db.AiTaskProfiles.CountAsync());
        });
    }

    [Fact]
    public async Task ProbeWithMissingStoredSecretReturnsActionableConflict()
    {
        await using var application = await AiAdminTestApplication.CreateAsync();
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "sk-or-test-openrouter-key-1234567890",
                AiProviders.OpenRouter,
                OpenRouterModel));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = createdDocument.RootElement
            .GetProperty("id")
            .GetString();
        application.RemoveStoredSecrets();

        var response = await application.PostAsync(
            $"/api/v1/admin/ai-connections/{connectionId}:test");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var responseBody = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(responseBody);
        Assert.Equal(
            "AI_CONNECTION_SECRET_MISSING",
            problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(
            "保存済みのAI APIキーを読み込めません",
            problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(
            "APIキーを再登録し、もう一度接続を確認してください。",
            problem.RootElement.GetProperty("detail").GetString());
        Assert.DoesNotContain("test-secret:", responseBody, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "sk-or-test-openrouter-key",
            responseBody,
            StringComparison.Ordinal);
        Assert.Equal(0, application.OpenRouterClient.ProbeCount);

        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections
                .AsNoTracking()
                .SingleAsync(item => item.Id == connectionId);
            Assert.Equal("pending_probe", connection.State);
            Assert.Equal(0, await db.AiCapabilityProbes.CountAsync());
        });
    }

    private static object ConnectionBody(
        string apiKey,
        string provider,
        string modelId,
        long? revision = null,
        bool testAndEnable = false,
        string? initialGradingMediaResolution = null) => new
        {
            apiKey,
            provider,
            modelId,
            timeoutSeconds = 75,
            concurrencyLimit = 2,
            revision,
            testAndEnable,
            initialGradingMediaResolution,
        };

    private static async Task<(string ConnectionId, long Revision)>
        CreateGeminiConnectionWithActiveBatchAsync(
            AiAdminTestApplication application)
    {
        var created = await application.PostAsync(
            "/api/v1/admin/ai-connections",
            ConnectionBody(
                "AIza-active-batch-gemini-key-1234567890",
                AiProviders.GeminiDirect,
                GeminiModel,
                testAndEnable: true));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDocument = await ReadJsonAsync(created);
        var connectionId = Assert.IsType<string>(createdDocument.RootElement
            .GetProperty("id").GetString());
        var revision = createdDocument.RootElement.GetProperty("revision")
            .GetInt64();

        await application.WithDatabaseAsync(async db =>
        {
            var connection = await db.AiConnections.SingleAsync(
                item => item.Id == connectionId);
            var profile = await db.AiTaskProfiles
                .OrderBy(item => item.TaskType)
                .FirstAsync(item => item.AiConnectionId == connectionId);
            var now = DateTimeOffset.UtcNow;
            db.AiBatches.Add(new AiBatchEntity
            {
                Id = UlidId.New(now),
                Provider = AiProviders.GeminiDirect,
                ModelId = connection.ModelId,
                AiConnectionId = connection.Id,
                ConnectionRevision = connection.CredentialRevision,
                AiTaskProfileId = profile.Id,
                TaskProfileRevision = profile.Revision,
                CompatibilityKey = new string('b', 64),
                ManifestJson = "{}",
                ManifestHash = new string('c', 64),
                DisplayName = $"ooki-test-active-{connection.Id}",
                State = "running",
                SubmissionEpoch = 1,
                CreateAttemptCount = 1,
                ProviderBatchName = $"batches/test-{connection.Id}",
                InputJsonLinesSha256 = new string('d', 64),
                InputJsonLinesBytes = 1,
                RequestCount = 1,
                PendingRequestCount = 1,
                CleanupState = "not_started",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        });

        return (connectionId, revision);
    }

    private static object PricingBody(string sourceUrl) => new
    {
        provider = AiProviders.OpenRouter,
        modelId = OpenRouterModel,
        inputUsdMicrosPerMillionTokens = 250_000,
        outputUsdMicrosPerMillionTokens = 1_500_000,
        thinkingUsdMicrosPerMillionTokens = 0,
        sourceUrl,
    };

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<string?> ProblemCodeAsync(
        HttpResponseMessage response)
    {
        using var document = await ReadJsonAsync(response);
        return document.RootElement.GetProperty("code").GetString();
    }

    private sealed class AiAdminTestApplication : IAsyncDisposable
    {
        public static readonly DateTimeOffset UtcNow = new(
            2026,
            8,
            6,
            4,
            0,
            0,
            TimeSpan.Zero);

        private readonly IHost _host;
        private readonly SqliteConnection _connection;
        private readonly TestProviderFeaturePolicy _featurePolicy;

        private AiAdminTestApplication(
            IHost host,
            SqliteConnection connection,
            ProbeProviderClient geminiClient,
            ProbeProviderClient openRouterClient,
            TestProviderFeaturePolicy featurePolicy)
        {
            _host = host;
            _connection = connection;
            _featurePolicy = featurePolicy;
            GeminiClient = geminiClient;
            OpenRouterClient = openRouterClient;
            Client = host.GetTestClient();
            Client.Timeout = TimeSpan.FromSeconds(5);
        }

        private HttpClient Client { get; }
        public ProbeProviderClient GeminiClient { get; }
        public ProbeProviderClient OpenRouterClient { get; }

        public static async Task<AiAdminTestApplication> CreateAsync(
            AiCapabilityProbeResult? openRouterProbe = null,
            IAiSecretStore? secretStore = null,
            AiCapabilityProbeResult? geminiProbe = null,
            IAiBatchProviderClient? batchProvider = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var geminiClient = new ProbeProviderClient(
                AiProviders.GeminiDirect,
                geminiProbe ?? PassedProbe());
            var openRouterClient = new ProbeProviderClient(
                AiProviders.OpenRouter,
                openRouterProbe ?? PassedProbe());
            secretStore ??= new InMemorySecretStore();
            var featurePolicy = new TestProviderFeaturePolicy();

            var hostBuilder = new HostBuilder()
                .UseEnvironment(Environments.Development)
                .ConfigureWebHost(webBuilder =>
                {
                    webBuilder.UseTestServer();
                    webBuilder.ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddDataProtection();
                        services.AddSingleton<ProtectedCursorCodec>();
                        services.AddSingleton(connection);
                        services.AddSingleton<TimeProvider>(
                            new FixedTimeProvider(UtcNow));
                        services.AddDbContext<OokiGraderDbContext>(
                            options => options.UseSqlite(connection));
                        services.AddSingleton<IAiSecretStore>(secretStore);
                        services.AddSingleton<IAiBatchProviderClient>(batchProvider ?? new GeminiBatchCapabilityProbeTests.ProbeBatchProvider());
                        services.AddSingleton<GeminiBatchCapabilityProbe>();
                        services.AddSingleton<IAiProviderClient>(geminiClient);
                        services.AddSingleton<IAiProviderClient>(openRouterClient);
                        services.AddSingleton<IAiProviderClientResolver>(provider =>
                            new AiProviderClientResolver(
                                provider.GetServices<IAiProviderClient>()));
                        services.AddSingleton<IAiProviderFeaturePolicy>(
                            featurePolicy);
                        services.AddSingleton<IAiPromptBundleCatalog>(
                            new StubPromptBundleCatalog());
                        services
                            .AddAuthentication(
                                TestAuthenticationHandler.SchemeName)
                            .AddScheme<
                                AuthenticationSchemeOptions,
                                TestAuthenticationHandler>(
                                TestAuthenticationHandler.SchemeName,
                                _ => { });
                        services.AddAuthorizationBuilder()
                            .SetFallbackPolicy(
                                new AuthorizationPolicyBuilder(
                                    TestAuthenticationHandler.SchemeName)
                                    .RequireAuthenticatedUser()
                                    .Build())
                            .AddPolicy(
                                "administrator",
                                policy => policy
                                    .AddAuthenticationSchemes(
                                        TestAuthenticationHandler.SchemeName)
                                    .RequireRole("administrator"));
                    });
                    webBuilder.Configure(application =>
                    {
                        application.UseRouting();
                        application.UseAuthentication();
                        application.UseAuthorization();
                        application.UseEndpoints(
                            endpoints => endpoints.MapAiAdminEndpoints());
                    });
                });

            var host = hostBuilder.Build();
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider
                    .GetRequiredService<OokiGraderDbContext>();
                await db.Database.EnsureCreatedAsync()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }

            await host.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return new AiAdminTestApplication(
                host,
                connection,
                geminiClient,
                openRouterClient,
                featurePolicy);
        }

        public void DisableOpenRouter() =>
            _featurePolicy.OpenRouterEnabled = false;

        public void RemoveStoredSecrets() =>
            ((InMemorySecretStore)_host.Services
                .GetRequiredService<IAiSecretStore>())
                .Clear();

        public int StoredSecretCount =>
            ((InMemorySecretStore)_host.Services
                .GetRequiredService<IAiSecretStore>())
                .Count;

        public async Task<string> ReadStoredSecretAsync(string reference)
        {
            var store = _host.Services.GetRequiredService<IAiSecretStore>();
            using var lease = await store.ReadAsync(
                new AiSecretReference(reference));
            return Encoding.UTF8.GetString(lease.Utf8Bytes.Span);
        }

        public Task<HttpResponseMessage> GetAsync(string path) =>
            SendAsync(HttpMethod.Get, path);

        public Task<HttpResponseMessage> PostAsync(
            string path,
            object? body = null) => SendAsync(HttpMethod.Post, path, body);

        public Task<HttpResponseMessage> PutAsync(
            string path,
            object body) => SendAsync(HttpMethod.Put, path, body);

        public async Task WithDatabaseAsync(
            Func<OokiGraderDbContext, Task> action)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider
                .GetRequiredService<OokiGraderDbContext>();
            await action(db);
        }

        public async Task<int> EnsureCurrentProfilesAsync()
        {
            await using var scope = _host.Services.CreateAsyncScope();
            return await AiAdminEndpoints.EnsureCurrentProfilesAsync(
                scope.ServiceProvider.GetRequiredService<OokiGraderDbContext>(),
                scope.ServiceProvider
                    .GetRequiredService<IAiPromptBundleCatalog>(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>(),
                _featurePolicy);
        }

        private async Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add(
                TestAuthenticationHandler.RoleHeader,
                "administrator");
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            return await Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            await _connection.DisposeAsync();
        }

        private static AiCapabilityProbeResult PassedProbe() => new(
            Authentication: true,
            ModelAvailable: true,
            ImageInput: true,
            StructuredOutput: true,
            UsageMetadata: true,
            State: "passed",
            SafeErrorCode: null,
            Latency: TimeSpan.FromMilliseconds(10));
    }

    public sealed class ProbeProviderClient(
        string provider,
        AiCapabilityProbeResult result) : IAiProviderClient
    {
        private int _probeCount;

        public string Provider { get; } = provider;
        public AiCapabilityProbeResult Result { get; set; } = result;
        public Func<Task>? BeforeProbeReturnsAsync { get; set; }
        public int ProbeCount => Volatile.Read(ref _probeCount);
        public AiConnectionSettings? LastConnection { get; private set; }

        public Task<AiProviderResponse> GenerateAsync(
            AiConnectionSettings connection,
            ReadOnlyMemory<byte> credentialUtf8,
            AiProviderRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<AiCapabilityProbeResult> ProbeAsync(
            AiConnectionSettings connection,
            ReadOnlyMemory<byte> credentialUtf8,
            CancellationToken cancellationToken = default)
        {
            LastConnection = connection;
            Interlocked.Increment(ref _probeCount);
            if (BeforeProbeReturnsAsync is not null)
            {
                await BeforeProbeReturnsAsync();
            }

            return Result;
        }
    }

    private sealed class InMemorySecretStore : IAiSecretStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _secrets = new();

        public Task<AiSecretReference> WriteAsync(
            string ownerId,
            long credentialRevision,
            ReadOnlyMemory<char> secret,
            CancellationToken cancellationToken = default)
        {
            var reference = new AiSecretReference(
                $"test-secret:{ownerId}:{credentialRevision}");
            _secrets[reference.Value] = Encoding.UTF8.GetBytes(secret.ToString());
            return Task.FromResult(reference);
        }

        public Task<AiSecretLease> ReadAsync(
            AiSecretReference reference,
            CancellationToken cancellationToken = default)
        {
            if (!_secrets.TryGetValue(reference.Value, out var bytes))
            {
                throw new KeyNotFoundException("Test secret was not found.");
            }

            return Task.FromResult(AiSecretLease.CopyFrom(bytes));
        }

        public Task<bool> DeleteAsync(
            AiSecretReference reference,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_secrets.TryRemove(reference.Value, out _));

        public int Count => _secrets.Count;

        public void Clear() => _secrets.Clear();
    }

    private sealed class ThrowingDeleteSecretStore : IAiSecretStore
    {
        private readonly InMemorySecretStore _inner = new();

        public bool ThrowOnDelete { get; set; }

        public Task<AiSecretReference> WriteAsync(
            string ownerId,
            long credentialRevision,
            ReadOnlyMemory<char> secret,
            CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(
                ownerId,
                credentialRevision,
                secret,
                cancellationToken);

        public Task<AiSecretLease> ReadAsync(
            AiSecretReference reference,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(reference, cancellationToken);

        public Task<bool> DeleteAsync(
            AiSecretReference reference,
            CancellationToken cancellationToken = default) =>
            ThrowOnDelete
                ? throw new IOException("Injected secret cleanup failure.")
                : _inner.DeleteAsync(reference, cancellationToken);
    }

    private sealed class StubPromptBundleCatalog : IAiPromptBundleCatalog
    {
        private static readonly JsonElement Schema =
            JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\"}");

        public AiPromptBundle GetRequired(string taskType) => new(
            taskType,
            "test-prompt-v1",
            "test-schema-v1",
            "Test prompt",
            Schema,
            new string('a', 64));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class TestProviderFeaturePolicy : IAiProviderFeaturePolicy
    {
        public bool OpenRouterEnabled { get; set; } = true;

        public bool IsEnabled(string provider) => provider switch
        {
            AiProviders.GeminiDirect => true,
            AiProviders.OpenRouter => OpenRouterEnabled,
            _ => false,
        };
    }

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(
            options,
            logger,
            encoder)
    {
        public const string SchemeName = "AiAdminConnectionIntegrationTest";
        public const string RoleHeader = "X-Test-Role";
        private const string AdministratorId =
            "01J00000000000000000000000";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers[RoleHeader].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(role))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, AdministratorId),
                    new Claim(ClaimTypes.Name, "ai-admin-test-user"),
                    new Claim(ClaimTypes.Role, role),
                ],
                SchemeName,
                ClaimTypes.Name,
                ClaimTypes.Role);
            return Task.FromResult(
                AuthenticateResult.Success(
                    new AuthenticationTicket(
                        new ClaimsPrincipal(identity),
                        SchemeName)));
        }
    }
}
