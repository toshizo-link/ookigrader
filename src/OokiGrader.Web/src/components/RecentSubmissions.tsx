import { Icon } from "./Icon";
import { Card, EmptyState, ErrorState, SkeletonRows, StatusBadge } from "./ui";
import { Link } from "../router";
import { useApiQuery } from "../hooks/useApiQuery";
import { api, asPaged } from "../lib/api";
import { formatDateTime } from "../lib/format";
import { submissionWorkflowHref } from "../lib/submissionNavigation";
import type { PagedResponse, SubmissionSummary } from "../types";

export function RecentSubmissions({ refresh }: { refresh: number }) {
  const recent = useApiQuery<PagedResponse<SubmissionSummary>>(
    `recent-submissions:${refresh}`,
    async (signal) =>
      asPaged(
        await api.get(
          "/submissions",
          { sort: "-updatedAt", pageSize: 6 },
          signal,
        ),
      ),
  );
  return (
    <section aria-labelledby="recent-title">
      <Card>
        <div className="card__header">
          <div>
            <h2 id="recent-title">最近の答案</h2>
          </div>
        </div>
        {recent.status === "loading" ? (
          <SkeletonRows rows={4} />
        ) : recent.status === "error" ? (
          <ErrorState error={recent.error} onRetry={recent.reload} compact />
        ) : recent.data?.items.length ? (
          <div className="table-scroll">
            <table>
              <thead>
                <tr>
                  <th>答案</th>
                  <th>生徒</th>
                  <th>状態</th>
                  <th>更新日時</th>
                  <th>
                    <span className="sr-only">操作</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {recent.data.items.map((submission) => {
                  const workflowHref = submissionWorkflowHref(submission);
                  const destination =
                    workflowHref ||
                    (submission.testSessionId
                      ? `/sessions/${encodeURIComponent(submission.testSessionId)}`
                      : "/sessions");
                  return (
                    <tr className="linked-table-row" key={submission.id}>
                      <td>
                        <div className="table-primary">
                          <span className="file-icon">
                            <Icon name="file" size={18} />
                          </span>
                          <strong>{submission.fileName || "答案"}</strong>
                        </div>
                      </td>
                      <td>{submission.studentDisplayName || "未割り当て"}</td>
                      <td>
                        <StatusBadge status={submission.state} />
                      </td>
                      <td>{formatDateTime(submission.updatedAt)}</td>
                      <td className="table-action">
                        <Link
                          className="linked-table-row__link"
                          aria-label={`${submission.fileName || "答案"}を開く`}
                          to={destination}
                        >
                          <Icon name="chevronRight" size={18} />
                        </Link>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        ) : (
          <EmptyState
            title="答案はまだありません"
            description="取り込んだ答案がここに表示されます。"
            icon="upload"
          />
        )}
      </Card>
    </section>
  );
}
