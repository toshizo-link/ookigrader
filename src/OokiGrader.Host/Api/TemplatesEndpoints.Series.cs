using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Identifiers;
using OokiGrader.Domain.Templates;
using OokiGrader.Host.Services;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Api;

public static partial class TemplatesEndpoints
{
    private sealed record SeriesNameRequest(string? Name, long? Revision);
    private sealed record SeriesSummary(string Id, string Name, long Revision, int TemplateCount);

    private static async Task<IResult> GetSeriesCatalog(OokiGraderDbContext db, CancellationToken token)
    {
        var items = await db.TemplateSeriesCatalog.AsNoTracking().OrderBy(s => s.Name)
            .Select(s => new SeriesSummary(s.Id, s.Name, s.Revision,
                db.TestTemplates.Count(t => t.TestSeriesName == s.Name)))
            .ToListAsync(token);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> CreateSeries([FromBody] SeriesNameRequest request,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token)
    {
        var name = TemplateSeries.NormalizeName(request.Name);
        if (ValidateSeriesName(context, name) is { } error) return error;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (await db.TemplateSeriesCatalog.AnyAsync(s => s.Name == name, token))
            return DuplicateSeriesName(context);
        var now = clock.GetUtcNow();
        var series = new TemplateSeriesEntity { Id = UlidId.New(now), Name = name! };
        db.TemplateSeriesCatalog.Add(series);
        AddAudit(db, now, context.User, context, "template_series.created", "template_series", series.Id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        ApiHelpers.SetRevisionEtag(context.Response, series.Revision);
        return Results.Created($"/api/v1/templates/series/catalog/{series.Id}",
            new SeriesSummary(series.Id, series.Name, series.Revision, 0));
    }

    private static Task<IResult> RenameSeries(string seriesId, [FromBody] SeriesNameRequest request,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token)
    {
        var name = TemplateSeries.NormalizeName(request.Name);
        if (ValidateSeriesName(context, name) is { } error) return Task.FromResult(error);
        return ChangeSeries(seriesId, name, request.Revision, context, db, clock, token);
    }

    private static Task<IResult> DeleteSeries(string seriesId,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token) =>
        ChangeSeries(seriesId, null, null, context, db, clock, token);

    private static async Task<IResult> ChangeSeries(string id, string? newName, long? expectedRevision,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token)
    {
        if (!ApiHelpers.TryReadExpectedRevision(context.Request, expectedRevision, out var expected))
            return RevisionRequired(context);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var series = await db.TemplateSeriesCatalog.SingleOrDefaultAsync(s => s.Id == id, token);
        if (series is null) return Results.NotFound();
        if (series.Revision != expected) return Stale(context, series.Revision);
        var previousName = series.Name;
        var templates = db.TestTemplates.Where(t => t.TestSeriesName == previousName);
        if (newName == previousName)
            return Results.Ok(new SeriesSummary(id, previousName, series.Revision, await templates.CountAsync(token)));
        if (newName is not null && await db.TemplateSeriesCatalog.AnyAsync(s => s.Name == newName, token))
            return DuplicateSeriesName(context);
        var now = clock.GetUtcNow();
        var count = await templates.ExecuteUpdateAsync(set => set
            .SetProperty(t => t.TestSeriesName, newName)
            .SetProperty(t => t.SeriesRound, t => newName == null ? null : t.SeriesRound)
            .SetProperty(t => t.SeriesTerm, t => newName == null ? null : t.SeriesTerm)
            .SetProperty(t => t.Revision, t => t.Revision + 1)
            .SetProperty(t => t.UpdatedAt, now), token);
        await db.TemplateGenerationBatches.Where(b => b.TestSeriesName == previousName)
            .ExecuteUpdateAsync(set => set
                .SetProperty(b => b.TestSeriesName, newName)
                .SetProperty(b => b.SeriesRound, b => newName == null ? null : b.SeriesRound)
                .SetProperty(b => b.SeriesTerm, b => newName == null ? null : b.SeriesTerm)
                .SetProperty(b => b.Revision, b => b.Revision + 1)
                .SetProperty(b => b.UpdatedAt, now), token);
        if (newName is null)
            db.TemplateSeriesCatalog.Remove(series);
        else
            series.Name = newName;
        AddAudit(db, now, context.User, context, newName is null ? "template_series.deleted" : "template_series.renamed", "template_series", id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        if (newName is null) return Results.NoContent();
        ApiHelpers.SetRevisionEtag(context.Response, series.Revision);
        return Results.Ok(new SeriesSummary(id, newName, series.Revision, count));
    }

    private static IResult? ValidateSeriesName(HttpContext context, string? name)
    {
        var error = name is null ? "テストタイプの名前を入力してください。" : TemplateSeries.Validate(name, null, null);
        return error is null ? null : ApiHelpers.Problem(context, 422, "SERIES_NAME_INVALID", "名前を確認してください", error);
    }

    private static IResult DuplicateSeriesName(HttpContext context) => ApiHelpers.Problem(context, 409,
        "SERIES_NAME_EXISTS", "同じ名前のテストタイプがあります", "登録済みの名前を選ぶか、別の名前を入力してください。");

    private static IResult MissingSeries(HttpContext context) => ApiHelpers.Problem(context, 409,
        "SERIES_MISSING", "テストタイプを選び直してください", TemplateSeriesCatalog.MissingMessage);
}
