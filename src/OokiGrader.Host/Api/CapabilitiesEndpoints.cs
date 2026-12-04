using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Host.Jobs;
using OokiGrader.Host.Services;
using OokiGrader.Infrastructure.Persistence;

namespace OokiGrader.Host.Api;

internal static class CapabilitiesEndpoints
{
    public static IEndpointRouteBuilder MapCapabilitiesEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/capabilities", GetAsync)
            .WithTags("Capabilities");
        return endpoints;
    }

    internal static async Task<RuntimeCapabilities> ReadAsync(
        OokiGraderDbContext db,
        IConfiguration configuration,
        IAiPromptBundleCatalog promptCatalog,
        CancellationToken cancellationToken)
    {
        var profiles = await db.AiTaskProfiles
            .AsNoTracking()
            .Where(profile =>
                profile.Active && profile.AiConnection.Provider == AiProviders.OpenRouter
                && AiTaskProfileRuntimePolicy.ReadyApprovalStates.Contains(
                    profile.ApprovalState))
            .Select(profile => new ReadyProfile(
                profile.TaskType,
                profile.ModelId,
                profile.ConnectionRevision,
                profile.PromptVersion,
                profile.SchemaVersion,
                profile.PromptContentHash,
                profile.AiConnection.Provider,
                profile.AiConnection.EndpointProfile,
                profile.AiConnection.ModelId,
                profile.AiConnection.CredentialRevision,
                profile.AiConnection.State,
                profile.AiConnection.LastCapabilityProbeState))
            .ToArrayAsync(cancellationToken);

        var templateEnabled = configuration.GetValue(
            "Features:Ai.TemplateGeneration",
            false);
        var semanticEnabled = configuration.GetValue(
            "Features:Grading.Semantic",
            false);
        var reportsEnabled = configuration.GetValue(
            "Features:Reports.Pdf",
            false);
        var openRouterEnabled = configuration.GetValue(
            "Features:Ai.OpenRouter",
            false);
        var activeProfile = profiles.FirstOrDefault(profile => profile.TaskType == AiTaskTypes.InitialGrading)
            ?? profiles.FirstOrDefault(profile => profile.TaskType == AiTaskTypes.TemplateExtraction);
        var provider = AiProviders.OpenRouter;
        return new RuntimeCapabilities(
            new RuntimeReportCapabilities(reportsEnabled),
            new RuntimeAiCapabilities(
                Provider: provider,
                ModelId: activeProfile?.ProfileModelId ?? AiProviderRuntime.DefaultModel(provider),
                TemplateGeneration: new RuntimeFeatureCapability(
                    templateEnabled && openRouterEnabled,
                    templateEnabled
                    && openRouterEnabled
                    && profiles.Any(profile => IsReady(
                        profile,
                        AiTaskTypes.TemplateExtraction,
                        promptCatalog.GetRequired(
                            AiTaskTypes.TemplateExtraction),
                        openRouterEnabled))),
                NameTranscription: new RuntimeFeatureCapability(
                    Enabled: openRouterEnabled,
                    Ready: openRouterEnabled
                    && profiles.Any(profile => IsReady(
                        profile,
                        AiTaskTypes.NameTranscription,
                        promptCatalog.GetRequired(
                            AiTaskTypes.NameTranscription),
                        openRouterEnabled))),
                SemanticGrading: new RuntimeFeatureCapability(
                    semanticEnabled && openRouterEnabled,
                    semanticEnabled
                    && openRouterEnabled
                    && profiles.Any(profile => IsReady(
                        profile,
                        AiTaskTypes.InitialGrading,
                        promptCatalog.GetRequired(
                            AiTaskTypes.InitialGrading),
                        openRouterEnabled))),
                GeminiBatch: new RuntimeFeatureCapability(Enabled: false, Ready: false),
                OpenRouterEnabled: openRouterEnabled),
            new RuntimeSafetyCapabilities(
                configuration.GetValue(
                    "Features:Recognition.AutoAssign",
                    false),
                configuration.GetValue(
                    "Features:Grading.AutoFinalize",
                    false)));
    }

    internal static (string Mode, IResult? Error) ResolveGradingMode(string? mode, HttpContext context) =>
        mode is null or "standard" ? ("standard", null) :
            (mode, ApiHelpers.Problem(context, StatusCodes.Status422UnprocessableEntity,
                "TEST_SESSION_GRADING_MODE_INVALID", "採点方法を確認してください",
                "このバージョンではOpenRouterで通常採点します。画面を更新してもう一度お試しください。"));

    private static async Task<IResult> GetAsync(
        OokiGraderDbContext db,
        IConfiguration configuration,
        IAiPromptBundleCatalog promptCatalog,
        CancellationToken cancellationToken)
    {
        var capabilities = await ReadAsync(
            db,
            configuration,
            promptCatalog,
            cancellationToken);
        return Results.Ok(capabilities);
    }

    private static bool IsReady(
        ReadyProfile profile,
        string taskType,
        AiPromptBundle bundle,
        bool openRouterEnabled) =>
        profile.TaskType == taskType
        && profile.ProfileModelId == profile.ConnectionModelId
        && profile.ProfileConnectionRevision
            == profile.ConnectionCredentialRevision
        && openRouterEnabled && profile.Provider == AiProviders.OpenRouter
        && AiProviderCatalog.IsConnectionShapeValid(
            profile.Provider,
            profile.EndpointProfile,
            profile.ConnectionModelId)
        && AiProviderCatalog.SupportsImageTasks(
            profile.Provider,
            profile.ConnectionModelId)
        && profile.ConnectionState == "active"
        && profile.ProbeState == "passed"
        && profile.PromptVersion == bundle.PromptVersion
        && profile.SchemaVersion == bundle.SchemaVersion
        && profile.PromptContentHash == bundle.ContentHash;

    private sealed record ReadyProfile(
        string TaskType,
        string ProfileModelId,
        long ProfileConnectionRevision,
        string PromptVersion,
        string SchemaVersion,
        string PromptContentHash,
        string Provider,
        string EndpointProfile,
        string ConnectionModelId,
        int ConnectionCredentialRevision,
        string ConnectionState,
        string? ProbeState);
}

internal sealed record RuntimeCapabilities(
    RuntimeReportCapabilities Reports,
    RuntimeAiCapabilities Ai,
    RuntimeSafetyCapabilities Safety);

internal sealed record RuntimeReportCapabilities(bool PdfExport);

internal sealed record RuntimeAiCapabilities(
    string Provider,
    string ModelId,
    RuntimeFeatureCapability TemplateGeneration,
    RuntimeFeatureCapability NameTranscription,
    RuntimeFeatureCapability SemanticGrading,
    RuntimeFeatureCapability GeminiBatch,
    bool OpenRouterEnabled);

internal sealed record RuntimeFeatureCapability(bool Enabled, bool Ready);

internal sealed record RuntimeSafetyCapabilities(
    bool AutomaticAssignment,
    bool AutomaticFinalization);
