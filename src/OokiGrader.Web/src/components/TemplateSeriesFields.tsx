import { useId } from "react";
import { useApiQuery } from "../hooks/useApiQuery";
import { api } from "../lib/api";
import type { TemplateSeriesMetadata } from "../types";
import { Field } from "./ui";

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

export function TemplateSeriesFields({ value, onChange, disabled = false, batch = false }: {
  value: TemplateSeriesMetadata;
  onChange: (next: TemplateSeriesMetadata) => void;
  disabled?: boolean;
  batch?: boolean;
}) {
  const names = useTemplateSeriesNames();
  const id = useId();
  const hasName = Boolean(value.testSeriesName?.trim());
  return <div className="form-grid">
    <Field htmlFor={id} label="テストタイプ（教材・シリーズ）" hint="登録済みの名前を選ぶか、新しい名前を入力してください。">
      <input id={id} list={`${id}-names`} value={value.testSeriesName || ""} disabled={disabled} maxLength={200}
        placeholder="例：5年理科予習シリーズ"
        onChange={event => onChange(event.target.value.trim() ? { ...value, testSeriesName: event.target.value } : {})} />
      <datalist id={`${id}-names`}>{names.data?.map(name => <option key={name} value={name} />)}</datalist>
    </Field>
    {hasName && <div className="form-grid form-grid--2">
      <Field htmlFor={`${id}-term`} label="巻">
        <select id={`${id}-term`} value={value.seriesTerm || ""} disabled={disabled}
          onChange={event => onChange({ ...value, seriesTerm: event.target.value === "upper" ? "upper" : event.target.value === "lower" ? "lower" : null })}>
          <option value="">指定なし</option><option value="upper">上</option><option value="lower">下</option>
        </select>
      </Field>
      <Field htmlFor={`${id}-round`} label={batch ? "開始回" : "回"} hint={batch ? "複数回分をまとめて作ると、この回から順番に割り当てます。" : undefined}>
        <input id={`${id}-round`} type="number" min={1} max={999} step={1} value={value.seriesRound ?? ""} disabled={disabled}
          onChange={event => onChange({ ...value, seriesRound: event.target.value ? Number(event.target.value) : null })} />
      </Field>
    </div>}
  </div>;
}
