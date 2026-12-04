using OokiGrader.Host.Middleware;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OokiGrader.Application.Abstractions;
using OokiGrader.Application.Identifiers;
using OokiGrader.Host.Jobs;
using OokiGrader.Infrastructure.Persistence;
using OokiGrader.Infrastructure.Persistence.Entities;

namespace OokiGrader.Host.Api;

public static partial class ReviewEndpoints
{
    private const string NameQueueRoute = "GET:/api/v1/review/name";
    private const string GradingQueueRoute = "GET:/api/v1/review/grading";
    private const string FinalizeQueueRoute = "GET:/api/v1/review/finalize";

    public static IEndpointRouteBuilder MapReviewEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/review")
            .WithTags("Review")
            .RequireAuthorization("review");
        group.MapPost("/group-actions/preview", PreviewGroupAction).RequireAuthorization("teacher");
        group.MapPost("/group-actions", ExecuteGroupAction).RequireAuthorization("teacher").RequireIdempotency();
        group.MapGet("/counts", GetCounts);
        group.MapGet("/groups", GetGroups).RequireAuthorization("teacher");
        group.MapGet("/name", GetNameQueue);
        group.MapGet(
            "/artifacts/{artifactId}/content",
            GetIdentityArtifact);
        group.MapGet(
            "/pages/{pageId}/content",
            GetSubmissionPage);
        group.MapGet("/grading", GetGradingQueue);
        group.MapGet("/grading/groups", GetGradingGroups);
        group.MapGet("/finalize", GetFinalizeQueue);
        return endpoints;
    }

    internal static IQueryable<SubmissionEntity> ReviewQueue(IQueryable<SubmissionEntity> query) =>
        query.Where(s => s.VoidedAt == null && s.FinalizedAt == null && s.TestSession.State != "archived"
            && (s.State == "needs_name_review" || s.State == "needs_grade_review" || s.State == "ready_to_finalize"
                || ((s.State == "failed" || s.State == "needs_attention") && s.AssignedStudentId != null
                    && s.ScanPayloadState == "scan_available")));

    internal static IQueryable<SubmissionEntity> SelectGroupSubmissions(
        OokiGraderDbContext db, string groupBy, string? groupId, string? studentId)
    {
        var query = ReviewQueue(db.Submissions);
        return groupBy switch
        {
            "template" when groupId is not null => query.Where(s => s.TestSession.TemplateVersion.TestTemplateId == groupId
                && (studentId == null || s.AssignedStudentId == studentId)),
            "student" when studentId is null => query.Where(s => s.AssignedStudentId == groupId),
            _ => query.Where(_ => false),
        };
    }

    private static async Task<IResult> GetGroups(
        string? groupBy, string? templateId, OokiGraderDbContext db, CancellationToken cancellationToken)
    {
        if (groupBy is not ("template" or "student") || (templateId is not null && groupBy != "student"))
        {
            return Results.BadRequest();
        }
        var query = templateId is null ? ReviewQueue(db.Submissions)
            : SelectGroupSubmissions(db, "template", templateId, null);
        var byTemplate = groupBy == "template";
        var groups = await query.AsNoTracking().GroupBy(s => new
            {
                Id = byTemplate ? s.TestSession.TemplateVersion.TestTemplateId : s.AssignedStudentId,
                Label = byTemplate ? s.TestSession.TemplateVersion.TestTemplate.Title
                    : s.AssignedStudent == null ? "氏名未確認" : s.AssignedStudent.DisplayName,
                StudentNumber = !byTemplate && s.AssignedStudent != null ? s.AssignedStudent.StudentNumber : null,
            }).Select(g => new
            {
                groupId = g.Key.Id,
                label = g.Key.Label,
                studentNumber = g.Key.StudentNumber,
                submissionCount = g.Count(),
                needsNameReview = g.Count(s => s.State == "needs_name_review"),
                needsGradeReview = g.Count(s => s.State == "needs_grade_review"),
                readyToFinalize = g.Count(s => s.State == "ready_to_finalize"),
                failedCount = g.Count(s => s.State == "failed" || s.State == "needs_attention"),
            }).OrderByDescending(g => g.submissionCount).ThenBy(g => g.label).ThenBy(g => g.groupId)
            .ToListAsync(cancellationToken);
        return Results.Ok(new { items = groups });
    }

    private static async Task<IResult> GetCounts(
        OokiGraderDbContext db,
        CancellationToken cancellationToken)
    {
        var nameCount = await db.Submissions.CountAsync(
            submission => submission.State == "needs_name_review"
                && submission.VoidedAt == null
                && submission.TestSession.State != "archived",
            cancellationToken);
        var pending = await PendingGradeResults(db, null, null, null)
            .GroupBy(_ => 1)
            .Select(g => new { results = g.Count(), questions = g.Select(r => r.QuestionId).Distinct().Count() })
            .SingleOrDefaultAsync(cancellationToken);
        var gradingCount = pending?.results ?? 0;
        var finalizeCount = await db.Submissions.CountAsync(
            submission => submission.State == "ready_to_finalize"
                && submission.VoidedAt == null
                && submission.FinalizedAt == null
                && submission.TestSession.State != "archived",
            cancellationToken);

        return Results.Ok(new
        {
            needsNameReview = nameCount,
            needsGradeReview = gradingCount,
            pendingQuestionCount = pending?.questions ?? 0,
            readyToFinalize = finalizeCount,
            total = checked(checked(nameCount + gradingCount) + finalizeCount),
        });
    }

    private static IQueryable<QuestionResultEntity> PendingGradeResults(OokiGraderDbContext db, string? templateId, string? studentId, string? search)
    {
        var query = db.QuestionResults.AsNoTracking().Where(result => result.ReviewRequired
            && result.ReviewStatus != "resolved"
            && result.GradingRun.Submission.CurrentGradingRunId == result.GradingRunId
            && result.GradingRun.Submission.VoidedAt == null
            && result.GradingRun.Submission.FinalizedAt == null
            && result.GradingRun.Submission.TestSession.State != "archived");
        if (templateId != null) query = query.Where(r => r.Question.TemplateVersion.TestTemplateId == templateId);
        if (studentId != null) query = query.Where(r => r.GradingRun.Submission.AssignedStudentId == studentId);
        if (search != null) query = query.Where(r => r.Question.DisplayLabel.Contains(search)
            || r.Question.QuestionText.Contains(search)
            || r.Question.TemplateVersion.TestTemplate.Title.Contains(search)
            || (r.GradingRun.Submission.TestSession.TitleOverride != null && r.GradingRun.Submission.TestSession.TitleOverride.Contains(search))
            || (r.GradingRun.Submission.AssignedStudent != null && (r.GradingRun.Submission.AssignedStudent.DisplayName.Contains(search)
                || r.GradingRun.Submission.AssignedStudent.StudentNumber.Contains(search))));
        return query;
    }

    private static async Task<IResult> GetGradingGroups(string mode, string? templateId, string? studentId, string? q, string? sort,
        OokiGraderDbContext db, CancellationToken cancellationToken)
    {
        var query = PendingGradeResults(db, templateId, studentId, CursorPagination.TrimToNull(q));
        if (mode == "question")
        {
            var groups = query.GroupBy(r => new { r.QuestionId, r.Question.DisplayLabel, r.Question.OrderIndex,
                    r.Question.TemplateVersionId, r.Question.TemplateVersion.TestTemplate.Title, r.Question.TemplateVersion.VersionNumber })
                .Select(g => new { id = g.Key.QuestionId, label = g.Key.DisplayLabel, testTitle = g.Key.Title,
                    questionText = g.Max(r => r.Question.QuestionText), order = g.Key.OrderIndex,
                    versionNumber = g.Key.VersionNumber, versionId = g.Key.TemplateVersionId, count = g.Count() });
            if (sort is not (null or "question" or "-question" or "test" or "-count")) return Results.BadRequest();
            var ordered = sort switch
            {
                "-count" => groups.OrderByDescending(x => x.count).ThenBy(x => x.testTitle).ThenBy(x => x.order),
                "-question" => groups.OrderByDescending(x => x.order).ThenBy(x => x.testTitle),
                "test" => groups.OrderBy(x => x.testTitle).ThenBy(x => x.versionNumber).ThenBy(x => x.versionId).ThenBy(x => x.order),
                _ => groups.OrderBy(x => x.order).ThenBy(x => x.testTitle),
            };
            return Results.Ok(new { items = await ordered.ThenBy(x => x.id).ToListAsync(cancellationToken) });
        }
        if (mode == "paper")
        {
            var items = await query.GroupBy(r => new { r.GradingRun.SubmissionId, r.GradingRun.Submission.AttemptNumber,
                    Name = r.GradingRun.Submission.AssignedStudent == null ? null : r.GradingRun.Submission.AssignedStudent.DisplayName,
                    Number = r.GradingRun.Submission.AssignedStudent == null ? null : r.GradingRun.Submission.AssignedStudent.StudentNumber,
                    Title = r.GradingRun.Submission.TestSession.TitleOverride ?? r.Question.TemplateVersion.TestTemplate.Title })
                .OrderBy(g => g.Key.Title).ThenBy(g => g.Key.Number).ThenBy(g => g.Key.Name).ThenBy(g => g.Key.AttemptNumber)
                .ThenBy(g => g.Key.SubmissionId)
                .Select(g => new { id = g.Key.SubmissionId, label = g.Key.Name ?? "氏名未確認", testTitle = g.Key.Title,
                    studentNumber = g.Key.Number, attemptNumber = g.Key.AttemptNumber, count = g.Count() }).ToListAsync(cancellationToken);
            return Results.Ok(new { items });
        }
        return Results.BadRequest();
    }

    [SuppressMessage(
        "Globalization",
        "CA1309:Use ordinal string comparison",
        Justification =
            "EF Core translates this predicate to SQLite BINARY collation but cannot translate CompareOrdinal.")]
    private static async Task<IResult> GetNameQueue(
        HttpContext context,
        string? sessionId,
        string? testSessionId,
        string? submissionId,
        string? templateId,
        string? q,
        string? sort,
        string? cursor,
        int? limit,
        int? pageSize,
        OokiGraderDbContext db,
        ProtectedCursorCodec cursorCodec,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(pageSize ?? limit ?? 50, 1, 200);
        var query = db.Submissions
            .AsNoTracking()
            .Where(submission => submission.State == "needs_name_review"
                && submission.AssignedStudentId == null
                && submission.VoidedAt == null
                && submission.TestSession.State != "archived");
        var requestedSessionId = CursorPagination.TrimToNull(
            string.IsNullOrWhiteSpace(testSessionId)
                ? sessionId
                : testSessionId);
        if (requestedSessionId is not null)
        {
            query = query.Where(
                submission => submission.TestSessionId == requestedSessionId);
        }

        var target = CursorPagination.TrimToNull(submissionId);
        if (target is not null)
        {
            query = query.Where(submission => submission.Id == target);
        }

        if (templateId != null) query = query.Where(s => s.TestSession.TemplateVersion.TestTemplateId == templateId);
        var order = sort ?? "oldest";
        if (order is not ("oldest" or "newest" or "test" or "name")) return Results.BadRequest();
        var search = CursorPagination.TrimToNull(q);
        var filterBinding = CursorPagination.Bind(("submissionId", target), ("sessionId", requestedSessionId),
            ("templateId", templateId), ("search", search), ("sort", order));
        if (!CursorPagination.TryRead(context, cursorCodec, cursor, NameQueueRoute, filterBinding,
                out NameQueuePosition position, out var cursorError)) return cursorError!;

        // Extract the OCR fields in SQLite so filtering, ordering and paging use the same values
        // across the whole queue, including older papers without usable recognition evidence.
        var identity = db.Database.SqlQueryRaw<NameQueueIdentity>("""
            SELECT id AS Id,
                CASE WHEN json_valid(assignment_evidence_json) THEN json_extract(assignment_evidence_json, '$.transcription.visibleName') END AS Name,
                CASE WHEN json_valid(assignment_evidence_json) THEN json_extract(assignment_evidence_json, '$.transcription.visibleStudentNumber') END AS Number
            FROM submission
            """);
        var entries = from sheet in query
                      join fields in identity on sheet.Id equals fields.Id
                      select new { Sheet = sheet, Title = sheet.TestSession.TitleOverride ?? sheet.TestSession.TemplateVersion.TestTemplate.Title,
                          Name = fields.Name ?? fields.Number ?? "", fields.Number, sheet.UploadCompletedAt };
        if (search != null) entries = entries.Where(e => e.Title.Contains(search) || e.Name.Contains(search)
            || (e.Number != null && e.Number.Contains(search)) || (e.Sheet.OriginalFileName != null && e.Sheet.OriginalFileName.Contains(search)));
        var total = await entries.CountAsync(cancellationToken);
        if (position != null)
        {
            if (string.IsNullOrEmpty(position.Id) || position.Id.Length > 128) return CursorPagination.Invalid(context);
            if (order is "test" or "name")
            {
                entries = entries.Where(e => string.Compare(order == "test" ? e.Title : e.Name, position.Text) > 0
                    || ((order == "test" ? e.Title : e.Name) == position.Text && string.Compare(e.Sheet.Id, position.Id) > 0));
            }
            else
            {
                var newer = order == "newest";
                entries = entries.Where(e => (newer
                        ? e.UploadCompletedAt < position.Time || (e.UploadCompletedAt == null && position.Time != null)
                        : e.UploadCompletedAt > position.Time || (e.UploadCompletedAt != null && position.Time == null))
                    || (e.UploadCompletedAt == position.Time && string.Compare(e.Sheet.Id, position.Id) > 0));
            }
        }
        var ordered = order switch
        {
            "name" => entries.OrderBy(e => e.Name),
            "test" => entries.OrderBy(e => e.Title),
            "newest" => entries.OrderByDescending(e => e.UploadCompletedAt),
            _ => entries.OrderBy(e => e.UploadCompletedAt),
        };
        var rows = await ordered.ThenBy(e => e.Sheet.Id)
            .Select(e => new { e.Sheet.Id, e.Name, e.Title, e.UploadCompletedAt })
            .Take(take + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > take;
        if (hasMore) rows.RemoveAt(take);
        var ids = rows.Select(row => row.Id).ToArray();
        var sheets = await query.Where(sheet => ids.Contains(sheet.Id)).Include(sheet => sheet.Pages)
            .ToDictionaryAsync(sheet => sheet.Id, cancellationToken);
        var items = rows.Where(row => sheets.ContainsKey(row.Id))
            .Select(row => CreateNameReviewItem(sheets[row.Id], row.Title)).ToArray();
        var last = rows.LastOrDefault();
        var nextCursor = last == null ? null : CursorPagination.Next(cursorCodec, NameQueueRoute, filterBinding, hasMore,
            new NameQueuePosition(last.Id, last.UploadCompletedAt, order == "name" ? last.Name : order == "test" ? last.Title : null));

        return Results.Ok(new
        {
            items,
            nextCursor,
            totalApproximate = total,
        });
    }

    private static async Task<IResult> GetIdentityArtifact(
        HttpContext context,
        string artifactId,
        OokiGraderDbContext db,
        IContentStore contentStore,
        CancellationToken cancellationToken)
    {
        if (!UlidId.IsCanonical(artifactId))
        {
            return Results.NotFound();
        }

        var artifact = await db.SubmissionArtifacts
            .AsNoTracking()
            .Include(item => item.Submission)
            .Include(item => item.FileReference)
                .ThenInclude(reference => reference.FileObject)
            .SingleOrDefaultAsync(
                item => item.Id == artifactId,
                cancellationToken)
            .ConfigureAwait(false);
        if (artifact is null
            || artifact.ArtifactType is not (
                "name_crop" or "student_number_crop")
            || artifact.QuestionId is not null
            || !artifact.ProviderDisclosureAllowed
            || artifact.Submission.State != "needs_name_review"
            || artifact.Submission.AssignedStudentId is not null
            || artifact.Submission.VoidedAt is not null)
        {
            return Results.NotFound();
        }

        var fileObject = artifact.FileReference.FileObject;
        if (artifact.FileReference.OwnerType != "submission_artifact"
            || artifact.FileReference.OwnerId != artifact.Id
            || artifact.FileReference.Purpose != artifact.ArtifactType
            || fileObject.State != "available"
            || fileObject.StorageClass
                != ContentStorageClass.ManagedScanDerived.ToString()
            || fileObject.VerifiedMime is not ("image/png" or "image/jpeg")
            || fileObject.Bytes <= 0)
        {
            return ApiHelpers.Problem(
                context,
                StatusCodes.Status410Gone,
                "IDENTITY_CROP_UNAVAILABLE",
                "氏名欄の画像を表示できません",
                "保存期間または保存領域を管理者に確認してください。");
        }

        var locator = new ContentObjectLocator(
            ContentStorageClass.ManagedScanDerived,
            fileObject.Sha256,
            fileObject.Bytes,
            fileObject.Extension);
        Stream stream;
        try
        {
            stream = await contentStore
                .OpenReadAsync(locator, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return ApiHelpers.Problem(
                context,
                StatusCodes.Status410Gone,
                "IDENTITY_CROP_GONE",
                "氏名欄の画像が見つかりません",
                "保存期間または保存領域を管理者に確認してください。");
        }

        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.ETag = $"\"sha256-{fileObject.Sha256}\"";
        return Results.File(
            stream,
            fileObject.VerifiedMime,
            lastModified: fileObject.VerifiedAt,
            entityTag: null,
            enableRangeProcessing: true);
    }

    private static async Task<IResult> GetSubmissionPage(
        HttpContext context,
        string pageId,
        OokiGraderDbContext db,
        IContentStore contentStore,
        CancellationToken cancellationToken)
    {
        if (!UlidId.IsCanonical(pageId))
        {
            return Results.NotFound();
        }

        var page = await db.SubmissionPages
            .AsNoTracking()
            .Include(item => item.Submission)
            .Include(item => item.NormalizedFileReference)
                .ThenInclude(reference => reference.FileObject)
            .SingleOrDefaultAsync(item => item.Id == pageId, cancellationToken)
            .ConfigureAwait(false);
        if (page is null || page.Submission.VoidedAt is not null)
        {
            return Results.NotFound();
        }

        var reference = page.NormalizedFileReference;
        var fileObject = reference.FileObject;
        if (reference.OwnerType != "submission_page"
            || reference.OwnerId != page.Id
            || reference.Purpose != "normalized_page"
            || fileObject.State != "available"
            || fileObject.StorageClass
                != ContentStorageClass.ManagedScanDerived.ToString()
            || fileObject.VerifiedMime is not ("image/png" or "image/jpeg")
            || fileObject.Bytes <= 0)
        {
            return ApiHelpers.Problem(
                context,
                StatusCodes.Status410Gone,
                "SUBMISSION_PAGE_UNAVAILABLE",
                "答案ページを表示できません",
                "保存期間または保存領域を管理者に確認してください。");
        }

        var locator = new ContentObjectLocator(
            ContentStorageClass.ManagedScanDerived,
            fileObject.Sha256,
            fileObject.Bytes,
            fileObject.Extension);
        Stream stream;
        try
        {
            stream = await contentStore.OpenReadAsync(locator, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return ApiHelpers.Problem(
                context,
                StatusCodes.Status410Gone,
                "SUBMISSION_PAGE_GONE",
                "答案ページが見つかりません",
                "保存期間または保存領域を管理者に確認してください。");
        }

        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.ETag = $"\"sha256-{fileObject.Sha256}\"";
        return Results.File(
            stream,
            fileObject.VerifiedMime,
            lastModified: fileObject.VerifiedAt,
            entityTag: null,
            enableRangeProcessing: true);
    }

    private sealed record NameQueuePosition(string Id, DateTimeOffset? Time, string? Text);
    private sealed record NameQueueIdentity(string Id, string? Name, string? Number);

    internal static string? NameTranscription(SubmissionEntity submission) =>
        submission.State == "needs_name_review"
            ? ParseEvidence(submission.AssignmentEvidenceJson)?.Transcription.VisibleName
            : null;

    private static object CreateNameReviewItem(SubmissionEntity submission, string testTitle)
    {
        var evidence = ParseEvidence(submission.AssignmentEvidenceJson);
        var firstPage = submission.Pages
            .OrderBy(item => item.PageNumber)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        var transcription = evidence?.Transcription.VisibleName
            ?? evidence?.Transcription.VisibleStudentNumber;
        var warnings = BuildIdentityWarnings(evidence)
            .Concat(SubmissionQualityWarnings.Build(
                submission.QualitySummaryJson))
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToArray();
        var candidates = evidence?.Candidates
            .Take(5)
            .Select((candidate, index) => new
            {
                candidate.StudentId,
                candidate.DisplayName,
                candidate.StudentNumber,
                candidate.Kana,
                candidate.ClassLabel,
                rank = index + 1,
                evidence = candidate.Evidence
                    .Select(IdentityEvidenceLabel)
                    .ToArray(),
                confidenceLabel =
                    $"{candidate.RankScore / 100}.{candidate.RankScore % 100:00}",
                candidate.Expected,
                candidate.StudentNumberConflict,
                candidate.NameSimilarityBasisPoints,
            })
            .ToArray()
            ?? [];

        return new
        {
            id = submission.Id,
            submissionId = submission.Id,
            testTitle,
            submission.OriginalFileName,
            sourceRevision = submission.Revision,
            transcription,
            transcribedStudentNumber =
                evidence?.Transcription.VisibleStudentNumber,
            legibility = evidence?.Transcription.Legibility,
            providerConfidenceBasisPoints =
                evidence?.Transcription.ProviderConfidenceBasisPoints,
            nameCropUrl = SubmissionPageUrl(firstPage?.Id),
            studentNumberCropUrl = (string?)null,
            candidates,
            qualityWarnings = warnings,
        };
    }

    private static NameAssignmentEvidence? ParseEvidence(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 16_000)
        {
            return null;
        }

        try
        {
            var evidence =
                JsonSerializer.Deserialize<NameAssignmentEvidence>(json);
            var supported = evidence is not null
                && ((evidence.SchemaVersion == "name_assignment_evidence_v1"
                        && evidence.PipelineVersion
                            == AiNameTranscriptionJobWorker.PipelineVersion)
                    || (evidence.SchemaVersion == "name_assignment_evidence_v2"
                        && evidence.PipelineVersion
                            == AiInitialGradingJobWorker.PipelineVersion));
            return supported
                && !evidence!.AutomaticAssignmentEnabled
                ? evidence
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string[] BuildIdentityWarnings(
        NameAssignmentEvidence? evidence)
    {
        if (evidence is null)
        {
            return ["AIによる氏名欄の読み取りはまだ完了していません。"];
        }

        var warnings = new List<string>(2);
        if (evidence.Transcription.UnexpectedContent)
        {
            warnings.Add("氏名欄に想定外の内容が検出されました。");
        }

        var legibilityWarning = evidence.Transcription.Legibility switch
        {
            "ambiguous" => "氏名欄の文字が曖昧です。",
            "unreadable" => "氏名欄を判読できませんでした。",
            "blank" => "氏名欄が空欄です。",
            "cropped" => "氏名欄の一部が切れている可能性があります。",
            _ => null,
        };
        if (legibilityWarning is not null)
        {
            warnings.Add(legibilityWarning);
        }

        return warnings.ToArray();
    }

    private static string IdentityEvidenceLabel(string value) => value switch
    {
        "exact_student_number" => "生徒番号が完全一致",
        "exact_full_name" => "氏名が完全一致",
        "exact_alias" => "登録済み別名が完全一致",
        "exact_stored_kana" => "登録済みカナが完全一致",
        "expected_roster" => "この試験の予定名簿",
        "student_number_conflict" => "生徒番号が不一致",
        "normalized_name_similarity" => "正規化した氏名が類似",
        _ => "ローカル名簿との比較",
    };

    private static string? IdentityArtifactUrl(string? artifactId)
    {
        return artifactId is null
            ? null
            : $"/api/v1/review/artifacts/{Uri.EscapeDataString(artifactId)}/content";
    }

    private static string? SubmissionPageUrl(string? pageId) =>
        pageId is null
            ? null
            : $"/api/v1/review/pages/{Uri.EscapeDataString(pageId)}/content";

    [SuppressMessage(
        "Globalization",
        "CA1309:Use ordinal string comparison",
        Justification =
            "EF Core translates these predicates to SQLite BINARY collation but cannot translate CompareOrdinal.")]
    private static async Task<IResult> GetGradingQueue(
        HttpContext context,
        string? sessionId,
        string? studentId,
        string? templateId,
        string? questionId,
        string? q,
        string? submissionId,
        string? cursor,
        int? limit,
        int? pageSize,
        OokiGraderDbContext db,
        ProtectedCursorCodec cursorCodec,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(pageSize ?? limit ?? 50, 1, 200);
        var normalizedStudentId = CursorPagination.TrimToNull(studentId);
        var search = CursorPagination.TrimToNull(q);
        var query = PendingGradeResults(db, templateId, normalizedStudentId, search)
            .Include(result => result.Question)
                .ThenInclude(question => question.AcceptedAnswers)
            .Include(result => result.Revisions)
            .Include(result => result.GradingRun)
                .ThenInclude(run => run.Submission)
                    .ThenInclude(submission => submission.AssignedStudent)
            .Include(result => result.GradingRun)
                .ThenInclude(run => run.Submission)
                    .ThenInclude(submission => submission.Pages)
            .Include(result => result.GradingRun)
                .ThenInclude(run => run.Submission)
                    .ThenInclude(submission => submission.TestSession)
                        .ThenInclude(session => session.TemplateVersion)
                            .ThenInclude(version => version.TestTemplate)
            .AsQueryable();

        var normalizedSessionId = CursorPagination.TrimToNull(sessionId);
        if (normalizedSessionId is not null)
        {
            query = query.Where(result =>
                result.GradingRun.Submission.TestSessionId == normalizedSessionId);
        }

        if (questionId != null) query = query.Where(result => result.QuestionId == questionId);
        if (submissionId != null) query = query.Where(result => result.GradingRun.SubmissionId == submissionId);

        var filterBinding = CursorPagination.Bind(
            ("sessionId", normalizedSessionId),
            ("templateId", templateId),
            ("questionId", questionId),
            ("q", search),
            ("submissionId", submissionId),
            ("sort", "uploadCompletedAt,submissionId,questionOrder,id"),
            ("studentId", normalizedStudentId));
        if (!CursorPagination.TryRead(
                context,
                cursorCodec,
                cursor,
                GradingQueueRoute,
                filterBinding,
                out GradingQueueCursorPosition position,
                out var cursorError))
        {
            return cursorError!;
        }

        if (position is not null
            && (string.IsNullOrEmpty(position.SubmissionId)
                || position.SubmissionId.Length > 128
                || position.QuestionOrder < 0
                || string.IsNullOrEmpty(position.Id)
                || position.Id.Length > 128))
        {
            return CursorPagination.Invalid(context);
        }

        var total = await query.CountAsync(cancellationToken);
        if (position is not null)
        {
            if (position.UploadCompletedAt is null)
            {
                query = query.Where(result =>
                    result.GradingRun.Submission.UploadCompletedAt != null
                    || (result.GradingRun.Submission.UploadCompletedAt == null
                        && (string.Compare(
                                result.GradingRun.SubmissionId,
                                position.SubmissionId) > 0
                            || (result.GradingRun.SubmissionId
                                    == position.SubmissionId
                                && (result.Question.OrderIndex
                                        > position.QuestionOrder
                                    || (result.Question.OrderIndex
                                            == position.QuestionOrder
                                        && string.Compare(
                                            result.Id,
                                            position.Id) > 0))))));
            }
            else
            {
                query = query.Where(result =>
                    result.GradingRun.Submission.UploadCompletedAt
                        > position.UploadCompletedAt.Value
                    || (result.GradingRun.Submission.UploadCompletedAt
                            == position.UploadCompletedAt.Value
                        && (string.Compare(
                                result.GradingRun.SubmissionId,
                                position.SubmissionId) > 0
                            || (result.GradingRun.SubmissionId
                                    == position.SubmissionId
                                && (result.Question.OrderIndex
                                        > position.QuestionOrder
                                    || (result.Question.OrderIndex
                                            == position.QuestionOrder
                                        && string.Compare(
                                            result.Id,
                                            position.Id) > 0))))));
            }
        }

        var rows = await query
            .OrderBy(result => result.GradingRun.Submission.UploadCompletedAt)
            .ThenBy(result => result.GradingRun.SubmissionId)
            .ThenBy(result => result.Question.OrderIndex)
            .ThenBy(result => result.Id)
            .Take(take + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > take;
        if (hasMore)
        {
            rows.RemoveAt(take);
        }

        var items = rows.Select(result =>
        {
            var revision = result.Revisions.SingleOrDefault(
                item => item.Id == result.CurrentRevisionId);
            return new
            {
                id = result.Id,
                resultId = result.Id,
                submissionId = result.GradingRun.SubmissionId,
                gradingRunId = result.GradingRunId,
                result.QuestionId,
                questionLabel = result.Question.DisplayLabel,
                result.Question.QuestionText,
                studentDisplayName =
                    result.GradingRun.Submission.AssignedStudent?.DisplayName,
                testTitle = result.GradingRun.Submission.TestSession.TitleOverride
                    ?? result.GradingRun.Submission.TestSession.TemplateTitleSnapshot
                    ?? result.GradingRun.Submission.TestSession
                        .TemplateVersion.TestTemplate.Title,
                testDate = result.GradingRun.Submission.TestSession.TestDate,
                result.GradingRun.Submission.TestSession.TemplateVersion.CorrectnessOnly,
                expectedAnswers = result.Question.AcceptedAnswers
                    .OrderBy(answer => answer.Id)
                    .Select(answer => answer.AnswerText)
                    .ToArray(),
                transcription =
                    revision?.AnswerTextCorrection ?? result.TranscribedAnswer,
                answerCropUrl = SubmissionPageUrl(
                    result.GradingRun.Submission.Pages
                        .OrderBy(page => page.PageNumber)
                        .Select(page => page.Id)
                        .FirstOrDefault()),
                proposedPointsMilli =
                    revision?.AwardedPointsMilli ?? result.ProposedPointsMilli,
                maxPointsMilli = result.MaximumPointsMilli,
                pointIncrementMilli = result.Question.PointIncrementMilli,
                proposedOutcome = revision?.Outcome ?? result.Outcome,
                reason = revision?.ReasonCode ?? result.ReasonCode,
                kanjiRequired = QuestionEntityDomainMapper.RequiresKanji(result.Question),
                warning = revision?.ReasonCode ?? result.ReasonCode,
                qualityWarnings = SubmissionQualityWarnings.Build(
                    result.GradingRun.Submission.QualitySummaryJson),
                result.ReviewStatus,
                sourceResultRevision = revision?.RevisionNumber ?? 0,
                result.GradingRun.ResultSourceRevision,
                submissionRevision = result.GradingRun.Submission.Revision,
            };
        });
        var nextCursor = rows.Count == 0
            ? null
            : CursorPagination.Next(
                cursorCodec,
                GradingQueueRoute,
                filterBinding,
                hasMore,
                new GradingQueueCursorPosition(
                    rows[^1].GradingRun.Submission.UploadCompletedAt,
                    rows[^1].GradingRun.SubmissionId,
                    rows[^1].Question.OrderIndex,
                    rows[^1].Id));

        return Results.Ok(new
        {
            items,
            nextCursor,
            totalApproximate = total,
        });
    }

    [SuppressMessage(
        "Globalization",
        "CA1309:Use ordinal string comparison",
        Justification =
            "EF Core translates this predicate to SQLite BINARY collation but cannot translate CompareOrdinal.")]
    private static async Task<IResult> GetFinalizeQueue(
        HttpContext context,
        string? sessionId,
        string? testSessionId,
        string? cursor,
        int? limit,
        int? pageSize,
        OokiGraderDbContext db,
        ProtectedCursorCodec cursorCodec,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(pageSize ?? limit ?? 50, 1, 200);
        var query = db.Submissions
            .AsNoTracking()
            .Include(submission => submission.AssignedStudent)
            .Include(submission => submission.GradingRuns)
            .Include(submission => submission.TestSession)
                .ThenInclude(session => session.TemplateVersion)
            .Where(submission => submission.State == "ready_to_finalize"
                && submission.FinalizedAt == null
                && submission.VoidedAt == null
                && submission.CurrentGradingRunId != null
                && submission.TestSession.State != "archived");
        var requestedSessionId = CursorPagination.TrimToNull(
            string.IsNullOrWhiteSpace(testSessionId)
                ? sessionId
                : testSessionId);
        if (requestedSessionId is not null)
        {
            query = query.Where(
                submission => submission.TestSessionId == requestedSessionId);
        }

        var filterBinding = CursorPagination.Bind(
            ("sessionId", requestedSessionId),
            ("sort", "uploadCompletedAt,id"));
        if (!CursorPagination.TryRead(
                context,
                cursorCodec,
                cursor,
                FinalizeQueueRoute,
                filterBinding,
                out SubmissionQueueCursorPosition position,
                out var cursorError))
        {
            return cursorError!;
        }

        if (!ValidSubmissionQueuePosition(position))
        {
            return CursorPagination.Invalid(context);
        }

        var total = await query.CountAsync(cancellationToken);
        if (position is not null)
        {
            if (position.UploadCompletedAt is null)
            {
                query = query.Where(submission =>
                    submission.UploadCompletedAt != null
                    || (submission.UploadCompletedAt == null
                        && string.Compare(
                            submission.Id,
                            position.Id) > 0));
            }
            else
            {
                query = query.Where(submission =>
                    submission.UploadCompletedAt > position.UploadCompletedAt.Value
                    || (submission.UploadCompletedAt
                            == position.UploadCompletedAt.Value
                        && string.Compare(
                            submission.Id,
                            position.Id) > 0));
            }
        }

        var rows = await query
            .OrderBy(submission => submission.UploadCompletedAt)
            .ThenBy(submission => submission.Id)
            .Take(take + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > take;
        if (hasMore)
        {
            rows.RemoveAt(take);
        }

        var items = rows.Select(submission =>
        {
            var run = submission.GradingRuns.Single(
                candidate => candidate.Id == submission.CurrentGradingRunId);
            return new
            {
                submission.Id,
                fileName = submission.OriginalFileName,
                studentId = submission.AssignedStudentId,
                studentDisplayName = submission.AssignedStudent?.DisplayName,
                studentNumber = submission.AssignedStudent?.StudentNumber,
                submission.State,
                totalEarnedPointsMilli = run.EarnedPointsMilli,
                submission.TestSession.TemplateVersion.CorrectnessOnly,
                totalPossiblePointsMilli = run.PossiblePointsMilli,
                uploadedAt = submission.UploadCompletedAt,
                submission.UpdatedAt,
                submission.Revision,
            };
        });
        var nextCursor = rows.Count == 0
            ? null
            : CursorPagination.Next(
                cursorCodec,
                FinalizeQueueRoute,
                filterBinding,
                hasMore,
                new SubmissionQueueCursorPosition(
                    rows[^1].UploadCompletedAt,
                    rows[^1].Id));

        return Results.Ok(new
        {
            items,
            nextCursor,
            totalApproximate = total,
        });
    }

    private static bool ValidSubmissionQueuePosition(
        SubmissionQueueCursorPosition? position) =>
        position is null
        || (!string.IsNullOrEmpty(position.Id)
            && position.Id.Length <= 128);

    private sealed record SubmissionQueueCursorPosition(
        DateTimeOffset? UploadCompletedAt,
        string Id);

    private sealed record GradingQueueCursorPosition(
        DateTimeOffset? UploadCompletedAt,
        string SubmissionId,
        int QuestionOrder,
        string Id);
}
