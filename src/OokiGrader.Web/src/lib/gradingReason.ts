const gradingReasonLabels: Record<string, string> = {
  ai_always_review: "ひな形で、この設問は毎回先生が確認する設定になっています。",
  ai_low_confidence: "AIの確信度が50%未満です。元の答案を確認してください。",
  ai_judgment_uncertain: "AIが採点基準から点数を決められませんでした。",
  ai_manual_question: "この設問は先生が採点する設定です。",
  ai_nontext_answer_review: "記入された図や印を文字として読み取れませんでした。",
  ai_invalid_point_award: "AIの点数がこの設問の配点や採点単位と一致しません。",
  ai_deterministic_review_required: "登録された採点ルールだけでは判定できませんでした。",
  ai_deterministic_recomputed: "登録された採点ルールによる判定とAIの判定が異なります。",
  ai_complete_answer_required: "完答が必要な設問のため、AIの部分点を0点に修正しました。",
  ai_layout_line_wrap_reconciled: "改行を除くと登録された正答と一致しています。",
  ai_chunk_observation_conflict: "同じ設問について、答案の読み取り結果が複数ありました。",
  ai_missing_question: "答案上の解答欄を見つけられませんでした。",
  ai_unexpected_content: "答案に想定外の内容が検出されました。",
};

export function gradingReasonText(value?: string | null) {
  const text = value?.trim();
  if (!text) return undefined;
  if (Object.hasOwn(gradingReasonLabels, text)) return gradingReasonLabels[text];
  return /^[A-Za-z][A-Za-z0-9_.:-]*$/.test(text) ? undefined : text;
}
