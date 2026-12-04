import { useEffect, useRef, useState } from "react";
import { Link, useNavigate } from "../router";
import { useApiQuery } from "../hooks/useApiQuery";
import { useListQueryState } from "../hooks/useListQueryState";
import { ApiError, api, asPaged, newIdempotencyKey } from "../lib/api";
import { formatPoints } from "../lib/format";
import { submissionWorkflowHref } from "../lib/submissionNavigation";
import { FinalizeSubmissionDialog, isReadyToFinalize } from "./FinalizeSubmissionDialog";
import type { PagedResponse, SubmissionSummary } from "../types";
import { Icon } from "./Icon";
import { ListPagination } from "./ListControls";
import { Badge, Button, Card, EmptyState, ErrorState, InlineAlert, LoadingState, Modal, StatusBadge } from "./ui";

type GroupAction = "confirm" | "regrade" | "finalize";
interface ReviewGroup {
  groupId: string | null;
  studentNumber?: string | null;
  label: string;
  submissionCount: number;
  needsNameReview: number;
  needsGradeReview: number;
  readyToFinalize: number;
  failedCount: number;
}
interface GroupScope { groupBy: "template"; groupId: string; studentId?: string; }
interface ActionCounts { matched: number; questionCount: number; skipped: { reason: string; count: number }[]; }
interface ActionPreview extends ActionCounts { token: string; eligible: number; }
interface ActionResult extends ActionCounts { completed: number; followUpFinalize?: ActionPreview | null; }
interface OpenAction { kind: GroupAction; scopeKey: string; pinned?: ActionPreview; }
interface ReviewSheet extends SubmissionSummary { testTitle?: string; nameTranscription?: string | null; }

const options = {
  allowedSorts: ["-updatedAt"], defaultSort: "-updatedAt", defaultPageSize: 25,
  enumParams: { tab: ["all", "finalize"], groupBy: ["template", "student"] },
  textParams: ["group", "studentId"],
} as const;

const unassigned = "unassigned";
function groupLabel(group: ReviewGroup) {
  return group.studentNumber ? `${group.label}（${group.studentNumber}）` : group.label;
}

export function ReviewGroups({ onlyFinalize, onActionComplete }: { onlyFinalize: boolean; onActionComplete: () => void }) {
  const list = useListQueryState(options);
  const navigate = useNavigate();
  const legacyStudentGroup = list.searchParams.get("groupBy") === "student";
  const group = legacyStudentGroup ? null : list.searchParams.get("group");
  const student = group ? list.searchParams.get("studentId") : null;
  useEffect(() => {
    if (legacyStudentGroup) navigate("/review", { replace: true });
  }, [legacyStudentGroup, navigate]);
  const inList = !onlyFinalize && !group;
  const groups = useApiQuery<{items: ReviewGroup[]}>("review-groups:template",
    signal => api.get("/review/groups", {groupBy: "template"}, signal), !onlyFinalize);
  const students = useApiQuery<{items: ReviewGroup[]}>(`review-students:${group}`,
    signal => api.get("/review/groups", {groupBy: "student", templateId: group}, signal), !!group);
  const state = onlyFinalize ? "readyToFinalize" : "reviewQueue";
  const sheets = useApiQuery<PagedResponse<ReviewSheet>>(
    `review-sheets:${state}:${group}:${student}:${list.cursor ?? ""}:${list.pageSize}`,
    async signal => asPaged(await api.get("/submissions", {
      state, sort: list.sort, cursor: list.cursor, pageSize: list.pageSize,
      templateId: group || undefined,
      studentId: student && student !== unassigned ? student : undefined,
      assigned: student === unassigned ? false : undefined,
    }, signal)), !inList);
  const [action, setAction] = useState<OpenAction>();
  const [feedback, setFeedback] = useState<{ scope: string; action: GroupAction; result: ActionResult; testLabel?: string; studentLabel?: string }>();
  const [expiredToken, setExpiredToken] = useState("");
  const lastRequest = useRef<{ token: string; key: string } | null>(null);
  const [selectedPaper, setSelectedPaper] = useState<{id: string; scope: string}>();
  const [finalized, setFinalized] = useState<{ id: string; scope: string; name: string; testLabel?: string; studentLabel?: string }>();
  const key = `${state}:${group}:${student}`;
  useEffect(() => { setAction(undefined); setFeedback(undefined); setExpiredToken(""); }, [key]);
  const {reload: reloadGroups} = groups, {reload: reloadStudents} = students, {reload: reloadSheets} = sheets;
  useEffect(() => {
    function refresh(event: Event) {
      if ((event as CustomEvent<{ type?: string }>).detail?.type === "review.counts") {
        reloadGroups(); reloadStudents(); reloadSheets();
      }
    }
    window.addEventListener("ooki:status", refresh);
    return () => window.removeEventListener("ooki:status", refresh);
  }, [reloadGroups, reloadStudents, reloadSheets]);

  const scope: GroupScope | undefined = !onlyFinalize && group && group !== unassigned && student !== unassigned
    ? { groupBy: "template", groupId: group, ...(student && {studentId: student}) } : undefined;
  const current = groups.data?.items.find(item => (item.groupId ?? unassigned) === group);
  const selectedStudent = students.data?.items.find(item => (item.groupId ?? unassigned) === student);
  const selectedGroup = student ? selectedStudent : current;
  function refreshReview() {
    reloadGroups(); reloadStudents(); reloadSheets(); onActionComplete();
  }
  function requestKey(token: string) {
    if (lastRequest.current?.token !== token) lastRequest.current = {token, key: newIdempotencyKey()};
    return lastRequest.current.key;
  }
  function complete(result: ActionResult) {
    if (action) setFeedback({ scope: action.scopeKey, action: action.kind, result,
      testLabel: current && groupLabel(current), studentLabel: selectedStudent && groupLabel(selectedStudent) });
    setAction(undefined); setFinalized(undefined); refreshReview();
  }
  if (inList) return <Card className="review-overview">
    <div className="card__header"><h2>テスト一覧</h2></div>
    {groups.status === "loading" ? <LoadingState label="答案を読み込んでいます" />
      : groups.status === "error" ? <ErrorState error={groups.error} onRetry={groups.reload} />
      : groups.data?.items.length ? <ul className="review-overview-list">
        {groups.data.items.map(item => <li key={item.groupId ?? unassigned}>
          <Link to={`/review?group=${encodeURIComponent(item.groupId ?? unassigned)}`}>
            <div><strong>{groupLabel(item)}</strong>
              <small>{[
                item.needsNameReview && `氏名の確認 ${item.needsNameReview}件`,
                item.needsGradeReview && `採点の確認 ${item.needsGradeReview}件`,
                item.readyToFinalize && `確定待ち ${item.readyToFinalize}件`,
                item.failedCount && `処理エラー ${item.failedCount}件`,
              ].filter(Boolean).join(" ・ ")}</small>
            </div>
            <Badge tone="neutral">{item.submissionCount}件</Badge><Icon name="chevronRight" size={17} />
          </Link>
        </li>)}</ul> : <EmptyState icon="check" title="確認が必要な答案はありません" description="" />}
  </Card>;

  const items = sheets.data?.items ?? [];
  const latest = finalized?.scope === key ? finalized : undefined;
  const outcome = feedback?.scope === key ? feedback : undefined;
  const followUp = outcome?.action === "confirm" ? outcome.result.followUpFinalize : null;
  const questionsParams = new URLSearchParams({ tab: "grading", templateId: group ?? "" });
  if (student) questionsParams.set("studentId", student);
  const reportParams = new URLSearchParams();
  if (group && group !== unassigned) reportParams.set("templateId", group);
  if (student && student !== unassigned) reportParams.set("studentId", student);
  return <>
    <Card className="review-overview">
      <div className="card__header"><h2>{onlyFinalize ? "確定待ちの答案" : current ? groupLabel(current) : latest?.testLabel || outcome?.testLabel || "答案一覧"}</h2>
        <div className="button-row">
          {scope && selectedGroup && selectedGroup.submissionCount > 0 && <>
            {selectedGroup.needsGradeReview > 0 && <>
              <Link className="button button--secondary button--small" to={`/review?${questionsParams}`}>問題一覧</Link>
              <Button size="small" onClick={() => setAction({kind: "confirm", scopeKey: key})}>一括確認</Button>
            </>}
            {selectedGroup.readyToFinalize > 0 && <Button size="small" variant={selectedGroup.needsGradeReview > 0 ? "secondary" : "primary"}
              onClick={() => setAction({kind: "finalize", scopeKey: key})}>一括確定</Button>}
            <Button size="small" variant="secondary" leadingIcon="spark" onClick={() => setAction({kind: "regrade", scopeKey: key})}>一括再採点</Button>
          </>}
          {student !== unassigned && <Link className="button button--quiet button--small"
            to={reportParams.size ? `/reports?${reportParams}` : "/reports"}>確定済みの答案</Link>}
        </div>
      </div>
      {group && students.status === "error" && <ErrorState compact error={students.error} onRetry={students.reload} />}
      {group && (students.data?.items.length || student) ? <label className="review-student-filter">生徒
        <select aria-label="生徒" value={student ?? ""} onChange={e => { list.updateParam("studentId", e.target.value); setFeedback(undefined); }}>
          <option value="">すべての生徒</option>
          {students.data?.items.map(item => <option key={item.groupId ?? unassigned} value={item.groupId ?? unassigned}>{groupLabel(item)}</option>)}
          {student && !students.data?.items.some(item => (item.groupId ?? unassigned) === student) &&
            <option value={student}>{latest?.studentLabel || outcome?.studentLabel || "選択中の生徒"}</option>}
        </select></label> : null}
      {outcome && <InlineAlert tone={outcome.result.skipped.length || !outcome.result.completed ? "info" : "success"}
        action={followUp && followUp.eligible > 0 && followUp.token && followUp.token !== expiredToken ?
          <Button size="small" onClick={() => setAction({kind: "finalize", scopeKey: key, pinned: followUp})}>続けて一括確定</Button>
          : undefined}>
        {outcome.action === "confirm" ? `${outcome.result.completed}件の答案を確認済みにしました。`
          : outcome.action === "finalize" ? (outcome.result.completed ? `${outcome.result.completed}件の採点を確定しました。` : "確定した答案はありません。")
          : `${outcome.result.completed}件の答案の再採点を受け付けました。`}
        <SkipReasons counts={outcome.result} />
      </InlineAlert>}
      {latest && <InlineAlert tone="success" action={<Link className="button button--secondary button--small"
        to={`/results/${encodeURIComponent(latest.id)}`}>採点結果の確認・修正</Link>}>
        {latest.name}の採点を確定しました。
      </InlineAlert>}
      {sheets.status === "loading" ? <LoadingState label="答案を読み込んでいます" />
        : sheets.status === "error" ? <ErrorState error={sheets.error} onRetry={sheets.reload} />
        : items.length ? <ul className="review-overview-list">{items.map(item => {
          const ready = isReadyToFinalize(item.state);
          const href = submissionWorkflowHref(item)
            ?? `/sessions/${encodeURIComponent(item.testSessionId ?? "")}`;
          const needsName = item.state === "needsNameReview" || item.state === "needs_name_review";
          const name = item.studentDisplayName || (needsName && item.nameTranscription ? `読み取り：${item.nameTranscription}` : item.fileName || "氏名未確認");
          return <li key={item.id} className="review-sheet-row"><Link to={href}><div><strong>{name}{item.studentNumber ? `（${item.studentNumber}）` : ""}</strong>
            <small>{item.testTitle || item.fileName || "答案"}{item.attemptNumber && item.attemptNumber > 1 ? ` ・ ${item.attemptNumber}回目` : ""}</small>
          </div>
            {ready && item.totalEarnedPointsMilli != null && item.totalPossiblePointsMilli != null &&
              <span>{formatPoints(item.totalEarnedPointsMilli)} / {formatPoints(item.totalPossiblePointsMilli)}{item.correctnessOnly ? "問正解" : "点"}</span>}
            {needsName ? <Badge tone="warning">氏名を確認</Badge> : <StatusBadge status={item.state} />}<Icon name="chevronRight" size={17} /></Link>
            {ready && <Button size="small" onClick={() => setSelectedPaper({id: item.id, scope: key})}>採点を確定</Button>}
          </li>;
        })}</ul> : <EmptyState icon="check" title="該当する答案はありません" description="" />}
      {(list.page > 1 || sheets.data?.nextCursor) && <ListPagination page={list.page} pageSize={list.pageSize}
        itemCount={items.length} totalApproximate={sheets.data?.totalApproximate} hasNext={list.canNavigateNext(sheets.data?.nextCursor)}
        canGoPrevious={list.canGoPrevious} onNext={() => list.nextPage(sheets.data?.nextCursor)}
        onPrevious={list.previousPage} onPageSizeChange={list.setPageSize} />}
    </Card>
    {action?.scopeKey === key && scope && <GroupActionDialog key={`${key}:${action.kind}:${action.pinned?.token ?? ""}`}
      scope={scope} action={action.kind} pinned={action.pinned} onClose={() => setAction(undefined)}
      onExpired={token => { setExpiredToken(token); refreshReview(); }}
      requestKey={requestKey}
      label={[current ? groupLabel(current) : outcome?.testLabel, selectedStudent ? groupLabel(selectedStudent) : outcome?.studentLabel].filter(Boolean).join(" ・ ")}
      onComplete={complete} />}
    {selectedPaper?.scope === key && <FinalizeSubmissionDialog key={selectedPaper.id} submissionId={selectedPaper.id}
      onClose={() => setSelectedPaper(undefined)} onFinalized={name => {
        setFinalized({...selectedPaper, name, testLabel: current && groupLabel(current), studentLabel: selectedStudent && groupLabel(selectedStudent)});
        setSelectedPaper(undefined); setFeedback(undefined); refreshReview();
      }} />}
  </>;
}

function SkipReasons({ counts }: { counts: ActionCounts }) {
  return counts.skipped.length ? <ul>{counts.skipped.map(item => <li key={item.reason}>{item.reason}（{item.count}件）</li>)}</ul> : null;
}

function GroupActionDialog({ scope, label, action, pinned, requestKey, onClose, onExpired, onComplete }: {
  scope: GroupScope; label: string; action: GroupAction; pinned?: ActionPreview; requestKey: (token: string) => string;
  onClose: () => void; onExpired: (token: string) => void; onComplete: (result: ActionResult) => void;
}) {
  const preview = useApiQuery<ActionPreview>(JSON.stringify([scope, action]), signal =>
    api.post("/review/group-actions/preview", { ...scope, action }, { signal }), !pinned);
  const target = pinned ?? (preview.status === "success" ? preview.data : undefined);
  const [working, setWorking] = useState(false);
  const submitting = useRef(false);
  const [invalid, setInvalid] = useState(false);
  const [error, setError] = useState<string>();
  async function submit() {
    if (!target?.eligible || !target.token || invalid || submitting.current) return;
    submitting.current = true;
    setWorking(true); setError(undefined);
    try {
      onComplete(await api.post("/review/group-actions", {token: target.token}, {idempotencyKey: requestKey(target.token)}));
    } catch (reason) {
      if (reason instanceof ApiError && (reason.problem.code === "REVIEW_PREVIEW_EXPIRED" || reason.status === 401 || reason.status === 403)) {
        setInvalid(true); onExpired(target.token);
      }
      setError(reason instanceof Error ? reason.message : "実行できませんでした。");
    } finally {
      submitting.current = false; setWorking(false);
    }
  }
  const confirming = action === "confirm";
  const finalizing = action === "finalize";
  return <Modal open title={confirming ? "採点を一括確認" : finalizing ? "採点を一括確定" : "答案を一括再採点"} description={label}
    onClose={() => !working && onClose()} size="small" footer={<>
      <Button variant="secondary" disabled={working} onClick={onClose}>戻る</Button>
      <Button leadingIcon={action === "regrade" ? "spark" : undefined}
        disabled={working || invalid || !target?.eligible || !target.token} onClick={() => void submit()}>
        {working ? "処理中…" : confirming ? "確認済みにする" : finalizing && target?.eligible ? `${target.eligible}件の採点を確定` : finalizing ? "採点を確定" : "再採点する"}</Button>
    </>}>
    {target ? <>
      <p><strong>{pinned ? `今回確認した答案 ${target.eligible}件` : `対象 ${target.eligible} / ${target.matched} 件`}</strong>
        {confirming && `（未確認の設問 ${target.questionCount}問）`}</p>
      <p>{confirming ? "対象の設問を現在の採点内容で確認済みにします。続けて採点を確定できます。"
        : finalizing ? "採点結果に反映します。自動配信を設定している場合は、配信の対象になります。"
        : "対象の答案を全問、最初から採点し直します。これまでの採点と手直しは新しい結果に置き換わります。"}</p>
      <SkipReasons counts={target} />
    </> : preview.status === "error" ? <ErrorState compact error={preview.error} onRetry={preview.reload} />
      : <LoadingState label="対象の答案を確認しています" />}
    {error && <InlineAlert tone="danger">{error}</InlineAlert>}
  </Modal>;
}
