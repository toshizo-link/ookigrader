using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Ai.Abstractions;
using OokiGrader.Application.Identifiers;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Services;

public sealed class OpenRouterPricingCatalog(HttpClient http)
{
    public async Task<PricingSnapshotEntity?> FetchAsync(string model, DateTimeOffset now, CancellationToken token)
    {
        if (!AiProviderCatalog.IsModelIdValid(AiProviders.OpenRouter, model)) return null;
        var address = new Uri(AiProviderCatalog.OpenRouterBaseAddress, "model/" + model);
        try
        {
            using var response = await http.GetAsync(address, token);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("id", out var id) || !id.ValueEquals(model)
                || !data.TryGetProperty("pricing", out var pricing) || pricing.ValueKind != JsonValueKind.Object
                || !TryRate(pricing, "prompt", out var input) || !TryRate(pricing, "completion", out var output))
                return null;

            // The reservation schema has one rate per token class. Use the highest applicable tier.
            long thinking = output;
            if (!IncludeTier(pricing, ref input, ref output, ref thinking)) return null;
            if (pricing.TryGetProperty("overrides", out var tiers))
            {
                if (tiers.ValueKind != JsonValueKind.Array) return null;
                foreach (var tier in tiers.EnumerateArray())
                    if (!IncludeTier(tier, ref input, ref output, ref thinking)) return null;
            }
            return new PricingSnapshotEntity
            {
                Id = UlidId.New(now), Provider = AiProviders.OpenRouter, ModelId = model,
                InputUsdMicrosPerMillionTokens = input, OutputUsdMicrosPerMillionTokens = Math.Max(output, thinking),
                ThinkingUsdMicrosPerMillionTokens = Math.Max(output, thinking),
                NativePdfContextTokens = NativePdfContextLength(data),
                SourceUrl = address.AbsoluteUri, EffectiveAt = now, CapturedAt = now,
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static int NativePdfContextLength(JsonElement data) =>
        data.TryGetProperty("architecture", out var architecture) && architecture.ValueKind == JsonValueKind.Object
        && architecture.TryGetProperty("input_modalities", out var modalities) && modalities.ValueKind == JsonValueKind.Array
        && modalities.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals("file"))
        && data.TryGetProperty("context_length", out var length) && length.ValueKind == JsonValueKind.Number
        && length.TryGetInt32(out var tokens) && tokens > 0 ? tokens : 0;

    private static bool IncludeTier(JsonElement tier, ref long input, ref long output, ref long thinking)
    {
        if (tier.ValueKind != JsonValueKind.Object
            || !IncludeRate(tier, "prompt", ref input) || !IncludeRate(tier, "completion", ref output)
            || !IncludeRate(tier, "internal_reasoning", ref thinking)) return false;
        // Flat request and image charges cannot be represented by a token-only snapshot.
        long flat = 0;
        return IncludeRate(tier, "request", ref flat) && IncludeRate(tier, "image", ref flat) && flat == 0;
    }

    private static bool IncludeRate(JsonElement obj, string key, ref long maximum)
    {
        if (!obj.TryGetProperty(key, out _)) return true;
        if (!TryRate(obj, key, out var rate)) return false;
        maximum = Math.Max(maximum, rate);
        return true;
    }

    private static bool TryRate(JsonElement pricing, string key, out long microsPerMillion)
    {
        microsPerMillion = 0;
        if (!pricing.TryGetProperty(key, out var field)
            || field.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)
            || !decimal.TryParse(field.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var usdPerToken)
            || usdPerToken < 0 || usdPerToken >= long.MaxValue / 1_000_000_000_000m) return false;
        microsPerMillion = (long)decimal.Ceiling(usdPerToken * 1_000_000_000_000m);
        return true;
    }
}

internal readonly record struct BudgetPriceLookup(bool CanFetch, PricingSnapshotEntity? CatalogPrice)
{
    public static async Task<T> PrepareAsync<T>(OpenRouterPricingCatalog? catalog, TimeProvider time,
        Func<BudgetPriceLookup, Task<T>> prepare, CancellationToken token)
    {
        try
        {
            return await prepare(new(catalog is not null, null)).ConfigureAwait(false);
        }
        catch (MissingPrice missing) when (catalog is not null)
        {
            // Preparation has released the write transaction. Re-check price, budget and lease after the fetch.
            var price = await catalog.FetchAsync(missing.Model, time.GetUtcNow(), token).ConfigureAwait(false);
            return await prepare(new(false, price)).ConfigureAwait(false);
        }
    }

    public async Task<PricingSnapshotEntity?> FindAsync(OokiGraderDbContext db, string provider, string model,
        bool priceRequired, DateTimeOffset now, CancellationToken token, bool useNativePdfLimit = false)
    {
        var cached = await db.PricingSnapshots
            .Where(item => item.Provider == provider && item.ModelId == model && item.EffectiveAt <= now)
            .OrderByDescending(item => item.EffectiveAt).ThenByDescending(item => item.CapturedAt)
            .ThenByDescending(item => item.Id).FirstOrDefaultAsync(token).ConfigureAwait(false);
        if (!priceRequired || provider != AiProviders.OpenRouter) return cached;
        if (cached is not null && (!useNativePdfLimit || cached.NativePdfContextTokens.HasValue)) return cached;
        if (CanFetch) throw new MissingPrice(model);
        if (CatalogPrice?.ModelId != model) return cached;
        if (cached is not null)
        {
            cached.NativePdfContextTokens = CatalogPrice.NativePdfContextTokens;
            return cached;
        }
        db.PricingSnapshots.Add(CatalogPrice);
        return CatalogPrice;
    }

    private sealed class MissingPrice(string model) : Exception
    {
        public string Model { get; } = model;
    }
}
