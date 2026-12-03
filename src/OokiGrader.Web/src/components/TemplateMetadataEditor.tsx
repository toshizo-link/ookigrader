import { useState } from "react";
import { api } from "../lib/api";
import type { TemplateSeriesMetadata, TemplateSummary } from "../types";
import { TemplateSeriesFields } from "./TemplateSeriesFields";
import { Button, Field, InlineAlert, Modal } from "./ui";

export function TemplateMetadataEditor({ template, onClose, onSaved }: {
  template: TemplateSummary;
  onClose: () => void;
  onSaved: (updated: TemplateSummary) => void;
}) {
  const [form, setForm] = useState({
    title: template.title, subject: template.subject ?? "", gradeLabel: template.gradeLabel ?? "",
    category: template.category ?? "", course: template.course ?? "",
  });
  const [series, setSeries] = useState<TemplateSeriesMetadata>({
    testSeriesName: template.testSeriesName, seriesTerm: template.seriesTerm, seriesRound: template.seriesRound,
  });
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  const fields = [
    ["subject", "教科", 300], ["gradeLabel", "学年", 200],
    ["category", "カテゴリ", 300], ["course", "コース", 300],
  ] as const;
  async function save() {
    setSaving(true);
    setError("");
    try {
      const updated = await api.put<Partial<TemplateSummary>>(`/templates/${encodeURIComponent(template.id)}/metadata`, {
        ...form, testSeriesName: series.testSeriesName ?? null, seriesTerm: series.seriesTerm ?? null,
        seriesRound: series.seriesRound ?? null, revision: template.revision,
      });
      onSaved({ ...template, ...updated });
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "保存できませんでした。");
    } finally { setSaving(false); }
  }
  return <Modal open title="ひな形の基本情報" onClose={() => { if (!saving) onClose(); }}>
    <form className="form-grid" onSubmit={event => { event.preventDefault(); if (!saving) void save(); }}>
      <Field label="テスト名" htmlFor="template-info-title">
        <input id="template-info-title" value={form.title} maxLength={500} required disabled={saving}
          onChange={event => setForm({ ...form, title: event.target.value })} />
      </Field>
      <div className="form-grid form-grid--2">{fields.map(([key, label, limit]) => <Field key={key} label={label} htmlFor={`template-info-${key}`}>
        <input id={`template-info-${key}`} value={form[key]} maxLength={limit} required={key === "subject"}
          disabled={saving} onChange={event => setForm({ ...form, [key]: event.target.value })} />
      </Field>)}</div>
      <TemplateSeriesFields value={series} onChange={setSeries} disabled={saving} />
      {error && <InlineAlert tone="danger">{error}</InlineAlert>}
      <Button type="submit" disabled={saving || !form.title.trim() || !form.subject.trim()}>{saving ? "保存中…" : "変更を保存"}</Button>
    </form>
  </Modal>;
}
