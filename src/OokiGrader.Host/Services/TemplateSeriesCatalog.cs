using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Identifiers;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Services;

internal static class TemplateSeriesCatalog
{
    public const string MissingMessage = "選んだテストタイプは変更または削除されました。最新の一覧から選び直してください。";

    // Call inside the template/batch write transaction so a concurrent rename or removal
    // cannot leave a stale assignment. Older clients can still register a name inline.
    public static async Task<bool> PrepareAssignmentAsync(OokiGraderDbContext db, string? name,
        bool requireExisting, DateTimeOffset now, CancellationToken token)
    {
        if (name is null || await db.TemplateSeriesCatalog.AnyAsync(series => series.Name == name, token))
            return true;
        if (requireExisting) return false;
        db.TemplateSeriesCatalog.Add(new TemplateSeriesEntity { Id = UlidId.New(now), Name = name });
        return true;
    }
}
