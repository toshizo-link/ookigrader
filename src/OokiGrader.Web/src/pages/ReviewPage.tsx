import {
  useEffect,
  useMemo,
  useRef,
  useState,
  type FormEvent,
} from "react";
import { Link, useLocation, useSearchParams } from "../router";
import { WorkflowBackLink, useWorkflowReturn } from "../components/WorkflowBackLink";
import { FinalizeSubmissionDialog } from "../components/FinalizeSubmissionDialog";
import { ReviewGroups } from "../components/ReviewGroups";
import { FilterDisclosure, ListPagination } from "../components/ListControls";
import { useListQueryState } from "../hooks/useListQueryState";
import { gradingReasonText } from "../lib/gradingReason";
import { focusReviewDetail } from "../lib/focusReviewDetail";
import "../styles/reception.css";
import "../styles/reviewLists.css";
import { useSession } from "../auth/SessionContext";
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
  SearchInput,
  Score,
  StatusBadge,
  Tabs,
} from "../components/ui";
import { useApiQuery } from "../hooks/useApiQuery";
import { ApiError, api, asPaged, newIdempotencyKey } from "../lib/api";
import {
  classNames,
  formatPoints,
} from "../lib/format";
import type {
  GradeReviewItem,
  NameCandidate,
  NameReviewItem,
  PagedResponse,
  ReviewCounts,
  StudentSummary,
} from "../types";

type ReviewTab = "all" | "name" | "grading";

export function ReviewPage() {
  const [searchParams, setSearchParams] = useSearchParams();
  const location = useLocation();
  const { hasAnyRole } = useSession();
  const canGrade = hasAnyRole("administrator", "teacher");
  const requested = searchParams.get("tab");
  const tab: ReviewTab = !canGrade || requested === "name" ? "name"
    : requested === "grading" ? "grading" : "all";
  const submissionParam = searchParams.get("submission");
  const questionId = searchParams.get("questionId");
  const finalizing = canGrade && requested === "finalize" && submissionParam;
  const parentParams = new URLSearchParams(searchParams);
  for (const key of ["questionId", "answer", "submission", "page", "pageSize", "cursor", "trail"]) parentParams.delete(key);
  const nameListParams = new URLSearchParams(searchParams);
  nameListParams.delete("submission");
  nameListParams.set("tab", "name");
  const fallback = questionId ? `/review?${parentParams}` : tab === "name" ? `/review?${nameListParams}` : "/review";
  const returnTarget = useWorkflowReturn(fallback);
  const inDetail = Boolean(searchParams.get("group") || submissionParam || questionId || requested === "finalize");
  const fromTest = tab === "grading" && searchParams.has("templateId") &&
    location.previousHref?.startsWith("/review?") && new URLSearchParams(location.previousHref.split("?")[1]).has("group");

  const reviewCounts = useApiQuery<ReviewCounts>(
    "review-counts",
    (signal) => api.get("/review/counts", undefined, signal),
  );
  useEffect(() => {
    function handleStatus(event: Event) {
      const detail = (event as CustomEvent<{ type?: string }>).detail;
      if (detail?.type === "review.counts") reviewCounts.reload();
    }

    window.addEventListener("ooki:status", handleStatus);
    return () => window.removeEventListener("ooki:status", handleStatus);
  }, [reviewCounts.reload]);


  function setTab(value: ReviewTab) {
    if (value === tab) return;
    const next = new URLSearchParams();
    if (value !== "all") next.set("tab", value);
    setSearchParams(next);
  }

  return (
    <div className="page review-page">
      <PageHeader
        title={finalizing ? "答案の確定" : tab === "name" && submissionParam ? "氏名の確認" : "答案一覧・確認"}
        backAction={inDetail || fromTest ? <WorkflowBackLink fallbackHref={fallback} /> : undefined}
      />
      {!inDetail && <Tabs
        value={tab}
        onChange={setTab}
        label="確認内容"
        tabs={[
          ...(canGrade ? [{ value: "all" as const, label: "答案一覧" }] : []),
          ...(canGrade
            ? [
                {
                  value: "grading" as const,
                  label: "問題一覧",
                  count: reviewCounts.data?.pendingQuestionCount,
                },
              ]
            : []),
          { value: "name", label: "氏名確認", count: reviewCounts.data?.needsNameReview },
        ]}
      />}
      {tab === "name" ? (
        <NameQueue
          preferredSubmission={submissionParam || undefined}
          onQueueChanged={() => { reviewCounts.reload(); if (submissionParam) returnTarget.goBack(); }}
        />
      ) : null}
      {tab === "grading" && canGrade ? (
        <QuestionQueue onQueueChanged={reviewCounts.reload} />
      ) : null}
      {tab === "all" && (finalizing ? (
        <FinalizeSubmissionDialog key={finalizing} submissionId={finalizing} onClose={returnTarget.goBack}
          onFinalized={() => { reviewCounts.reload(); returnTarget.goBack(); }} />
      ) : <ReviewGroups onlyFinalize={requested === "finalize"} onActionComplete={reviewCounts.reload} />)}
    </div>
  );
}

const nameSorts = ["oldest", "newest", "test", "name"];
const questionSorts = ["question", "-question", "test", "-count"];
const nameOptions = {
  allowedSorts: nameSorts, defaultSort: "oldest", enumParams: { tab: ["name"] },
  textParams: ["submission", "templateId"], defaultPageSize: 25,
};
const questionOptions = {
  allowedSorts: questionSorts, defaultSort: "question", enumParams: { tab: ["grading"] },
  textParams: ["questionId", "answer", "templateId", "studentId", "submission"], defaultPageSize: 100,
};
const sortLabels: Record<string, string> = {
  oldest: "受付が古い順", newest: "受付が新しい順", test: "テスト名順", name: "読み取った氏名順",
  question: "問題番号順", "-question": "問題番号の逆順", "-count": "確認待ちが多い順",
};

function ReviewListTools({ list, kind, sorts }: {
  list: ReturnType<typeof useListQueryState>; kind: "question" | "name"; sorts: string[];
}) {
  const tests = useApiQuery<{ items: { groupId: string; label: string }[] }>("review-filter-tests",
    signal => api.get("/review/groups", { groupBy: "template" }, signal));
  const filter = list.searchParams.get("templateId") || "";
  return <div className="review-list-tools">
    <SearchInput value={list.search} onChange={list.setSearch} label={kind === "question" ? "問題を検索" : "答案の氏名を検索"}
      placeholder={kind === "question" ? "テスト名・問題・生徒名・番号で検索" : "氏名・番号・テスト名で検索"} />
    <FilterDisclosure label="絞り込み・並び替え" count={Number(Boolean(filter)) + Number(list.sort !== sorts[0])}>
      <div className="list-sort-controls">
        <label><span>テスト</span><select value={filter} onChange={e => list.updateParam("templateId", e.target.value)}>
          <option value="">すべてのテスト</option>
          {tests.data?.items.map(test => <option key={test.groupId} value={test.groupId}>{test.label}</option>)}
          {filter && !tests.data?.items.some(test => test.groupId === filter) && <option value={filter}>選択中のテスト</option>}
        </select></label>
        <label><span>並び順</span><select value={list.sort} onChange={e => list.updateParam("sort", e.target.value === sorts[0] ? "" : e.target.value)}>
          {sorts.map(value => <option key={value} value={value}>{sortLabels[value]}</option>)}
        </select></label>
      </div>
    </FilterDisclosure>
  </div>;
}

function NameQueue({ preferredSubmission, onQueueChanged }: { preferredSubmission?: string; onQueueChanged: () => void }) {
  const list = useListQueryState(nameOptions);
  const params = preferredSubmission ? { submissionId: preferredSubmission } : {
    q: list.searchParams.get("q") || undefined, templateId: list.searchParams.get("templateId") || undefined,
    sort: list.sort, pageSize: list.pageSize, cursor: list.cursor,
  };
  const query = useApiQuery<PagedResponse<NameReviewItem>>(JSON.stringify(["name-queue", params]),
    async signal => asPaged(await api.get("/review/name", params, signal)));
  if (preferredSubmission) return <NameReview key={preferredSubmission} query={query} submissionId={preferredSubmission} onQueueChanged={onQueueChanged} />;
  return <Card className="review-overview">
    <ReviewListTools list={list} kind="name" sorts={nameSorts} />
    {query.status === "loading" ? <LoadingState label="答案を読み込んでいます" />
      : query.status === "error" ? <ErrorState error={query.error} onRetry={query.reload} />
      : query.data?.items.length ? <ul className="review-overview-list">{query.data.items.map(item => {
        const next = new URLSearchParams(list.searchParams);
        next.set("tab", "name");
        next.set("submission", item.submissionId);
        return <li key={item.id}><Link to={`/review?${next}`}>
          <div><small>{item.testTitle || item.originalFileName}</small>
            <strong>{item.transcription || "判読できない氏名"}{item.transcribedStudentNumber ? `（${item.transcribedStudentNumber}）` : ""}</strong></div>
          <Badge tone="neutral">{item.candidates.length ? `候補${item.candidates.length}名` : "候補なし"}</Badge><Icon name="chevronRight" size={17} />
        </Link></li>;
      })}</ul> : <EmptyState icon="check" title="該当する答案はありません" description="" />}
    {(list.page > 1 || query.data?.nextCursor) && <ListPagination
      page={list.page} pageSize={list.pageSize} itemCount={query.data?.items.length ?? 0} totalApproximate={query.data?.totalApproximate}
      hasNext={list.canNavigateNext(query.data?.nextCursor)} canGoPrevious={list.canGoPrevious}
      onNext={() => list.nextPage(query.data?.nextCursor)} onPrevious={list.previousPage} onPageSizeChange={list.setPageSize}
    />}
  </Card>;
}

interface QuestionReviewGroup { id: string; label: string; questionText: string; testTitle: string; count: number; }

function QuestionQueue({ onQueueChanged }: { onQueueChanged: () => void }) {
  const list = useListQueryState(questionOptions);
  const questionId = list.searchParams.get("questionId");
  const filters = {
    q: list.searchParams.get("q") || undefined, templateId: list.searchParams.get("templateId") || undefined,
    studentId: list.searchParams.get("studentId") || undefined,
  };
  const groups = useApiQuery<{ items: QuestionReviewGroup[] }>(JSON.stringify(["questions", list.sort, filters]),
    signal => api.get("/review/grading/groups", { ...filters, mode: "question", sort: list.sort }, signal), !questionId);
  const query = useApiQuery<PagedResponse<GradeReviewItem>>(JSON.stringify(["question-answers", questionId, filters, list.cursor, list.pageSize]),
    async signal => asPaged(await api.get("/review/grading", {
      ...filters, questionId, pageSize: list.pageSize, cursor: list.cursor,
    }, signal)), Boolean(questionId));
  if (questionId) return <>
    <GradeReview query={query} onQueueChanged={onQueueChanged} />
    {(list.page > 1 || query.data?.nextCursor) && <ListPagination
      page={list.page} pageSize={list.pageSize} itemCount={query.data?.items.length ?? 0} totalApproximate={query.data?.totalApproximate}
      hasNext={list.canNavigateNext(query.data?.nextCursor)} canGoPrevious={list.canGoPrevious}
      onNext={() => list.nextPage(query.data?.nextCursor)} onPrevious={list.previousPage} onPageSizeChange={list.setPageSize}
    />}
  </>;
  return <Card className="review-overview">
    <ReviewListTools list={list} kind="question" sorts={questionSorts} />
    {groups.status === "loading" ? <LoadingState label="問題を読み込んでいます" />
      : groups.status === "error" ? <ErrorState error={groups.error} onRetry={groups.reload} />
      : groups.data?.items.length ? <ul className="review-overview-list">{groups.data.items.map(group => {
        const next = new URLSearchParams(list.searchParams);
        next.set("questionId", group.id);
        return <li key={group.id}><Link to={`/review?${next}`}>
          <div><small>{group.testTitle}</small><strong>{group.label}　{group.questionText}</strong></div>
          <Badge tone="neutral">答案{group.count}件</Badge><Icon name="chevronRight" size={17} />
        </Link></li>;
      })}</ul> : <EmptyState icon="check" title="該当する問題はありません" description="" />}
  </Card>;
}

function NameReview({
  query,
  submissionId,
  onQueueChanged,
}: {
  query: ReturnType<typeof useApiQuery<PagedResponse<NameReviewItem>>>;
  submissionId: string;
  onQueueChanged: () => void;
}) {
  const [candidateId, setCandidateId] = useState("");
  const [rosterSearch, setRosterSearch] = useState("");
  const [working, setWorking] = useState(false);
  const [error, setError] = useState<string>();
  const [duplicateConflict, setDuplicateConflict] = useState<{
    studentId: string;
    existingSubmissionId?: string;
    existingAttemptNumber?: number;
    nextAttemptNumber?: number;
  }>();
  const searchRef = useRef<HTMLInputElement>(null);

  const selected = query.data?.items.find(item => item.submissionId === submissionId);
  useEffect(() => {
    setCandidateId(selected?.candidates[0]?.studentId || "");
    setRosterSearch("");
    setError(undefined);
  }, [selected?.id, selected?.candidates]);

  const roster = useApiQuery<PagedResponse<StudentSummary>>(
    `name-review-search:${rosterSearch}`,
    async (signal) =>
      asPaged(
        await api.get(
          "/students",
          { search: rosterSearch, status: "active", pageSize: 10 },
          signal,
        ),
      ),
    rosterSearch.trim().length > 0,
  );

  const candidates = useMemo(() => {
    if (!rosterSearch.trim()) return selected?.candidates || [];
    return (roster.data?.items || []).map(
      (student): NameCandidate => ({
        studentId: student.id,
        displayName: student.displayName,
        kana:
          student.kana ||
          [student.familyNameKana, student.givenNameKana]
            .filter(Boolean)
            .join(" "),
        studentNumber: student.studentNumber,
        classLabel: student.classLabel,
        evidence: ["名簿検索"],
      }),
    );
  }, [roster.data, rosterSearch, selected?.candidates]);

  useEffect(() => {
    function handleKeyboard(event: KeyboardEvent) {
      const target = event.target as HTMLElement;
      if (
        target.closest("input, textarea, select, button, a") ||
        target.isContentEditable
      ) {
        return;
      }
      if (event.key === "/") {
        event.preventDefault();
        searchRef.current?.focus();
      } else if (/^[1-5]$/.test(event.key)) {
        const candidate = candidates[Number(event.key) - 1];
        if (candidate) setCandidateId(candidate.studentId);
      } else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
        event.preventDefault();
        const current = Math.max(
          0,
          candidates.findIndex((item) => item.studentId === candidateId),
        );
        const next =
          event.key === "ArrowDown"
            ? Math.min(candidates.length - 1, current + 1)
            : Math.max(0, current - 1);
        if (candidates[next]) setCandidateId(candidates[next].studentId);
      } else if (event.key === "Enter" && candidateId && !working) {
        event.preventDefault();
        void assign(candidateId);
      }
    }
    document.addEventListener("keydown", handleKeyboard);
    return () => document.removeEventListener("keydown", handleKeyboard);
  });

  async function completeAction(
    action: "assignStudent" | "markUnidentified",
    body: object,
  ) {
    if (!selected || working) return;
    setWorking(true);
    setError(undefined);
    try {
      await api.post(
        `/submissions/${encodeURIComponent(selected.submissionId)}:${action}`,
        body,
        { idempotencyKey: newIdempotencyKey() },
      );
      query.reload();
      onQueueChanged();
    } catch (reason) {
      setError(
        reason instanceof Error ? reason.message : "割り当てを保存できませんでした。",
      );
    } finally {
      setWorking(false);
    }
  }

  async function assign(
    studentId: string,
    duplicateResolution?: "additionalAttempt" | "replaceCanonical",
  ) {
    if (!selected || working) return;
    setWorking(true);
    setError(undefined);
    try {
      await api.post(
        `/submissions/${encodeURIComponent(selected.submissionId)}:assignStudent`,
        {
          studentId,
          sourceRevision: selected.sourceRevision,
          reasonCode: duplicateResolution
            ? "teacher_resolved_duplicate"
            : "teacher_confirmed_handwriting",
          note: "",
          duplicateResolution,
          attemptNumber:
            duplicateResolution === "additionalAttempt"
              ? duplicateConflict?.nextAttemptNumber
              : undefined,
        },
        { idempotencyKey: newIdempotencyKey() },
      );
      setDuplicateConflict(undefined);
      query.reload();
      onQueueChanged();
    } catch (reason) {
      if (
        reason instanceof ApiError &&
        reason.problem.code === "CANONICAL_SUBMISSION_DUPLICATE"
      ) {
        setDuplicateConflict({
          studentId,
          existingSubmissionId: reason.problem.existingSubmissionId,
          existingAttemptNumber: reason.problem.existingAttemptNumber,
          nextAttemptNumber: reason.problem.nextAttemptNumber,
        });
      } else {
        setError(
          reason instanceof Error
            ? reason.message
            : "割り当てを保存できませんでした。",
        );
      }
    } finally {
      setWorking(false);
    }
  }

  if (query.status === "loading") {
    return <LoadingState label="生徒名の確認待ちを読み込んでいます" />;
  }
  if (query.status === "error") {
    return <ErrorState error={query.error} onRetry={query.reload} />;
  }
  if (!query.data?.items.length || !selected) {
    return (
      <Card>
        <EmptyState
          icon="check"
          title="生徒名の確認待ちはありません" description=""
        />
      </Card>
    );
  }

  return (
    <>
      <Card className="name-review-workspace" aria-label="選んだ答案の氏名確認">
        {error ? (
          <InlineAlert tone="danger">
            <p>{error}</p>
          </InlineAlert>
        ) : null}
        <div className="review-workspace-heading">
          <div>
            <span>答案から読み取った氏名</span>
            <h2>{selected.transcription || "判読できませんでした"}</h2>
          </div>
          <Badge tone="warning">確認が必要</Badge>
        </div>
        <div className="name-review-grid">
          <div className="crop-panel">
            <span className="crop-panel__label">答案全体（1ページ目）</span>
            <div className="name-crop">
              {selected.nameCropUrl ? (
                <img src={selected.nameCropUrl} alt="答案の1ページ目" />
              ) : (
                <span>答案ページを表示できません</span>
              )}
            </div>
            {selected.qualityWarnings?.map((warning) => (
              <InlineAlert tone="warning" key={warning}>
                <p>{warning}</p>
              </InlineAlert>
            ))}
          </div>
          <div className="candidate-panel">
            <label className="search-input">
              <span className="sr-only">在籍中の生徒を検索</span>
              <Icon name="search" size={18} />
              <input
                ref={searchRef}
                type="search"
                value={rosterSearch}
                onChange={(event) => {
                  const value = event.target.value;
                  setRosterSearch(value);
                  setCandidateId(
                    value.trim()
                      ? ""
                      : selected.candidates[0]?.studentId || "",
                  );
                }}
                placeholder="名簿全体を検索（/）"
              />
            </label>
            {rosterSearch.trim() && roster.status === "loading" ? (
              <LoadingState compact label="名簿を検索しています" />
            ) : rosterSearch.trim() && roster.status === "error" ? (
              <ErrorState error={roster.error} onRetry={roster.reload} compact />
            ) : candidates.length ? (
              <div className="candidate-list" role="radiogroup" aria-label="生徒候補">
                {candidates.slice(0, 10).map((candidate, index) => (
                  <label
                    className={classNames(
                      candidateId === candidate.studentId && "is-selected",
                    )}
                    key={candidate.studentId}
                  >
                    <input
                      type="radio"
                      name="student-candidate"
                      value={candidate.studentId}
                      checked={candidateId === candidate.studentId}
                      onChange={() => setCandidateId(candidate.studentId)}
                    />
                    <span className="candidate-list__rank">
                      {index < 5 ? index + 1 : "・"}
                    </span>
                    <span className="candidate-list__copy">
                      <strong>{candidate.displayName}</strong>
                      <span>
                        {candidate.kana || "カナ未設定"}・
                        {candidate.studentNumber || "番号未設定"}
                      </span>
                      <small>
                        {[candidate.classLabel, ...(candidate.evidence || [])]
                          .filter(Boolean)
                          .join("・") || "在籍中"}
                      </small>
                    </span>
                    {candidate.confidenceLabel ? (
                      <Badge tone="neutral">{candidate.confidenceLabel}</Badge>
                    ) : null}
                  </label>
                ))}
              </div>
            ) : (
              <EmptyState
                icon="search"
                title="候補が見つかりません"
                description="氏名や生徒番号を変えて検索してください。"
              />
            )}
          </div>
        </div>
        <div className="review-footer">
          <div className="review-footer__secondary">
            <Button
              variant="quiet"
              disabled={working}
              onClick={() =>
                void completeAction("markUnidentified", {
                  sourceRevision: selected.sourceRevision,
                  status: "unidentified",
                })
              }
            >
              判読できない
            </Button>
            <Button
              variant="quiet"
              disabled={working}
              onClick={() =>
                void completeAction("markUnidentified", {
                  sourceRevision: selected.sourceRevision,
                  status: "nonStudentSample",
                })
              }
            >
              生徒の答案ではない
            </Button>
          </div>
          <Button
            size="large"
            disabled={!candidateId || working}
            onClick={() => void assign(candidateId)}
          >
            {working ? "割り当てています…" : "この生徒に割り当てる"}
          </Button>
        </div>
        <p className="keyboard-help">
          <kbd>1</kbd>〜<kbd>5</kbd> 候補を選択　<kbd>↑</kbd>
          <kbd>↓</kbd> 移動　<kbd>Enter</kbd> 決定　<kbd>/</kbd> 検索
        </p>
      </Card>
      <Modal
        open={Boolean(duplicateConflict)}
        onClose={() => !working && setDuplicateConflict(undefined)}
        title="同じ生徒の答案が既にあります"
        description="点数や進捗を二重に数えないよう、この答案の扱いを選んでください。"
        size="small"
        footer={
          <>
            <Button
              variant="secondary"
              disabled={working}
              onClick={() => setDuplicateConflict(undefined)}
            >
              生徒を選び直す
            </Button>
            <Button
              variant="quiet"
              disabled={working}
              onClick={() =>
                duplicateConflict &&
                void assign(
                  duplicateConflict.studentId,
                  "additionalAttempt",
                )
              }
            >
              第{duplicateConflict?.nextAttemptNumber ?? 2}回として登録
            </Button>
            <Button
              disabled={working}
              onClick={() =>
                duplicateConflict &&
                void assign(
                  duplicateConflict.studentId,
                  "replaceCanonical",
                )
              }
            >
              この答案を成績に使う
            </Button>
          </>
        }
      >
        <InlineAlert tone="warning">
          <p>
            既存答案
            {duplicateConflict?.existingAttemptNumber
              ? `（第${duplicateConflict.existingAttemptNumber}回）`
              : ""}
            が成績の集計に使われています。
          </p>
        </InlineAlert>
        <p>
          「第{duplicateConflict?.nextAttemptNumber ?? 2}
          回として登録」を選ぶと、今の答案を成績に使い、この答案は別の受験分として保存します。「この答案を成績に使う」を選ぶと、以前の答案は受験履歴に残ります。
        </p>
      </Modal>
    </>
  );
}

function GradeReview({
  query,
  onQueueChanged,
}: {
  query: ReturnType<typeof useApiQuery<PagedResponse<GradeReviewItem>>>;
  onQueueChanged: () => void;
}) {
  const [searchParams, setSearchParams] = useSearchParams();
  const selectedId = searchParams.get("answer");
  function chooseAnswer(id: string) {
    setSearchParams(current => {
      const next = new URLSearchParams(current);
      next.set("answer", id);
      return next;
    }, { replace: true });
  }
  const detailRef = useRef<HTMLElement>(null);
  const [points, setPoints] = useState(0);
  const [transcription, setTranscription] = useState("");
  const [working, setWorking] = useState(false);
  const [error, setError] = useState<string>();

  const items = query.data?.items ?? [];
  const selected = items.find(item => item.id === selectedId) ?? items[0];
  useEffect(() => {
    if (!selected) return;
    setPoints(selected.proposedPointsMilli / 1000);
    setTranscription(selected.transcription || "");
    setError(undefined);
  }, [selected]);

  async function saveOverride(event: FormEvent) {
    event.preventDefault();
    if (!selected) return;
    setWorking(true);
    setError(undefined);
    try {
      await api.post(
        `/submissions/${encodeURIComponent(selected.submissionId)}/results/${encodeURIComponent(selected.resultId)}:override`,
        {
          sourceResultRevision: selected.sourceResultRevision,
          awardedPointsMilli: Math.round(points * 1000),
          outcome:
            points <= 0
              ? "incorrect"
              : points >= selected.maxPointsMilli / 1000
                ? "correct"
                : "partial",
          transcriptionCorrection:
            transcription !== selected.transcription ? transcription : undefined,
        },
        { idempotencyKey: newIdempotencyKey() },
      );
      query.reload();
      onQueueChanged();
    } catch (reasonValue) {
      setError(
        reasonValue instanceof ApiError && reasonValue.status === 412
          ? "別の先生がこの答案を更新しました。最新の内容を読み込んでください。"
          : reasonValue instanceof Error
            ? reasonValue.message
            : "採点を保存できませんでした。",
      );
    } finally {
      setWorking(false);
    }
  }

  if (query.status === "loading") {
    return <LoadingState label="採点の確認待ちを読み込んでいます" />;
  }
  if (query.status === "error") {
    return <ErrorState error={query.error} onRetry={query.reload} />;
  }
  if (!query.data?.items.length || !selected) {
    return (
      <Card>
        <EmptyState
          icon="check"
          title="採点の確認待ちはありません"
          description="判読困難、部分点、漢字判定など先生の判断が必要な答案が表示されます。"
        />
      </Card>
    );
  }

  const reviewReason = gradingReasonText(selected.warning) ?? gradingReasonText(selected.reason);
  return (
    <>
      <div className="review-layout review-layout--grading">
        <aside className="review-queue-list" aria-labelledby="question-review-answers">
          <div className="review-queue-list__header">
            <strong id="question-review-answers">この問題の答案</strong>
            <small>{query.data.totalApproximate ?? items.length}件</small>
          </div>
          {query.data.items.map((item) => (
            <button
              type="button"
              className={item.id === selected.id ? "is-selected" : ""}
              aria-pressed={item.id === selected.id}
              key={item.id}
              onClick={() => { chooseAnswer(item.id); focusReviewDetail(detailRef); }}
            >
              <span>{item.questionLabel}</span>
              <div>
                <strong>
                  {item.studentDisplayName || "氏名未確認"}
                </strong>
                <small>
                  {item.transcription || "読み取り結果なし"}
                </small>
              </div>
              <Icon name="chevronRight" size={17} />
            </button>
          ))}
        </aside>
        <section className="grade-review-workspace" ref={detailRef} tabIndex={-1} aria-label="選んだ設問の採点">
          <header className="grade-context">
            <div>
              <Badge tone="neutral">{selected.questionLabel}</Badge>
              <strong>{selected.studentDisplayName || "氏名未確認"}</strong>
              <h2>{selected.questionText}</h2>
              <p>
                正解:{" "}
                <strong>
                  {selected.expectedAnswers?.join("・") || "採点基準を参照"}
                </strong>
              </p>
            </div>
            <div>
              {selected.correctnessOnly ? <Badge tone="neutral">正誤のみ</Badge> : <>
                <span>配点</span>
                <strong>{formatPoints(selected.maxPointsMilli)}点</strong>
              </>}
              {selected.kanjiRequired ? (
                <Badge tone="warning">漢字必須</Badge>
              ) : null}
              <Link
                className="button button--secondary button--small"
                to={`/submissions/${encodeURIComponent(selected.submissionId)}/grading`}
              >
                この答案をまとめて確認
              </Link>
            </div>
          </header>
          {error ? (
            <InlineAlert tone="danger">
              <p>{error}</p>
            </InlineAlert>
          ) : null}
          {reviewReason ? (
            <InlineAlert tone="warning" title="確認が必要な理由">
              <p>{reviewReason}</p>
            </InlineAlert>
          ) : null}
          {selected.qualityWarnings?.map((warning) => (
            <InlineAlert tone="warning" key={warning}>
              <p>{warning}</p>
            </InlineAlert>
          ))}
          <div className="grade-answer-card">
            <div className="grade-answer-card__crop">
              <span>答案全体（1ページ目）</span>
              {selected.answerCropUrl ? (
                <img src={selected.answerCropUrl} alt="答案の1ページ目" />
              ) : (
                <div>答案画像を表示できません</div>
              )}
            </div>
            <form onSubmit={saveOverride}>
              <Field label="読み取り結果" htmlFor="grade-transcription">
                <input
                  id="grade-transcription"
                  value={transcription}
                  onChange={(event) => setTranscription(event.target.value)}
                />
              </Field>
              <div className="proposed-grade">
                <span>提案</span>
                <StatusBadge status={selected.proposedOutcome} />
                {!selected.correctnessOnly && <Score
                  compact
                  earned={formatPoints(selected.proposedPointsMilli)}
                  possible={formatPoints(selected.maxPointsMilli)}
                />}
              </div>
              {selected.correctnessOnly ? <fieldset>
                <legend>判定</legend>
                <div className="quick-score-buttons">
                  <button type="button" aria-pressed={points === 1} onClick={() => setPoints(1)}>正解</button>
                  <button type="button" aria-pressed={points === 0} onClick={() => setPoints(0)}>不正解</button>
                </div>
              </fieldset> : <fieldset>
                <legend>点数</legend>
                <div className="quick-score-buttons">
                  {Array.from(
                    new Set([
                      0,
                      Math.round(
                        selected.maxPointsMilli /
                          2 /
                          selected.pointIncrementMilli,
                      ) *
                        selected.pointIncrementMilli /
                        1000,
                      selected.maxPointsMilli / 1000,
                    ]),
                  ).map((value) => (
                    <button
                      type="button"
                      className={points === value ? "is-selected" : ""}
                      aria-pressed={points === value}
                      onClick={() => setPoints(value)}
                      key={value}
                    >
                      {value}点
                    </button>
                  ))}
                  <label>
                    <span className="sr-only">任意の点数</span>
                    <input
                      type="number"
                      min={0}
                      max={selected.maxPointsMilli / 1000}
                      step={selected.pointIncrementMilli / 1000}
                      value={points}
                      onChange={(event) => setPoints(Number(event.target.value))}
                    />
                    <span>点</span>
                  </label>
                </div>
              </fieldset>}
              <div className="provisional-total">
                <span>この問題の確定点</span>
                <strong>
                  {points} / {selected.maxPointsMilli / 1000}点
                </strong>
              </div>
              <Button
                type="submit"
                size="large"
                disabled={
                  working ||
                  points < 0 ||
                  points > selected.maxPointsMilli / 1000
                }
              >
                {working ? "保存しています…" : "この採点を確定して次へ"}
              </Button>
            </form>
          </div>
        </section>
      </div>
    </>
  );
}
