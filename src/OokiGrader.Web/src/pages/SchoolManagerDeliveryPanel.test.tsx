import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../lib/api";
import { BrowserRouter } from "../router";
import { SchoolManagerDeliveryPanel } from "./SchoolManagerDeliveryPanel";

const settings = { configured: true, enabled: true, dryRun: true, username: "demo", settingsRevision: 7 };
const sent = { id: "1", studentName: "見本 太郎", studentNumber: "1002", submissionId: "example", kind: "result_pdf",
  state: "sent", sentAt: "2026-12-03T08:00:00Z", testTitle: "理科 第2回" };
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

it("separates accepted deliveries with status warnings from unconfirmed sends and pages history", async () => {
  const get = vi.spyOn(api, "get").mockImplementation(async (path, query) => path.endsWith("/deliveries")
    ? query?.before ? { items: [sent] } : { items: [{ ...sent, lastErrorCode: "school_manager_resolution_unconfirmed" },
      { ...sent, id: "2", state: "failed", sentAt: null, lastErrorCode: "message_send_outcome_unknown" }], nextCursor: "2" }
    : settings);
  render(<BrowserRouter><SchoolManagerDeliveryPanel /></BrowserRouter>);
  const table = within(await screen.findByRole("table"));
  expect(table.getByText("送信済み")).toBeVisible();
  expect(table.getByText("送信結果不明")).toBeVisible();
  expect(table.getByText(/「解決済」に変更/)).toBeVisible();
  expect(table.getByText(/自動再送は行いません/)).toBeVisible();
  expect(table.getAllByRole("link", { name: "理科 第2回" })[0]).toHaveAttribute("href", "/results/example");
  fireEvent.click(screen.getByRole("button", { name: "次の25件" }));
  await waitFor(() => expect(get).toHaveBeenCalledWith(expect.stringContaining("/deliveries"), { status: "", before: "2", limit: 25 }, expect.any(AbortSignal)));
  fireEvent.change(screen.getByLabelText("状態"), { target: { value: "attention" } });
  await waitFor(() => expect(get).toHaveBeenCalledWith(expect.stringContaining("/deliveries"), { status: "attention", before: "", limit: 25 }, expect.any(AbortSignal)));
});

it("only enables real sending on explicit save and keeps a stored password", async () => {
  vi.spyOn(api, "get").mockImplementation(async path => path.endsWith("/deliveries") ? { items: [] } : settings);
  const put = vi.spyOn(api, "put").mockResolvedValue({});
  render(<BrowserRouter><SchoolManagerDeliveryPanel /></BrowserRouter>);
  await screen.findByText("宛先確認のみ");
  fireEvent.click(screen.getByRole("button", { name: "配信設定" }));
  const dlg = within(screen.getByRole("dialog"));
  fireEvent.change(dlg.getByLabelText("配信方法"), { target: { value: "live" } });
  expect(dlg.getByText(/送信待ちの分も含め/)).toBeVisible();
  expect(put).not.toHaveBeenCalled();
  fireEvent.click(dlg.getByRole("button", { name: "自動送信を開始" }));
  await waitFor(() => expect(put).toHaveBeenCalledExactlyOnceWith("/admin/school-manager", {
    baseUrl: "https://fsm.flens.jp/", username: "demo", password: null, enabled: true, dryRun: false, settingsRevision: 7,
  }));
});
