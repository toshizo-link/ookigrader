import { gradingReasonText } from "../lib/gradingReason";
import { focusReviewDetail } from "../lib/focusReviewDetail";
import { RegradeSubmissionAction } from "../components/RegenerationActions";
import { WorkflowBackLink } from "../components/WorkflowBackLink";
import {
  useEffect,
  useMemo,
  useRef,
  useState,
} from "react";
import { useNavigate, useParams } from "../router";
import { DeleteSubmissionButton } from "../components/DeleteRecordButton";
import { Icon } from "../components/Icon";
import {
  Badge,
  Button,
  Card,
  EmptyState,
  ErrorState,
  Field,
  InlineAlert,
  LoadingState,
  Modal,
  PageHeader,
  Score,
  StatusBadge,
} from "../components/ui";
import { useApiQuery } from "../hooks/useApiQuery";
import {
  ApiError,
  api,
  newIdempotencyKey,
  requestWithMeta,
} from "../lib/api";
import {
  classNames,
  formatDate,
  formatDateTime,
  formatPoints,
} from "../lib/format";
import type {
  SubmissionBulkConfirmResponse,
  SubmissionGradingResult,
  SubmissionGradingSnapshotItem,
  SubmissionGradingWorkspace,
} from "../types";

type ResultListMode = "all" | "incorrect";



interface WorkspaceEnvelope {
  workspace: SubmissionGradingWorkspace;
  etag?: string;
}

interface EditDraft {
  pointsMilli: number;
  outcome: string;
  transcription: string;
}

interface BulkSnapshot {
  sourceSubmissionRevision: number;
  gradingRunId: string;
  sourceResultSourceRevision: number;
  items: SubmissionGradingSnapshotItem[];
  etag?: string;
  idempotencyKey: string;
}

interface BulkReport {
  confirmed: number;
  skipped: number;
  stale: number;
}

export function SubmissionGradingPage() {
  const { submissionId = "" } = useParams();
  const query = useApiQuery<WorkspaceEnvelope>(
    `submission-grading:${submissionId}`,
    async (signal) => {
      const response = await requestWithMeta<SubmissionGradingWorkspace>(
        `/submissions/${encodeURIComponent(submissionId)}/grading-workspace`,
        { signal },
      );
      return { workspace: response.data, etag: response.etag };
    },
    Boolean(submissionId),
  );

  const waitingForRegrade = query.data?.workspace.submission.id === submissionId &&
    query.data.workspace.submission.state === "grading";
  useEffect(() => {
    if (!waitingForRegrade || query.status !== "success") return;
    const timer = window.setTimeout(query.reload, 3500);
    return () => window.clearTimeout(timer);
  }, [waitingForRegrade, query.status, query.reload]);

  if (query.status === "loading" && !waitingForRegrade) {
    return (
      <div className="page submission-grading-page">
        <LoadingState label="答案と採点結果を読み込んでいます" />
      </div>
    );
  }
  if (query.status === "error" || !query.data) {
    return (
      <div className="page submission-grading-page">
        <ErrorState error={query.error} onRetry={query.reload} />
      </div>
    );
  }

  return (
    <SubmissionGradingWorkspaceView
      envelope={query.data}
      reload={query.reload}
    />
  );
}

function SubmissionGradingWorkspaceView({
  envelope,
  reload,
}: {
  envelope: WorkspaceEnvelope;
  reload: () => void;
}) {
  const { workspace } = envelope;
  const navigate = useNavigate();
  const sortedResults = useMemo(
    () =>
      [...workspace.results].sort(
        (left, right) => left.orderIndex - right.orderIndex,
      ),
    [workspace.results],
  );
  const sortedPages = useMemo(
    () =>
      [...workspace.pages].sort(
        (left, right) => left.pageNumber - right.pageNumber,
      ),
    [workspace.pages],
  );
  const originalPdfUrl = safeSameOriginUrl(
    workspace.originalPdf?.available ? workspace.originalPdf.url : undefined,
  );
  const [resultListMode, setResultListMode] =
    useState<ResultListMode>("all");
  const incorrectCount = useMemo(
    () => sortedResults.filter((result) => result.outcome === "incorrect").length,
    [sortedResults],
  );
  const visibleResults = useMemo(
    () =>
      resultListMode === "incorrect"
        ? sortedResults.filter((result) => result.outcome === "incorrect")
        : sortedResults,
    [resultListMode, sortedResults],
  );
  const [selectedResultId, setSelectedResultId] = useState(
    () =>
      sortedResults.find((result) => isUnresolved(result))?.resultId ||
      sortedResults[0]?.resultId ||
      "",
  );
  const selectedResult =
    visibleResults.find((result) => result.resultId === selectedResultId) ||
    visibleResults[0];
  const gradingExplanation = gradingReasonText(selectedResult?.reason)
    ?? gradingReasonText(selectedResult?.explanation);
  const confidenceBasisPoints = selectedResult?.confidenceBasisPoints;
  const confidenceLabel = confidenceBasisPoints == null ? undefined
    : selectedResult?.reason === "ai_low_confidence" && confidenceBasisPoints === 5000
      ? "50%未満"
      : `${confidenceBasisPoints / 100}%`;
  const [selectedPageNumber, setSelectedPageNumber] = useState(
    () => selectedResult?.pageNumbers[0] || sortedPages[0]?.pageNumber || 1,
  );
  const [draft, setDraft] = useState<EditDraft>(() =>
    draftFromResult(selectedResult),
  );
  const [baseline, setBaseline] = useState<EditDraft>(() =>
    draftFromResult(selectedResult),
  );
  const draftRef = useRef(draft);
  draftRef.current = draft;
  const [saving, setSaving] = useState(false);
  const [editError, setEditError] = useState<string>();
  const [editSaved, setEditSaved] = useState(false);
  const editAttemptRef = useRef<
    { signature: string; key: string } | undefined
  >(undefined);
  const sourceResultRevisionRef = useRef(
    selectedResult?.sourceResultRevision ?? 0,
  );
  const failedDraftSignatureRef = useRef<string | undefined>(undefined);
  const [bulkOpen, setBulkOpen] = useState(false);
  const [bulkAcknowledged, setBulkAcknowledged] = useState(false);
  const [bulkSnapshot, setBulkSnapshot] = useState<BulkSnapshot>();
  const [bulkWorking, setBulkWorking] = useState(false);
  const [bulkError, setBulkError] = useState<string>();
  const [bulkReport, setBulkReport] = useState<BulkReport>();

  const dirty = !sameDraft(draft, baseline);
  const pendingSaveRef = useRef(dirty || saving);
  pendingSaveRef.current = dirty || saving;

  const finalized =
    workspace.submission.state === "finalized" ||
    Boolean(workspace.submission.finalizedAt);
  const archived = workspace.session.state === "archived";
  const readOnly = finalized || archived || workspace.submission.state === "grading";
  const unresolvedCount = workspace.unresolvedSnapshot.length;

  useEffect(() => {
    if (
      selectedResultId &&
      visibleResults.some((result) => result.resultId === selectedResultId)
    ) {
      return;
    }
    setSelectedResultId(
      visibleResults.find((result) => isUnresolved(result))?.resultId ||
        visibleResults[0]?.resultId ||
        "",
    );
  }, [selectedResultId, visibleResults]);

  useEffect(() => {
    const next = draftFromResult(selectedResult);
    setDraft(next);
    setBaseline(next);
    setEditError(undefined);
    setEditSaved(false);
    editAttemptRef.current = undefined;
    failedDraftSignatureRef.current = undefined;
    sourceResultRevisionRef.current =
      selectedResult?.sourceResultRevision ?? 0;
    const evidencePage = selectedResult?.pageNumbers.find((pageNumber) =>
      sortedPages.some((page) => page.pageNumber === pageNumber),
    );
    setSelectedPageNumber(
      evidencePage || sortedPages[0]?.pageNumber || selectedPageNumber || 1,
    );
    // Page selection intentionally follows a newly selected result revision.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selectedResult?.resultId, selectedResult?.sourceResultRevision]);

  useEffect(() => {
    const handleBeforeUnload = (event: BeforeUnloadEvent) => {
      if (!pendingSaveRef.current) return;
      event.preventDefault();
      event.returnValue = "";
    };
    const handleLinkClick = (event: MouseEvent) => {
      if (!pendingSaveRef.current || event.defaultPrevented) return;
      const target = event.target;
      if (!(target instanceof Element)) return;
      const anchor = target.closest<HTMLAnchorElement>("a[href]");
      if (!anchor || anchor.target === "_blank" || anchor.hasAttribute("download")) {
        return;
      }
      const destination = new URL(anchor.href, window.location.href);
      if (
        destination.origin !== window.location.origin ||
        destination.href === window.location.href
      ) {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
    };
    window.addEventListener("beforeunload", handleBeforeUnload);
    document.addEventListener("click", handleLinkClick, true);
    return () => {
      window.removeEventListener("beforeunload", handleBeforeUnload);
      document.removeEventListener("click", handleLinkClick, true);
    };
  }, []);

  useEffect(() => {
    if (!dirty || saving || readOnly || !selectedResult) return;
    if (failedDraftSignatureRef.current === JSON.stringify(draft)) return;
    const validation = validateDraft(draft, selectedResult);
    if (validation) {
      setEditError(validation);
      return;
    }
    const timer = window.setTimeout(() => void saveOverride(), 600);
    return () => window.clearTimeout(timer);
  }, [dirty, draft, readOnly, saving, selectedResult]);

  const editorHeading = useRef<HTMLHeadingElement>(null);

  function chooseResult(result: SubmissionGradingResult) {
    if (dirty || saving) return;
    setSelectedResultId(result.resultId);
    focusReviewDetail(editorHeading);
  }

  function changeResultListMode(next: ResultListMode) {
    if (next === resultListMode) return;
    if (dirty || saving) return;
    setResultListMode(next);
  }

  function openBulkConfirmation() {
    if (
      !workspace.canBulkConfirm ||
      readOnly ||
      !workspace.gradingRun ||
      workspace.unresolvedSnapshot.length === 0
    ) {
      return;
    }
    if (dirty || saving) return;
    setBulkSnapshot({
      sourceSubmissionRevision: workspace.submission.revision,
      gradingRunId: workspace.gradingRun.id,
      sourceResultSourceRevision:
        workspace.gradingRun.resultSourceRevision,
      items: workspace.unresolvedSnapshot.map((item) => ({ ...item })),
      etag: envelope.etag,
      idempotencyKey: newIdempotencyKey(),
    });
    setBulkAcknowledged(false);
    setBulkError(undefined);
    setBulkOpen(true);
  }

  async function saveOverride() {
    if (!selectedResult || saving || readOnly) return;
    const draftToSave = { ...draft };
    const draftSignature = JSON.stringify(draftToSave);
    const validation = validateDraft(draftToSave, selectedResult);
    if (validation) {
      setEditError(validation);
      return;
    }
    setSaving(true);
    setEditError(undefined);
    setEditSaved(false);
    const body = {
      sourceResultRevision: sourceResultRevisionRef.current,
      awardedPointsMilli: draftToSave.pointsMilli,
      outcome: draftToSave.outcome,
      // Always send the effective text shown to the teacher. The API treats a
      // missing value as "keep the previous correction" and an empty string as
      // an explicit correction to a blank answer.
      transcriptionCorrection: draftToSave.transcription,
    };
    const signature = JSON.stringify(body);
    if (editAttemptRef.current?.signature !== signature) {
      editAttemptRef.current = { signature, key: newIdempotencyKey() };
    }
    try {
      await api.post(
        `/submissions/${encodeURIComponent(workspace.submission.id)}/results/${encodeURIComponent(selectedResult.resultId)}:override`,
        body,
        { idempotencyKey: editAttemptRef.current.key },
      );
      editAttemptRef.current = undefined;
      failedDraftSignatureRef.current = undefined;
      sourceResultRevisionRef.current += 1;
      setBaseline(draftToSave);
      setEditSaved(true);
      if (sameDraft(draftRef.current, draftToSave)) {
        reload();
      }
    } catch (reason) {
      failedDraftSignatureRef.current = draftSignature;
      setEditError(
        reason instanceof ApiError && reason.status === 412
          ? "別の先生がこの採点を更新しました。再読み込みしてから確認してください。"
          : reason instanceof Error
            ? reason.message
            : "採点を保存できませんでした。",
      );
    } finally {
      setSaving(false);
    }
  }

  function retrySave() {
    failedDraftSignatureRef.current = undefined;
    void saveOverride();
  }

  async function confirmUnresolved() {
    if (!bulkSnapshot || !bulkAcknowledged || bulkWorking) return;
    setBulkWorking(true);
    setBulkError(undefined);
    try {
      const response = await api.post<SubmissionBulkConfirmResponse>(
        `/submissions/${encodeURIComponent(workspace.submission.id)}/results:confirm-unresolved`,
        {
          sourceSubmissionRevision:
            bulkSnapshot.sourceSubmissionRevision,
          gradingRunId: bulkSnapshot.gradingRunId,
          sourceResultSourceRevision:
            bulkSnapshot.sourceResultSourceRevision,
          items: bulkSnapshot.items,
        },
        {
          idempotencyKey: bulkSnapshot.idempotencyKey,
          etag: bulkSnapshot.etag,
        },
      );
      const staleSkipped = response.skipped.filter((item) =>
        /STALE|REVISION|CHANGED/i.test(item.code),
      ).length;
      setBulkReport({
        confirmed: response.confirmed.length,
        skipped: response.skipped.length - staleSkipped,
        stale: staleSkipped,
      });
      setBulkOpen(false);
      setBulkSnapshot(undefined);
      reload();
    } catch (reason) {
      if (reason instanceof ApiError && reason.status === 412) {
        setBulkReport({
          confirmed: 0,
          skipped: 0,
          stale: bulkSnapshot.items.length,
        });
        setBulkError(
          "確認を開いた後に採点結果が更新されました。最新の状態を読み込んで、もう一度確認してください。",
        );
        setBulkOpen(false);
      } else {
        setBulkError(
          reason instanceof Error
            ? reason.message
            : "一括確認を保存できませんでした。",
        );
      }
    } finally {
      setBulkWorking(false);
    }
  }

  const pdfPageUrl = originalPdfUrl
    ? `${originalPdfUrl}#page=${selectedPageNumber}&zoom=page-width`
    : undefined;
  const possiblePoints = workspace.gradingRun?.possiblePointsMilli ?? 0;
  const earnedPoints = workspace.gradingRun?.earnedPointsMilli ?? 0;
  return (
    <div className="page submission-grading-page">
      <PageHeader
        title={workspace.test.title}
        description={[
          formatDate(workspace.session.testDate),
          workspace.test.subject,
          workspace.test.gradeLabel,
          workspace.session.classLabel,
          workspace.test.course,
        ]
          .filter((value) => value && value !== "—")
          .join("・")}
        backAction={<WorkflowBackLink fallbackHref="/review" />}
        actions={
          <>
            <StatusBadge status={workspace.submission.state} />
            <Button
              variant="secondary"
              leadingIcon="check"
              disabled={
                !workspace.canBulkConfirm ||
                readOnly ||
                unresolvedCount === 0 ||
                bulkWorking
              }
              onClick={openBulkConfirmation}
            >
              未確認{unresolvedCount}問を一括確認
            </Button>
            {!archived && workspace.submission.scanPayloadState === "scan_available" && (
              <RegradeSubmissionAction
                submissionId={workspace.submission.id} revision={workspace.submission.revision} size="medium"
                disabled={workspace.submission.state === "grading" || saving || dirty || bulkWorking} onQueued={reload}
              />
            )}
            <DeleteSubmissionButton size="medium" id={workspace.submission.id}
              target={[workspace.test.title, workspace.student?.displayName, workspace.submission.fileName].filter(Boolean).join("・")}
              disabled={saving || dirty || bulkWorking} revision={workspace.submission.revision}
              onDeleted={() => navigate(`/sessions/${encodeURIComponent(workspace.session.id)}`, { replace: true })}
            />
          </>
        }
      />

      {workspace.submission.state === "grading" ? (
        <InlineAlert tone="info" title="再採点中です">完了すると新しい採点結果が表示されます。</InlineAlert>
      ) : readOnly ? (
        <InlineAlert tone="info" title="この答案は読み取り専用です">
          <p>
            {archived
              ? "テスト実施がアーカイブされているため、答案と採点履歴のみ確認できます。"
              : "答案は確定済みです。採点を変更する場合は、先に所定の手順で答案を開き直してください。"}
          </p>
        </InlineAlert>
      ) : null}
      {workspace.submission.lastRegradeErrorCode && (
        <InlineAlert tone="warning" title="再採点が完了しませんでした">
          {workspace.submission.lastRegradeErrorCode === "ai_pricing_snapshot_missing"
            ? "AIモデルの料金を取得できませんでした。時間をおいて「全問を再採点」を押してください。"
            : workspace.submission.lastRegradeErrorCode.includes("budget")
              ? "AIの利用上限を確認してから、もう一度お試しください。"
              : "処理状況を確認してから、もう一度お試しください。"}
          現在は前回の採点結果を表示しています。
        </InlineAlert>
      )}
      {bulkReport ? (
        <InlineAlert
          tone={bulkReport.stale > 0 ? "warning" : "success"}
          title="一括確認の結果"
          action={
            bulkReport.stale > 0 ? (
              <Button variant="secondary" size="small" onClick={reload}>
                最新の状態を読み込む
              </Button>
            ) : undefined
          }
        >
          <p>
            確認済み {bulkReport.confirmed}件・対象外 {bulkReport.skipped}件・更新あり {bulkReport.stale}件
          </p>
          {bulkError ? <p>{bulkError}</p> : null}
        </InlineAlert>
      ) : bulkError && !bulkOpen ? (
        <InlineAlert tone="danger">
          <p>{bulkError}</p>
        </InlineAlert>
      ) : null}

      <section className="grading-metadata" aria-label="答案情報">
        <Card>
          <span>生徒</span>
          <strong>{workspace.student?.displayName || "未割り当て"}</strong>
          <small>
            {[
              workspace.student?.studentNumber,
              workspace.student?.schoolClass,
              workspace.student?.gradeLabel,
            ]
              .filter(Boolean)
              .join("・") || "生徒情報なし"}
          </small>
        </Card>
        <Card>
          <span>{workspace.test.correctnessOnly ? "正解数" : "得点"}</span>
          <Score
            unit={workspace.test.correctnessOnly ? "問" : "点"}
            earned={formatPoints(earnedPoints)}
            possible={formatPoints(possiblePoints)}
          />
          <small>{sortedResults.length}問</small>
        </Card>
        <Card>
          <span>テスト</span>
          <strong>
            {workspace.test.title}
          </strong>
          <small>
            {[workspace.test.category, workspace.test.course]
              .filter(Boolean)
              .join("・") || "分類未設定"}
          </small>
        </Card>
        <Card>
          <span>答案</span>
          <strong>{workspace.submission.pageCount}ページ</strong>
          <small>{workspace.submission.fileName || "ファイル名なし"}</small>
        </Card>
      </section>

      <div className="submission-grading-layout">
        <Card className="submission-document-card">
          <header className="submission-document-card__header">
            <div>
              <h2>答案</h2>
              <p>
                {selectedResult
                  ? `${selectedResult.displayLabel} の参照ページを表示中`
                  : "答案全体を表示します"}
              </p>
            </div>
          </header>

          {pdfPageUrl ? (
            <div className="submission-pdf-viewer">
              <iframe
                src={pdfPageUrl}
                title={`答案PDF（${selectedPageNumber}ページ目）`}
                loading="lazy"
                referrerPolicy="no-referrer"
              />
            </div>
          ) : (
            <EmptyState title={workspace.submission.scanPayloadState === "scan_deleted"
              ? "答案PDFの保存期間が終了しました" : "答案PDFを表示できません"}
              description={workspace.submission.scanDeletedAt
                ? `削除日時：${formatDateTime(workspace.submission.scanDeletedAt)}` : "設問ごとの採点結果は引き続き確認できます。"} />
          )}
        </Card>

        <div className="submission-results-column">
          <Card className="submission-result-list-card">
            <header>
              <div>
                <h2>全問題</h2>
                <p>問題を選ぶと答案の該当ページへ移動します。</p>
              </div>
              <Badge tone={unresolvedCount ? "warning" : "success"}>
                未確認 {unresolvedCount}
              </Badge>
            </header>
            <div
              className="submission-result-filter"
              role="group"
              aria-label="採点結果の絞り込み"
            >
              <button
                type="button"
                className={resultListMode === "all" ? "is-active" : ""}
                aria-pressed={resultListMode === "all"}
                onClick={() => changeResultListMode("all")}
              >
                すべて {sortedResults.length}
              </button>
              <button
                type="button"
                className={resultListMode === "incorrect" ? "is-active" : ""}
                aria-pressed={resultListMode === "incorrect"}
                onClick={() => changeResultListMode("incorrect")}
              >
                不正解のみ {incorrectCount}
              </button>
            </div>
            {visibleResults.length ? (
              <div className="submission-result-list" aria-label="採点結果一覧">
                {visibleResults.map((result) => (
                  <button
                    type="button"
                    key={result.resultId}
                    className={classNames(
                      result.resultId === selectedResult?.resultId &&
                        "is-selected",
                    )}
                    aria-pressed={result.resultId === selectedResult?.resultId}
                    onClick={() => chooseResult(result)}
                  >
                    <span className="submission-result-list__label">
                      {result.displayLabel}
                    </span>
                    <span className="submission-result-list__answer">
                      <strong>{result.transcription || "（無解答）"}</strong>
                      <small>{reviewLabel(result)}</small>
                    </span>
                    {workspace.test.correctnessOnly ? <StatusBadge status={result.outcome} /> : <Score
                      compact
                      earned={formatPoints(result.awardedPointsMilli)}
                      possible={formatPoints(result.maxPointsMilli)}
                    />}
                    <Icon name="chevronRight" size={16} />
                  </button>
                ))}
              </div>
            ) : (
              <EmptyState
                icon={resultListMode === "incorrect" ? "check" : "file"}
                title={
                  resultListMode === "incorrect"
                    ? "不正解の問題はありません"
                    : "採点結果がありません"
                }
                description={
                  resultListMode === "incorrect"
                    ? "「すべて」に戻すと全問題を確認できます。"
                    : "AI採点が完了すると、全問題の結果がここに表示されます。"
                }
              />
            )}
          </Card>

          {selectedResult ? (
            <Card className="submission-result-editor">
              <header>
                <div>
                  <Badge tone="neutral">{selectedResult.displayLabel}</Badge>
                  <h2 ref={editorHeading} tabIndex={-1} className="selected-question-heading">{selectedResult.questionText}</h2>
                  <p>
                    正解: {selectedResult.expectedAnswers.join("・") || "採点基準を参照"}
                  </p>
                </div>
                <StatusBadge status={selectedResult.outcome} />
              </header>
              <div className="grading-rule-badges">
                {selectedResult.kanjiRequired ? (
                  <Badge tone="warning">漢字必須</Badge>
                ) : null}
                {selectedResult.requiresCompleteAnswer ? (
                  <Badge tone="neutral">完答</Badge>
                ) : null}
                {selectedResult.answerOrderInsensitive ? (
                  <Badge tone="neutral">順不同</Badge>
                ) : null}
                {selectedResult.reviewRequired ? (
                  <Badge tone={isUnresolved(selectedResult) ? "warning" : "success"}>
                    {isUnresolved(selectedResult) ? "先生の確認待ち" : "確認済み"}
                  </Badge>
                ) : null}
              </div>
              {gradingExplanation || confidenceLabel ? (
                <InlineAlert
                  tone={isUnresolved(selectedResult) ? "warning" : "info"}
                  title="採点の詳細"
                >
                  {gradingExplanation && <p>{gradingExplanation}</p>}
                  {confidenceLabel && <p>確信度 {confidenceLabel}</p>}
                </InlineAlert>
              ) : null}
              {editError ? (
                <InlineAlert
                  tone="danger"
                  action={
                    editError.includes("再読み込み") ? (
                      <Button variant="secondary" size="small" onClick={reload}>
                        再読み込み
                      </Button>
                    ) : dirty ? (
                      <Button
                        variant="secondary"
                        size="small"
                        disabled={saving}
                        onClick={retrySave}
                      >
                        保存を再試行
                      </Button>
                    ) : undefined
                  }
                >
                  <p>{editError}</p>
                </InlineAlert>
              ) : null}
              {editSaved ? (
                <InlineAlert tone="success">
                  <p>採点を保存しました。</p>
                </InlineAlert>
              ) : null}
              <form onSubmit={(event) => event.preventDefault()}>
                <Field
                  label="読み取り結果"
                  htmlFor={`grading-transcription-${selectedResult.resultId}`}
                >
                  <input
                    id={`grading-transcription-${selectedResult.resultId}`}
                    value={draft.transcription}
                    disabled={readOnly}
                    onChange={(event) =>
                      setDraft((current) => ({
                        ...current,
                        transcription: event.target.value,
                      }))
                    }
                  />
                </Field>
                {!workspace.test.correctnessOnly && <Field
                  label="点数"
                  htmlFor={`grading-points-${selectedResult.resultId}`}
                  hint={`0〜${formatPoints(selectedResult.maxPointsMilli)}点（${formatPoints(selectedResult.pointIncrementMilli)}点単位）`}
                >
                  <div className="submission-points-input">
                    <input
                      id={`grading-points-${selectedResult.resultId}`}
                      type="number"
                      min={0}
                      max={selectedResult.maxPointsMilli / 1000}
                      step={selectedResult.pointIncrementMilli / 1000}
                      value={draft.pointsMilli / 1000}
                      disabled={readOnly}
                      onChange={(event) =>
                        setDraft((current) => {
                          const pointsMilli = Math.round(
                            Number(event.target.value) * 1000,
                          );
                          return {
                            ...current,
                            pointsMilli,
                            outcome: outcomeForChangedPoints(
                              pointsMilli,
                              current.outcome,
                              selectedResult,
                            ),
                          };
                        })
                      }
                    />
                    <span>点</span>
                  </div>
                </Field>}
                <Field
                  label="判定"
                  htmlFor={`grading-outcome-${selectedResult.resultId}`}
                >
                  <select
                    id={`grading-outcome-${selectedResult.resultId}`}
                    value={draft.outcome}
                    disabled={readOnly}
                    onChange={(event) => {
                      const outcome = event.target.value;
                      setDraft((current) => ({
                        ...current,
                        outcome,
                        pointsMilli: pointsForChangedOutcome(
                          outcome,
                          current.pointsMilli,
                          selectedResult,
                        ),
                        transcription:
                          outcome === "blank" ? "" : current.transcription,
                      }));
                    }}
                  >
                    <option value="correct">正解</option>
                    {!workspace.test.correctnessOnly && <option
                      value="partial"
                      disabled={
                        selectedResult.requiresCompleteAnswer ||
                        selectedResult.maxPointsMilli <=
                          selectedResult.pointIncrementMilli
                      }
                    >
                      一部正解
                    </option>}
                    <option value="incorrect">不正解</option>
                    <option value="blank">無解答</option>
                    <option value="unreadable">判読困難</option>
                  </select>
                </Field>
                <div className="submission-editor-actions" aria-live="polite">
                  {saving ? (
                    <Badge tone="neutral">保存しています…</Badge>
                  ) : dirty ? (
                    <Badge tone="warning">自動保存待ち</Badge>
                  ) : (
                    <Badge tone="success">保存済み</Badge>
                  )}
                </div>
              </form>
            </Card>
          ) : null}
        </div>
      </div>

      <Modal
        open={bulkOpen}
        onClose={() => !bulkWorking && setBulkOpen(false)}
        title="この答案の未確認項目を一括確認しますか？"
        description="画面を開いた時点の採点結果だけを、変更せず確認済みにします。"
        size="small"
        footer={
          <>
            <Button
              variant="secondary"
              disabled={bulkWorking}
              onClick={() => setBulkOpen(false)}
            >
              戻る
            </Button>
            <Button
              disabled={!bulkAcknowledged || bulkWorking}
              onClick={() => void confirmUnresolved()}
            >
              {bulkWorking
                ? "確認を保存しています…"
                : `${bulkSnapshot?.items.length || 0}問を確認済みにする`}
            </Button>
          </>
        }
      >
        {bulkError ? (
          <InlineAlert tone="danger">
            <p>{bulkError}</p>
          </InlineAlert>
        ) : null}
        <InlineAlert tone="warning" title="点数や読み取り内容は変更しません">
          <p>
            対象は現在表示している1人分の答案だけです。別の先生が1件でも更新していた場合は一括確認を中止し、最新の状態を読み込み直します。
          </p>
        </InlineAlert>
        <label className="setting-check grading-bulk-acknowledgment">
          <input
            type="checkbox"
            checked={bulkAcknowledged}
            disabled={bulkWorking}
            onChange={(event) => setBulkAcknowledged(event.target.checked)}
          />
          <span>
            <strong>
              この答案の未確認{bulkSnapshot?.items.length || 0}問を確認しました
            </strong>
            <small>各問題の点数と読み取り内容が妥当であることを確認済みです。</small>
          </span>
        </label>
      </Modal>
    </div>
  );
}

function safeSameOriginUrl(value?: string | null) {
  if (!value) return undefined;
  try {
    const url = new URL(value, window.location.origin);
    if (url.origin !== window.location.origin) return undefined;
    return `${url.pathname}${url.search}`;
  } catch {
    return undefined;
  }
}

function isUnresolved(result: SubmissionGradingResult) {
  if (!result.reviewRequired) return false;
  return !["confirmed", "resolved", "overridden"].includes(
    result.reviewStatus.toLowerCase(),
  );
}

function reviewLabel(result: SubmissionGradingResult) {
  if (!result.reviewRequired) return "AI採点";
  return isUnresolved(result) ? "先生の確認待ち" : "確認済み";
}

function draftFromResult(result?: SubmissionGradingResult): EditDraft {
  return {
    pointsMilli: result?.awardedPointsMilli || 0,
    outcome: result?.outcome || "incorrect",
    transcription: result?.transcription || "",
  };
}

function sameDraft(left: EditDraft, right: EditDraft) {
  return (
    left.pointsMilli === right.pointsMilli &&
    left.outcome === right.outcome &&
    left.transcription === right.transcription
  );
}

function validateDraft(
  draft: EditDraft,
  result: SubmissionGradingResult,
) {
  if (!Number.isFinite(draft.pointsMilli)) return "点数を入力してください。";
  if (draft.pointsMilli < 0 || draft.pointsMilli > result.maxPointsMilli) {
    return `点数は0〜${formatPoints(result.maxPointsMilli)}点で入力してください。`;
  }
  if (draft.pointsMilli % result.pointIncrementMilli !== 0) {
    return `${formatPoints(result.pointIncrementMilli)}点単位で入力してください。`;
  }
  if (
    result.requiresCompleteAnswer &&
    draft.pointsMilli !== 0 &&
    draft.pointsMilli !== result.maxPointsMilli
  ) {
    return "完答問題は0点または満点で入力してください。";
  }
  if (draft.outcome === "correct" && draft.pointsMilli !== result.maxPointsMilli) {
    return "「正解」の点数は満点にしてください。";
  }
  if (
    draft.outcome === "partial" &&
    (draft.pointsMilli <= 0 || draft.pointsMilli >= result.maxPointsMilli)
  ) {
    return "「一部正解」の点数は0点より大きく、満点より小さくしてください。";
  }
  if (
    ["incorrect", "blank", "unreadable"].includes(draft.outcome) &&
    draft.pointsMilli !== 0
  ) {
    return "不正解・無解答・判読困難の点数は0点にしてください。";
  }
  if (draft.outcome === "blank" && draft.transcription.trim()) {
    return "無解答にする場合は読み取り結果を空欄にしてください。";
  }
  return undefined;
}

function outcomeForChangedPoints(
  pointsMilli: number,
  currentOutcome: string,
  result: SubmissionGradingResult,
) {
  if (pointsMilli >= result.maxPointsMilli) return "correct";
  if (pointsMilli > 0) return "partial";
  if (["blank", "unreadable"].includes(currentOutcome)) return currentOutcome;
  return "incorrect";
}

function pointsForChangedOutcome(
  outcome: string,
  currentPointsMilli: number,
  result: SubmissionGradingResult,
) {
  if (outcome === "correct") return result.maxPointsMilli;
  if (outcome !== "partial") return 0;
  if (
    currentPointsMilli > 0 &&
    currentPointsMilli < result.maxPointsMilli &&
    currentPointsMilli % result.pointIncrementMilli === 0
  ) {
    return currentPointsMilli;
  }
  return result.pointIncrementMilli;
}
