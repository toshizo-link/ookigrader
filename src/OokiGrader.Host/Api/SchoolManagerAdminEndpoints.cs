using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Abstractions;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Api;

public static class SchoolManagerAdminEndpoints
{
    private const string SecretOwnerId = "00000000000000000000000001";

    public static IEndpointRouteBuilder MapSchoolManagerAdminEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/admin/school-manager")
            .WithTags("School Manager administration")
            .RequireAuthorization("administrator");
        group.MapGet("/", GetSettingsAsync);
        group.MapPut("/", SaveSettingsAsync);
        group.MapGet("/message-templates", GetMessageTemplatesAsync);
        group.MapPut("/message-templates", SaveMessageTemplatesAsync).Produces<MessageTemplatesResponse>();
        group.MapGet("/deliveries", ListDeliveriesAsync);
        return endpoints;
    }

    private static async Task<IResult> GetSettingsAsync(
        OokiGraderDbContext db,
        CancellationToken cancellationToken)
    {
        var settings = await db.SchoolManagerSettings
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        var counts = await db.GuardianDeliveries
            .AsNoTracking()
            .GroupBy(item => item.State)
            .Select(group => new { State = group.Key, Count = group.Count() })
            .ToArrayAsync(cancellationToken);
        return Results.Ok(new
        {
            configured = settings?.PasswordSecretReference is not null,
            enabled = settings?.Enabled ?? false,
            dryRun = settings?.DryRun ?? true,
            baseUrl = settings?.BaseUrl ?? "https://fsm.flens.jp/",
            username = settings?.Username ?? string.Empty,
            settings?.ActivationStartedAt,
            settings?.LastCredentialTestedAt,
            settings?.LastErrorCode,
            settings?.SafeErrorDetail,
            settingsRevision = settings?.Revision ?? 0,
            deliveries = counts.ToDictionary(item => item.State, item => item.Count),
        });
    }

    private static async Task<IResult> SaveSettingsAsync(
        HttpContext context,
        ClaimsPrincipal principal,
        [FromBody] SaveSchoolManagerSettingsRequest request,
        OokiGraderDbContext db,
        IAiSecretStore secretStore,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!TryValidate(request, out var baseUri, out var error))
        {
            return ApiHelpers.Problem(
                context,
                StatusCodes.Status422UnprocessableEntity,
                "SCHOOL_MANAGER_SETTINGS_INVALID",
                "School Manager の設定を確認してください",
                error!);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.SchoolManagerSettings.SingleOrDefaultAsync(cancellationToken);
        if (request.SettingsRevision is { } revision && revision != (settings?.Revision ?? 0))
            return ApiHelpers.Problem(context, StatusCodes.Status412PreconditionFailed, "REVISION_STALE",
                "配信設定が更新されています", "最新の設定を開き直してください。");
        if (settings?.PasswordSecretReference is not null && string.IsNullOrEmpty(request.Password)
            && !string.Equals(settings.Username, request.Username.Trim(), StringComparison.Ordinal))
            return ApiHelpers.Problem(context, StatusCodes.Status422UnprocessableEntity, "SCHOOL_MANAGER_CREDENTIAL_MISSING",
                "パスワードが必要です", "ログインIDを変更する場合は、新しいIDのパスワードも入力してください。");
        if (request.Enabled
            && string.IsNullOrEmpty(request.Password)
            && settings?.PasswordSecretReference is null)
        {
            return ApiHelpers.Problem(
                context,
                StatusCodes.Status422UnprocessableEntity,
                "SCHOOL_MANAGER_CREDENTIAL_MISSING",
                "School Manager の認証情報が必要です",
                "有効化する前にパスワードを登録してください。");
        }

        var now = timeProvider.GetUtcNow();
        var wasEnabled = settings?.Enabled ?? false;
        var previousReference = settings?.PasswordSecretReference;
        AiSecretReference? newReference = null;
        if (!string.IsNullOrEmpty(request.Password))
        {
            var nextRevision = checked((settings?.CredentialRevision ?? 0) + 1);
            newReference = await secretStore.WriteAsync(
                SecretOwnerId,
                nextRevision,
                request.Password.AsMemory(),
                cancellationToken);
            settings ??= new SchoolManagerSettingsEntity
            {
                Id = "school-manager",
                CreatedAt = now,
            };
            settings.CredentialRevision = nextRevision;
            settings.PasswordSecretReference = newReference.Value;
        }

        settings ??= new SchoolManagerSettingsEntity
        {
            Id = "school-manager",
            CreatedAt = now,
        };
        settings.BaseUrl = baseUri!.AbsoluteUri;
        settings.Username = request.Username.Trim();
        settings.Enabled = request.Enabled;
        settings.DryRun = request.DryRun ?? true;
        if (request.Enabled && !wasEnabled)
        {
            settings.ActivationStartedAt = now;
        }
        else if (!request.Enabled)
        {
            settings.ActivationStartedAt = null;
            var unsent = await db.GuardianDeliveries
                .Where(item => item.State == "pending"
                    || item.State == "ready"
                    || (item.State == "failed" && item.LastErrorCode != "message_send_outcome_unknown"))
                .ToArrayAsync(cancellationToken);
            foreach (var delivery in unsent)
            {
                delivery.State = "canceled";
                delivery.LastErrorCode = "automation_disabled";
                delivery.SafeErrorDetail =
                    "The unsent delivery was canceled when automation was disabled.";
                delivery.UpdatedAt = now;
            }
        }

        settings.LastErrorCode = null;
        settings.SafeErrorDetail = null;
        settings.UpdatedAt = now;
        if (db.Entry(settings).State == EntityState.Detached)
        {
            db.SchoolManagerSettings.Add(settings);
        }

        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Application.Identifiers.UlidId.New(now),
            OccurredAt = now,
            ActorStaffUserId = ApiHelpers.StaffId(principal),
            EventType = "school_manager.settings_updated",
            ObjectType = "school_manager_settings",
            ObjectId = settings.Id,
            Outcome = "succeeded",
            CorrelationId = context.TraceIdentifier,
            SafeMetadataJson = JsonSerializer.Serialize(new
            {
                settings.Enabled,
                settings.DryRun,
                credentialChanged = newReference is not null,
            }),
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (newReference is not null)
            {
                await TryDeleteAsync(secretStore, newReference);
            }

            throw;
        }

        if (newReference is not null
            && previousReference is not null
            && !string.Equals(
                previousReference,
                newReference.Value,
                StringComparison.Ordinal))
        {
            await TryDeleteAsync(secretStore, new AiSecretReference(previousReference));
        }

        return Results.Ok(new
        {
            configured = settings.PasswordSecretReference is not null,
            settings.Enabled,
            settings.DryRun,
            settings.BaseUrl,
            settings.Username,
            settings.ActivationStartedAt,
            settingsRevision = settings.Revision,
        });
    }

    private static async Task<MessageTemplatesResponse> GetMessageTemplatesAsync(
        OokiGraderDbContext db, CancellationToken cancellationToken) =>
        MessageTemplatesResponse.From(await db.GuardianMessageTemplates.AsNoTracking().SingleOrDefaultAsync(cancellationToken)
            ?? new GuardianMessageTemplatesEntity());

    private static async Task<IResult> SaveMessageTemplatesAsync(
        HttpContext context, ClaimsPrincipal principal, [FromBody] MessageTemplatesBody request,
        OokiGraderDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 100
            || request.Title.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
            || !IsValidBody(request.Pass) || !IsValidBody(request.Fail) || !IsValidBody(request.Unconfigured))
        {
            return ApiHelpers.Problem(context, StatusCodes.Status422UnprocessableEntity,
                "MESSAGE_TEMPLATE_INVALID", "文面を保存できませんでした", "件名は1行100文字以内、各本文は2,000文字以内で入力してください。");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var templates = await db.GuardianMessageTemplates.SingleOrDefaultAsync(cancellationToken);
        if (request.Revision != (templates?.Revision ?? 0))
        {
            return ApiHelpers.Problem(context, StatusCodes.Status412PreconditionFailed,
                "REVISION_STALE", "配信文面が更新されています", "最新の文面を読み込み直してから保存してください。");
        }

        if (templates is null)
        {
            templates = new GuardianMessageTemplatesEntity();
            db.GuardianMessageTemplates.Add(templates);
        }
        templates.Title = request.Title.Trim();
        templates.Pass = request.Pass.ReplaceLineEndings("\n");
        templates.Fail = request.Fail.ReplaceLineEndings("\n");
        templates.Unconfigured = request.Unconfigured.ReplaceLineEndings("\n");
        var now = timeProvider.GetUtcNow();
        db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Application.Identifiers.UlidId.New(now),
            OccurredAt = now,
            ActorStaffUserId = ApiHelpers.StaffId(principal),
            EventType = "school_manager.message_templates_updated",
            ObjectType = "guardian_message_templates",
            ObjectId = templates.Id,
            Outcome = "succeeded",
            CorrelationId = context.TraceIdentifier,
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(MessageTemplatesResponse.From(templates));
    }

    private static bool IsValidBody(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.ReplaceLineEndings("\n").Length <= 2_000
        && !value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    public sealed record MessageTemplatesBody(string Title, string Pass, string Fail, string Unconfigured, long Revision);

    public sealed record MessageTemplateDefaults(string Title, string Pass, string Fail, string Unconfigured);

    public sealed record MessageTemplatesResponse(
        string Title, string Pass, string Fail, string Unconfigured, long Revision, MessageTemplateDefaults Defaults)
    {
        internal static MessageTemplatesResponse From(GuardianMessageTemplatesEntity templates)
        {
            var defaults = new GuardianMessageTemplatesEntity();
            return new(templates.Title, templates.Pass, templates.Fail, templates.Unconfigured, templates.Revision,
                new(defaults.Title, defaults.Pass, defaults.Fail, defaults.Unconfigured));
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1309:Use ordinal string comparison",
        Justification = "EF translates this comparison to SQLite using the ID column's binary collation.")]
    private static async Task<IResult> ListDeliveriesAsync(
        int? limit,
        string? status,
        string? before,
        OokiGraderDbContext db,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var query = db.GuardianDeliveries.AsNoTracking();
        if (!string.IsNullOrEmpty(before))
        {
            var anchor = await query.Where(item => item.Id == before).Select(item => new { item.CreatedAt, item.Id })
                .SingleOrDefaultAsync(cancellationToken);
            if (anchor is null) return Results.BadRequest();
            query = query.Where(item => item.CreatedAt < anchor.CreatedAt
                || (item.CreatedAt == anchor.CreatedAt && string.Compare(item.Id, anchor.Id) < 0));
        }
        query = status switch
        {
            null or "" => query,
            "waiting" => query.Where(item => item.State == "pending" || item.State == "ready"),
            "attention" => query.Where(item => item.State == "failed" || item.LastErrorCode == "school_manager_resolution_unconfirmed"),
            _ => query.Where(item => item.State == status),
        };
        var deliveries = await query
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(take + 1)
            .Select(item => new
            {
                item.Id,
                item.Kind,
                item.StudentId,
                studentName = item.Student.DisplayName,
                studentNumber = item.Student.StudentNumber,
                testTitle = item.ResultTitle ?? (item.Submission == null ? null
                    : item.Submission.TestSession.TitleOverride ?? item.Submission.TestSession.TemplateTitleSnapshot
                        ?? item.Submission.TestSession.TemplateVersion.TestTemplate.Title),
                item.SubmissionId,
                item.State,
                item.NotBeforeAt,
                item.AttemptCount,
                item.LastAttemptAt,
                item.LastDryRunAt,
                item.SentAt,
                item.LastErrorCode,
                item.SafeErrorDetail,
                item.CreatedAt,
                item.UpdatedAt,
                item.Revision,
            })
            .ToArrayAsync(cancellationToken);
        return Results.Ok(new { items = deliveries.Take(take), nextCursor = deliveries.Length > take ? deliveries[take - 1].Id : null });
    }

    private static bool TryValidate(
        SaveSchoolManagerSettingsRequest request,
        out Uri? baseUri,
        out string? error)
    {
        baseUri = null;
        error = null;
        if (!Uri.TryCreate(request.BaseUrl, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !string.Equals(parsed.Host, "fsm.flens.jp", StringComparison.OrdinalIgnoreCase)
            || parsed.Port != 443
            || parsed.AbsolutePath != "/")
        {
            error = "接続先は https://fsm.flens.jp/ に固定されています。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Username)
            || request.Username.Length > 200
            || request.Username.Any(char.IsControl))
        {
            error = "ユーザー名を確認してください。";
            return false;
        }

        if (request.Password is { Length: > 4096 }
            || request.Password?.Any(char.IsControl) == true)
        {
            error = "パスワードを確認してください。";
            return false;
        }

        baseUri = new Uri("https://fsm.flens.jp/", UriKind.Absolute);
        return true;
    }

    private static async Task TryDeleteAsync(
        IAiSecretStore secretStore,
        AiSecretReference reference)
    {
        try
        {
            await secretStore.DeleteAsync(reference);
        }
        catch
        {
            // The new database reference remains authoritative. An orphaned
            // encrypted envelope is safer than failing a credential rotation.
        }
    }

    public sealed record SaveSchoolManagerSettingsRequest(
        string BaseUrl,
        string Username,
        string? Password,
        bool Enabled,
        bool? DryRun,
        long? SettingsRevision = null);
}
