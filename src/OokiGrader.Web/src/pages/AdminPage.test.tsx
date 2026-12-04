import {
  cleanup,
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BrowserRouter } from "../router";
import { AdminPage } from "./AdminPage";

const queryState = vi.hoisted(() => ({
  connections: [] as Record<string, unknown>[],
  profiles: [] as Record<string, unknown>[],
  usageModels: [] as { provider: string; model: string; requestCount: number; estimatedUsdMicros: number; estimatedJpyMicros: number; totalTokens: number }[],
  connectionsReload: vi.fn(),
  profilesReload: vi.fn(),
  healthReload: vi.fn(),
  passesReload: vi.fn(),
  maintenanceMode: false,
  jobs: [] as { id: string; jobType: string; state: string; attempt: number }[],
  metrics: undefined as Record<string, unknown> | undefined,
}));

const apiState = vi.hoisted(() => ({
  post: vi.fn(),
  put: vi.fn(),
  patch: vi.fn(),
}));

vi.mock("../hooks/useApiQuery", () => ({
  useApiQuery: (key: string) => {
    if (key === "admin-ai-metrics" && queryState.metrics) {
      return { data: queryState.metrics, status: "success" as const, reload: vi.fn() };
    }
    if (key === "admin-jobs") {
      return { data: { items: queryState.jobs }, status: "success" as const, reload: vi.fn() };
    }
    if (key === "admin-ai-usage") {
      const byModel = queryState.usageModels;
      return { status: "success" as const, reload: vi.fn(), data: {
        from: "2026-11-04", to: "2026-12-03", byModel,
        requestCount: byModel.reduce((n, row) => n + row.requestCount, 0),
        estimatedUsdMicros: byModel.reduce((n, row) => n + row.estimatedUsdMicros, 0),
        estimatedJpyMicros: byModel.reduce((n, row) => n + row.estimatedJpyMicros, 0),
      }};
    }
    if (key === "admin-template-passes") {
      return { data: { templatePassCount: 2, revision: 7 }, status: "success", reload: queryState.passesReload };
    }
    if (key === "admin-ai-connections") {
      return {
        data: {
          items: queryState.connections,
          nextCursor: null,
          totalApproximate: queryState.connections.length,
        },
        error: undefined,
        status: "success" as const,
        reload: queryState.connectionsReload,
      };
    }
    if (key === "admin-ai-profiles") {
      return {
        data: {
          items: queryState.profiles,
          nextCursor: null,
          totalApproximate: queryState.profiles.length,
        },
        error: undefined,
        status: "success" as const,
        reload: queryState.profilesReload,
      };
    }
    if (key === "admin-health") {
      return {
        data: {
          maintenanceMode: queryState.maintenanceMode,
          components: [],
        },
        error: undefined,
        status: "success" as const,
        reload: queryState.healthReload,
      };
    }
    if (key === "admin-backups") {
      return {
        data: { items: [], configuration: {} },
        error: undefined,
        status: "success" as const,
        reload: vi.fn(),
      };
    }
    return {
      data: undefined,
      error: undefined,
      status: "loading" as const,
      reload: vi.fn(),
    };
  },
}));

vi.mock("../lib/api", async () => {
  const actual = await vi.importActual<typeof import("../lib/api")>(
    "../lib/api",
  );
  return {
    ...actual,
    api: {
      ...actual.api,
      post: apiState.post,
      put: apiState.put,
      patch: apiState.patch,
    },
  };
});

beforeEach(() => {
  window.history.replaceState(null, "", "/admin?tab=ai");
  queryState.connections = [];
  queryState.profiles = [];
  queryState.usageModels = [];
  queryState.maintenanceMode = false;
  queryState.jobs = [];
  queryState.metrics = undefined;
  apiState.post.mockResolvedValue(undefined);
  apiState.put.mockResolvedValue(undefined);
});

it.each([false, true])("shows only OpenRouter usage (new usage: %s)", (hasNewUsage) => {
  queryState.usageModels = [{
    provider: "geminiDirect", model: "gemini-older", requestCount: 9, estimatedUsdMicros: 90_000, estimatedJpyMicros: 13_500_000, totalTokens: 240,
  }];
  if (hasNewUsage) queryState.usageModels.push({
    provider: "openRouter", model: "google/gemini-via-openrouter", requestCount: 2, estimatedUsdMicros: 10_000, estimatedJpyMicros: 1_500_000, totalTokens: 71,
  });
  renderPage();
  const card = screen.getByRole("heading", { name: "OpenRouterの使用量（直近30日）" }).closest(".card")!;
  expect(card.querySelectorAll("dd")[0]).toHaveTextContent(hasNewUsage ? "2件" : "0件");
  expect(card.querySelectorAll("dd")[1]).toHaveTextContent(hasNewUsage ? "$0.01" : "$0.00");
  if (hasNewUsage) expect(within(card as HTMLElement).getByText("google/gemini-via-openrouter")).toBeVisible();
  expect(card).not.toHaveTextContent(/以前の接続|gemini-older|240トークン/);
});

it("displays Japanese process names for saved jobs and offers only actions the server accepts", async () => {
  window.history.replaceState(null, "", "/admin?tab=jobs");
  queryState.jobs = [
    { id: "template", jobType: "gemini_template_generation_unit", state: "failed", attempt: 1 },
    { id: "grade", jobType: "gemini_initial_grade", state: "blocked", attempt: 1 },
    { id: "image", jobType: "submission.preprocess", state: "retry_waiting", attempt: 2 },
    { id: "pdf", jobType: "result_pdf.render", state: "succeeded", attempt: 1 },
    { id: "future", jobType: "some_future_worker", state: "leased", attempt: 1 },
    { id: "legacy", jobType: "gemini_answer_adjudication", state: "failed", attempt: 1 },
  ];
  renderPage();
  const row = (name: string) => within(screen.getByRole("row", { name: new RegExp(name) }));
  expect(row("ひな形作成").getByRole("button", { name: "再試行" })).toBeVisible();
  expect(row("答案画像の処理").getByRole("button", { name: "中止" })).toBeVisible();
  expect(row("採点結果の再確認").queryByRole("button")).not.toBeInTheDocument();
  fireEvent.click(row("答案の採点").getByRole("button", { name: "再試行" }));
  await waitFor(() => expect(apiState.post).toHaveBeenCalledWith("/admin/jobs/grade:retry", {}, expect.anything()));
  expect(screen.queryByRole("row", { name: /採点結果PDFの作成/ })).not.toBeInTheDocument();
  fireEvent.change(screen.getByRole("combobox", { name: "表示する処理" }), { target: { value: "all" } });
  expect(row("採点結果PDFの作成").queryByRole("button")).not.toBeInTheDocument();
  expect(row("その他の処理").getByText("実行中")).toBeVisible();
  expect(screen.getByRole("table")).not.toHaveTextContent(/gemini_|result_pdf|submission\.preprocess|some_future_worker/);
});

it("shows missing AI timings as dashes and preserves the timings measured by the host", () => {
  queryState.metrics = {
    totals: {
      requestCount: 2, successCount: 1, failureCount: 0, retriedRequestCount: 0, retryAttemptCount: 0, ambiguousCount: 0,
      errors: { rateLimited429: 0, provider5Xx: 0, schemaOrOutputValidation: 0 },
      queueWait: { sampleCount: 0 },
      providerLatency: { sampleCount: 2, averageMilliseconds: 2500, p95Milliseconds: 3000 },
      tokens: { total: 15 }, cost: { estimatedUsdMicros: 10 }, teacherCorrection: { available: false },
    },
    stateCounts: [], sampling: { latencySamplesTruncated: false },
  };
  renderPage();
  fireEvent.click(screen.getByText("利用量・費用の詳細設定"));
  expect(screen.getByText("キュー待ち 平均 / p95").nextElementSibling).toHaveTextContent("— / —");
  expect(screen.getByText("プロバイダー処理 平均 / p95").nextElementSibling).toHaveTextContent("2.5秒 / 3.0秒");
  expect(screen.queryByText(/NaN/)).not.toBeInTheDocument();
});

describe("AdminPage maintenance mode", () => {
  it("requires confirmation and enters maintenance mode", async () => {
    window.history.replaceState(null, "", "/admin?tab=health");
    vi.spyOn(window, "confirm").mockReturnValue(true);
    renderPage();

    fireEvent.click(
      screen.getByRole("button", { name: "メンテナンスに入る" }),
    );

    await waitFor(() => {
      expect(apiState.post).toHaveBeenCalledWith(
        "/admin/maintenance:enter",
        {},
        expect.objectContaining({ idempotencyKey: expect.any(String) }),
      );
    });
    expect(queryState.healthReload).toHaveBeenCalledOnce();
  });

  it("shows the exit action while maintenance mode is active", () => {
    window.history.replaceState(null, "", "/admin?tab=health");
    queryState.maintenanceMode = true;
    renderPage();

    expect(
      screen.getByRole("heading", { name: "メンテナンスモード" }),
    ).toBeVisible();
    expect(
      screen.getByRole("button", { name: "メンテナンスを終了" }),
    ).toBeVisible();
  });
});

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe("AdminPage AI configuration", () => {
  it("shows the total template calls for the selected model and saves a changed pass count with the site revision", async () => {
    renderPage();
    fireEvent.click(screen.getByText("ひな形作成の詳細設定"));
    const select = screen.getByRole("combobox", { name: "AIモデルの作成・照合回数" });
    expect(select).toHaveValue("2");
    expect(within(select).getByText("2回（作成1回＋照合1回）")).toBeInTheDocument();
    fireEvent.change(select, { target: { value: "1" } });
    const save = screen.getByRole("button", { name: "回数を保存" });
    expect(save).not.toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(save);
    await waitFor(() => expect(queryState.passesReload).toHaveBeenCalledOnce());
    expect(apiState.patch).toHaveBeenCalledWith("/admin/settings/site", { templatePassCount: 1, revision: 7 });
  });

  it("tests, saves, and enables every AI feature in one action", async () => {
    let finishSave: (() => void) | undefined;
    apiState.post.mockReturnValue(
      new Promise<void>((resolve) => {
        finishSave = resolve;
      }),
    );
    renderPage();

    const connectionCard = screen
      .getByRole("heading", { name: "OpenRouter接続" })
      .closest(".card");
    expect(connectionCard).not.toBeNull();
    fireEvent.click(
      within(connectionCard as HTMLElement).getByRole("button", {
        name: "APIキーを登録",
      }),
    );

    expect(
      screen.getByText(
        "入力したキーをすぐに接続確認し、成功した場合だけ暗号化して保存します。",
      ),
    ).toBeVisible();
    expect(screen.getByLabelText("通常の応答待ち時間（秒）")).not.toBeVisible();
    fireEvent.click(screen.getByText("詳細設定"));
    expect(screen.getByLabelText("通常の応答待ち時間（秒）")).toBeVisible();
    expect(screen.getByText("ひな形の読み取りは最大10分待ちます。")).toBeVisible();

    fireEvent.change(screen.getByLabelText(/OpenRouter APIキー/), {
      target: { value: "sk-or-test-openrouter-key-1234567890" },
    });
    fireEvent.click(
      screen.getByRole("button", { name: "接続を確認して有効化" }),
    );

    expect(
      await screen.findByRole("button", { name: "確認中…" }),
    ).toBeDisabled();
    expect(apiState.post).toHaveBeenCalledWith(
      "/admin/ai-connections",
      expect.objectContaining({
        apiKey: "sk-or-test-openrouter-key-1234567890",
        provider: "openRouter",
        modelId: "anthropic/claude-haiku-5.5",
        timeoutSeconds: 300,
        concurrencyLimit: 2,
        testAndEnable: true,
      }),
      expect.objectContaining({ idempotencyKey: expect.any(String) }),
    );

    finishSave?.();
    expect(
      await screen.findByText(
        "OpenRouterの接続を確認して保存しました。ひな形作成と通常採点を利用できます。",
      ),
    ).toBeVisible();
    expect(queryState.connectionsReload).toHaveBeenCalledOnce();
    expect(queryState.profilesReload).toHaveBeenCalledOnce();
    expect(
      screen.queryByRole("dialog", { name: "AI接続を追加" }),
    ).not.toBeInTheDocument();
  });

  it("shows the active workflow's three read-only feature statuses", () => {
    queryState.connections = [configuredOpenRouterConnection()];
    queryState.profiles = [
      profile("templateExtraction", true),
      profile("nameTranscription", true),
      profile("initialGrading", false),
      profile("adjudication", false),
    ];
    renderPage();

    expect(
      within(screen.getByRole("row", { name: /ひな形の作成/ })).getByText(
        "利用できます",
      ),
    ).toBeVisible();
    expect(
      within(screen.getByRole("row", { name: /氏名の読み取り/ })).getByText(
        "利用できます",
      ),
    ).toBeVisible();
    expect(
      within(screen.getByRole("row", { name: /答案のAI採点/ })).getByText(
        "APIキーを再設定",
      ),
    ).toBeVisible();
    expect(screen.queryByRole("row", { name: /採点結果の再確認/ })).not.toBeInTheDocument();
    expect(screen.queryByText(/パイロット/)).not.toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "評価記録を承認" }),
    ).not.toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "有効化" }),
    ).not.toBeInTheDocument();
  });

  it("does not advertise an active profile whose connection is blocked", () => {
    queryState.connections = [
      {
        ...configuredOpenRouterConnection(),
        state: "blocked",
      },
    ];
    queryState.profiles = [profile("templateExtraction", true)];
    renderPage();

    expect(
      within(screen.getByRole("row", { name: /ひな形の作成/ })).getByText(
        "APIキーを再設定",
      ),
    ).toBeVisible();
  });

  it("defaults new installations to a probed OpenRouter image model and offers Terra", async () => {
    renderPage();

    const openRouterCard = screen
      .getByRole("heading", { name: "OpenRouter接続" })
      .closest(".card");
    expect(openRouterCard).not.toBeNull();
    fireEvent.click(
      within(openRouterCard as HTMLElement).getByRole("button", {
        name: "APIキーを登録",
      }),
    );

    expect(
      screen.getByText(
        "入力したキーをすぐに接続確認し、成功した場合だけ暗号化して保存します。",
      ),
    ).toBeVisible();
    expect(screen.getByLabelText(/AIモデルID/)).toHaveValue("anthropic/claude-haiku-5.5");
    expect(document.querySelector('#openrouter-model-options option[value="openai/gpt-6.1-terra"]')).toBeTruthy();
    expect(screen.queryByLabelText("初回採点の画像解像度")).toBeNull();
    fireEvent.change(screen.getByLabelText(/AIモデルID/), { target: { value: "openai/gpt-6.1-terra" } });
    expect(screen.getByLabelText("初回採点の画像解像度")).toHaveValue("medium");
    fireEvent.change(screen.getByLabelText(/AIモデルID/), { target: { value: "anthropic/claude-haiku-5.5" } });
    fireEvent.change(screen.getByLabelText(/OpenRouter APIキー/), {
      target: { value: "sk-or-test-openrouter-key-1234567890" },
    });
    fireEvent.click(screen.getByRole("button", { name: "接続を確認して有効化" }));

    await waitFor(() => {
      expect(apiState.post).toHaveBeenCalledWith(
        "/admin/ai-connections",
        expect.objectContaining({
          apiKey: "sk-or-test-openrouter-key-1234567890",
          provider: "openRouter",
          modelId: "anthropic/claude-haiku-5.5",
          timeoutSeconds: 300,
          testAndEnable: true,
        }),
        expect.objectContaining({ idempotencyKey: expect.any(String) }),
      );
    });
    expect(
      await screen.findByText(
        "OpenRouterの接続を確認して保存しました。ひな形作成と通常採点を利用できます。",
      ),
    ).toBeVisible();
  });

  it("keeps a simple recheck action for a configured connection", async () => {
    queryState.connections = [configuredOpenRouterConnection()];
    apiState.post.mockResolvedValue({
      state: "passed",
      authentication: true,
      modelAvailable: true,
      imageInput: true,
      structuredOutput: true,
      usageMetadata: true,
    });
    renderPage();

    const recheck = screen.getByRole("button", { name: "再確認" });
    expect(recheck).toHaveAccessibleDescription("AIを使用します");
    fireEvent.click(recheck);

    await waitFor(() => {
      expect(apiState.post).toHaveBeenCalledWith(
        "/admin/ai-connections/connection-openrouter:test",
        {},
        expect.objectContaining({ idempotencyKey: expect.any(String) }),
      );
    });
    expect(
      await screen.findByText(
        "OpenRouterとの接続を確認しました。",
      ),
    ).toBeVisible();
  });

  it("changes the OpenRouter model while reusing the saved API key", async () => {
    queryState.connections = [configuredOpenRouterConnection()];
    renderPage();

    const connectionCard = screen
      .getByRole("heading", { name: "OpenRouter接続" })
      .closest(".card");
    fireEvent.click(
      within(connectionCard as HTMLElement).getByRole("button", {
        name: "モデル・接続設定を変更",
      }),
    );
    fireEvent.click(within(connectionCard as HTMLElement).getByRole("button", { name: "モデル・接続設定を変更" }));
    fireEvent.change(screen.getByLabelText(/AIモデルID/), { target: { value: "openai/gpt-6.1-terra" } });
    fireEvent.click(
      screen.getByRole("button", { name: "接続を確認して有効化" }),
    );

    await waitFor(() => expect(apiState.put).toHaveBeenCalledOnce());
    const call = apiState.put.mock.calls.at(0);
    expect(call).toBeDefined();
    const [path, body] = call!;
    expect(path).toBe("/admin/ai-connections/connection-openrouter");
    expect(body).toEqual(
      expect.objectContaining({
        provider: "openRouter",
        modelId: "openai/gpt-6.1-terra",
        revision: 3,
        testAndEnable: true,
      }),
    );
    expect(body).not.toHaveProperty("apiKey");
    expect(
      await screen.findByText(
        "OpenRouterのモデルと接続設定を確認して保存しました。ひな形作成と通常採点を利用できます。",
      ),
    ).toBeVisible();
  });

  it("requires every backend capability before reporting recheck success", async () => {
    queryState.connections = [configuredOpenRouterConnection()];
    apiState.post.mockResolvedValue({
      state: "passed",
      authentication: true,
      modelAvailable: true,
      imageInput: true,
      structuredOutput: true,
      usageMetadata: false,
      safeErrorCode: "openrouter_usage_metadata_missing",
    });
    renderPage();

    fireEvent.click(screen.getByRole("button", { name: "再確認" }));

    expect(
      await screen.findByText(/接続を確認できませんでした/),
    ).toBeVisible();
    expect(queryState.connectionsReload).toHaveBeenCalledOnce();
    expect(queryState.profilesReload).toHaveBeenCalledOnce();
  });

  it("keeps an old Gemini connection out of the setup and batch controls", () => {
    queryState.connections = [configuredGeminiConnection()];
    renderPage();
    expect(screen.getByRole("button", { name: "APIキーを登録" })).toBeVisible();
    expect(screen.queryByText("Gemini接続")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Batch接続を確認" })).not.toBeInTheDocument();
  });

});

function renderPage() {
  return render(
    <BrowserRouter>
      <AdminPage />
    </BrowserRouter>,
  );
}

function profile(taskType: string, active: boolean) {
  return {
    id: `profile-${taskType}`,
    taskType,
    connectionId: "connection-openrouter",
    active,
    stale: false,
  };
}

function configuredOpenRouterConnection() {
  return {
    ...configuredGeminiConnection(),
    id: "connection-openrouter",
    provider: "openRouter",
    modelId: "google/gemini-3.1-flash-lite",
  };
}

function configuredGeminiConnection() {
  return {
    id: "connection-gemini",
    provider: "geminiDirect",
    configured: true,
    modelId: "gemini-3.7-flash",
    state: "active",
    timeoutSeconds: 75,
    concurrencyLimit: 2,
    revision: 3,
    lastCapabilityProbe: {
      state: "passed",
      checkedAt: "2026-08-11T00:00:00Z",
      imageInput: true,
      structuredOutput: true,
    },
  };
}
