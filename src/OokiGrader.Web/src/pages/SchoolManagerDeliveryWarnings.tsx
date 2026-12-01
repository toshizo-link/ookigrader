import { ErrorState, InlineAlert } from "../components/ui";
import { useApiQuery } from "../hooks/useApiQuery";
import { api } from "../lib/api";
import { formatDateTime } from "../lib/format";
import { Link } from "../router";

interface Delivery {
  id: string;
  kind: string;
  submissionId?: string | null;
  state: string;
  sentAt?: string | null;
  lastErrorCode?: string | null;
}

const path = "/admin/school-manager/deliveries";
const limit = 200;

export function SchoolManagerDeliveryWarnings() {
  const query = useApiQuery<{ items: Delivery[] }>(path, (signal) => api.get(path, { limit }, signal));
  if (query.status === "error") {
    return <ErrorState compact title="スクマネの配信記録を読み込めませんでした" error={query.error} onRetry={query.reload} />;
  }
  if (!query.data || query.status === "loading") return null;
  const warnings = query.data.items.filter(
    (delivery) => delivery.state === "sent" && delivery.lastErrorCode === "school_manager_resolution_unconfirmed",
  );
  if (!warnings.length) return null;

  return (
    <InlineAlert tone="warning" title={`送信時に「解決済」を確認できなかった配信が${warnings.length}件あります`}>
      <p>これらのメッセージは送信済みです。スクマネで該当のメッセージを開き、「対応中」の場合は「状況」を「解決済」に変更して「完了」を押してください。</p>
      <details>
        <summary>対象の送信日時を表示（直近{limit}件の配信から）</summary>
        <ul>
          {warnings.map((delivery) => (
            <li key={delivery.id}>
              {formatDateTime(delivery.sentAt)}　{delivery.kind === "pass_fail_table" ? "合否表" : "採点結果"}
              {delivery.submissionId && <>　<Link to={`/results/${encodeURIComponent(delivery.submissionId)}`}>対象の答案を確認</Link></>}
            </li>
          ))}
        </ul>
      </details>
    </InlineAlert>
  );
}
