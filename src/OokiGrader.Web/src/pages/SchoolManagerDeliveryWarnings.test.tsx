import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "../lib/api";
import { BrowserRouter } from "../router";
import { SchoolManagerDeliveryWarnings } from "./SchoolManagerDeliveryWarnings";

const warning = {
  id: "delivery-1", kind: "result_pdf", submissionId: "exam-1", studentId: "private-student",
  state: "sent", sentAt: "2026-11-30T15:42:00Z", lastErrorCode: "school_manager_resolution_unconfirmed",
};

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

it("identifies accepted messages with unconfirmed status without offering another delivery", async () => {
  const get = vi.spyOn(api, "get").mockResolvedValue({ items: [
    warning,
    { ...warning, id: "delivery-2", kind: "pass_fail_table", submissionId: null },
    { ...warning, id: "failed", state: "failed" },
    { ...warning, id: "resolved", lastErrorCode: null },
  ] });
  render(<BrowserRouter><SchoolManagerDeliveryWarnings /></BrowserRouter>);
  expect(await screen.findByText("送信時に「解決済」を確認できなかった配信が2件あります")).toBeVisible();
  expect(screen.getByText(/「解決済」に変更して「完了」/)).toBeVisible();
  fireEvent.click(screen.getByText(/対象の送信日時を表示/));
  expect(screen.getAllByRole("listitem")).toHaveLength(2);
  expect(screen.getByRole("link", { name: "対象の答案を確認" })).toHaveAttribute("href", "/results/exam-1");
  expect(screen.queryByText("private-student")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /再送/ })).not.toBeInTheDocument();
  expect(get).toHaveBeenCalledWith("/admin/school-manager/deliveries", { limit: 200 }, expect.any(AbortSignal));
});

it("allows retrying a failed lookup independently and hides the notice for confirmed deliveries", async () => {
  const get = vi.spyOn(api, "get").mockRejectedValueOnce(new Error("読み込み失敗"))
    .mockResolvedValueOnce({ items: [{ ...warning, lastErrorCode: null }] });
  const { container } = render(<BrowserRouter><SchoolManagerDeliveryWarnings /></BrowserRouter>);
  expect(await screen.findByRole("alert")).toHaveTextContent("スクマネの配信記録を読み込めませんでした");
  fireEvent.click(screen.getByRole("button", { name: "再読み込み" }));
  await waitFor(() => expect(get).toHaveBeenCalledTimes(2));
  await waitFor(() => expect(container).toBeEmptyDOMElement());
});
