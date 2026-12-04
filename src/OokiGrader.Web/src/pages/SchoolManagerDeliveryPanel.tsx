import { useEffect, useState } from "react";
import { Badge, Button, Card, ErrorState, Field, InlineAlert, LoadingState, Modal } from "../components/ui";
import { useApiQuery } from "../hooks/useApiQuery";
import { api, ApiError } from "../lib/api";
import { formatDateTime } from "../lib/format";
import { Link } from "../router";

const path = "/admin/school-manager";
type Mode = "off" | "check" | "live";
const modes = { off: "停止中", check: "宛先確認のみ", live: "自動送信中" };
type Settings = { configured: boolean; enabled: boolean; dryRun: boolean; username: string; settingsRevision: number };
type Delivery = {
  id: string; state: string; kind: string; studentNumber?: string; studentName?: string;
  submissionId?: string; testTitle?: string; sentAt?: string; lastDryRunAt?: string;
  lastErrorCode?: string; safeErrorDetail?: string;
};
type History = { items: Delivery[]; nextCursor?: string };
const stateNames: Record<string, string> = {
  pending: "準備中", ready: "送信待ち", sending: "送信中", sent: "送信済み", canceled: "取消済み", failed: "配信失敗",
};
function modeOf(settings: Settings): Mode {
  return settings.enabled ? (settings.dryRun ? "check" : "live") : "off";
}

export function SchoolManagerDeliveryPanel() {
  const config = useApiQuery<Settings>(path, signal => api.get(path, undefined, signal));
  const [editing, setEditing] = useState(false);
  const [status, setStatus] = useState("");
  const [pageStarts, setPageStarts] = useState([""]);
  const before = pageStarts[pageStarts.length - 1];
  const history = useApiQuery<History>(`deliveries:${status}:${before}`, signal =>
    api.get(path + "/deliveries", { limit: 25, status, before }, signal));
  useEffect(() => {
    if (before || editing) return;
    const timer = window.setInterval(() => {
      if (!document.hidden) history.reload();
    }, 30_000);
    return () => window.clearInterval(timer);
  }, [before, editing, history.reload]);
  return <Card>
    <div className="card__header">
      <div className="delivery-heading"><h2>自動配信</h2>
        {config.data && <Badge tone={config.data.enabled ? "accent" : "neutral"}>
          {config.data.configured ? modes[modeOf(config.data)] : "未設定"}
        </Badge>}
      </div>
      <Button variant="secondary" onClick={() => setEditing(true)} disabled={!config.data || config.status === "error"}>配信設定</Button>
    </div>
    {config.status === "error" && <ErrorState compact title="配信設定を読み込めませんでした" error={config.error} onRetry={config.reload} />}
    {editing && config.data && <DeliverySettings initial={config.data} onClose={() => setEditing(false)} onSaved={() => {
      setEditing(false); config.reload(); setPageStarts([""]); history.reload();
    }} />}
    <div className="delivery-history">
      <div className="delivery-history__toolbar"><h3>配信履歴</h3>
        <label>状態<select value={status} onChange={e => { setStatus(e.target.value); setPageStarts([""]); }}>
          <option value="">すべて</option><option value="sent">送信済み</option><option value="waiting">送信待ち</option>
          <option value="sending">送信中</option><option value="attention">要確認</option><option value="canceled">取消済み</option>
        </select></label>
        <Button variant="secondary" onClick={() => { config.reload(); history.reload(); }}>更新</Button>
      </div>
      {history.status === "loading" ? <LoadingState compact /> : history.status === "error" ?
        <ErrorState compact title="配信履歴を読み込めませんでした" error={history.error} onRetry={history.reload} /> :
        !history.data?.items?.length ? <p>{status ? "この状態の配信はありません。" : "配信履歴はまだありません。"}</p> :
        <div className="table-scroll"><table><thead><tr><th>生徒</th><th>配信内容</th><th>状態</th><th>送信日時</th></tr></thead>
          <tbody>{history.data.items.map(d => {
            const unknown = d.lastErrorCode === "message_send_outcome_unknown";
            const unresolved = d.state === "sent" && d.lastErrorCode === "school_manager_resolution_unconfirmed";
            const checked = d.state === "ready" && d.lastDryRunAt;
            const title = d.kind === "pass_fail_table" ? "クラス合否表" : d.testTitle || "採点結果";
            return <tr key={d.id}>
              <td>{d.studentName}<small>{d.studentNumber}</small></td>
              <td>{d.submissionId ? <Link to={`/results/${encodeURIComponent(d.submissionId)}`}>{title}</Link> : title}</td>
              <td><Badge tone={d.state === "sent" ? "success" : d.state === "failed" ? "warning" : "neutral"}>
                {unknown ? "送信結果不明" : checked ? "宛先確認済み・送信待ち" : stateNames[d.state] || "要確認"}
              </Badge>
                {unknown ? <small>スクマネの送信済みメッセージを確認してください。自動再送は行いません。</small>
                  : unresolved ? <small>スクマネで「対応中」の場合は「解決済」に変更してください。</small>
                  : d.state === "failed" && <small>{d.safeErrorDetail && /[ぁ-んァ-ン一-龯]/.test(d.safeErrorDetail)
                    ? d.safeErrorDetail : "スクマネの宛先と接続設定を確認してください。"}</small>}
              </td><td>{d.sentAt ? formatDateTime(d.sentAt) : "—"}</td>
            </tr>;
          })}</tbody></table></div>}
      {(before || history.data?.nextCursor) && <div className="button-row">
        <Button variant="secondary" disabled={!before || history.status === "loading"} onClick={() => setPageStarts(old => old.slice(0, -1))}>前の25件</Button>
        <Button variant="secondary" disabled={!history.data?.nextCursor || history.status === "loading"} onClick={() => {
          if (history.data?.nextCursor) setPageStarts([...pageStarts, history.data.nextCursor]);
        }}>次の25件</Button>
      </div>}
    </div>
  </Card>;
}

function DeliverySettings({ initial, onClose, onSaved }: { initial: Settings; onClose: () => void; onSaved: () => void }) {
  const [username, setUsername] = useState(initial.username || "");
  const [password, setPassword] = useState("");
  const [mode, setMode] = useState<Mode>(initial.configured ? modeOf(initial) : "check");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [stale, setStale] = useState(false);
  const requirePassword = !initial.configured || username.trim() !== initial.username;
  const startSending = mode === "live" && (!initial.enabled || initial.dryRun);
  async function save() {
    if (busy || stale) return;
    setBusy(true); setError("");
    try {
      await api.put(path, { baseUrl: "https://fsm.flens.jp/", username: username.trim(), password: password || null,
        enabled: mode !== "off", dryRun: mode !== "live", settingsRevision: initial.settingsRevision });
      setPassword(""); onSaved();
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 412) setStale(true);
      setError(cause instanceof Error ? cause.message : "配信設定を保存できませんでした。");
    } finally { setBusy(false); }
  }
  return <Modal open size="small" title="スクマネの配信設定" onClose={() => { if (!busy) onClose(); }}
    footer={<>
      <Button type="button" variant="secondary" disabled={busy} onClick={stale ? onSaved : onClose}>
        {stale ? "最新の設定を読み込む" : "キャンセル"}
      </Button>
      <Button type="submit" form="delivery-settings-form" disabled={busy || stale || !username.trim() || (requirePassword && !password)}>
        {busy ? "保存中…" : startSending ? "自動送信を開始" : mode === "off" && initial.enabled ? "配信を停止" : "保存"}
      </Button>
    </>}>
    <form id="delivery-settings-form" className="form-grid" onSubmit={e => { e.preventDefault(); void save(); }}>
      <Field label="スクマネのログインID" htmlFor="delivery-user"><input id="delivery-user" value={username} required maxLength={200} autoComplete="off"
        onChange={e => setUsername(e.target.value)} /></Field>
      <Field label="パスワード" htmlFor="delivery-password" hint={!requirePassword ? "変更する場合のみ入力してください。" : undefined}>
        <input id="delivery-password" type="password" autoComplete="new-password" value={password} required={requirePassword}
          onChange={e => setPassword(e.target.value)} /></Field>
      <Field label="配信方法" htmlFor="delivery-mode" hint={mode === "check" ? "保護者の宛先を確認します。PDFは送信しません。" : undefined}><select id="delivery-mode" value={mode} onChange={e => setMode(e.target.value as Mode)}>
        <option value="off">停止</option><option value="check">宛先確認のみ</option><option value="live">自動送信</option>
      </select></Field>
      {startSending && <InlineAlert tone="warning">送信待ちの分も含め、対象の保護者への配信が始まります。</InlineAlert>}
      {mode === "off" && initial.enabled && <InlineAlert tone="warning">送信待ちの配信は取り消されます。</InlineAlert>}
      {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    </form>
  </Modal>;
}
