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

it("creates an empty type, renames it, and removes only the confirmed type", async () => {
  const record = { id: "science", name: "5年理科 上巻", revision: 1, templateCount: 0 };
  let items: typeof record[] = [];
  vi.spyOn(api, "get").mockImplementation(async () => ({ items }));
  const post = vi.spyOn(api, "post").mockImplementation(async () => {
    items = [record];
    return record;
  });
  const put = vi.spyOn(api, "put").mockImplementation(async () => {
    const renamed = { ...record, name: "5年理科 下巻", revision: 2 };
    items = [renamed];
    return renamed;
  });
  const remove = vi.spyOn(api, "delete").mockImplementation(async () => { items = []; });
  const onChanged = vi.fn();
  render(<TemplateSeriesManager onClose={vi.fn()} onChanged={onChanged} />);
  await screen.findByText("登録済みのテストタイプはありません。");
  fireEvent.change(screen.getByLabelText("新しいテストタイプ名"), { target: { value: record.name } });
  fireEvent.click(screen.getByRole("button", { name: "追加" }));
  expect(await screen.findByText("ひな形 0件")).toBeVisible();
  expect(post).toHaveBeenCalledWith(catalogRoute, { name: record.name });

  fireEvent.click(screen.getByRole("button", { name: "「5年理科 上巻」の名前を変更" }));
  fireEvent.change(screen.getByLabelText("テストタイプ名"), { target: { value: "5年理科 下巻" } });
  fireEvent.click(screen.getByRole("button", { name: "変更を保存" }));
  const deleteButton = await screen.findByRole("button", { name: "「5年理科 下巻」を削除" });
  expect(put).toHaveBeenCalledWith(catalogRoute + "/science", { name: "5年理科 下巻", revision: 1 });
  expect(onChanged).toHaveBeenCalledWith(record.name, "5年理科 下巻");
  fireEvent.click(deleteButton);
  expect(screen.getByText(/教材別の合否表から外れます/)).toBeVisible();
  expect(remove).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button", { name: "削除する" }));
  await screen.findByText("登録済みのテストタイプはありません。");
  expect(remove).toHaveBeenCalledWith(catalogRoute + "/science", { etag: '"rev-2"' });
  expect(onChanged).toHaveBeenCalledWith("5年理科 下巻", null);
});

it("allows a named volume and keeps the existing round on a title-only edit", async () => {
  vi.spyOn(api, "get").mockResolvedValue(["理科"]);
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
  vi.spyOn(api, "get").mockResolvedValue([]);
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
