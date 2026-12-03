using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Abstractions;
using OokiGrader.Application.Identifiers;
using OokiGrader.Host.Reports;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;
using OokiGrader.Reports.Pdf;
using OokiGrader.SchoolManager.Delivery;

namespace OokiGrader.Host.SchoolManager;

public sealed class GuardianDeliveryProcessor(
    IDbContextFactory<OokiGraderDbContext> dbContextFactory,
    IWriteCoordinator writeCoordinator,
    IContentStore contentStore,
    IAiSecretStore secretStore,
    ISchoolManagerClient schoolManagerClient,
    TimeProvider timeProvider)
{
    private const int MaximumAttachmentBytes = 25 * 1024 * 1024;
    private const string UnknownSendDetail =
        "送信結果を確認できません。自動再送は行いません。School Managerの送信済みメッセージを確認してください。";
    private const string ResolutionUnconfirmedCode = "school_manager_resolution_unconfirmed";
    private const string ResolutionUnconfirmedDetail =
        "メッセージは送信済みです。スクマネで送信済みのメッセージを開き、状況が「対応中」の場合は「解決済」に変更してください。";

    internal Task<bool> RecoverInterruptedSendsAsync(CancellationToken cancellationToken) =>
        writeCoordinator.ExecuteAsync(async token =>
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(token)
                .ConfigureAwait(false);
            var interrupted = await db.GuardianDeliveries.Where(item => item.State == "sending")
                .ToArrayAsync(token).ConfigureAwait(false);
            if (interrupted.Length == 0)
            {
                return false;
            }

            var now = timeProvider.GetUtcNow();
            foreach (var item in interrupted)
            {
                item.State = "failed";
                item.LastErrorCode = "message_send_outcome_unknown";
                item.SafeErrorDetail = UnknownSendDetail;
                item.UpdatedAt = now;
                db.AuditEvents.Add(DeliveryAudit(item, now, "guardian_delivery.failed", item.LastErrorCode));
            }

            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    public async Task<bool> ProcessNextAsync(
        CancellationToken cancellationToken = default)
    {
        if (await PromoteOrFailWaitingResultAsync(cancellationToken)
            .ConfigureAwait(false))
        {
            return true;
        }

        await using var db = await dbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        var settings = await db.SchoolManagerSettings
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (settings is not { Enabled: true }
            || settings.PasswordSecretReference is null)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow();
        var delivery = await LoadNextAsync(db, settings.DryRun, now, cancellationToken)
            .ConfigureAwait(false);
        if (delivery is null)
        {
            return false;
        }

        if (delivery.Kind == "pass_fail_table")
        {
            var lastSent = await db.GuardianDeliveries
                .AsNoTracking()
                .Where(item => item.StudentId == delivery.StudentId
                    && item.Kind == "pass_fail_table"
                    && (item.State == "sent"
                        || item.State == "sending"
                        || item.LastErrorCode == "message_send_outcome_unknown"))
                .OrderByDescending(item => item.SentAt ?? item.LastAttemptAt)
                .Select(item => item.SentAt ?? item.LastAttemptAt)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            var allowedAt = GuardianDeliverySchedule.NextPassFailNotBefore(
                now,
                lastSent);
            if (allowedAt > now)
            {
                await RescheduleAsync(delivery.Id, allowedAt, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
        }

        byte[] attachment;
        try
        {
            attachment = await ReadAttachmentAsync(delivery, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is FileNotFoundException
                or InvalidDataException
                or UnauthorizedAccessException)
        {
            await FailAsync(
                    delivery.Id,
                    "delivery_attachment_unavailable",
                    "The verified PDF attachment is unavailable.",
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        var clientInvoked = false;
        try
        {
            var message = await TryStartAttemptAsync(
                    delivery,
                    settings,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
            if (message is null)
            {
                return true;
            }

            using var secret = await secretStore.ReadAsync(
                    new AiSecretReference(settings.PasswordSecretReference),
                    cancellationToken)
                .ConfigureAwait(false);
            var password = Encoding.UTF8.GetString(secret.Utf8Bytes.Span);
            clientInvoked = true;
            var result = await schoolManagerClient.DeliverAsync(
                    new SchoolManagerDeliveryRequest(
                        new Uri(settings.BaseUrl, UriKind.Absolute),
                        new SchoolManagerCredentials(settings.Username, password),
                        delivery.StudentNumber,
                        delivery.StudentDisplayName,
                        message.Title,
                        message.Body,
                        delivery.AttachmentName,
                        attachment,
                        settings.DryRun),
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.DryRun)
            {
                await CompleteDryRunAsync(delivery.Id, now, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                // Persist the confirmed send even if shutdown interrupted the separate status check.
                await CompleteSendAsync(delivery.Id, result, now)
                    .ConfigureAwait(false);
            }
        }
        catch (SchoolManagerClientException exception)
        {
            await FailAsync(
                    delivery.Id,
                    exception.OutcomeUnknown
                        ? "message_send_outcome_unknown"
                        : exception.Code,
                    exception.OutcomeUnknown
                        ? UnknownSendDetail
                        : SafeBrowserFailureDetail(exception.Code),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!clientInvoked && exception is
            (KeyNotFoundException or ArgumentException or InvalidDataException
                or IOException or UnauthorizedAccessException or CryptographicException))
        {
            await FailAsync(
                    delivery.Id,
                    "school_manager_credential_unavailable",
                    "The protected School Manager credential is unavailable.",
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(attachment);
        }

        return true;
    }

    private async Task<bool> PromoteOrFailWaitingResultAsync(
        CancellationToken cancellationToken)
    {
        return await writeCoordinator.ExecuteAsync(async token =>
        {
            await using var db = await dbContextFactory
                .CreateDbContextAsync(token)
                .ConfigureAwait(false);
            var delivery = await db.GuardianDeliveries
                .Include(item => item.ExportRecord)
                .Where(item => item.Kind == "result_pdf" && item.State == "pending"
                    && item.ExportRecord!.RendererVersion == ResultPdfRenderer.CurrentRendererVersion
                    && (item.ExportRecord.State == "verified" || item.ExportRecord.State == "failed"
                        || item.ExportRecord.State == "superseded"))
                .OrderBy(item => item.CreatedAt)
                .ThenBy(item => item.Id)
                .FirstOrDefaultAsync(token)
                .ConfigureAwait(false);
            if (delivery is null || delivery.ExportRecord is null)
            {
                return false;
            }

            if (delivery.ExportRecord.State == "verified")
            {
                delivery.State = "ready";
            }
            else if (delivery.ExportRecord.State is "failed" or "superseded")
            {
                delivery.State = "failed";
                delivery.LastErrorCode = "result_pdf_unavailable";
                delivery.SafeErrorDetail =
                    "The result PDF could not be prepared for guardian delivery.";
            }
            else
            {
                return false;
            }

            delivery.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<DeliveryMaterial?> LoadNextAsync(
        OokiGraderDbContext db,
        bool dryRun,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        return await db.GuardianDeliveries
            .AsNoTracking()
            .Where(item => item.State == "ready"
                && (item.Kind != "result_pdf" || item.ExportRecord!.RendererVersion == ResultPdfRenderer.CurrentRendererVersion)
                && item.NotBeforeAt <= now
                && (!dryRun || item.LastDryRunAt == null))
            .OrderBy(item => item.NotBeforeAt)
            .ThenBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .Select(item => new DeliveryMaterial(
                item.Id,
                item.Kind,
                item.ExportRecordId,
                item.StudentId,
                item.Student.StudentNumber,
                item.Student.DisplayName,
                item.AttachmentName,
                item.Kind == "result_pdf"
                    ? item.ExportRecord!.FileReference!.FileObject.StorageClass
                    : item.FileReference!.FileObject.StorageClass,
                item.Kind == "result_pdf"
                    ? item.ExportRecord!.FileReference!.FileObject.Sha256
                    : item.FileReference!.FileObject.Sha256,
                item.Kind == "result_pdf"
                    ? item.ExportRecord!.FileReference!.FileObject.Bytes
                    : item.FileReference!.FileObject.Bytes,
                item.Kind == "result_pdf"
                    ? item.ExportRecord!.FileReference!.FileObject.Extension
                    : item.FileReference!.FileObject.Extension,
                item.Kind == "result_pdf"
                    ? item.ExportRecord!.FileReference!.FileObject.State
                    : item.FileReference!.FileObject.State))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<byte[]> ReadAttachmentAsync(
        DeliveryMaterial delivery,
        CancellationToken cancellationToken)
    {
        if (delivery.StorageClass != ContentStorageClass.ResultReport.ToString()
            || delivery.State != "available"
            || delivery.Extension != "pdf"
            || delivery.Bytes is <= 4 or > MaximumAttachmentBytes
            || delivery.Sha256.Length != 64)
        {
            throw new InvalidDataException("The delivery PDF metadata is invalid.");
        }

        var locator = new ContentObjectLocator(
            ContentStorageClass.ResultReport,
            delivery.Sha256,
            delivery.Bytes,
            delivery.Extension);
        await using var stream = await contentStore.OpenReadAsync(
                locator,
                cancellationToken)
            .ConfigureAwait(false);
        using var output = new MemoryStream((int)delivery.Bytes);
        await stream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        var bytes = output.ToArray();
        if (bytes.LongLength != delivery.Bytes
            || bytes[0] != (byte)'%'
            || bytes[1] != (byte)'P'
            || bytes[2] != (byte)'D'
            || bytes[3] != (byte)'F'
            || !string.Equals(
                Convert.ToHexString(SHA256.HashData(bytes)),
                delivery.Sha256,
                StringComparison.OrdinalIgnoreCase))
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new InvalidDataException("The delivery PDF failed verification.");
        }

        return bytes;
    }

    private Task<GuardianMessage?> TryStartAttemptAsync(
        DeliveryMaterial material,
        SchoolManagerSettingsEntity settings,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        writeCoordinator.ExecuteAsync<GuardianMessage?>(async token =>
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(token)
                .ConfigureAwait(false);
            // Keep the recipient/source check and the claim atomic with concurrent grading writes.
            await using var transaction = await db.Database.BeginTransactionAsync(token)
                .ConfigureAwait(false);
            var deliveryId = material.Id;
            var delivery = await db.GuardianDeliveries.Include(d => d.ExportRecord)
                .SingleOrDefaultAsync(item => item.Id == deliveryId, token)
                .ConfigureAwait(false);
            if (delivery is null || delivery.State != "ready" || delivery.ExportRecordId != material.ExportRecordId
                || !await db.SchoolManagerSettings.AnyAsync(item => item.Id == settings.Id
                    && item.Enabled && item.Revision == settings.Revision, token).ConfigureAwait(false))
            {
                return null;
            }

            if (delivery.Kind == "result_pdf"
                && await GuardianResultSource.ObsoleteDeliveries(db).AnyAsync(item => item.Id == deliveryId, token)
                    .ConfigureAwait(false))
            {
                GuardianResultSource.Cancel(delivery, now);
                await db.SaveChangesAsync(token).ConfigureAwait(false);
                await transaction.CommitAsync(token).ConfigureAwait(false);
                return null;
            }

            // A corrected or deleted earlier attempt can change this student's history
            // without changing this submission's revision. Check immediately before sending.
            if (delivery.Kind == "result_pdf" && delivery.ExportRecord is { } originalExport)
            {
                var current = await db.Submissions.Where(s => s.Id == delivery.SubmissionId)
                    .Select(s => new { Series = s.TestSession.TemplateVersion.TestTemplate.TestSeriesName, s.FinalizedAt })
                    .SingleAsync(token).ConfigureAwait(false);
                var history = await ResultSeriesHistory.LoadAsync(db, current.Series, delivery.StudentId,
                    current.FinalizedAt!.Value, token).ConfigureAwait(false);
                if (history?.Fingerprint != originalExport.SeriesHistoryFingerprint)
                {
                    var source = await ResultReportSourceLoader.LoadAsync(db, delivery.SubmissionId!, UlidId.New(now),
                        now, includeTeacherComments: false, token).ConfigureAwait(false);
                    await AutomaticResultDeliveryPlanner.RefreshAttachmentAsync(db, delivery, source, now, token)
                        .ConfigureAwait(false);
                    await db.SaveChangesAsync(token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    return null;
                }
            }
            var message = delivery.Kind == "result_pdf"
                ? GuardianResultMessage.Format(delivery,
                    await db.GuardianMessageTemplates.AsNoTracking().SingleOrDefaultAsync(token).ConfigureAwait(false)
                        ?? new GuardianMessageTemplatesEntity())
                : new GuardianMessage("合否表更新のお知らせ", "合否表を更新しました。氏名と生徒IDを除いた、同じクラスの範囲をお送りします。");
            delivery.AttemptCount = checked(delivery.AttemptCount + 1);
            delivery.LastAttemptAt = now;
            delivery.LastErrorCode = null;
            delivery.SafeErrorDetail = null;
            delivery.UpdatedAt = now;
            if (!settings.DryRun)
            {
                delivery.State = "sending";
                if (delivery.Kind == "pass_fail_table")
                {
                    delivery.SentLocalDate = GuardianDeliverySchedule.TokyoDate(now);
                }
            }

            await db.SaveChangesAsync(token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return message;
        }, cancellationToken);

    private Task CompleteDryRunAsync(
        string deliveryId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        UpdateAsync(deliveryId, delivery =>
        {
            if (delivery.State != "ready")
            {
                throw new InvalidOperationException(
                    "The guardian delivery dry run is no longer current.");
            }

            delivery.LastDryRunAt = now;
            delivery.LastErrorCode = null;
            delivery.SafeErrorDetail = null;
        }, cancellationToken, "guardian_delivery.dry_run_verified", "dry_run",
            markSettingsSuccess: true);

    private Task CompleteSendAsync(
        string deliveryId,
        SchoolManagerDeliveryResult result,
        DateTimeOffset now) =>
        UpdateAsync(deliveryId, delivery =>
        {
            if (delivery.State != "sending")
            {
                throw new InvalidOperationException(
                    "The guardian delivery send is no longer current.");
            }

            delivery.State = "sent";
            delivery.SentAt = now;
            delivery.SentLocalDate = GuardianDeliverySchedule.TokyoDate(now);
            delivery.SchoolManagerThreadId = result.ThreadId;
            delivery.LastErrorCode = result.ResolutionConfirmed ? null : ResolutionUnconfirmedCode;
            delivery.SafeErrorDetail = result.ResolutionConfirmed ? null : ResolutionUnconfirmedDetail;
        }, CancellationToken.None, "guardian_delivery.sent",
            result.ResolutionConfirmed ? "school_manager_confirmed" : ResolutionUnconfirmedCode,
            markSettingsSuccess: true);

    private Task FailAsync(
        string deliveryId,
        string errorCode,
        string safeDetail,
        CancellationToken cancellationToken) =>
        UpdateAsync(deliveryId, delivery =>
        {
            if (delivery.State is "sent" or "canceled")
            {
                return;
            }

            delivery.State = "failed";
            delivery.LastErrorCode = errorCode;
            delivery.SafeErrorDetail = safeDetail;
            if (delivery.Kind == "pass_fail_table"
                && errorCode == "message_send_outcome_unknown")
            {
                delivery.SentLocalDate = GuardianDeliverySchedule.TokyoDate(
                    delivery.LastAttemptAt ?? timeProvider.GetUtcNow());
            }
            else if (delivery.Kind == "pass_fail_table")
            {
                delivery.SentLocalDate = null;
            }
        }, cancellationToken, "guardian_delivery.failed", errorCode);

    private Task RescheduleAsync(
        string deliveryId,
        DateTimeOffset notBefore,
        CancellationToken cancellationToken) =>
        UpdateAsync(deliveryId, delivery => delivery.NotBeforeAt = notBefore,
            cancellationToken);

    private Task UpdateAsync(
        string deliveryId,
        Action<GuardianDeliveryEntity> update,
        CancellationToken cancellationToken,
        string? auditEvent = null,
        string? reasonCode = null,
        bool markSettingsSuccess = false) =>
        writeCoordinator.ExecuteAsync(async token =>
        {
            await using var db = await dbContextFactory
                .CreateDbContextAsync(token)
                .ConfigureAwait(false);
            var delivery = await db.GuardianDeliveries
                .SingleAsync(item => item.Id == deliveryId, token)
                .ConfigureAwait(false);
            update(delivery);
            var now = timeProvider.GetUtcNow();
            delivery.UpdatedAt = now;
            if (markSettingsSuccess)
            {
                var settings = await db.SchoolManagerSettings
                    .SingleOrDefaultAsync(token)
                    .ConfigureAwait(false);
                if (settings is not null)
                {
                    settings.LastCredentialTestedAt = now;
                    settings.LastErrorCode = null;
                    settings.SafeErrorDetail = null;
                    settings.UpdatedAt = now;
                }
            }

            if (auditEvent is not null)
            {
                db.AuditEvents.Add(DeliveryAudit(delivery, now, auditEvent, reasonCode));
            }

            await db.SaveChangesAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    private static AuditEventEntity DeliveryAudit(
        GuardianDeliveryEntity delivery, DateTimeOffset now, string eventType, string? reasonCode) => new()
        {
            Id = UlidId.New(now),
            OccurredAt = now,
            EventType = eventType,
            ObjectType = "guardian_delivery",
            ObjectId = delivery.Id,
            Outcome = eventType.EndsWith("failed", StringComparison.Ordinal) ? "failed" : "succeeded",
            ReasonCode = reasonCode,
            SafeMetadataJson = JsonSerializer.Serialize(new { delivery.Kind, delivery.AttemptCount }),
        };

    // Never copy browser errors into the API: they can contain URLs, field values or student data.
    private static string SafeBrowserFailureDetail(string code) => code switch
    {
        "school_manager_browser_start_failed" => "自動配信用ブラウザーを起動できませんでした。",
        "school_manager_login_page_failed" => "スクマネのログイン画面を読み込めませんでした。",
        "school_manager_login_failed" => "スクマネのログインを完了できませんでした。",
        "school_manager_recipient_page_failed" => "メッセージ一覧または宛先選択画面の操作中に停止しました。",
        "school_manager_guardian_page_failed" => "保護者宛先の確認中に停止しました。",
        "school_manager_compose_page_failed" => "メッセージ作成画面への移動中に停止しました。",
        "school_manager_thread_status_failed" => "状況を「解決済」に設定できなかったため、送信を中止しました。",
        "school_manager_attachment_failed" => "PDFの添付中に停止しました。",
        "school_manager_message_prepare_failed" => "本文または送信ボタンの準備中に停止しました。",
        _ => "School Manager delivery stopped before a confirmed send.",
    };

    private sealed record DeliveryMaterial(
        string Id,
        string Kind,
        string? ExportRecordId,
        string StudentId,
        string StudentNumber,
        string StudentDisplayName,
        string AttachmentName,
        string StorageClass,
        string Sha256,
        long Bytes,
        string Extension,
        string State);
}
