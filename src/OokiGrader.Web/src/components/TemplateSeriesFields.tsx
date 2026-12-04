import { useId, useState } from "react";
import { useApiQuery } from "../hooks/useApiQuery";
import { api } from "../lib/api";
import type { TemplateSeriesMetadata } from "../types";
import { createSeries, SeriesNameField, useSeriesCatalog, type SeriesDefaults, type SeriesItem } from "./TemplateSeriesManager";
import { Button, Field, InlineAlert } from "./ui";

export function useTemplateSeriesNames() {
  return useApiQuery<string[]>("template-series", async signal => {
    const names = await api.get<string[]>("/templates/series", undefined, signal);
    return Array.isArray(names) ? names : [];
  });
}

export function seriesRoundLabel(term?: string | null, round?: number | null) {
  const volume = term === "upper" ? "上" : term === "lower" ? "下" : "";
  return round == null ? volume : `${volume || "第"}${round}回`;
}

export function TemplateSeriesFields({ value, onChange, adding, onAddingChange, disabled = false, batch = false, presetDefaults }: {
  value: TemplateSeriesMetadata;
  onChange: (next: TemplateSeriesMetadata, preset?: SeriesItem) => void;
  adding: boolean;
  onAddingChange: (adding: boolean) => void;
  disabled?: boolean;
  batch?: boolean;
  presetDefaults?: SeriesDefaults;
}) {
  const catalog = useSeriesCatalog();
  const id = useId();
  const [newName, setNewName] = useState("");
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");

  function changeCategory(name: string, preset = catalog.data?.items.find(item => item.name === name)) {
    onChange(name ? { testSeriesName: name, ...(!batch && { seriesRound: value.seriesRound }) } : {}, preset);
  }

  async function add() {
    if (!newName.trim() || disabled || saving) return;
    setSaving(true);
    setError("");
    try {
      const created = await createSeries(newName, presetDefaults);
      changeCategory(created.name, created);
      setNewName("");
      onAddingChange(false);
      catalog.reload();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "テストタイプを追加できませんでした。");
    } finally { setSaving(false); }
  }
  return <div className="form-grid">
    {adding ? <div className="series-name-row">
      <SeriesNameField label="新しいテストタイプ名" name={newName} onChange={setNewName} disabled={saving}
        onSubmit={() => void add()} />
      <Button type="button" size="small" disabled={!newName.trim() || saving} onClick={() => void add()}>追加して選択</Button>
      <Button type="button" size="small" variant="quiet" disabled={saving}
        onClick={() => { onAddingChange(false); setError(""); setNewName(""); }}>戻る</Button>
    </div> : <div className="series-name-row">
      <Field htmlFor={id} label="テストタイプ（教材・シリーズ）">
        <select id={id} value={value.testSeriesName || ""} disabled={disabled} onChange={event => changeCategory(event.target.value)}>
          <option value="">指定なし</option>
          {[...new Set([...(catalog.data?.items ?? []).map(item => item.name), ...(value.testSeriesName ? [value.testSeriesName] : [])])].map(name =>
            <option key={name} value={name}>{name}</option>)}
        </select>
      </Field>
      <Button type="button" size="small" variant="secondary" disabled={disabled} onClick={() => onAddingChange(true)}>テストタイプを追加</Button>
    </div>}
    {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    {catalog.status === "error" && !adding && <InlineAlert tone="warning" action={
      <Button type="button" size="small" variant="secondary" onClick={catalog.reload}>読み直す</Button>}>テストタイプを読み込めませんでした。</InlineAlert>}
    {!batch && !adding && value.testSeriesName && <Field htmlFor={`${id}-round`} label="回">
        <input id={`${id}-round`} type="number" min={1} max={999} step={1} value={value.seriesRound ?? ""} disabled={disabled}
          onChange={event => onChange({ ...value, seriesRound: event.target.value ? Number(event.target.value) : null })} />
      </Field>}
  </div>;
}
