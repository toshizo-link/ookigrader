import type { TemplateGenerationSubject, TemplateGenerationTestType } from "../types";

export const TEST_TYPES: Array<{ value: TemplateGenerationTestType; label: string; description: string }> = [
  { value: "hop", label: "HOP", description: "1ページずつ別のテストとして取り込みます。" },
  { value: "step", label: "STEP", description: "6ページを1組とし、2ページずつ3種類のテストに分けます。" },
  { value: "classPlacement", label: "クラス分けテスト", description: "PDF全体を1つのテストとして取り込みます。" },
  { value: "other", label: "その他", description: "PDF全体を1つのテストとして取り込みます。" },
];

export const SUBJECTS: TemplateGenerationSubject[] = ["算数", "国語", "理科", "社会"];
export const GRADE_LABELS = ["1年生", "2年生", "3年生", "4年生", "5年生", "6年生"];
