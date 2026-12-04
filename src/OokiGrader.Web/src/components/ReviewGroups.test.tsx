import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BrowserRouter } from "../router";
import { ReviewGroups } from "./ReviewGroups";
import { ApiError } from "../lib/api";

const service = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock("../lib/api", async original => {
  const real = await original<typeof import("../lib/api")>();
  return { ...real, api: { ...real.api, ...service } };
});

const template = { groupId: "t1", label: "理科テスト", submissionCount: 2, needsNameReview: 1, needsGradeReview: 1, readyToFinalize: 0, failedCount: 0 };
beforeEach(() => {
  service.get.mockImplementation(async (path: string, params: Record<string, unknown>) => {
    if (path === "/review/groups" && params.groupBy === "template") return { items: [template] };
    if (path === "/review/groups") return { items: [
      { ...template, groupId: "s1", label: "山田 太郎", studentNumber: "101" },
      { ...template, groupId: null, label: "氏名未確認" },
    ] };
    return { items: [{ id: "p", testTitle: "理科", studentDisplayName: "山田 太郎", state: "needs_grade_review" }] };
  });
  service.post.mockImplementation(async (path: string) => path.endsWith("/preview")
    ? { token: "scoped", matched: 2, eligible: 1, questionCount: 3, skipped: [{ reason: "氏名未確認", count: 1 }] }
    : { matched: 2, completed: 1, questionCount: 3, skipped: [{ reason: "氏名未確認", count: 1 }] });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function open(query: string) {
  window.history.replaceState(null, "", `/review?${query}`);
  render(<BrowserRouter><ReviewGroups onlyFinalize={false} onActionComplete={vi.fn()} /></BrowserRouter>);
}

async function confirmForFollowUp() {
  service.post
    .mockResolvedValueOnce({ token: "confirm-snapshot", matched: 4, eligible: 2, questionCount: 11, skipped: [] })
    .mockResolvedValueOnce({ completed: 2, matched: 4, questionCount: 11, skipped: [],
      followUpFinalize: { token: "just-confirmed", matched: 2, eligible: 2, questionCount: 0, skipped: [] } });
  open("group=t1&studentId=s1");
  fireEvent.click(await screen.findByRole("button", {name:"一括確認"}));
  const confirm = within(screen.getByRole("dialog")).getByRole("button", {name:"確認済みにする"});
  await waitFor(() => expect(confirm).toBeEnabled());
  fireEvent.click(confirm);
  fireEvent.click(await screen.findByRole("button",{name:"続けて一括確定"}));
  return within(screen.getByRole("dialog", {name:"採点を一括確定"}));
}

describe("group review", () => {
  it("shows a server preview scoped to the selected student and submits only that snapshot", async () => {
    open("groupBy=template&group=t1&studentId=s1");
    const confirm = await screen.findByRole("button", { name: "一括確認" });
    expect(confirm).not.toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(confirm);
    const dialog = screen.getByRole("dialog");
    expect(await within(dialog).findByText("対象 1 / 2 件")).toBeVisible();
    expect(within(dialog).getByText("氏名未確認（1件）")).toBeVisible();
    expect(service.post).toHaveBeenCalledWith("/review/group-actions/preview", { action: "confirm", groupBy: "template", groupId: "t1", studentId: "s1" }, expect.anything());
    fireEvent.click(within(dialog).getByRole("button", { name: "確認済みにする" }));
    expect(await screen.findByText(/1件の答案を確認済み/)).toBeVisible();
    expect(service.post).toHaveBeenCalledWith("/review/group-actions", {token: "scoped"}, {idempotencyKey: expect.any(String)});
  });

  it("exposes bulk regrading directly and distinguishes it from manual confirmation", async () => {
    open("group=t1");
    const regrade = await screen.findByRole("button", { name: "一括再採点" });
    expect(regrade).toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(regrade);
    const dialog = screen.getByRole("dialog");
    const start = within(dialog).getByRole("button", { name: "再採点する" });
    expect(start).toHaveAccessibleDescription("AIを使用します");
    await waitFor(() => expect(start).toBeEnabled());
    expect(service.post).not.toHaveBeenCalledWith("/review/group-actions", expect.anything(), expect.anything());
  });

  it("shows unassigned papers without offering group-wide writes", async () => {
    open("group=t1&studentId=unassigned");
    await waitFor(() => expect(service.get).toHaveBeenCalledWith("/submissions",
      expect.objectContaining({state: "reviewQueue", assigned: false}), expect.anything()));
    expect(await screen.findByText("理科")).toBeVisible();
    expect(screen.queryByRole("button", {name:"一括再採点"})).toBeNull();
    expect(screen.queryByRole("button", {name:"一括確認"})).toBeNull();
    expect(screen.queryByRole("button", {name:"一括確定"})).toBeNull();
  });

  it("opens the test list for links from the removed student tab", async () => {
    open("groupBy=student&group=s1");
    expect(await screen.findByRole("link", { name: /理科テスト/ })).toHaveAttribute("href", "/review?group=t1");
    await waitFor(() => expect(window.location.search).toBe(""));
    expect(screen.queryByRole("button", { name: "生徒別" })).toBeNull();
    expect(service.get).not.toHaveBeenCalledWith("/submissions", expect.anything(), expect.anything());
  });

  it("confirms questions as a group, then lets the teacher finalize only the selected paper", async () => {
    const checked = { studentAssigned: true, gradingComplete: true, reviewsResolved: true };
    const paper = { id: "p", testTitle: "理科テスト", studentId: "s1", studentDisplayName: "山田 太郎", studentNumber: "101",
      revision: 3, state: "needs_grade_review", totalEarnedPointsMilli: 9000, totalPossiblePointsMilli: 10000, correctnessOnly: true };
    service.get.mockImplementation(async (path: string, params) => {
      if (path === "/review/groups") {
        const count = paper.state === "needs_grade_review" ? 1 : 0;
        return {items: [{...template, needsGradeReview: count, ...(params.groupBy === "student" && {
          groupId: "s1", label: paper.studentDisplayName, studentNumber: paper.studentNumber })}]};
      }
      if (path === "/submissions/p") return {...paper, revision: 9,
        finalizationChecks: Object.entries(checked).map(([key, passed]) => ({key, passed, label: key}))};
      return {items: paper.state === "finalized" ? [] : [paper]};
    });
    service.post.mockImplementation(async (path: string) => {
      if (path.endsWith("/preview")) return {token:"scope", matched:1, eligible:1, questionCount:1, skipped:[]};
      if (path === "/review/group-actions") { paper.state = "ready_to_finalize"; return {completed:1, skipped:[]}; }
      if (path === "/submissions/p:finalize") { paper.state = "finalized"; return {}; }
      throw new Error(path);
    });
    open("group=t1&studentId=s1");
    const confirmGroup = await screen.findByRole("button", {name:"一括確認"});
    expect(screen.queryByRole("button", {name:"採点を確定"})).toBeNull();
    fireEvent.click(confirmGroup);
    const confirmQuestions = within(screen.getByRole("dialog")).getByRole("button", {name:"確認済みにする"});
    await waitFor(() => expect(confirmQuestions).toBeEnabled());
    fireEvent.click(confirmQuestions);
    fireEvent.click(await screen.findByRole("button", {name:"採点を確定"}));
    let dialog = screen.getByRole("dialog", {name:"採点を確定しますか？"});
    expect(await within(dialog).findByText("山田 太郎（101）")).toBeVisible();
    expect(within(dialog).getByText("9 / 10問正解")).toBeVisible();
    expect(within(dialog).getByText("理科テスト")).toBeVisible();
    fireEvent.click(within(dialog).getByRole("button", {name:"戻る"}));
    expect(service.post.mock.calls.some(([path]) => path.endsWith(":finalize"))).toBe(false);
    fireEvent.click(screen.getByRole("button", {name:"採点を確定"}));
    dialog = screen.getByRole("dialog");
    const save = within(dialog).getByRole("button", {name:"採点を確定"});
    await waitFor(() => expect(save).toBeEnabled());
    fireEvent.click(save);
    expect(await screen.findByRole("link", {name:"採点結果の確認・修正"})).toHaveAttribute("href","/results/p");
    expect(screen.getByRole("link", {name:"確定済みの答案"})).toHaveAttribute("href","/reports?templateId=t1&studentId=s1");
    expect(service.post).toHaveBeenCalledWith("/submissions/p:finalize",{sourceRevision:9},{idempotencyKey:expect.any(String)});
    expect(window.location.search).toBe("?group=t1&studentId=s1");
  });

  it("rereads a conflicting paper and blocks finalization when an assignment or a question needs review", async () => {
    const paper = { id: "p", studentDisplayName: "田中", state:"readyToFinalize", revision:4,
      totalEarnedPointsMilli:5000, totalPossiblePointsMilli:6000, testTitle:"算数" };
    let conflict = false;
    service.get.mockImplementation(async (path: string) => {
      if (path === "/review/groups") return {items:[template]};
      if (path === "/submissions/p") return {...paper, revision: conflict ? 5 : 4,
        finalizationChecks: ["studentAssigned","gradingComplete","reviewsResolved"].map(key => ({
          key, passed: !conflict || key === "gradingComplete", label:key
        }))};
      return {items: [paper]};
    });
    service.post.mockImplementation(async () => { conflict = true; throw new ApiError(412,{title:"他の先生が答案を変更しました。"}); });
    open("group=t1");
    fireEvent.click(await screen.findByRole("button", {name:"採点を確定"}));
    const dialog = screen.getByRole("dialog");
    expect(await within(dialog).findByText("5 / 6点")).toBeVisible();
    const save = within(dialog).getByRole("button",{name:"採点を確定"});
    fireEvent.click(save);
    expect(await within(dialog).findByText("他の先生が答案を変更しました。")).toBeVisible();
    expect(await within(dialog).findByText("答案の氏名を確認してください。")).toBeVisible();
    expect(within(dialog).getByText("未確認の設問があります。")).toBeVisible();
    expect(save).toBeDisabled();
    expect(service.post).toHaveBeenCalledTimes(1);
  });

  it("finalizes only the returned snapshot and keeps the same request key when the network fails", async () => {
    const dialog = await confirmForFollowUp();
    expect(dialog.getByText("今回確認した答案 2件")).toBeVisible();
    expect(service.post).toHaveBeenCalledTimes(2);
    service.post.mockRejectedValueOnce(new TypeError("接続が切れました。"))
      .mockResolvedValueOnce({matched:2,completed:1,questionCount:0,skipped:[{reason:"確認後に答案が変更されました",count:1}]});
    const commit = dialog.getByRole("button",{name:"2件の採点を確定"});
    fireEvent.click(commit);
    expect(await dialog.findByRole("alert")).toHaveTextContent("接続が切れました");
    fireEvent.click(dialog.getByRole("button",{name:"戻る"}));
    fireEvent.click(screen.getByRole("button",{name:"続けて一括確定"}));
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button",{name:"2件の採点を確定"}));
    expect(await screen.findByText("1件の採点を確定しました。")).toBeVisible();
    expect(screen.getByText("確認後に答案が変更されました（1件）")).toBeVisible();
    const writes = service.post.mock.calls.slice(2);
    expect(writes).toHaveLength(2);
    expect(writes[0]).toEqual(["/review/group-actions",{token:"just-confirmed"},{idempotencyKey:expect.any(String)}]);
    expect(writes[1]).toEqual(writes[0]);
    expect(window.location.search).toBe("?group=t1&studentId=s1");
  });

  it("retires an expired follow-up without reselecting every ready paper", async () => {
    const dialog = await confirmForFollowUp();
    service.post.mockRejectedValueOnce(new ApiError(409,{code:"REVIEW_PREVIEW_EXPIRED",title:"対象を確認し直してください"}));
    const commit = dialog.getByRole("button",{name:"2件の採点を確定"});
    fireEvent.click(commit);
    expect(await dialog.findByRole("alert")).toHaveTextContent("対象を確認し直してください");
    expect(commit).toBeDisabled();
    fireEvent.click(dialog.getByRole("button",{name:"戻る"}));
    expect(screen.queryByRole("button",{name:"続けて一括確定"})).not.toBeInTheDocument();
    expect(service.post.mock.calls.filter(([path]) => path.endsWith("/preview"))).toHaveLength(1);
  });

  it("clears the pinned follow-up when the teacher changes the student filter", async () => {
    const dialog = await confirmForFollowUp();
    fireEvent.click(dialog.getByRole("button", {name:"戻る"}));
    fireEvent.change(screen.getByRole("combobox", {name:"生徒"}), {target: {value:""}});
    await waitFor(() => expect(window.location.search).toBe("?group=t1"));
    expect(screen.queryByRole("button", {name:"続けて一括確定"})).toBeNull();
    expect(service.post).toHaveBeenCalledTimes(2);
  });

  it("previews the entire filtered group for standalone finalization, including papers on other pages", async () => {
    service.get.mockImplementation(async (path, params) => {
      if (path === "/review/groups") return {items:[{...template, groupId: params.groupBy === "student" ? "s1" : "t1",
        label:params.groupBy === "student" ? "山田 太郎" : template.label, readyToFinalize:29, submissionCount:30}]};
      return {items:[{id:"p",state:"needs_grade_review",studentDisplayName:"山田 太郎"}],nextCursor:"page2"};
    });
    service.post.mockResolvedValueOnce({token:"filtered-ready",matched:30,eligible:29,questionCount:0,skipped:[{reason:"設問が未確認",count:1}]})
      .mockResolvedValueOnce({matched:30,completed:29,questionCount:0,skipped:[{reason:"設問が未確認",count:1}]});
    open("group=t1&studentId=s1");
    fireEvent.click(await screen.findByRole("button",{name:"一括確定"}));
    const dialog = within(screen.getByRole("dialog"));
    expect(await dialog.findByText("対象 29 / 30 件")).toBeVisible();
    expect(dialog.getByText("設問が未確認（1件）")).toBeVisible();
    expect(service.post).toHaveBeenCalledExactlyOnceWith("/review/group-actions/preview",
      {action:"finalize",groupId:"t1",groupBy:"template",studentId:"s1"},expect.anything());
    fireEvent.click(dialog.getByRole("button",{name:"29件の採点を確定"}));
    expect(await screen.findByText("29件の採点を確定しました。")).toBeVisible();
    expect(service.post).toHaveBeenLastCalledWith("/review/group-actions",{token:"filtered-ready"},{idempotencyKey:expect.any(String)});
  });
});
