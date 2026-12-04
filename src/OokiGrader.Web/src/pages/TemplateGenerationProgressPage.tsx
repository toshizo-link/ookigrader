import { RegenerateBatchAction } from "../components/RegenerationActions";
import { useEffect, useState } from "react";
import { seriesRoundLabel } from "../components/TemplateSeriesFields";
import { Icon } from "../components/Icon";
import {
  Button,
  Card,
  ErrorState,
  InlineAlert,
  LoadingState,
  PageHeader,
} from "../components/ui";
import { ApiError } from "../lib/api";
import {
  answerStyleLabel,
  isActiveBatchStatus,
  pageRangeLabel,
  rememberTemplateGenerationBatchId,
  templateGenerationApi,
  testTypeLabel,
  unitStatusLabel,
  warningMessage,
} from "../lib/templateGeneration";
import { Link, useNavigate, useParams } from "../router";
import type { TemplateGenerationBatch } from "../types";
import { useApiQuery } from "../hooks/useApiQuery";

export function TemplateGenerationProgressPage() {
  const { batchId = "" } = useParams<{ batchId: string }>();
  const navigate = useNavigate();
  const batchQuery = useApiQuery<TemplateGenerationBatch>(
    `template-generation:${batchId}`,
    (signal) => templateGenerationApi.getBatch(batchId, signal),
    Boolean(batchId),
  );
  const [retrying, setRetrying] = useState(false);
  const [starting, setStarting] = useState(false);
  const [actionError, setActionError] = useState<string>();
  const batch = batchQuery.data;

  useEffect(() => {
    if (batchId) rememberTemplateGenerationBatchId(batchId);
  }, [batchId]);

  useEffect(() => {
    if (
      !batch ||
      !isActiveBatchStatus(batch.status) ||
      batchQuery.status === "loading"
    ) {
      return;
    }
    const timer = window.setTimeout(
      () => batchQuery.reload(),
      batchQuery.status === "error" ? 5000 : 2000,
    );
    return () => window.clearTimeout(timer);
  }, [batch, batchQuery.reload, batchQuery.status]);

  async function retryFailedUnits() {
    if (!batch || retrying) return;
    setRetrying(true);
    setActionError(undefined);
    try {
      await templateGenerationApi.retryFailedUnits(
        batch.batchId,
        batch.rowVersion,
      );
      batchQuery.reload();
    } catch (reason) {
      setActionError(actionErrorMessage(reason));
    } finally {
      setRetrying(false);
    }
  }

  async function startDraftBatch() {
    if (!batch || batch.status !== "draft" || starting) return;
    setStarting(true);
    setActionError(undefined);
    try {
      await templateGenerationApi.startGeneration(
        batch.batchId,
        batch.rowVersion,
      );
      batchQuery.reload();
    } catch (reason) {
      setActionError(actionErrorMessage(reason));
    } finally {
      setStarting(false);
    }
  }

  if (!batch && batchQuery.status === "loading") {
    return <LoadingState label="生成状況を読み込んでいます" />;
  }

  if (!batch) {
    return (
      <div className="page">
        <ErrorState error={batchQuery.error} onRetry={batchQuery.reload} />
      </div>
    );
  }

  const completed = batch.completedUnitCount ?? 0;
  const expected = Math.max(batch.expectedUnitCount, 1);
  const progress = Math.min(100, Math.round((completed / expected) * 100));
  const progressCopy = generationProgressCopy(batch);
  const createdTemplates =
    batch.createdTemplates ??
    batch.units
      .filter(
        (unit) => unit.createdTemplateId && unit.createdTemplateVersionId,
      )
      .map((unit) => ({
        templateId: unit.createdTemplateId as string,
        versionId: unit.createdTemplateVersionId as string,
        title: unit.finalTemplateName || `ひな形 ${unit.sequence}`,
      }));

  return (
    <div className="page template-generation-page">
      <PageHeader
        title="ひな形の作成状況"
        actions={(batch.status === "failed" || batch.status === "needsFinalCheck") && (
          <RegenerateBatchAction batchId={batch.batchId} revision={batch.rowVersion} onQueued={batchQuery.reload} />
        )}
        backAction={
          <Link className="back-link" to="/templates">
            <Icon name="arrowLeft" size={17} />
            ひな形一覧へ
          </Link>
        }
      />

      {actionError ? (
        <InlineAlert tone="danger" title="操作を開始できませんでした">
          <p>{actionError}</p>
        </InlineAlert>
      ) : null}

      {batchQuery.status === "error" ? (
        <InlineAlert
          tone="warning"
          title="最新の生成状況を取得できませんでした"
          action={
            <Button size="small" variant="secondary" onClick={batchQuery.reload}>
              今すぐ再読み込み
            </Button>
          }
        >
          <p>表示中の情報を残したまま、自動で再接続します。</p>
        </InlineAlert>
      ) : null}

      {batch.status === "failed" ? (
        <InlineAlert
          tone="warning"
          title="ひな形の読み取りを再試行できます"
          action={
            <Button
              size="small"
              leadingIcon="spark"
              disabled={retrying}
              onClick={() => void retryFailedUnits()}
            >
              {retrying ? "再試行しています" : "失敗した項目を再試行"}
            </Button>
          }
        >
          <p>{batch.lastErrorCode ? warningMessage(batch.lastErrorCode)
            : "各ページのエラーを確認して、失敗した項目を再試行してください。"}</p>
          {batch.lastErrorCode && <details><summary>詳細</summary><small>エラーコード：{batch.lastErrorCode}</small></details>}
        </InlineAlert>
      ) : null}

      {batch.status === "draft" ? (
        <InlineAlert
          tone="info"
          title="作成予定が保存されています"
          action={
            <Button
              size="small"
              leadingIcon="spark"
              disabled={starting}
              onClick={() => void startDraftBatch()}
            >
              {starting ? "開始しています" : "ひな形の作成を開始"}
            </Button>
          }
        >
          <p>PDFを再アップロードせず、この作成予定から生成を開始できます。</p>
        </InlineAlert>
      ) : null}

      {batch.status === "needsFinalCheck" ? (
        <InlineAlert
          tone="success"
          title="すべてのひな形を生成しました"
          action={
            <Button
              size="small"
              onClick={() =>
                navigate(
                  `/templates/generation/${encodeURIComponent(batch.batchId)}/final-check`,
                )
              }
            >
              最終確認へ
            </Button>
          }
        >
          <p>テスト名と学年を確認してからひな形を作成します。</p>
        </InlineAlert>
      ) : null}

      {batch.status === "completed" ? (
        <InlineAlert tone="success" title="ひな形を作成しました">
          <p>各ひな形を開いて内容を編集し、「受付を開始」から使用できます。</p>
        </InlineAlert>
      ) : null}

      <Card className="template-generation-progress-card">
        <div className="template-progress-heading" role="status" aria-live="polite">
          {isActiveBatchStatus(batch.status) ? (
            <span className="spinner" aria-hidden="true" />
          ) : (
            <span className="template-progress-heading__icon">
              <Icon
                name={
                  batch.status === "failed"
                    ? "alert"
                    : batch.status === "draft"
                      ? "clock"
                      : "check"
                }
                size={22}
              />
            </span>
          )}
          <div>
            <strong>{progressCopy.title}</strong>
            <small>{progressCopy.detail}</small>
          </div>
          <b>{completed} / {batch.expectedUnitCount}</b>
        </div>
        <div
          className="template-generation-progress-bar"
          role="progressbar"
          aria-label="ひな形作成の進み具合"
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={progress}
        >
          <span style={{ width: `${progress}%` }} />
        </div>
      </Card>

      <dl className="template-plan-summary template-progress-summary">
        <div>
          <dt>問題用紙の形式</dt>
          <dd>{testTypeLabel(batch.testType)}</dd>
        </div>
        {batch.testSeriesName && <div><dt>テストタイプ</dt><dd>{batch.testSeriesName}</dd></div>}
        {batch.seriesRound != null && <div><dt>最初のテストの回</dt><dd>{seriesRoundLabel(batch.seriesTerm, batch.seriesRound)}</dd></div>}
        <div>
          <dt>教科</dt>
          <dd>{batch.subject}</dd>
        </div>
        {batch.testType === "other" ? (
          <div>
            <dt>解答形式</dt>
            <dd>{answerStyleLabel(batch.answerStyle)}</dd>
          </div>
        ) : null}
        <div>
          <dt>ページ数</dt>
          <dd>{batch.sourcePageCount}ページ</dd>
        </div>
        <div>
          <dt>ひな形</dt>
          <dd>{batch.expectedUnitCount}件</dd>
        </div>
      </dl>

      <Card className="template-generation-unit-card">
        <div className="template-generation-section-heading">
          <div>
            <h2>生成するひな形</h2>
            <p>1件ずつ独立して生成しています。</p>
          </div>
          {isActiveBatchStatus(batch.status) ? (
            <Button size="small" variant="quiet" onClick={batchQuery.reload}>
              状況を更新
            </Button>
          ) : null}
        </div>
        <div className="template-generation-unit-list">
          {batch.units.map((unit) => {
            const warnings = [
              ...(unit.warnings ?? []),
              ...(unit.blockingWarnings ?? []),
            ];
            const warningMessages = new Set<string>();
            for (const warning of warnings) {
              const code = typeof warning === "string" ? warning : warning.code;
              if (batch.status === "failed" && code === batch.lastErrorCode) continue;
              const message = (typeof warning === "string" ? undefined : warning.message)
                || (/^[A-Z0-9_.]+$/u.test(code) ? warningMessage(code) : code);
              warningMessages.add(message);
            }
            return (
              <article key={unit.id} className={`template-generation-unit is-${unit.status}`}>
                <span className="template-generation-unit__sequence">
                  {unit.sequence}
                </span>
                <div className="template-generation-unit__copy">
                  <div>
                    <strong>{pageRangeLabel(unit)}</strong>
                    {unit.stepSetIndex ? (
                      <small>
                        STEPセット {unit.stepSetIndex}・固定枝番
                        {unit.deterministicSuffix}
                      </small>
                    ) : null}
                  </div>
                  <span>{unitStatusLabel(unit.status)}</span>
                  {unit.questionCount !== undefined && (unit.questionCount > 0 || unit.status === "extracted" || unit.status === "confirmed") ? (
                    <small>{unit.questionCount}問を抽出</small>
                  ) : null}
                  {unit.orientationCorrectionSummary ? (
                    <small>{unit.orientationCorrectionSummary}</small>
                  ) : unit.appliedRotations?.some(
                      (rotation) => rotation.clockwiseDegrees !== 0,
                    ) ? (
                    <small>ページの向きを自動で補正しました</small>
                  ) : null}
                  {Array.from(warningMessages, message => <small key={message}>{message}</small>)}
                </div>
                <span className={`template-unit-status template-unit-status--${unit.status}`}>
                  {unit.status === "extracted" || unit.status === "confirmed" ? (
                    <Icon name="check" size={16} />
                  ) : unit.status === "failed" ? (
                    <Icon name="alert" size={16} />
                  ) : (
                    <span className="spinner" aria-hidden="true" />
                  )}
                </span>
              </article>
            );
          })}
        </div>
      </Card>

      {batch.status === "completed" && createdTemplates.length ? (
        <Card className="template-created-links">
          <h2>作成したひな形</h2>
          <div>
            {createdTemplates.map((template) => (
              <Link
                className="button button--secondary button--medium"
                key={`${template.templateId}-${template.versionId}`}
                to={`/templates/${encodeURIComponent(template.templateId)}/versions/${encodeURIComponent(template.versionId)}`}
              >
                <span>{template.title}</span>
                <Icon name="arrowRight" size={17} />
              </Link>
            ))}
          </div>
        </Card>
      ) : null}
    </div>
  );
}

export function generationProgressCopy(batch: TemplateGenerationBatch) {
  if (batch.status === "validating") {
    return {
      title: "PDFを分割しています",
      detail: "選択した問題用紙の形式の固定ルールを適用しています。",
    };
  }
  if (batch.status === "draft") {
    return {
      title: "ひな形の作成を待っています",
      detail: "作成画面で固定された分割計画を確認してください。",
    };
  }
  if (batch.units.some((unit) => unit.status === "rotating")) {
    return {
      title: "ページの向きを補正しています",
      detail: "指定されたページだけを端末側で回転しています。",
    };
  }
  if (batch.units.some((unit) => unit.status === "retryingAfterRotation")) {
    return {
      title: "補正後のひな形を生成しています",
      detail: "向きを補正したページで1回だけ再試行しています。",
    };
  }
  if (batch.status === "needsFinalCheck") {
    return {
      title: "最終確認を準備しました",
      detail: "テスト名と学年を確認できます。",
    };
  }
  if (batch.status === "confirming") {
    return {
      title: "ひな形を作成しています",
      detail: "確認済みの内容をまとめて保存しています。",
    };
  }
  if (batch.status === "completed") {
    return {
      title: "すべてのひな形を作成しました",
      detail: "各ひな形は個別に編集し、「受付を開始」から使用できます。",
    };
  }
  if (batch.status === "failed") {
    return {
      title: `生成済み ${batch.completedUnitCount ?? 0} / ${batch.expectedUnitCount}件`,
      detail: "再試行には保存済みのPDFを使用します。",
    };
  }
  if (batch.status === "cancelled") {
    return {
      title: "生成は取り消されました",
      detail: "新しく作成する場合は、設定画面からやり直してください。",
    };
  }
  const completed = batch.completedUnitCount ?? 0;
  return {
    title: `ひな形 ${completed} / ${batch.expectedUnitCount} を生成しています`,
    detail: "指定したページから問題と模範解答を読み取っています。",
  };
}

function actionErrorMessage(reason: unknown) {
  if (reason instanceof ApiError) {
    const code = reason.problem.code || reason.problem.errors?.[0]?.code;
    return code ? warningMessage(code) : reason.message;
  }
  return reason instanceof Error ? reason.message : "再試行を開始できませんでした。";
}
