import {
  act,
  cleanup,
  fireEvent,
  render,
  screen,
  within,
  waitFor,
} from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BrowserRouter } from "../router";
import { ReviewPage } from "./ReviewPage";

const apiState = vi.hoisted(() => ({
  canGrade: true,
  counts: {
    needsNameReview: 4,
    needsGradeReview: 7,
    pendingQuestionCount: 5,
    readyToFinalize: 3,
  },
  get: vi.fn(),
}));

vi.mock("../auth/SessionContext", () => ({
  useSession: () => ({ hasAnyRole: () => apiState.canGrade }),
}));

vi.mock("../lib/api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../lib/api")>();
  return {
    ...actual,
    api: {
      ...actual.api,
      get: apiState.get,
    },
  };
});

beforeEach(() => {
  apiState.canGrade = true;
  window.history.replaceState(null, "", "/review");
  apiState.counts = {
    needsNameReview: 4,
    needsGradeReview: 7,
    pendingQuestionCount: 5,
    readyToFinalize: 3,
  };
  apiState.get.mockImplementation((path: string) => {
    if (path === "/review/counts") return Promise.resolve(apiState.counts);
    return Promise.resolve({
      items: [],
      nextCursor: null,
      totalApproximate: 0,
    });
  });
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe("ReviewPage queue counts", () => {
  it("keeps bulk actions out of a group deep link for staff assigned only to name review", async () => {
    apiState.canGrade = false;
    window.history.replaceState(null, "", "/review?group=t1");
    render(<BrowserRouter><ReviewPage /></BrowserRouter>);
    expect(await screen.findByRole("searchbox", {name: "答案の氏名を検索"})).toBeVisible();
    expect(screen.queryByRole("button", {name: /一括確認|一括確定|一括再採点/})).toBeNull();
    expect(apiState.get).not.toHaveBeenCalledWith("/submissions", expect.anything(), expect.anything());
  });

  it("opens the same question across papers even beyond the first hundred questions, then returns to the filtered list", async () => {
    const groups = Array.from({ length: 102 }, (_, order) => ({
      id: `q${order + 1}`, label: `設問${order + 1}`, testTitle: "理科", questionText: `問題文${order + 1}`, count: 2,
    }));
    const answers = ["山田", "佐藤"].map((name, i) => ({
      id: `a${i}`, resultId: `r${i}`, submissionId: `s${i}`, studentDisplayName: name, testTitle: "理科", questionId: "q102",
      questionLabel: "設問102", questionText: "問題文102", transcription: `解答${i}`,
      proposedPointsMilli: 0, maxPointsMilli: 1000, pointIncrementMilli: 1000, sourceResultRevision: 1,
    }));
    apiState.get.mockImplementation(async (path, params) => {
      if (path === "/review/counts") return apiState.counts;
      if (path === "/review/grading/groups") return { items: groups };
      if (path === "/review/grading") return { items: params.questionId === "q102" ? answers : [], totalApproximate: 2 };
      return { items: [] };
    });
    window.history.replaceState(null, "", "/review?tab=grading&templateId=t1&sort=-count");
    render(<BrowserRouter><ReviewPage /></BrowserRouter>);
    const last = await screen.findByText(/^設問102\s+問題文102$/);
    expect(screen.getByText(/^設問1\s+問題文1$/)).toBeVisible();
    fireEvent.click(last);
    const sheets = await screen.findByRole("complementary", { name: "この問題の答案" });
    expect(within(sheets).getByText("山田")).toBeVisible();
    fireEvent.click(within(sheets).getByRole("button", { name: /佐藤/ }));
    expect(await screen.findByRole("link", { name: "この答案をまとめて確認" })).toHaveAttribute("href", "/submissions/s1/grading");
    expect(apiState.get).toHaveBeenCalledWith("/review/grading", expect.objectContaining({ questionId: "q102", templateId: "t1" }), expect.any(AbortSignal));
    fireEvent.click(screen.getByRole("link", { name: "問題一覧へ戻る" }));
    expect(await screen.findByText(/^設問102\s+問題文102$/)).toBeVisible();
    expect(window.location.search).toBe("?tab=grading&templateId=t1&sort=-count");
  });

  it("sends search, test and ordering for name review and reads the next page", async () => {
    apiState.get.mockImplementation(async (path, params) => {
      if (path === "/review/counts") return apiState.counts;
      if (path === "/review/groups") return { items: [{ groupId: "t1", label: "算数" }] };
      if (path === "/review/name") return { items: [{ id: "id1", submissionId: "s1", transcription: params.cursor || params.submissionId ? "二枚目" : "一枚目", candidates: [] }],
        nextCursor: params.cursor ? null : "next", totalApproximate: 50 };
      return { items: [] };
    });
    window.history.replaceState(null, "", "/review?tab=name");
    render(<BrowserRouter><ReviewPage /></BrowserRouter>);
    fireEvent.change(await screen.findByRole("searchbox", { name: "答案の氏名を検索" }), { target: { value: "山田" } });
    await waitFor(() => expect(window.location.search).toContain("q="));
    fireEvent.click(screen.getByText("絞り込み・並び替え"));
    fireEvent.change(screen.getByRole("combobox", { name: "テスト" }), { target: { value: "t1" } });
    fireEvent.change(screen.getByRole("combobox", { name: "並び順" }), { target: { value: "newest" } });
    await waitFor(() => expect(apiState.get).toHaveBeenCalledWith("/review/name", expect.objectContaining({ q:"山田", templateId:"t1", sort:"newest" }), expect.any(AbortSignal)));
    fireEvent.click(await screen.findByRole("button", { name: "次へ" }));
    const sheet = await screen.findByRole("link", { name: /二枚目/ });
    expect(sheet.closest(".review-overview")).toContainElement(screen.getByRole("searchbox", { name: "答案の氏名を検索" }));
    expect(apiState.get).toHaveBeenCalledWith("/review/name", expect.objectContaining({ q:"山田", templateId:"t1", sort:"newest", cursor:"next" }), expect.any(AbortSignal));
    const origin = window.location.search;
    fireEvent.click(sheet);
    expect(await screen.findByRole("heading", { name: "二枚目" })).toBeVisible();
    expect(apiState.get).toHaveBeenCalledWith("/review/name", { submissionId: "s1" }, expect.any(AbortSignal));
    fireEvent.click(screen.getByRole("link", { name: /氏名確認へ戻る/ }));
    await waitFor(() => expect(window.location.search).toBe(origin));
  });
  it("shows every section count on first load without fetching inactive queues", async () => {
    render(
      <BrowserRouter>
        <ReviewPage />
      </BrowserRouter>,
    );

    expect(
      await screen.findByRole("tab", { name: /氏名確認\s*4/ }),
    ).toBeVisible();
    expect(screen.getByRole("heading", { level: 1, name: "答案一覧・確認" })).toBeVisible();
    expect(screen.getByRole("tab", { name: /問題一覧\s*5/ })).toBeVisible();
    expect(screen.getByRole("tab", { name: "答案一覧" })).toBeVisible();

    await waitFor(() => {
      expect(apiState.get).toHaveBeenCalledWith(
        "/review/counts",
        undefined,
        expect.any(AbortSignal),
      );
      expect(apiState.get).toHaveBeenCalledWith(
        "/review/groups",
        { groupBy: "template" },
        expect.any(AbortSignal),
      );
    });
    expect(apiState.get).not.toHaveBeenCalledWith("/review/name", expect.anything(), expect.anything());
    expect(apiState.get).not.toHaveBeenCalledWith("/review/grading", expect.anything(), expect.anything());

    fireEvent.click(screen.getByRole("tab", { name: /問題一覧\s*5/ }));

    await waitFor(() =>
      expect(apiState.get).toHaveBeenCalledWith(
        "/review/grading/groups",
        expect.objectContaining({ mode: "question", sort: "question" }),
        expect.any(AbortSignal),
      ),
    );
    expect(window.location.search).toBe("?tab=grading");
    expect(screen.getByRole("tab", { name: /氏名確認\s*4/ })).toBeVisible();
    expect(screen.getByRole("tab", { name: "答案一覧" })).toBeVisible();
  });

  it("refreshes all badges when the status stream reports changed counts", async () => {
    render(
      <BrowserRouter>
        <ReviewPage />
      </BrowserRouter>,
    );

    expect(
      await screen.findByRole("tab", { name: /氏名確認\s*4/ }),
    ).toBeVisible();
    apiState.counts = {
      needsNameReview: 2,
      needsGradeReview: 6,
      pendingQuestionCount: 3,
      readyToFinalize: 5,
    };

    act(() => {
      window.dispatchEvent(
        new CustomEvent("ooki:status", {
          detail: { type: "review.counts", payload: apiState.counts },
        }),
      );
    });

    expect(
      await screen.findByRole("tab", { name: /氏名確認\s*2/ }),
    ).toBeVisible();
    expect(screen.getByRole("tab", { name: /問題一覧\s*3/ })).toBeVisible();
    expect(screen.queryByRole("tab", { name: /確定/ })).not.toBeInTheDocument();
    expect(
      apiState.get.mock.calls.filter(([path]) => path === "/review/counts"),
    ).toHaveLength(2);
  });
});
