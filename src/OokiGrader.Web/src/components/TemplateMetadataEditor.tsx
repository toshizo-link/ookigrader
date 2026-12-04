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
  const [addingSeries, setAddingSeries] = useState(false);
  const [error, setError] = useState("");
  const fields = [
    ["subject", "教科", 300], ["gradeLabel", "学年", 200],
    ["category", "テストの用途", 300], ["course", "コース", 300],
  ] as const;
  async function save() {
    setSaving(true);
    setError("");
    try {
      const updated = await api.put<Partial<TemplateSummary>>(`/templates/${encodeURIComponent(template.id)}/metadata`, {
        ...form, testSeriesName: series.testSeriesName ?? null, requireExistingSeries: true,
        seriesRound: series.seriesRound ?? null, revision: template.revision,
      });
      onSaved({ ...template, ...updated });
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "保存できませんでした。");
    } finally { setSaving(false); }
  }
  return <Modal open title="テスト情報" onClose={() => { if (!saving) onClose(); }}>
    <form className="form-grid" onSubmit={event => { event.preventDefault(); if (!saving && !addingSeries) void save(); }}>
      <Field label="テスト名" htmlFor="template-info-title" hint="巻数もテスト名に書けます（例：上巻 第4回）。">
        <input id="template-info-title" value={form.title} maxLength={500} required disabled={saving}
          onChange={event => setForm({ ...form, title: event.target.value })} />
      </Field>
      <div className="form-grid form-grid--2">{fields.map(([key, label, limit]) => <Field key={key} label={label} htmlFor={`template-info-${key}`}>
        <input id={`template-info-${key}`} value={form[key]} maxLength={limit} required={key === "subject"}
          disabled={saving} placeholder={key === "category" ? "例：暗記テスト、模試" : undefined}
          onChange={event => setForm({ ...form, [key]: event.target.value })} />
      </Field>)}</div>
      <TemplateSeriesFields value={series} onChange={setSeries} disabled={saving} adding={addingSeries} onAddingChange={setAddingSeries} />
      {error && <InlineAlert tone="danger">{error}</InlineAlert>}
      <Button type="submit" disabled={saving || addingSeries || !form.title.trim() || !form.subject.trim()}>{saving ? "保存中…" : "変更を保存"}</Button>
    </form>
  </Modal>;
}
