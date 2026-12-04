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
    private sealed record SeriesSettingsRequest(string? Name, long? Revision, SeriesDefaults? Defaults);
    private sealed record SeriesDefaults(TestType? TestType, string? Subject, string? GradeLabel,
        AnswerStyle? AnswerStyle, bool? CorrectnessOnly)
    {
        public static SeriesDefaults From(TemplateSeriesEntity series) => new(series.DefaultTestType,
            series.DefaultSubject, series.DefaultGradeLabel, series.DefaultAnswerStyle, series.DefaultCorrectnessOnly);

        public SeriesDefaults Normalize() => this with { Subject = TrimOrNull(Subject), GradeLabel = TrimOrNull(GradeLabel) };

        public void ApplyTo(TemplateSeriesEntity series)
        {
            series.DefaultTestType = TestType;
            series.DefaultSubject = Subject;
            series.DefaultGradeLabel = GradeLabel;
            series.DefaultAnswerStyle = AnswerStyle;
            series.DefaultCorrectnessOnly = CorrectnessOnly;
        }
    }

    private sealed record SeriesSummary(string Id, string Name, long Revision, int TemplateCount,
        TestType? DefaultTestType, string? DefaultSubject, string? DefaultGradeLabel, AnswerStyle? DefaultAnswerStyle,
        bool? DefaultCorrectnessOnly)
    {
        public static SeriesSummary From(TemplateSeriesEntity series, int count) => new(series.Id, series.Name,
            series.Revision, count, series.DefaultTestType, series.DefaultSubject, series.DefaultGradeLabel,
            series.DefaultAnswerStyle, series.DefaultCorrectnessOnly);
    }

    private static async Task<IResult> GetSeriesCatalog(OokiGraderDbContext db, CancellationToken token)
    {
        var items = await db.TemplateSeriesCatalog.AsNoTracking().OrderBy(s => s.Name)
            .Select(s => SeriesSummary.From(s, db.TestTemplates.Count(t => t.TestSeriesName == s.Name)))
            .ToListAsync(token);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> CreateSeries([FromBody] SeriesSettingsRequest request,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token)
    {
        var name = TemplateSeries.NormalizeName(request.Name);
        var defaults = request.Defaults?.Normalize();
        if (ValidateSeries(context, name, defaults) is { } error) return error;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (await db.TemplateSeriesCatalog.AnyAsync(s => s.Name == name, token))
            return DuplicateSeriesName(context);
        var now = clock.GetUtcNow();
        var series = new TemplateSeriesEntity { Id = UlidId.New(now), Name = name! };
        defaults?.ApplyTo(series);
        db.TemplateSeriesCatalog.Add(series);
        AddAudit(db, now, context.User, context, "template_series.created", "template_series", series.Id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        ApiHelpers.SetRevisionEtag(context.Response, series.Revision);
        return Results.Created($"/api/v1/templates/series/catalog/{series.Id}",
            SeriesSummary.From(series, 0));
    }

    private static Task<IResult> UpdateSeries(string seriesId, [FromBody] SeriesSettingsRequest request,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token)
    {
        var name = TemplateSeries.NormalizeName(request.Name);
        var defaults = request.Defaults?.Normalize();
        if (ValidateSeries(context, name, defaults) is { } error) return Task.FromResult(error);
        return ChangeSeries(seriesId, name, defaults, request.Revision, context, db, clock, token);
    }

    private static Task<IResult> DeleteSeries(string seriesId,
        HttpContext context, OokiGraderDbContext db, TimeProvider clock, CancellationToken token) =>
        ChangeSeries(seriesId, null, null, null, context, db, clock, token);

    private static async Task<IResult> ChangeSeries(string id, string? newName, SeriesDefaults? defaults, long? expectedRevision,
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
        var now = clock.GetUtcNow();
        if (newName == previousName)
        {
            if (defaults is not null && defaults != SeriesDefaults.From(series))
            {
                defaults.ApplyTo(series);
                AddAudit(db, now, context.User, context, "template_series.updated", "template_series", id);
                await db.SaveChangesAsync(token);
            }
            var summary = SeriesSummary.From(series, await templates.CountAsync(token));
            await transaction.CommitAsync(token);
            ApiHelpers.SetRevisionEtag(context.Response, series.Revision);
            return Results.Ok(summary);
        }
        if (newName is not null && await db.TemplateSeriesCatalog.AnyAsync(s => s.Name == newName, token))
            return DuplicateSeriesName(context);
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
        {
            series.Name = newName;
            defaults?.ApplyTo(series);
        }
        AddAudit(db, now, context.User, context, newName is null ? "template_series.deleted" : "template_series.renamed", "template_series", id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        if (newName is null) return Results.NoContent();
        ApiHelpers.SetRevisionEtag(context.Response, series.Revision);
        return Results.Ok(SeriesSummary.From(series, count));
    }

    private static IResult? ValidateSeries(HttpContext context, string? name, SeriesDefaults? defaults)
    {
        var error = name is null ? "テストタイプの名前を入力してください。" : TemplateSeries.Validate(name, null, null);
        if (error is not null) return ApiHelpers.Problem(context, 422, "SERIES_NAME_INVALID", "名前を確認してください", error);
        error = defaults switch
        {
            { TestType: { } type } when !Enum.IsDefined(type) => "問題用紙の形式を選び直してください。",
            { Subject: { } subject } when !TemplateGenerationBatchService.IsSupportedSubject(subject) => "教科は算数、国語、理科、社会から選んでください。",
            { GradeLabel: { } grade } when grade is not [>= '1' and <= '6', '年', '生'] => "学年は1年生から6年生のいずれかを選んでください。",
            { AnswerStyle: { } style } when !Enum.IsDefined(style) || defaults.TestType != TestType.Other =>
                "解答形式は、問題用紙の形式が「その他」のときに「通常」か「穴埋め」を選べます。",
            _ => null,
        };
        return error is null ? null : ApiHelpers.Problem(context, 422, "SERIES_DEFAULTS_INVALID", "テストタイプの設定を確認してください", error);
    }

    private static IResult DuplicateSeriesName(HttpContext context) => ApiHelpers.Problem(context, 409,
        "SERIES_NAME_EXISTS", "同じ名前のテストタイプがあります", "登録済みの名前を選ぶか、別の名前を入力してください。");

    private static IResult MissingSeries(HttpContext context) => ApiHelpers.Problem(context, 409,
        "SERIES_MISSING", "テストタイプを選び直してください", TemplateSeriesCatalog.MissingMessage);
}
