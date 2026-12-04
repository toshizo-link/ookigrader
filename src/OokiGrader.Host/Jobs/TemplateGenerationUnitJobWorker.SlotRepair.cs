using System.Globalization;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Preprocessing;

namespace OokiGrader.Host.Jobs;

public sealed partial class TemplateGenerationUnitJobWorker
{
    private const int MaximumSlotRepairs = 5;
    internal const string SlotRepairPurpose = "template_slot_repair";

    private sealed record SlotRepairResult(AttemptResult Selected, int ProviderCalls, bool Replaced);

    private async Task<SlotRepairResult> RepairAnswerSlotsAsync(UnitClaim claim, AttemptResult original,
        DerivedPdfResult media, bool rotationsWereApplied, ReadOnlyMemory<byte> credential, CancellationToken token)
    {
        var draft = original.Extraction.Extraction!;
        if (!HasSlotErrors(draft)) return new(original, 0, false);

        // Keep the configured provider, credentials and data-retention policy for the retry.
        var model = claim.Connection.Provider == AiProviders.OpenRouter
            ? "google/" + AiProviderCatalog.GeminiLightModelId : AiProviderCatalog.GeminiLightModelId;
        var repairClaim = claim with { Connection = claim.Connection with { ModelId = model } };
        var minimumSlots = draft.Pages.ToDictionary(page => page.PageNumber, page => Math.Max(
            page.DetectedAnswerSlotCount, page.Questions.Select(question => question.SourceKey).Distinct().Count()));
        var inventory = string.Join("; ", draft.Pages.Select(page => string.Create(CultureInfo.InvariantCulture,
            $"page {page.PageNumber}: counted {page.DetectedAnswerSlotCount} slots, {page.Questions.Count} scoring rows covering {page.Questions.Sum(q => q.AnswerSlotCount)} slots")));
        var instruction = "Recheck the source from scratch. The previous extraction had inconsistent scoring units or answer slots. "
            + "Inventory every printed answer space on each page, then match each to its question and answer. "
            + "Use continuous per-page ordinals starting at 1, with no gaps or overlaps. Keep all independent subquestions. "
            + "Combine blanks only if the paper scores them together. For embedded blanks show only the target placeholders. "
            + "Return the complete extraction, including untouched pages. Verify the actual paper before changing a count. "
            + "Previous inventory (for locating discrepancies): " + inventory;
        var calls = 0;
        for (var ordinal = 1; ordinal <= MaximumSlotRepairs; ordinal++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var retry = await ExecuteAttemptAsync(repairClaim, media, ordinal + 1, rotationsWereApplied,
                    retryOfRequestId: null, credential, instruction, token).ConfigureAwait(false);
                if (retry.ProviderCallMade) calls++;
                var candidate = retry.Extraction.Extraction;
                if (candidate is not null && !HasSlotErrors(candidate)
                    && candidate.Pages.All(page => page.DetectedAnswerSlotCount >= minimumSlots[page.PageNumber]))
                    return new(retry, calls, true);
            }
            catch (UnitJobException error) when (error.ErrorCode is "TEMPLATE_DRAFT_INVALID"
                or "AI_STRUCTURED_OUTPUT_INVALID" or "ORIENTATION_RESPONSE_INVALID")
            {
                // This attempt already has a ledger entry. A malformed repair must not replace the original draft.
                if (error.ProviderCallMade) calls++;
                continue;
            }
            catch (AiProviderException error) when (ProviderFailureCode(error) == "AI_STRUCTURED_OUTPUT_INVALID")
            {
                calls++;
                continue;
            }
            catch (AiProviderException)
            {
                // Stop on quota, configuration, safety or delivery failures, preserving the editable draft.
                calls++;
                break;
            }
            catch (UnitJobException error) when (error.ErrorCode is "COST_RESERVATION_FAILED"
                or "AI_PRICING_UNAVAILABLE" or "AI_DAILY_BUDGET_LIMIT" or "AI_MONTHLY_BUDGET_LIMIT"
                or "AI_GENERATION_INTERRUPTED" or "SLOT_REPAIR_STOPPED")
            {
                break;
            }
        }
        return new(original, calls, false);
    }

    private static bool HasSlotErrors(ValidatedTemplateExtraction draft) =>
        draft.ReviewIssues.Any(issue => issue.Code == "template.answer_slot_inventory_mismatch")
        || draft.Pages.SelectMany(page => page.Questions).SelectMany(question => question.ReviewIssues)
            .Any(issue => issue.Blocking && issue.Code is "question.duplicate_answer_slot_ordinal"
                or "question.answer_slots_not_separated" or "question.fill_blank_placeholder_invalid");

    private static BuiltTemplateExtractionInstruction WithSlotRepairInstruction(
        BuiltTemplateExtractionInstruction instruction, string? repair) => repair is null ? instruction : instruction with
        {
            UserInstruction = repair + "\n\n" + instruction.UserInstruction,
            Fingerprint = Sha256(instruction.Fingerprint + "\nslot-repair-v1\n" + repair),
        };
}
