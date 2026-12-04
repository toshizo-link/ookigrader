import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api, ApiError } from "../lib/api";
import { BrowserRouter } from "../router";
import type { TemplateGenerationBatch, TemplateGenerationTestType, UploadFinalizeResponse } from "../types";
import { TemplateCreatePage } from "./TemplateCreatePage";

const mocks = vi.hoisted(() => ({
  uploadFile: vi.fn<() => Promise<UploadFinalizeResponse>>(),
  createBatch: vi.fn<() => Promise<TemplateGenerationBatch>>(),
  startGeneration: vi.fn<() => Promise<void>>(),
  cancelBatch: vi.fn<() => Promise<void>>(),
}));

vi.mock("../lib/api", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../lib/api")>();
  return { ...actual, uploadFile: mocks.uploadFile };
});

vi.mock("../lib/templateGeneration", async (importOriginal) => {
  const actual = await importOriginal<
    typeof import("../lib/templateGeneration")
  >();
  return {
    ...actual,
    templateGenerationApi: {
      ...actual.templateGenerationApi,
      createBatch: mocks.createBatch,
      startGeneration: mocks.startGeneration,
      cancelBatch: mocks.cancelBatch,
    },
  };
});

beforeEach(() => {
  window.history.replaceState(null, "", "/templates/new");
  mocks.uploadFile.mockResolvedValue({
    uploadId: "upload-1",
    state: "completed",
    rowVersion: 4,
  });
  mocks.createBatch.mockResolvedValue(makeBatch("hop", 3));
  mocks.startGeneration.mockResolvedValue(undefined);
  mocks.cancelBatch.mockResolvedValue(undefined);
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.clearAllMocks();
});

describe("TemplateCreatePage", () => {
  it("shows test settings before any upload surface and removes legacy routing controls", () => {
    const { container } = renderPage();

    expect(screen.getByLabelText("問題用紙の形式")).toBeVisible();
    expect(screen.getByLabelText("教科")).toBeVisible();
    expect(container.querySelector('input[type="file"]')).not.toBeInTheDocument();
    expect(screen.getByLabelText("学年")).toHaveValue("");
    expect(screen.queryByText("資料の種類")).not.toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("問題用紙の形式"), {
      target: { value: "hop" },
    });
    expect(container.querySelector('input[type="file"]')).not.toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("教科"), {
      target: { value: "算数" },
    });
    expect(container.querySelector('input[type="file"]')).toBeInTheDocument();
  });

  it.each<TemplateGenerationTestType>(["hop", "step", "classPlacement", "other"])(
    "uses the saved %s paper format and the teacher's grade override in the upload request", async format => {
      const name = `理科 ${format}`;
      const style = format === "other" ? "fillBlank" : null;
      vi.spyOn(api, "get").mockResolvedValue({ items: [{ id: "s", name, defaultTestType: format,
        defaultSubject: "理科", defaultGradeLabel: "5年生", defaultAnswerStyle: style, defaultCorrectnessOnly: true }] });
      const { container } = renderPage();
      await screen.findByRole("option", { name });
      fireEvent.change(screen.getByLabelText("テストタイプ（教材・シリーズ）"), { target: { value: name } });
      expect(screen.getByLabelText("問題用紙の形式")).toHaveValue(format);
      expect(screen.getByLabelText("学年")).toHaveValue("5年生");
      expect(screen.queryByLabelText("開始回")).toBeNull();
      fireEvent.change(screen.getByLabelText("学年"), { target: { value: "6年生" } });
      fireEvent.change(container.querySelector('input[type="file"]')!, {
        target: { files: [new File(["pdf"], "理科.pdf", { type: "application/pdf" })] },
      });
      await waitFor(() => expect(mocks.createBatch).toHaveBeenCalledWith({
        sourceId: "upload-1", testType: format, subject: "理科", grade: "grade6", answerStyle: style,
        correctnessOnly: true, testSeriesName: name, requireExistingSeries: true, expectedSourceRowVersion: 4,
      }));
    },
  );

  it("restores manual settings when switching away from a saved preset", async () => {
    vi.spyOn(api, "get").mockResolvedValue({ items: [
      { name: "暗記", defaultTestType: "other", defaultSubject: "社会", defaultGradeLabel: "5年生",
        defaultAnswerStyle: "fillBlank", defaultCorrectnessOnly: true },
      { name: "計算", defaultCorrectnessOnly: false },
    ] });
    renderPage();
    selectSettings("hop", "算数");
    fireEvent.change(screen.getByLabelText("配点"), { target: { value: "binary" } });
    await screen.findByRole("option", { name: "暗記" });
    const picker = screen.getByLabelText("テストタイプ（教材・シリーズ）");
    fireEvent.change(picker, { target: { value: "暗記" } });
    expect(screen.getByLabelText("解答形式")).toHaveValue("fillBlank");
    fireEvent.change(picker, { target: { value: "計算" } });
    expect(screen.queryByLabelText("解答形式")).toBeNull();
    expect(screen.getByLabelText("配点")).toHaveValue("points");
    expect(screen.getByLabelText("問題用紙の形式")).toHaveValue("hop");
    expect(screen.getByLabelText("教科")).toHaveValue("算数");
    expect(screen.getByLabelText("学年")).toHaveValue("");
    fireEvent.change(picker, { target: { value: "" } });
    expect(screen.getByLabelText("配点")).toHaveValue("binary");
  });

  it("plans correctness-only tests without point allocations", async () => {
    const { container } = renderPage();
    selectSettings("hop", "社会");
    fireEvent.change(screen.getByLabelText("配点"), { target: { value: "binary" } });
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: { files: [new File(["pdf"], "暗記.pdf", { type: "application/pdf" })] },
    });
    await waitFor(() => expect(mocks.createBatch).toHaveBeenCalledWith(
      expect.objectContaining({ testType: "hop", correctnessOnly: true }),
    ));
  });

  it("requires answer style only for Other before showing upload", () => {
    const { container } = renderPage();
    fireEvent.change(screen.getByLabelText("問題用紙の形式"), {
      target: { value: "other" },
    });
    fireEvent.change(screen.getByLabelText("教科"), {
      target: { value: "国語" },
    });

    expect(screen.getByLabelText("解答形式")).toBeVisible();
    expect(container.querySelector('input[type="file"]')).not.toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("解答形式"), {
      target: { value: "fillBlank" },
    });
    expect(container.querySelector('input[type="file"]')).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("問題用紙の形式"), {
      target: { value: "step" },
    });
    expect(screen.queryByLabelText("解答形式")).not.toBeInTheDocument();
  });

  it("carries Other fill-blank as the only configurable answer style", async () => {
    mocks.createBatch.mockResolvedValue({
      ...makeBatch("hop", 1),
      testType: "other",
      subject: "国語",
      answerStyle: "fillBlank",
      promptSystem: "fillBlank",
    });
    const { container } = renderPage();
    fireEvent.change(screen.getByLabelText("問題用紙の形式"), {
      target: { value: "other" },
    });
    fireEvent.change(screen.getByLabelText("教科"), {
      target: { value: "国語" },
    });
    fireEvent.change(screen.getByLabelText("解答形式"), {
      target: { value: "fillBlank" },
    });
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["pdf"], "穴埋め.pdf", { type: "application/pdf" })],
      },
    });

    await screen.findByText("PDF全体から1件のひな形を生成します。");
    expect(mocks.createBatch).toHaveBeenCalledWith(
      expect.objectContaining({
        testType: "other",
        subject: "国語",
        answerStyle: "fillBlank",
      }),
    );
  });

  it("uploads one PDF after settings and carries trusted settings into HOP planning", async () => {
    const { container } = renderPage();
    selectSettings("hop", "算数");
    const fileInput = container.querySelector(
      'input[type="file"]',
    ) as HTMLInputElement;

    fireEvent.change(fileInput, {
      target: {
        files: [new File(["pdf"], "HOP算数_小4.pdf", { type: "application/pdf" })],
      },
    });

    expect(
      await screen.findByText("1ページごとに分割し、3件のひな形を生成します。"),
    ).toBeVisible();
    expect(mocks.createBatch).toHaveBeenCalledWith({
      sourceId: "upload-1",
      testType: "hop",
      subject: "算数",
      answerStyle: null,
      expectedSourceRowVersion: 4,
    });
    expect(screen.getAllByText("3ページ").length).toBeGreaterThan(0);
    expect(screen.getByText("3件")).toBeVisible();
  });

  it("shows the deterministic STEP ranges and resets fixed suffixes", async () => {
    mocks.createBatch.mockResolvedValue(makeBatch("step", 12));
    const { container } = renderPage();
    selectSettings("step", "理科");

    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["pdf"], "STEP理科.pdf", { type: "application/pdf" })],
      },
    });

    expect(
      await screen.findByText(
        "2ページごとに分割し、3件を1セットとして -1 / -2 / -3 を付けます。6件のひな形を生成します。",
      ),
    ).toBeVisible();
    expect(screen.getByText("1〜2ページ")).toBeVisible();
    expect(screen.getByText("11〜12ページ")).toBeVisible();
    expect(screen.getAllByText("-1")).toHaveLength(2);
    expect(screen.getAllByText("-2")).toHaveLength(2);
    expect(screen.getAllByText("-3")).toHaveLength(2);
  });

  it("blocks an invalid STEP page count with the stable validation message", async () => {
    mocks.createBatch.mockRejectedValue(
      new ApiError(400, {
        code: "STEP_PAGE_COUNT_NOT_DIVISIBLE_BY_SIX",
        title: "Validation failed",
      }),
    );
    const { container } = renderPage();
    selectSettings("step", "社会");

    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["pdf"], "STEP_8pages.pdf", { type: "application/pdf" })],
      },
    });

    expect(
      await screen.findByText("STEPのPDFは、ページ数が6の倍数である必要があります。"),
    ).toBeVisible();
    expect(mocks.startGeneration).not.toHaveBeenCalled();
  });

  it("cancels and invalidates the plan when a trusted setting changes", async () => {
    const { container } = renderPage();
    selectSettings("hop", "算数");
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["pdf"], "HOP.pdf", { type: "application/pdf" })],
      },
    });
    await screen.findByText("1ページごとに分割し、3件のひな形を生成します。");

    fireEvent.change(screen.getByLabelText("教科"), {
      target: { value: "国語" },
    });

    expect(screen.queryByText(/1ページごとに分割し/)).not.toBeInTheDocument();
    await waitFor(() =>
      expect(mocks.cancelBatch).toHaveBeenCalledWith(
        "batch-1",
        1,
        expect.any(String),
      ),
    );
    await waitFor(() =>
      expect(
        screen.getByRole("button", { name: "この設定で再計画" }),
      ).toBeEnabled(),
    );
    expect(screen.queryByRole("button", { name: "ひな形の作成を開始" })).not.toBeInTheDocument();
  });

  it("starts the batch and navigates to its progress page", async () => {
    const { container } = renderPage();
    selectSettings("hop", "算数");
    fireEvent.change(container.querySelector('input[type="file"]') as HTMLInputElement, {
      target: {
        files: [new File(["pdf"], "HOP.pdf", { type: "application/pdf" })],
      },
    });
    const start = await screen.findByRole("button", {
      name: "ひな形の作成を開始",
    });
    fireEvent.click(start);

    await waitFor(() =>
      expect(window.location.pathname).toBe("/templates/generation/batch-1"),
    );
    expect(mocks.startGeneration).toHaveBeenCalledWith("batch-1", 1);
  });
});

function renderPage() {
  return render(
    <BrowserRouter>
      <TemplateCreatePage />
    </BrowserRouter>,
  );
}

function selectSettings(testType: "hop" | "step", subject: "算数" | "理科" | "社会") {
  fireEvent.change(screen.getByLabelText("問題用紙の形式"), {
    target: { value: testType },
  });
  fireEvent.change(screen.getByLabelText("教科"), {
    target: { value: subject },
  });
}

function makeBatch(
  testType: "hop" | "step",
  pageCount: number,
): TemplateGenerationBatch {
  const units =
    testType === "hop"
      ? Array.from({ length: pageCount }, (_, index) => ({
          id: `unit-${index + 1}`,
          sequence: index + 1,
          status: "pending" as const,
          firstPage: index + 1,
          lastPage: index + 1,
          rowVersion: 1,
        }))
      : Array.from({ length: pageCount / 2 }, (_, index) => ({
          id: `unit-${index + 1}`,
          sequence: index + 1,
          status: "pending" as const,
          firstPage: index * 2 + 1,
          lastPage: index * 2 + 2,
          stepSetIndex: Math.floor(index / 3) + 1,
          stepVariationIndex: (index % 3) + 1,
          deterministicSuffix: `-${(index % 3) + 1}`,
          rowVersion: 1,
        }));
  return {
    batchId: "batch-1",
    status: "draft",
    testType,
    subject: testType === "step" ? "理科" : "算数",
    answerStyle: null,
    promptSystem: "standard",
    sourcePageCount: pageCount,
    expectedUnitCount: units.length,
    units,
    rowVersion: 1,
  };
}
