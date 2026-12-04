using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Domain.Templates;
using OokiGrader.Host.Observability;
using OokiGrader.Host.Services;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Jobs;

public sealed partial class TemplateGenerationUnitJobWorker
{
    private const string AnswerReviewPurpose = "template_answer_review";

    private record PaidUnitAttempt(string RequestId, PricingInfo? Pricing, long UsdToJpyMicros);

    private sealed record UnitDispatch(
        string Id, string Key, string Purpose, int AttemptNumber, string InputHash,
        string? RetryOfRequestId, int MaxOutputTokens, string Instruction, int MediaBytes);

    private sealed record ReviewPreparation(PaidUnitAttempt? Paid, string? SavedPatch);

    private async Task<(ValidatedTemplateExtraction Extraction, int ProviderCalls)> ReviewAnswersAsync(
        UnitClaim claim,
        ValidatedTemplateExtraction extraction,
        string extractionRequestId,
        IReadOnlyList<AiMediaPart> media,
        int totalPasses,
        ReadOnlyMemory<byte> credentialUtf8,
        CancellationToken cancellationToken)
    {
        if (totalPasses == 1 || !HaikuTemplateAnswerReview.IsEligible(
            claim.Connection.Provider, claim.Connection.ModelId, extraction))
            return (extraction, 0);

        var providerCalls = 0;
        for (var ordinal = 1; ordinal < totalPasses; ordinal++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = HaikuTemplateAnswerReview.TryBuildRequest(
                "pending", extraction, media, claim.MaxOutputTokens, claim.MediaResolution);
            if (request is null)
                return (HaikuTemplateAnswerReview.MarkReviewInputTooLarge(extraction), providerCalls);
            // The exact draft and source are part of the identity, even when two successive reviews make no edits.
            var fingerprint = BindInputToConnection(Sha256(JsonSerializer.Serialize(new
            {
                extractionRequestId,
                ordinal,
                draft = Sha256(JsonSerializer.Serialize(extraction, JsonOptions)),
                request.PromptVersion,
                request.SchemaVersion,
                request.SystemInstruction,
                request.UserInstruction,
                request.ResponseJsonSchema,
                request.MaxOutputTokens,
                request.MediaResolution,
                request.ThinkingLevel,
                media = media.Select(part => new { part.MimeType, part.Sha256 }),
            }, JsonOptions)), claim);
            var prefix = GetGenerationRunRequestKeyPrefix(claim.JobId);
            var suffix = $"answer_review_{ordinal}_{fingerprint}";
            request = request with { RequestKey = prefix + suffix };
            var preparation = await BudgetPriceLookup.PrepareAsync(_pricingCatalog, _timeProvider,
                lookup => PrepareAnswerReviewAsync(claim, request, ordinal, suffix, lookup, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (preparation.SavedPatch is not null)
            {
                using var saved = JsonDocument.Parse(preparation.SavedPatch);
                extraction = HaikuTemplateAnswerReview.Apply(extraction, saved.RootElement);
                continue;
            }

            var paid = preparation.Paid!;
            AiProviderResponse response;
            try
            {
                TemplateGenerationMetrics.ExtractionCallDispatched(claim.Profile, claim.Connection.Provider, claim.Connection.ModelId);
                response = await _providerResolver.GetRequired(claim.Connection.Provider)
                    .GenerateAsync(claim.Connection, credentialUtf8, request, cancellationToken)
                    .ConfigureAwait(false);
                providerCalls++;
            }
            catch (AiProviderException exception)
            {
                await PersistProviderFailureAsync(paid, exception, cancellationToken).ConfigureAwait(false);
                throw;
            }

            string patchJson;
            try
            {
                if (!AiResponseMetadataValidator.IsAccepted(response, claim.Connection.Provider, claim.Connection.ModelId)
                    || response.StructuredOutput.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Invalid review response");
                patchJson = response.StructuredOutput.GetRawText();
                if (patchJson.Length > _options.MaximumStoredResponseCharacters)
                    throw new InvalidDataException("Review response exceeds storage limit");
                extraction = HaikuTemplateAnswerReview.Apply(extraction, response.StructuredOutput);
            }
            catch (InvalidDataException exception)
            {
                await PersistInvalidAttemptAsync(paid, response, "AI_STRUCTURED_OUTPUT_INVALID", cancellationToken)
                    .ConfigureAwait(false);
                throw new UnitJobException("AI_STRUCTURED_OUTPUT_INVALID", exception);
            }

            await PersistAttemptSuccessAsync(paid, response, patchJson, cancellationToken).ConfigureAwait(false);
        }

        return (extraction, providerCalls);
    }

    private Task<ReviewPreparation> PrepareAnswerReviewAsync(UnitClaim claim, AiProviderRequest request,
        int ordinal, string suffix, BudgetPriceLookup lookup, CancellationToken cancellationToken) =>
        _writeCoordinator.ExecuteAsync(async token =>
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(token).ConfigureAwait(false);
            await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
            var job = await LoadOwnedJobAsync(db, claim.JobId, token).ConfigureAwait(false);
            var unit = await db.TemplateGenerationUnits.SingleOrDefaultAsync(item => item.Id == claim.UnitId, token)
                .ConfigureAwait(false);
            if (unit is null || unit.ExtractionJobId != job.Id || job.LeaseOwner != _workerId
                || unit.Status is not (TemplateGenerationUnitStatus.Generating or TemplateGenerationUnitStatus.RetryingAfterRotation))
                throw new UnitJobException("SOURCE_CHANGED");

            // Attempts 1 and 2 are reserved for extraction and legacy orientation retries.
            var attemptNumber = 2 + ordinal;
            var unitReviews = db.AiRequests.AsNoTracking().Where(item => item.EntityType == "template_generation_unit"
                && item.EntityId == unit.Id && item.Purpose == AnswerReviewPurpose && item.AttemptNumber == attemptNumber);
            var runPrefix = GetGenerationRunRequestKeyPrefix(claim.JobId);
            var existing = await unitReviews.FirstOrDefaultAsync(item => item.RequestKey.StartsWith(runPrefix), token)
                .ConfigureAwait(false);
            var currentRun = existing is not null;
            if (existing is null && claim.PreviousFailedJobId is not null)
            {
                existing = await unitReviews.Where(item => item.State == "succeeded" && item.RequestKey.EndsWith(suffix))
                    .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
                    .FirstOrDefaultAsync(token).ConfigureAwait(false);
            }

            if (existing is not null)
            {
                if (!existing.RequestKey.EndsWith(suffix, StringComparison.Ordinal))
                    throw new UnitJobException("SOURCE_CHANGED");
                if (existing.State == "succeeded")
                {
                    var json = existing.ValidatedResponseJson;
                    if (json is null || json.Length > _options.MaximumStoredResponseCharacters || existing.AcceptedResponseHash != Sha256(json))
                        throw new UnitJobException("AI_STRUCTURED_OUTPUT_INVALID");
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    return new ReviewPreparation(null, json);
                }
                if (currentRun)
                    throw new UnitJobException(existing.State == "dispatching" ? "AI_GENERATION_INTERRUPTED"
                        : existing.ErrorCode ?? "TEMPLATE_EXTRACTION_FAILED");
            }

            if (claim.RecoveryOnly) throw new UnitJobException("AI_GENERATION_INTERRUPTED");
            var dispatch = new UnitDispatch(_ids.NewId(), request.RequestKey, AnswerReviewPurpose, attemptNumber,
                Sha256(request.RequestKey), null, request.MaxOutputTokens,
                request.SystemInstruction + request.UserInstruction, request.Media.Sum(part => part.Bytes.Length));
            var paid = await ReserveUnitDispatchAsync(db, job, unit, claim, dispatch, lookup, _timeProvider.GetUtcNow(), token)
                .ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return new ReviewPreparation(paid, null);
        }, cancellationToken);

    private async Task<PaidUnitAttempt> ReserveUnitDispatchAsync(
        OokiGraderDbContext db, BackgroundJobEntity job, TemplateGenerationUnitEntity unit,
        UnitClaim claim, UnitDispatch dispatch, BudgetPriceLookup lookup, DateTimeOffset now, CancellationToken token)
    {
        var budget = await db.AiBudgetPolicies.AsNoTracking().SingleOrDefaultAsync(item => item.Id == "default", token)
            .ConfigureAwait(false);
        var pricing = await lookup.FindAsync(db, claim.Connection.Provider, claim.Connection.ModelId,
            budget?.Active == true, now, token, useNativePdfLimit: true).ConfigureAwait(false);
        var reservedUsdMicros = pricing is null ? 0
            : EstimateMaximumCost(pricing, dispatch.MaxOutputTokens, dispatch.Instruction, dispatch.MediaBytes);
        var usageWindow = await GetUsageWindowAsync(db, now, token).ConfigureAwait(false);
        if (budget?.Active == true)
        {
            if (pricing is null) throw new UnitJobException("AI_PRICING_UNAVAILABLE");
            var spend = await GetCommittedSpendAsync(db, usageWindow, token).ConfigureAwait(false);
            if (WouldExceedHardLimit(spend.DailyUsdMicros, reservedUsdMicros, budget.DailyHardUsdMicros))
                throw new UnitJobException("AI_DAILY_BUDGET_LIMIT");
            if (WouldExceedHardLimit(spend.MonthlyUsdMicros, reservedUsdMicros, budget.MonthlyHardUsdMicros))
                throw new UnitJobException("AI_MONTHLY_BUDGET_LIMIT");
        }

        var parentRequestId = dispatch.RetryOfRequestId;
        if (dispatch.AttemptNumber == 1 && parentRequestId is null)
        {
            var runPrefix = GetGenerationRunRequestKeyPrefix(claim.JobId);
            parentRequestId = await db.AiRequests.AsNoTracking()
                .Where(item => item.EntityType == "template_generation_unit" && item.EntityId == unit.Id
                    && item.Purpose == AiTaskTypes.TemplateExtraction && !item.RequestKey.StartsWith(runPrefix)
                    && !db.AiRequests.Any(candidate => candidate.RetryOfAiRequestId == item.Id))
                .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id)
                .Select(item => item.Id).FirstOrDefaultAsync(token).ConfigureAwait(false);
        }

        db.AiRequests.Add(new AiRequestEntity
        {
            Id = dispatch.Id, RequestKey = dispatch.Key,
            AiTaskProfileId = claim.TaskProfileId, TaskProfileRevision = claim.TaskProfileRevision,
            Purpose = dispatch.Purpose, EntityType = "template_generation_unit", EntityId = unit.Id,
            EntityRevision = unit.Revision, InputManifestHash = dispatch.InputHash,
            AttemptNumber = dispatch.AttemptNumber, RetryOfAiRequestId = parentRequestId,
            State = "dispatching", DispatchAttempt = 1, PossibleDuplicate = false,
            CreatedAt = now, UpdatedAt = now, DispatchedAt = now,
        });
        db.AiBudgetReservations.Add(new AiBudgetReservationEntity
        {
            Id = _ids.NewId(), AiRequestId = dispatch.Id,
            UsageDay = usageWindow.Day, UsageMonth = usageWindow.Month,
            ReservedUsdMicros = reservedUsdMicros, ActualUsdMicros = 0, State = "reserved", CreatedAt = now,
        });
        var progress = dispatch.AttemptNumber switch { 1 => 4_000, 2 => 7_000, _ => 8_000 };
        job.ProgressBasisPoints = Math.Max(job.ProgressBasisPoints, progress);
        var requestTimeout = claim.Connection.RequestTimeout(AiTaskTypes.TemplateExtraction);
        var dispatchLease = requestTimeout + requestTimeout + TimeSpan.FromMinutes(1);
        job.LeaseExpiresAt = now.Add(dispatchLease > _options.LeaseDuration ? dispatchLease : _options.LeaseDuration);
        await db.SaveChangesAsync(token).ConfigureAwait(false);
        return new PaidUnitAttempt(dispatch.Id,
            pricing is null ? null : new PricingInfo(pricing.Id, pricing.InputUsdMicrosPerMillionTokens,
                pricing.OutputUsdMicrosPerMillionTokens, pricing.ThinkingUsdMicrosPerMillionTokens),
            budget?.UsdToJpyMicros ?? 150_000_000);
    }
}
