import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../lib/api";
import { TemplateMetadataEditor } from "./TemplateMetadataEditor";
import { TemplateSeriesManager } from "./TemplateSeriesManager";

const catalogRoute = "/templates/series/catalog";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

it("saves a material's processing format, subject and grade and allows editing defaults without renaming", async () => {
  const record = { id: "science", name: "5年理科 上巻", revision: 1, templateCount: 0,
    defaultTestType: "step", defaultSubject: "理科", defaultGradeLabel: "5年生", defaultCorrectnessOnly: true };
  let items: typeof record[] = [];
  vi.spyOn(api, "get").mockImplementation(async () => ({ items }));
  const post = vi.spyOn(api, "post").mockImplementation(async () => {
    items = [record];
    return record;
  });
  const put = vi.spyOn(api, "put").mockImplementation(async () => {
    const renamed = { ...record, defaultTestType: "other", revision: 2 };
    items = [renamed];
    return renamed;
  });
  const remove = vi.spyOn(api, "delete").mockImplementation(async () => { items = []; });
  const onChanged = vi.fn();
  render(<TemplateSeriesManager onClose={vi.fn()} onChanged={onChanged} />);
  await screen.findByText("登録済みのテストタイプはありません。");
  fireEvent.click(screen.getByRole("button", { name: "テストタイプを追加" }));
  fireEvent.change(screen.getByLabelText("テストタイプ名"), { target: { value: record.name } });
  fireEvent.change(screen.getByLabelText("問題用紙の形式"), { target: { value: "step" } });
  fireEvent.change(screen.getByLabelText("教科"), { target: { value: "理科" } });
  fireEvent.change(screen.getByLabelText("学年"), { target: { value: "5年生" } });
  fireEvent.click(screen.getByText("採点の設定"));
  fireEvent.change(screen.getByLabelText("配点"), { target: { value: "binary" } });
  expect(screen.queryByLabelText("解答形式")).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: "追加する" }));
  expect(await screen.findByText("STEP・理科・5年生・ひな形 0件")).toBeVisible();
  const defaults = { testType: "step", subject: "理科", gradeLabel: "5年生", answerStyle: null, correctnessOnly: true };
  expect(post).toHaveBeenCalledWith(catalogRoute, { name: record.name, defaults });

  expect(screen.getByRole("button", { name: "「5年理科 上巻」を削除" })).toBeVisible();
  fireEvent.click(screen.getByRole("button", { name: "「5年理科 上巻」を編集" }));
  expect(screen.getByLabelText("教科")).toHaveValue("理科");
  expect(screen.getByLabelText("学年")).toHaveValue("5年生");
  fireEvent.change(screen.getByLabelText("問題用紙の形式"), { target: { value: "other" } });
  fireEvent.click(screen.getByText("採点の設定"));
  fireEvent.change(screen.getByLabelText("解答形式"), { target: { value: "fillBlank" } });
  fireEvent.click(screen.getByRole("button", { name: "変更を保存" }));
  expect(await screen.findByText("その他・理科・5年生・ひな形 0件")).toBeVisible();
  const deleteButton = screen.getByRole("button", { name: "「5年理科 上巻」を削除" });
  expect(put).toHaveBeenCalledWith(catalogRoute + "/science", { name: record.name, revision: 1,
    defaults: { ...defaults, testType: "other", answerStyle: "fillBlank" } });
  expect(onChanged).toHaveBeenCalledWith(record.name, record.name);
  fireEvent.click(deleteButton);
  expect(screen.getByText(/教材別の合否表から外れます/)).toBeVisible();
  expect(remove).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "削除する" }));
  await screen.findByText("登録済みのテストタイプはありません。");
  expect(remove).toHaveBeenCalledWith(catalogRoute + "/science", { etag: '"rev-2"' });
  expect(onChanged).toHaveBeenCalledWith(record.name, null);
});

it("allows a named volume and keeps the existing round on a title-only edit", async () => {
  vi.spyOn(api, "get").mockResolvedValue({ items: [{ id: "science", name: "理科", revision: 1, templateCount: 1 }] });
  const put = vi.spyOn(api, "put").mockResolvedValue({});
  const onSaved = vi.fn();
  render(<TemplateMetadataEditor
    template={{ id: "t1", title: "てこ", subject: "理科", lifecycleState: "active", testSeriesName: "理科", seriesTerm: "upper", seriesRound: 4, revision: 5 }}
    onClose={vi.fn()} onSaved={onSaved} />);
  expect(screen.getByRole("dialog", { name: "テスト情報" })).toBeVisible();
  expect(screen.queryByLabelText("巻")).not.toBeInTheDocument();
  expect(screen.getByLabelText("回")).toHaveValue(4);
  fireEvent.change(screen.getByLabelText("テスト名"), { target: { value: "上巻 第4回 てこ" } });
  fireEvent.click(screen.getByRole("button", { name: "変更を保存" }));
  await waitFor(() => expect(onSaved).toHaveBeenCalled());
  const [url, data] = put.mock.calls[0]!;
  expect(url).toBe("/templates/t1/metadata");
  expect(data).toMatchObject({ testSeriesName: "理科", title: "上巻 第4回 てこ", seriesRound: 4, requireExistingSeries: true });
  expect(data).not.toHaveProperty("seriesTerm");
});

it("selects the new category in the current form without submitting any test edits", async () => {
  vi.spyOn(api, "get").mockResolvedValue({ items: [] });
  vi.spyOn(api, "post").mockResolvedValue({ id: "new", name: "6年Gバイブル", revision: 1, templateCount: 0 });
  const put = vi.spyOn(api, "put");
  render(<TemplateMetadataEditor template={{ id: "t", title: "割合", subject: "算数", lifecycleState: "draft", revision: 1 }}
    onClose={vi.fn()} onSaved={vi.fn()} />);
  fireEvent.click(screen.getByRole("button", { name: "テストタイプを追加" }));
  expect(screen.getByRole("button", { name: "変更を保存" })).toBeDisabled();
  const input = screen.getByLabelText("新しいテストタイプ名");
  fireEvent.change(input, { target: { value: "6年Gバイブル" } });
  fireEvent.keyDown(input, { key: "Enter", isComposing: true });
  expect(api.post).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "追加して選択" }));
  expect(await screen.findByLabelText("テストタイプ（教材・シリーズ）")).toHaveValue("6年Gバイブル");
  expect(put).not.toHaveBeenCalled();
});
