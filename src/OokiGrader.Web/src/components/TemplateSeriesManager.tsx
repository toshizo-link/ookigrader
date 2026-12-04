import { useId, useState } from "react";
import { useApiQuery } from "../hooks/useApiQuery";
import { api, ApiError } from "../lib/api";
import { Button, ErrorState, Field, InlineAlert, Modal } from "./ui";

const catalogPath = "/templates/series/catalog";

interface SeriesItem {
  id: string;
  name: string;
  revision: number;
  templateCount: number;
}

export function createSeries(name: string) {
  return api.post<SeriesItem>(catalogPath, { name: name.trim() });
}

export function SeriesNameField({ name, onChange, onSubmit, disabled, label }: {
  name: string;
  onChange: (name: string) => void;
  onSubmit: () => void;
  disabled: boolean;
  label: string;
}) {
  const id = useId();
  return <Field htmlFor={id} label={label}>
    <input id={id} value={name} maxLength={200} placeholder="例：5年理科予習シリーズ 上巻"
      disabled={disabled} onChange={event => onChange(event.target.value)}
      onKeyDown={event => {
        if (event.key === "Enter" && !event.nativeEvent.isComposing) {
          event.preventDefault();
          if (name.trim() && !disabled) onSubmit();
        }
      }} />
  </Field>;
}

export function TemplateSeriesManager({ onClose, onChanged }: {
  onClose: () => void;
  onChanged: (previousName: string | null, newName: string | null) => void;
}) {
  const catalog = useApiQuery("template-series-catalog", signal =>
    api.get<{ items: SeriesItem[] }>(catalogPath, undefined, signal));
  const [action, setAction] = useState<{ kind: "rename" | "delete"; item: SeriesItem }>();
  const [name, setName] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  function edit(next?: typeof action) {
    setAction(next);
    setName(next?.kind === "rename" ? next.item.name : "");
    setError("");
    setNotice("");
  }

  async function save() {
    if (busy || (action?.kind !== "delete" && !name.trim()) ||
        (action?.kind === "rename" && name.trim() === action.item.name)) return;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      let newName: string | null;
      if (action?.kind === "delete") {
        await api.delete(`${catalogPath}/${encodeURIComponent(action.item.id)}`, { etag: `"rev-${action.item.revision}"` });
        newName = null;
      } else if (action?.kind === "rename") {
        const updated = await api.put<SeriesItem>(`${catalogPath}/${encodeURIComponent(action.item.id)}`,
          { name: name.trim(), revision: action.item.revision });
        newName = updated.name;
      } else {
        newName = (await createSeries(name)).name;
      }
      onChanged(action?.item.name ?? null, newName);
      edit();
      setNotice(action?.kind === "delete" ? `「${action.item.name}」を削除しました。` :
        action?.kind === "rename" ? `「${newName}」に変更しました。` : `「${newName}」を追加しました。`);
      catalog.reload();
    } catch (reason) {
      if (reason instanceof ApiError && (reason.status === 412 || reason.status === 404)) {
        edit();
        catalog.reload();
      }
      setError(reason instanceof Error ? reason.message : "テストタイプを更新できませんでした。");
    } finally {
      setBusy(false);
    }
  }

  const title = action?.kind === "delete" ? "テストタイプを削除しますか？" :
    action?.kind === "rename" ? "テストタイプ名を変更" : "テストタイプを管理";
  return <Modal open title={title} size={action ? "small" : "medium"} onClose={() => { if (!busy) onClose(); }}
    footer={action && <>
      <Button variant="secondary" disabled={busy} onClick={() => edit()}>戻る</Button>
      <Button variant={action.kind === "delete" ? "danger" : "primary"}
        disabled={busy || (action.kind === "rename" && (!name.trim() || name.trim() === action.item.name))}
        onClick={() => void save()}>{action.kind === "delete" ? "削除する" : "変更を保存"}</Button>
    </>}>
    {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    {action?.kind === "delete" ? <>
      <p><strong>{action.item.name}</strong></p>
      <p>このタイプを使うひな形は「テストタイプ未設定」になり、教材別の合否表から外れます。ひな形・答案・成績は残ります。</p>
    </> : action?.kind === "rename" ? <>
      <SeriesNameField label="テストタイプ名" name={name} onChange={setName} onSubmit={() => void save()} disabled={busy} />
      <p>このタイプを使うひな形にも新しい名前が反映されます。</p>
    </> : <div className="series-manager">
      <div className="series-name-row">
        <SeriesNameField label="新しいテストタイプ名" name={name} onChange={setName} onSubmit={() => void save()} disabled={busy} />
        <Button disabled={busy || !name.trim()} onClick={() => void save()}>追加</Button>
      </div>
      {notice && <div role="status">{notice}</div>}
      {catalog.status === "error" ? <ErrorState error={catalog.error} title="テストタイプを読み込めませんでした" onRetry={catalog.reload} compact /> :
        !catalog.data ? <p role="status">読み込み中…</p> :
        catalog.data.items.length === 0 ? <p>登録済みのテストタイプはありません。</p> :
        <ul className="series-manager__list" aria-label="登録済みのテストタイプ">
          {catalog.data.items.map(item => <li key={item.id}>
            <div><strong>{item.name}</strong><small>ひな形 {item.templateCount}件</small></div>
            <div className="series-manager__actions">
              <Button variant="secondary" size="small" disabled={busy} aria-label={`「${item.name}」の名前を変更`}
                onClick={() => edit({ kind: "rename", item })}>名前を変更</Button>
              <Button variant="quiet" size="small" disabled={busy} aria-label={`「${item.name}」を削除`}
                onClick={() => edit({ kind: "delete", item })}>削除</Button>
            </div>
          </li>)}
        </ul>}
    </div>}
  </Modal>;
}
