import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { BrowserRouter } from "../router";
import { ApiError, api } from "../lib/api";
import { AdminPage } from "./AdminPage";

beforeEach(() => window.history.replaceState(null, "", "/admin?tab=storage"));
afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function open(months = 3) {
  const storage = { managedBytes: 1000, quotaBytes: 2000, physicalFreeBytes: 3000, databaseBytes: 1500,
    scanRetentionCalendarMonths: months, siteSettingsRevision: 7 };
  vi.spyOn(api, "get").mockImplementation(async path => path === "/admin/storage" ? { ...storage } : {});
  const patch = vi.spyOn(api, "patch").mockImplementation(async (_, body) => {
    storage.scanRetentionCalendarMonths = (body as {scanRetentionCalendarMonths:number}).scanRetentionCalendarMonths;
    storage.siteSettingsRevision += 1;
    return {};
  });
  const post = vi.spyOn(api, "post").mockResolvedValue({});
  render(<BrowserRouter><AdminPage /></BrowserRouter>);
  return { storage, patch, post };
}

it("shows the saved period and updates it with the site revision without starting a cleanup", async () => {
  const {patch, post} = open();
  const select = await screen.findByRole("combobox", {name:"保存期間"});
  expect(select).toHaveValue("3");
  expect(screen.getByRole("button", {name:"保存"})).toBeDisabled();
  expect(screen.getByText("生徒・成績などのデータベース").parentElement).toHaveTextContent("1.5 KB");
  fireEvent.change(select, {target:{value:"1"}});
  expect(screen.getByText(/すでに取り込んだ答案にも/)).toBeVisible();
  fireEvent.click(screen.getByRole("button", {name:"保存"}));
  expect(await screen.findByText("答案画像の保存期間を1か月に変更しました。")).toBeVisible();
  expect(patch).toHaveBeenCalledExactlyOnceWith("/admin/settings/site", {scanRetentionCalendarMonths:1,revision:7});
  expect(screen.getByRole("combobox", {name:"保存期間"})).toHaveValue("1");
  expect(post).not.toHaveBeenCalled();
});

it("keeps an existing custom period and reloads settings instead of overwriting a concurrent change", async () => {
  const {storage, patch} = open(4);
  const select = await screen.findByRole("combobox", {name:"保存期間"});
  expect(select).toHaveValue("4");
  patch.mockImplementationOnce(async () => {
    storage.scanRetentionCalendarMonths = 6;
    throw new ApiError(412,{ title:"設定が更新されました" });
  });
  fireEvent.change(select,{target:{value:"12"}});
  fireEvent.click(screen.getByRole("button",{name:"保存"}));
  expect(await screen.findByRole("alert")).toHaveTextContent("他の先生が設定を変更しました");
  await waitFor(() => expect(screen.getByRole("combobox",{name:"保存期間"})).toHaveValue("6"));
  expect(screen.getByRole("button",{name:"保存"})).toBeDisabled();
  expect(patch).toHaveBeenCalledTimes(1);
});

it("uses the saved period for manual cleanup and waits for confirmation", async () => {
  const {post, patch} = open(6);
  const select = await screen.findByRole("combobox",{name:"保存期間"});
  fireEvent.change(select,{target:{value:"1"}});
  fireEvent.click(screen.getByRole("button",{name:"今すぐ整理"}));
  const dialog = screen.getByRole("dialog");
  expect(within(dialog).getByText(/保存期間（6か月）/)).toBeVisible();
  fireEvent.click(within(dialog).getByRole("button",{name:"キャンセル"}));
  expect(post).not.toHaveBeenCalled();
  fireEvent.click(screen.getByRole("button",{name:"今すぐ整理"}));
  fireEvent.click(within(screen.getByRole("dialog")).getByRole("button",{name:"整理を開始"}));
  await waitFor(() => expect(post).toHaveBeenCalledExactlyOnceWith("/admin/retention:run",{}, {idempotencyKey:expect.any(String)}));
  expect(await screen.findByText("答案画像の整理を受け付けました。")).toBeVisible();
  expect(patch).not.toHaveBeenCalled();
});
