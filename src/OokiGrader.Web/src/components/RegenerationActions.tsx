import { useState } from "react";
import { api, newIdempotencyKey } from "../lib/api";
import { templateGenerationApi } from "../lib/templateGeneration";
import { Button, InlineAlert, Modal } from "./ui";

export function RegenerationAction({ label, description, disabled, size = "small", run }: {
  label: string;
  description: string;
  disabled?: boolean;
  size?: "small" | "medium";
  run: () => Promise<void>;
}) {
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  async function confirm() {
    if (busy) return;
    setBusy(true);
    setError("");
    try {
      await run();
      setOpen(false);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "処理を開始できませんでした。");
    } finally {
      setBusy(false);
    }
  }
  return <>
    <Button type="button" size={size} variant="secondary" leadingIcon="spark" disabled={disabled || busy}
      onClick={() => { setError(""); setOpen(true); }}>{label}</Button>
    <Modal open={open} size="small" title={label} onClose={() => { if (!busy) setOpen(false); }}
      footer={<><Button variant="secondary" disabled={busy} onClick={() => setOpen(false)}>戻る</Button>
        <Button leadingIcon="spark" disabled={busy} onClick={() => void confirm()}>{busy ? "開始しています…" : label}</Button></>}>
      <p>{description}</p>
      {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    </Modal>
  </>;
}

export function RegradeSubmissionAction({ submissionId, revision, onQueued, disabled, size }: {
  submissionId: string;
  revision: number;
  size?: "small" | "medium";
  onQueued: () => void;
  disabled?: boolean;
}) {
  return <RegenerationAction label="全問を再採点" size={size} disabled={disabled}
    description="答案を読み直し、すべての設問の読み取り結果と得点を置き換えます。手で修正した設問も再採点されます。結果を確認してから確定してください。"
    run={async () => {
      await api.post(`/submissions/${encodeURIComponent(submissionId)}:regrade`, { sourceRevision: revision },
        { idempotencyKey: newIdempotencyKey() });
      onQueued();
    }} />;
}

export function RegenerateBatchAction({ batchId, revision, onQueued, disabled }: {
  batchId: string;
  revision: number;
  onQueued: () => void;
  disabled?: boolean;
}) {
  return <RegenerationAction label="全ページを読み直す" disabled={disabled}
    description="元のPDFを最初から読み直します。生成済みの設問・模範解答・配点と、最終確認で編集したテスト名を置き換えます。"
    run={async () => {
      await templateGenerationApi.regenerateBatch(batchId, revision);
      onQueued();
    }} />;
}
