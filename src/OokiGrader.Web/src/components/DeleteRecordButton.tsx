import { useState } from "react";
import { api } from "../lib/api";
import { Button, InlineAlert, Modal } from "./ui";

interface DeleteRecordProps {
  label: string;
  title: string;
  target: string;
  description: string;
  onDelete: () => Promise<unknown>;
  onDeleted: () => void;
  disabled?: boolean;
  size?: "small" | "medium";
}

export function DeleteRecordButton({ label, title, target, description, onDelete, onDeleted, disabled, size = "small" }: DeleteRecordProps) {
  const [open, setOpen] = useState(false);
  const [working, setWorking] = useState(false);
  const [error, setError] = useState("");

  async function remove() {
    if (working) return;
    setWorking(true);
    setError("");
    try {
      await onDelete();
      setOpen(false);
      onDeleted();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "削除できませんでした。");
    } finally {
      setWorking(false);
    }
  }

  return <>
    <Button variant="quiet" size={size} disabled={disabled} onClick={() => { setError(""); setOpen(true); }}>
      {label}
    </Button>
    <Modal open={open} onClose={() => !working && setOpen(false)} title={title} size="small"
      footer={<>
        <Button variant="secondary" disabled={working} onClick={() => setOpen(false)}>戻る</Button>
        <Button variant="danger" disabled={working} onClick={() => void remove()}>{working ? "削除中…" : "削除する"}</Button>
      </>}>
      <p><strong>{target}</strong></p>
      <p>{description}</p>
      {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    </Modal>
  </>;
}

export function DeleteSubmissionButton({ id, target, revision, onDeleted, compact = false, disabled = false, size }: {
  id: string; target: string; revision?: number; onDeleted: () => void; compact?: boolean; disabled?: boolean; size?: "small" | "medium";
}) {
  return <DeleteRecordButton label={compact ? "削除" : "答案を削除"} title="答案を削除しますか？"
    target={target} description="この答案と採点結果を一覧・合否履歴から削除し、送信待ちの配信を取り消します。削除後は元に戻せません。"
    size={size} disabled={disabled || !revision} onDeleted={onDeleted}
    onDelete={() => api.delete(`/submissions/${encodeURIComponent(id)}`, { etag: `"rev-${revision}"` })} />;
}
