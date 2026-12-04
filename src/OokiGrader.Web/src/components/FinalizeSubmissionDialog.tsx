import { useMemo, useRef, useState } from "react";
import { useApiQuery } from "../hooks/useApiQuery";
import { ApiError, api, newIdempotencyKey } from "../lib/api";
import { formatDate, formatPoints } from "../lib/format";
import { Link } from "../router";
import type { SubmissionSummary } from "../types";
import { Button, ErrorState, InlineAlert, LoadingState, Modal } from "./ui";

interface FinalizationDetail extends SubmissionSummary {
  testTitle?: string;
  testDate?: string | null;
  finalizationChecks: { key: string; label: string; passed: boolean }[];
}

const incompleteChecks: Record<string, string> = {
  studentAssigned: "答案の氏名を確認してください。",
  gradingComplete: "採点結果がありません。",
  reviewsResolved: "未確認の設問があります。",
};

export function isReadyToFinalize(state: SubmissionSummary["state"]) {
  return state === "ready_to_finalize" || state === "readyToFinalize";
}

export function FinalizeSubmissionDialog({ submissionId, onClose, onFinalized }: {
  submissionId: string;
  onClose: () => void;
  onFinalized: (name: string) => void;
}) {
  const route = `/submissions/${encodeURIComponent(submissionId)}`;
  const detail = useApiQuery<FinalizationDetail>(route, signal => api.get(route, undefined, signal));
  const paper = detail.data;
  const [working, setWorking] = useState(false);
  const submitting = useRef(false);
  const [error, setError] = useState("");
  const key = useMemo(newIdempotencyKey, [submissionId, paper?.revision]);
  const checks = paper?.finalizationChecks ?? [];
  const canFinalize = detail.status === "success" && paper?.id === submissionId && isReadyToFinalize(paper.state)
    && paper.revision != null && paper.totalEarnedPointsMilli != null && paper.totalPossiblePointsMilli != null
    && ["studentAssigned", "gradingComplete", "reviewsResolved"].every(key => checks.some(check => check.key === key && check.passed))
    && checks.every(check => check.passed);
  const name = paper?.studentDisplayName || (checks.find(check => check.key === "studentAssigned")?.passed ? "氏名不明（確認済み）" : "氏名未確認");
  async function finalize() {
    if (!canFinalize || submitting.current) return;
    submitting.current = true;
    setWorking(true);
    setError("");
    try {
      await api.post(`${route}:finalize`, { sourceRevision: paper.revision }, { idempotencyKey: key });
      onFinalized(name);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "採点を確定できませんでした。");
      if (reason instanceof ApiError && (reason.status === 409 || reason.status === 412)) detail.reload();
    } finally {
      submitting.current = false;
      setWorking(false);
    }
  }
  return <Modal open title="採点を確定しますか？" size="small" onClose={() => !submitting.current && onClose()}
    footer={<>
      <Button variant="secondary" disabled={working} onClick={onClose}>戻る</Button>
      {paper?.state === "finalized"
        ? <Link className="button button--primary" to={`/results/${encodeURIComponent(submissionId)}`}>採点結果を見る</Link>
        : <Button disabled={!canFinalize || working} onClick={() => void finalize()}>{working ? "確定しています…" : "採点を確定"}</Button>}
    </>}>
    {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    {detail.status === "loading" ? <LoadingState compact label="答案を読み込んでいます" />
      : detail.status === "error" ? <ErrorState compact error={detail.error} onRetry={detail.reload} />
      : paper && <>
        <div className="finalize-person">
          <div><h2>{name}{paper.studentNumber ? `（${paper.studentNumber}）` : ""}</h2>
            <p>{[paper.testTitle || paper.fileName, !paper.studentId && paper.testTitle && paper.fileName,
              paper.testDate && formatDate(paper.testDate),
              paper.attemptNumber && paper.attemptNumber > 1 ? `${paper.attemptNumber}回目` : null].filter(Boolean).join(" ・ ")}</p>
          </div>
          <strong>{formatPoints(paper.totalEarnedPointsMilli)} / {formatPoints(paper.totalPossiblePointsMilli)}{paper.correctnessOnly ? "問正解" : "点"}</strong>
        </div>
        {paper.state === "finalized" ? <p>この答案の採点は確定済みです。</p>
          : !canFinalize && <InlineAlert tone="warning">この答案はまだ確定できません。
            {checks.some(check => !check.passed) && <ul>{checks.filter(check => !check.passed).map(check =>
              <li key={check.key}>{incompleteChecks[check.key] ?? check.label}</li>)}</ul>}
          </InlineAlert>}
      </>}
  </Modal>;
}
