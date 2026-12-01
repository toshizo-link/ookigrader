import { IconButton } from "./ui";
import { formatPoints } from "../lib/format";
import type { TemplateQuestion, ValidationIssue } from "../types";

export function readableReviewMessage(raw: string) {
  const message = raw.replace(/^\[(?:template|question|answer)\.[\w.]+\]\s*/u, "").trim();
  const points = /^提案配点合計 (\d+) は目標配点 (\d+) と一致しません。$/u.exec(message);
  return points
    ? `配点の合計は${formatPoints(Number(points[1]))}点、設定された満点は${formatPoints(Number(points[2]))}点です。`
    : message;
}

interface ReviewGroup {
  message: string;
  questionIds: Set<string>;
  finding?: ValidationIssue;
}

export function TemplateValidationIssues({ issues, questions, busy, onSelect, onClose, onConfirm }: {
  issues: ValidationIssue[];
  questions: TemplateQuestion[];
  busy: boolean;
  onSelect: (id: string) => void;
  onClose: () => void;
  onConfirm?: (finding: ValidationIssue) => void;
}) {
  const byMessage = new Map<string, ReviewGroup>();
  for (const issue of issues) {
    const message = readableReviewMessage(issue.message);
    const group: ReviewGroup = byMessage.get(message) ?? { message, questionIds: new Set<string>() };
    if (issue.questionId) group.questionIds.add(issue.questionId);
    if (!issue.questionId && ["template.answer_slot_inventory_mismatch", "template.target_total_mismatch"].includes(issue.code)) {
      group.finding = issue;
    }
    byMessage.set(message, group);
  }
  const groups = Array.from(byMessage.values());
  const renderGroup = (group: ReviewGroup) => {
    const ids = [...group.questionIds];
    const [first] = ids;
    const finding = group.finding;
    return <li key={group.message}>
      {ids.length === 1 && first
        ? <button disabled={busy} onClick={() => onSelect(first)}>{group.message}</button>
        : <span>{group.message}</span>}
      {ids.length > 1 && <details>
        <summary>該当する{ids.length}問</summary>
        <div className="editor-validation__links">{ids.map(id => (
          <button key={id} disabled={busy} onClick={() => onSelect(id)}>
            {questions.find(question => question.id === id)?.displayLabel || "問題を開く"}
          </button>
        ))}</div>
      </details>}
      {finding && onConfirm && (
        <button disabled={busy} onClick={() => onConfirm(finding)}>
          {finding.code === "template.target_total_mismatch" ? "配点の合計を満点に設定" : "原本と照合して解答欄を確認"}
        </button>
      )}
    </li>;
  };
  return <section className="editor-validation" aria-label="受付開始前の確認" aria-live="polite">
    <div>
      <strong>受付開始前の確認（{groups.length}件）</strong>
      <ul>{groups.slice(0, 3).map(renderGroup)}</ul>
      {groups.length > 3 && <details>
        <summary>ほかの{groups.length - 3}件を表示</summary>
        <ul>{groups.slice(3).map(renderGroup)}</ul>
      </details>}
    </div>
    <IconButton label="検証結果を閉じる" icon="close" onClick={onClose} />
  </section>;
}
