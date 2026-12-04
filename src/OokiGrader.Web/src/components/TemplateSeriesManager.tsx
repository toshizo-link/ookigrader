import { useId, useState } from "react";
import { useApiQuery } from "../hooks/useApiQuery";
import { api, ApiError } from "../lib/api";
import { GRADE_LABELS, SUBJECTS, TEST_TYPES } from "../lib/templateSeriesOptions";
import type { TemplateGenerationAnswerStyle, TemplateGenerationSubject, TemplateGenerationTestType } from "../types";
import { Button, ErrorState, Field, InlineAlert, Modal } from "./ui";

const catalogPath = "/templates/series/catalog";

export interface SeriesDefaults {
  testType: TemplateGenerationTestType | null;
  subject: TemplateGenerationSubject | null;
  gradeLabel: string | null;
  answerStyle?: TemplateGenerationAnswerStyle | null;
  correctnessOnly?: boolean | null;
}

export interface SeriesItem {
  id: string;
  name: string;
  revision: number;
  templateCount: number;
  defaultTestType?: TemplateGenerationTestType | null;
  defaultSubject?: TemplateGenerationSubject | null;
  defaultGradeLabel?: string | null;
  defaultAnswerStyle?: TemplateGenerationAnswerStyle | null;
  defaultCorrectnessOnly?: boolean | null;
}

export function createSeries(name: string, defaults?: SeriesDefaults) {
  return api.post<SeriesItem>(catalogPath, { name: name.trim(), ...(defaults && { defaults }) });
}

export function useSeriesCatalog() {
  return useApiQuery("template-series-catalog", signal =>
    api.get<{ items: SeriesItem[] }>(catalogPath, undefined, signal));
}

function defaultsOf(item?: SeriesItem): SeriesDefaults {
  return {
    testType: item?.defaultTestType ?? null, subject: item?.defaultSubject ?? null,
    gradeLabel: item?.defaultGradeLabel ?? null, answerStyle: item?.defaultAnswerStyle ?? null,
    correctnessOnly: item?.defaultCorrectnessOnly ?? null,
  };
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
  const catalog = useSeriesCatalog();
  const [action, setAction] = useState<{ kind: "create" } | { kind: "edit" | "delete"; item: SeriesItem }>();
  const [name, setName] = useState("");
  const [defaults, setDefaults] = useState<SeriesDefaults>(() => defaultsOf());
  const id = useId();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");

  function edit(next?: typeof action) {
    setAction(next);
    const item = next?.kind === "edit" ? next.item : undefined;
    setName(item?.name ?? "");
    setDefaults(defaultsOf(item));
    setError("");
    setNotice("");
  }

  async function save() {
    if (!action || busy || (action.kind !== "delete" && !name.trim())) return;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      let newName: string | null;
      if (action.kind === "delete") {
        await api.delete(`${catalogPath}/${encodeURIComponent(action.item.id)}`, { etag: `"rev-${action.item.revision}"` });
        newName = null;
      } else if (action.kind === "edit") {
        const updated = await api.put<SeriesItem>(`${catalogPath}/${encodeURIComponent(action.item.id)}`,
          { name: name.trim(), revision: action.item.revision, defaults });
        newName = updated.name;
      } else {
        newName = (await createSeries(name, defaults)).name;
      }
      onChanged(action.kind === "create" ? null : action.item.name, newName);
      edit();
      setNotice(action.kind === "delete" ? `「${action.item.name}」を削除しました。` :
        action.kind === "edit" ? `「${newName}」の設定を保存しました。` : `「${newName}」を追加しました。`);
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
    action?.kind === "edit" ? "テストタイプを編集" : action?.kind === "create" ? "テストタイプを追加" : "テストタイプを管理";
  return <Modal open title={title} size={action?.kind === "delete" ? "small" : "medium"} onClose={() => { if (!busy) onClose(); }}
    footer={action && <>
      <Button variant="secondary" disabled={busy} onClick={() => edit()}>戻る</Button>
      <Button variant={action.kind === "delete" ? "danger" : "primary"}
        disabled={busy || (action.kind !== "delete" && !name.trim())}
        onClick={() => void save()}>{action.kind === "delete" ? "削除する" : action.kind === "create" ? "追加する" : "変更を保存"}</Button>
    </>}>
    {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    {action?.kind === "delete" ? <>
      <p><strong>{action.item.name}</strong></p>
      <p>このタイプを使うひな形は「テストタイプ未設定」になり、教材別の合否表から外れます。ひな形・答案・成績は残ります。</p>
    </> : action ? <div className="form-grid">
      <SeriesNameField label="テストタイプ名" name={name} onChange={setName} onSubmit={() => void save()} disabled={busy} />
      <Field htmlFor={`${id}-format`} label="問題用紙の形式"
        hint={TEST_TYPES.find(option => option.value === defaults.testType)?.description}>
        <select id={`${id}-format`} disabled={busy} value={defaults.testType ?? ""}
          onChange={e => setDefaults({ ...defaults, testType: e.target.value as TemplateGenerationTestType || null, answerStyle: null })}>
          <option value="">その都度選ぶ</option>
          {TEST_TYPES.map(({ value, label }) => <option value={value} key={value}>{label}</option>)}
        </select>
      </Field>
      <div className="form-grid form-grid--2">
        <Field htmlFor={`${id}-subject`} label="教科">
          <select id={`${id}-subject`} disabled={busy} value={defaults.subject ?? ""}
            onChange={e => setDefaults({ ...defaults, subject: e.target.value as TemplateGenerationSubject || null })}>
            <option value="">その都度選ぶ</option>
            {SUBJECTS.map(value => <option key={value}>{value}</option>)}
          </select>
        </Field>
        <Field htmlFor={`${id}-grade`} label="学年">
          <select id={`${id}-grade`} disabled={busy} value={defaults.gradeLabel ?? ""}
            onChange={e => setDefaults({ ...defaults, gradeLabel: e.target.value || null })}>
            <option value="">その都度選ぶ</option>
            {GRADE_LABELS.map(value => <option key={value}>{value}</option>)}
          </select>
        </Field>
      </div>
      <details className="series-scoring">
        <summary>採点の設定</summary>
        <div className="form-grid form-grid--2">
          <Field htmlFor={`${id}-scoring`} label="配点">
            <select id={`${id}-scoring`} disabled={busy}
              value={defaults.correctnessOnly == null ? "" : defaults.correctnessOnly ? "binary" : "points"}
              onChange={e => setDefaults({ ...defaults, correctnessOnly: e.target.value ? e.target.value === "binary" : null })}>
              <option value="">その都度選ぶ</option>
              <option value="points">あり（点数で採点）</option><option value="binary">なし（正誤のみ）</option>
            </select>
          </Field>
          {defaults.testType === "other" && <Field htmlFor={`${id}-style`} label="解答形式">
            <select id={`${id}-style`} value={defaults.answerStyle ?? ""} disabled={busy}
              onChange={e => setDefaults({ ...defaults, answerStyle: e.target.value as TemplateGenerationAnswerStyle || null })}>
              <option value="">その都度選ぶ</option>
              <option value="normal">通常</option><option value="fillBlank">穴埋め</option>
            </select>
          </Field>}
        </div>
      </details>
    </div> : <div className="series-manager">
      <div><Button onClick={() => edit({ kind: "create" })}>テストタイプを追加</Button></div>
      {notice && <div role="status">{notice}</div>}
      {catalog.status === "error" ? <ErrorState error={catalog.error} title="テストタイプを読み込めませんでした" onRetry={catalog.reload} compact /> :
        catalog.status === "loading" || !catalog.data ? <p role="status">読み込み中…</p> :
        catalog.data.items.length === 0 ? <p>登録済みのテストタイプはありません。</p> :
        <ul className="series-manager__list" aria-label="登録済みのテストタイプ">
          {catalog.data.items.map(item => <li key={item.id}>
            <div><strong>{item.name}</strong><small>{[TEST_TYPES.find(option => option.value === item.defaultTestType)?.label,
              item.defaultSubject, item.defaultGradeLabel, `ひな形 ${item.templateCount}件`].filter(Boolean).join("・")}</small></div>
            <div className="series-manager__actions">
              <Button variant="secondary" size="small" disabled={busy} aria-label={`「${item.name}」を編集`}
                onClick={() => edit({ kind: "edit", item })}>編集</Button>
              <Button variant="quiet" size="small" disabled={busy} aria-label={`「${item.name}」を削除`}
                onClick={() => edit({ kind: "delete", item })}>削除</Button>
            </div>
          </li>)}
        </ul>}
    </div>}
  </Modal>;
}
