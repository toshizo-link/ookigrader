import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "../lib/api";
import { BrowserRouter, Route, Routes } from "../router";
import type { TemplateGenerationBatch } from "../types";
import { TemplateGenerationFinalCheckPage } from "./TemplateGenerationFinalCheckPage";

const state = vi.hoisted(() => ({
  data: undefined as TemplateGenerationBatch | undefined,
  reload: vi.fn(),
  updateUnit: vi.fn<() => Promise<TemplateGenerationBatch>>(),
  updateStepSet: vi.fn<() => Promise<void>>(),
  confirmBatch: vi.fn<() => Promise<TemplateGenerationBatch>>(),
  regenerateBatch: vi.fn<() => Promise<TemplateGenerationBatch>>(),
}));

vi.mock("../hooks/useApiQuery", () => ({
  useApiQuery: () => ({
    data: state.data,
    error: undefined,
    status: state.data ? "success" : "loading",
    reload: state.reload,
  }),
}));

vi.mock("../lib/templateGeneration", async (importOriginal) => {
  const actual = await importOriginal<
    typeof import("../lib/templateGeneration")
  >();
  return {
    ...actual,
    templateGenerationApi: {
      ...actual.templateGenerationApi,
      updateUnit: state.updateUnit,
      updateStepSet: state.updateStepSet,
      confirmBatch: state.confirmBatch,
      regenerateBatch: state.regenerateBatch,
    },
  };
});

beforeEach(() => {
  window.history.replaceState(
    null,
    "",
    "/templates/generation/batch-1/final-check",
  );
  state.data = makeOtherBatch();
  state.updateUnit.mockResolvedValue(makeOtherBatch());
  state.updateStepSet.mockResolvedValue(undefined);
  state.confirmBatch.mockResolvedValue({
    ...makeOtherBatch(),
    status: "completed",
  });
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe("TemplateGenerationFinalCheckPage", () => {
  it("reads all pages again only after the teacher confirms replacing the draft", async () => {
    state.regenerateBatch.mockResolvedValue(makeOtherBatch());
    renderPage();
    const open = screen.getByRole("button", { name: "全ページを読み直す" });
    expect(open).toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(open);
    let dialog = screen.getByRole("dialog", { name: "全ページを読み直す" });
    expect(within(dialog).getByText(/模範解答・配点/)).toBeVisible();
    const cancel = within(dialog).getByRole("button", { name: "戻る" });
    expect(cancel).not.toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(cancel);
    expect(state.regenerateBatch).not.toHaveBeenCalled();
    fireEvent.click(open);
    dialog = screen.getByRole("dialog", { name: "全ページを読み直す" });
    const confirm = within(dialog).getByRole("button", { name: "全ページを読み直す" });
    expect(confirm).toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(confirm);
    await waitFor(() => expect(state.regenerateBatch).toHaveBeenCalledExactlyOnceWith("batch-1", 4));
  });

  it("offers a retry route when the server rejects a generated draft", async () => {
    const batch = makeOtherBatch();
    batch.finalCheckReady = true;
    batch.blockingWarnings = [];
    batch.units[0] = { ...batch.units[0]!, resolvedGrade: "grade5", blockingWarnings: [] };
    state.data = batch;
    state.confirmBatch.mockRejectedValueOnce(new ApiError(409, {
      code: "TEMPLATE_DRAFT_INVALID", title: "生成結果を保存できませんでした",
    }));
    renderPage();
    fireEvent.click(screen.getByRole("button", { name: "ひな形を作成" }));
    expect(await screen.findByRole("link", { name: "生成状況で再試行する" }))
      .toHaveAttribute("href", "/templates/generation/batch-1");
    expect(state.reload).toHaveBeenCalledOnce();
    expect(screen.getByRole("button", { name: "ひな形を作成" })).toBeDisabled();
  });

  it("requires a grade only when filename and paper evidence are both missing", () => {
    renderPage();

    expect(
      screen.getByText(
        "学年がファイル名またはテスト用紙から確認できませんでした。学年を選択してください。",
      ),
    ).toBeVisible();
    expect(screen.getByLabelText("学年")).toHaveValue("");
    expect(
      screen.getByRole("button", { name: "ひな形を作成" }),
    ).toBeDisabled();
  });

  it("shows both grade values and requires an explicit choice on conflict", () => {
    const batch = makeOtherBatch();
    batch.units[0] = {
      ...batch.units[0]!,
      filenameGrade: "grade3",
      paperGrade: "grade4",
      blockingWarnings: [
        { code: "GRADE_CONFLICT", severity: "blocking" },
      ],
    };
    state.data = batch;
    renderPage();

    expect(screen.getByText("学年が一致しません")).toBeVisible();
    expect(
      screen.getByText("ファイル名は3年生、テスト用紙は4年生です。正しい学年を選択してください。"),
    ).toBeVisible();
    expect(screen.getByLabelText("学年")).toHaveValue("");
  });

  it("does not bulk-apply a grade to an ambiguous filename conflict", () => {
    const batch = makeOtherBatch();
    batch.units[0] = {
      ...batch.units[0]!,
      blockingWarnings: [
        { code: "FILENAME_GRADE_CONFLICT", severity: "blocking" },
      ],
    };
    state.data = batch;
    renderPage();

    expect(
      screen.queryByRole("button", {
        name: "未設定のすべてにこの学年を適用",
      }),
    ).not.toBeInTheDocument();
  });

  it("keeps final-check fields read-only until every extraction succeeds", () => {
    state.data = { ...makeOtherBatch(), status: "generating" };
    renderPage();

    expect(screen.getByLabelText("テスト名")).toBeDisabled();
    expect(screen.getByLabelText("学年")).toBeDisabled();
    expect(
      screen.queryByRole("button", { name: "変更を保存" }),
    ).not.toBeInTheDocument();
  });

  it("shows deterministic STEP names and never offers an AI-derived name edit", () => {
    state.data = makeStepBatch();
    renderPage();

    expect(screen.getAllByText("算数4年STEPセット1-1").length).toBeGreaterThan(0);
    expect(screen.getAllByText("算数4年STEPセット1-2").length).toBeGreaterThan(0);
    expect(screen.getAllByText("算数4年STEPセット1-3").length).toBeGreaterThan(0);
    expect(screen.queryByLabelText("基本名（枝番を除く）")).not.toBeInTheDocument();
    expect(screen.queryByLabelText("テスト名")).not.toBeInTheDocument();
    expect(state.updateStepSet).not.toHaveBeenCalled();
  });

  it("uses the fixed HOP sequence without showing a name input", () => {
    const batch = makeOtherBatch();
    state.data = {
      ...batch,
      testType: "hop",
      subject: "理科",
      units: [{
        ...batch.units[0]!,
        sequence: 2,
        resolvedGrade: "grade6",
        printedTestName: "AIが付けた別名",
        finalTemplateName: "AIが付けた別名",
        blockingWarnings: [],
      }],
      blockingWarnings: [],
      finalCheckReady: true,
    };
    renderPage();

    expect(screen.getAllByText("理科6年HOP2").length).toBeGreaterThan(0);
    expect(screen.queryByLabelText("テスト名")).not.toBeInTheDocument();
  });

  it("autosaves edits and surfaces a row-version conflict without discarding them", async () => {
    const batch = makeOtherBatch();
    batch.units[0] = {
      ...batch.units[0]!,
      resolvedGrade: "grade4",
      blockingWarnings: [],
    };
    batch.blockingWarnings = [];
    batch.finalCheckReady = true;
    state.data = batch;
    state.updateUnit.mockRejectedValue(
      new ApiError(409, {
        code: "STALE_ROW_VERSION",
        title: "Conflict",
      }),
    );
    renderPage();

    expect(screen.queryByText("学年の確認が必要です")).not.toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("テスト名"), {
      target: { value: "新しい名前" },
    });

    await waitFor(() => expect(state.updateUnit).toHaveBeenCalledTimes(1), {
      timeout: 2_000,
    });

    expect(
      await screen.findByText(
        "別の画面で内容が更新されました。最新の内容を読み直してください。",
      ),
    ).toBeVisible();
    expect(
      screen.getByRole("button", { name: "最新の内容を読み込む" }),
    ).toBeEnabled();
    expect(screen.getByLabelText("テスト名")).toHaveValue("新しい名前");
  });

  it("keeps a newer unit edit dirty and resaves it after an in-flight save", async () => {
    const batch = makeOtherBatch();
    batch.units[0] = {
      ...batch.units[0]!,
      resolvedGrade: "grade4",
      blockingWarnings: [],
    };
    batch.blockingWarnings = [];
    batch.finalCheckReady = true;
    state.data = batch;
    let completeFirstSave!: (value: TemplateGenerationBatch) => void;
    state.updateUnit
      .mockImplementationOnce(
        () =>
          new Promise<TemplateGenerationBatch>((resolve) => {
            completeFirstSave = resolve;
          }),
      )
      .mockImplementationOnce(async () => ({
        ...batch,
        units: [{ ...batch.units[0]!, rowVersion: 4 }],
        rowVersion: 6,
      }));
    renderPage();

    const nameInput = screen.getByLabelText("テスト名");
    fireEvent.change(nameInput, {
      target: { value: "先に送信した名前" },
    });
    await waitFor(() => expect(state.updateUnit).toHaveBeenCalledTimes(1), {
      timeout: 2_000,
    });

    expect(nameInput).toBeEnabled();
    fireEvent.change(nameInput, {
      target: { value: "送信中に入力した最新の名前" },
    });
    completeFirstSave({
      ...batch,
      units: [{ ...batch.units[0]!, rowVersion: 3 }],
      rowVersion: 5,
    });

    await waitFor(() =>
      expect(nameInput).toHaveValue("送信中に入力した最新の名前"),
    );
    await waitFor(() => expect(state.updateUnit).toHaveBeenCalledTimes(2), {
      timeout: 2_000,
    });
    expect(state.updateUnit).toHaveBeenLastCalledWith(
      "batch-1",
      "unit-1",
      expect.objectContaining({
        baseTestName: "送信中に入力した最新の名前",
        expectedRowVersion: 3,
      }),
    );
    await waitFor(() =>
      expect(screen.getByText("自動保存済み")).toBeInTheDocument(),
    );
  });
});

function renderPage() {
  return render(
    <BrowserRouter>
      <Routes>
        <Route
          path="/templates/generation/:batchId/final-check"
          element={<TemplateGenerationFinalCheckPage />}
        />
      </Routes>
    </BrowserRouter>,
  );
}

function makeOtherBatch(): TemplateGenerationBatch {
  return {
    batchId: "batch-1",
    status: "needsFinalCheck",
    testType: "other",
    subject: "国語",
    answerStyle: "normal",
    promptSystem: "standard",
    sourceDisplayName: "国語テスト.pdf",
    sourcePageCount: 2,
    expectedUnitCount: 1,
    completedUnitCount: 1,
    failedUnitCount: 0,
    finalCheckReady: false,
    blockingWarnings: [
      { code: "GRADE_REQUIRED", severity: "blocking" },
    ],
    units: [
      {
        id: "unit-1",
        sequence: 1,
        status: "extracted",
        firstPage: 1,
        lastPage: 2,
        printedTestName: "国語まとめテスト",
        finalTemplateName: "国語まとめテスト",
        filenameGrade: null,
        paperGrade: null,
        resolvedGrade: "unknown",
        questionCount: 12,
        blockingWarnings: [
          { code: "GRADE_REQUIRED", severity: "blocking" },
        ],
        rowVersion: 2,
      },
    ],
    rowVersion: 4,
  };
}

function makeStepBatch(): TemplateGenerationBatch {
  return {
    batchId: "batch-1",
    status: "needsFinalCheck",
    testType: "step",
    subject: "算数",
    answerStyle: null,
    promptSystem: "standard",
    sourcePageCount: 6,
    expectedUnitCount: 3,
    completedUnitCount: 3,
    failedUnitCount: 0,
    finalCheckReady: false,
    blockingWarnings: [
      { code: "STEP_NAME_MISMATCH", severity: "blocking" },
    ],
    units: [1, 2, 3].map((variation) => ({
      id: `unit-${variation}`,
      sequence: variation,
      status: "extracted",
      firstPage: variation * 2 - 1,
      lastPage: variation * 2,
      stepSetIndex: 1,
      stepVariationIndex: variation,
      deterministicSuffix: `-${variation}`,
      printedTestName: `読み取り名${variation}`,
      filenameGrade: "grade4",
      paperGrade: "grade4",
      resolvedGrade: "grade4",
      questionCount: 10,
      blockingWarnings: [
        { code: "STEP_NAME_MISMATCH", severity: "blocking" },
      ],
      rowVersion: 2,
    })),
    rowVersion: 4,
  };
}
