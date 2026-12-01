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
  connectionsReload: vi.fn(),
  profilesReload: vi.fn(),
  healthReload: vi.fn(),
  passesReload: vi.fn(),
  maintenanceMode: false,
}));

const apiState = vi.hoisted(() => ({
  post: vi.fn(),
  put: vi.fn(),
  patch: vi.fn(),
}));

vi.mock("../hooks/useApiQuery", () => ({
  useApiQuery: (key: string) => {
    if (key === "admin-haiku-template-passes") {
      return { data: { haikuTemplatePassCount: 2, revision: 7 }, status: "success", reload: queryState.passesReload };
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
  queryState.maintenanceMode = false;
  apiState.post.mockResolvedValue(undefined);
  apiState.put.mockResolvedValue(undefined);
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
  it("shows the total Haiku calls and saves a changed pass count with the site revision", async () => {
    renderPage();
    fireEvent.click(screen.getByText("ひな形作成の詳細設定"));
    const select = screen.getByRole("combobox", { name: "Haiku 5.5の作成・照合回数" });
    expect(select).toHaveValue("2");
    expect(within(select).getByText("2回（作成1回＋照合1回）")).toBeInTheDocument();
    fireEvent.change(select, { target: { value: "1" } });
    fireEvent.click(screen.getByRole("button", { name: "回数を保存" }));
    await waitFor(() => expect(queryState.passesReload).toHaveBeenCalledOnce());
    expect(apiState.patch).toHaveBeenCalledWith("/admin/settings/site", { haikuTemplatePassCount: 1, revision: 7 });
  });

  it("tests, saves, and enables every AI feature in one action", async () => {
    let finishSave: (() => void) | undefined;
    apiState.post.mockReturnValue(
      new Promise<void>((resolve) => {
        finishSave = resolve;
      }),
    );
    renderPage();

    const geminiCard = screen
      .getByRole("heading", { name: "Gemini接続" })
      .closest(".card");
    expect(geminiCard).not.toBeNull();
    fireEvent.click(
      within(geminiCard as HTMLElement).getByRole("button", {
        name: "接続を追加",
      }),
    );

    expect(
      screen.getByText(
        "入力したキーをすぐに接続確認し、成功した場合だけ暗号化して保存します。",
      ),
    ).toBeVisible();
    expect(screen.getByLabelText("応答待ち時間（秒）")).not.toBeVisible();
    fireEvent.click(screen.getByText("詳細設定"));
    expect(screen.getByLabelText("応答待ち時間（秒）")).toBeVisible();

    fireEvent.change(screen.getByLabelText(/Gemini APIキー/), {
      target: { value: "AIza-test-gemini-key-1234567890" },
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
        apiKey: "AIza-test-gemini-key-1234567890",
        provider: "geminiDirect",
        modelId: "gemini-3.8-flash",
        initialGradingMediaResolution: "medium",
        timeoutSeconds: 75,
        concurrencyLimit: 2,
        testAndEnable: true,
      }),
      expect.objectContaining({ idempotencyKey: expect.any(String) }),
    );

    finishSave?.();
    expect(
      await screen.findByText(
        "Geminiの接続を確認して保存しました。ひな形作成と通常採点を利用できます。",
      ),
    ).toBeVisible();
    expect(queryState.connectionsReload).toHaveBeenCalledOnce();
    expect(queryState.profilesReload).toHaveBeenCalledOnce();
    expect(
      screen.queryByRole("dialog", { name: "AI接続を追加" }),
    ).not.toBeInTheDocument();
  });

  it("shows the active workflow's three read-only feature statuses", () => {
    queryState.connections = [configuredGeminiConnection()];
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
        ...configuredGeminiConnection(),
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
        name: "接続を追加",
      }),
    );

    expect(
      screen.getByText(
        "入力したキーをすぐに接続確認し、成功した場合だけ暗号化して保存します。",
      ),
    ).toBeVisible();
    expect(screen.getByLabelText(/OpenRouterモデルID/)).toHaveValue("anthropic/claude-haiku-5.5");
    expect(document.querySelector('#openrouter-model-options option[value="openai/gpt-6.1-terra"]')).toBeTruthy();
    expect(screen.queryByLabelText("初回採点の画像解像度")).toBeNull();
    fireEvent.change(screen.getByLabelText(/OpenRouterモデルID/), { target: { value: "openai/gpt-6.1-terra" } });
    expect(screen.getByLabelText("初回採点の画像解像度")).toHaveValue("medium");
    fireEvent.change(screen.getByLabelText(/OpenRouterモデルID/), { target: { value: "anthropic/claude-haiku-5.5" } });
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
    queryState.connections = [configuredGeminiConnection()];
    apiState.post.mockResolvedValue({
      state: "passed",
      authentication: true,
      modelAvailable: true,
      imageInput: true,
      structuredOutput: true,
      usageMetadata: true,
    });
    renderPage();

    fireEvent.click(screen.getByRole("button", { name: "再確認" }));

    await waitFor(() => {
      expect(apiState.post).toHaveBeenCalledWith(
        "/admin/ai-connections/connection-gemini:test",
        {},
        expect.objectContaining({ idempotencyKey: expect.any(String) }),
      );
    });
    expect(
      await screen.findByText(
        "Geminiとの接続を確認しました。ひな形作成と通常採点を利用できます。",
      ),
    ).toBeVisible();
  });

  it("changes the Gemini model while reusing the saved API key", async () => {
    queryState.connections = [configuredGeminiConnection()];
    renderPage();

    const geminiCard = screen
      .getByRole("heading", { name: "Gemini接続" })
      .closest(".card");
    fireEvent.click(
      within(geminiCard as HTMLElement).getByRole("button", {
        name: "モデル・接続設定を変更",
      }),
    );
    expect(
      screen.getByText(/保存済みのAPIキーを使ってモデルを確認します/),
    ).toBeVisible();
    expect(
      screen.getByLabelText("Gemini APIキー（交換する場合のみ）"),
    ).not.toBeRequired();

    fireEvent.change(screen.getByLabelText(/GeminiモデルID/), {
      target: { value: "gemini-3.7-flash-preview" },
    });
    fireEvent.change(screen.getByLabelText("初回採点の画像解像度"), {
      target: { value: "medium" },
    });
    fireEvent.click(
      screen.getByRole("button", { name: "接続を確認して有効化" }),
    );

    await waitFor(() => expect(apiState.put).toHaveBeenCalledOnce());
    const call = apiState.put.mock.calls.at(0);
    expect(call).toBeDefined();
    const [path, body] = call!;
    expect(path).toBe("/admin/ai-connections/connection-gemini");
    expect(body).toEqual(
      expect.objectContaining({
        provider: "geminiDirect",
        modelId: "gemini-3.7-flash-preview",
        initialGradingMediaResolution: "medium",
        revision: 3,
        testAndEnable: true,
      }),
    );
    expect(body).not.toHaveProperty("apiKey");
    expect(
      await screen.findByText(
        "Geminiのモデルと接続設定を確認して保存しました。ひな形作成と通常採点を利用できます。",
      ),
    ).toBeVisible();
  });

  it("requires every backend capability before reporting recheck success", async () => {
    queryState.connections = [configuredGeminiConnection()];
    apiState.post.mockResolvedValue({
      state: "passed",
      authentication: true,
      modelAvailable: true,
      imageInput: true,
      structuredOutput: true,
      usageMetadata: false,
      safeErrorCode: "gemini_usage_metadata_missing",
    });
    renderPage();

    fireEvent.click(screen.getByRole("button", { name: "再確認" }));

    expect(
      await screen.findByText(/使用量情報をすべて確認できないため利用できません/),
    ).toBeVisible();
    expect(queryState.connectionsReload).toHaveBeenCalledOnce();
    expect(queryState.profilesReload).toHaveBeenCalledOnce();
  });

  it("runs the optional Batch connection check only when the administrator requests it", async () => {
    queryState.connections = [configuredGeminiConnection()];
    apiState.post.mockResolvedValue({ state: "passed", cleanupSucceeded: true });
    renderPage();
    expect(apiState.post).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Batch接続を確認" }));
    expect(await screen.findByText(/Batch接続を確認しました。新しいテスト実施/)).toBeVisible();
    expect(apiState.post).toHaveBeenCalledExactlyOnceWith("/admin/ai-connections/connection-gemini:test-batch", {});
  });

  it("enables Batch and reports a provider-managed output after a completed capability check", async () => {
    queryState.connections = [configuredGeminiConnection()];
    apiState.post.mockResolvedValue({
      state: "passed", cleanupSucceeded: false, safeErrorCode: "gemini_batch_probe_provider_managed_output",
    });
    renderPage();
    fireEvent.click(screen.getByRole("button", { name: "Batch接続を確認" }));
    expect(await screen.findByText(/最初に選択されます。 確認用の出力ファイルはGemini側に残っています/)).toBeVisible();
  });

  it("shows a retained probe output after reopening the AI settings", () => {
    queryState.connections = [{
      ...configuredGeminiConnection(),
      lastBatchCapabilityProbe: {
        state: "passed", checkedAt: "2026-11-25T20:00:00Z", safeErrorCode: "gemini_batch_probe_provider_managed_output",
      },
    }];
    renderPage();
    expect(screen.getByText(/確認済み.*確認用の出力ファイルはGemini側に残っています/)).toBeVisible();
  });

  it("surfaces failed Batch checks without disabling the immediate connection", async () => {
    queryState.connections = [configuredGeminiConnection()];
    apiState.post.mockResolvedValue({ state: "failed", cleanupSucceeded: false, safeErrorCode: "gemini_batch_probe_cleanup_failed" });
    renderPage();
    fireEvent.click(screen.getByRole("button", { name: "Batch接続を確認" }));
    expect(await screen.findByText(/確認用データの削除状況をGemini側で確認/)).toBeVisible();
    expect(screen.getByRole("button", { name: "再確認" })).toBeEnabled();
  });

  it("keeps a temporary service error distinct from hitting the project's usage limit", async () => {
    queryState.connections = [configuredGeminiConnection()];
    apiState.post.mockResolvedValue({ state: "failed", safeErrorCode: "gemini_provider_unavailable", previousConfigurationRetained: true });
    renderPage();
    fireEvent.click(screen.getByRole("button", { name: "再確認" }));
    expect(await screen.findByText("Gemini側の一時エラーで接続を確認できませんでした。前回確認できた接続設定を引き続き使います。")).toBeVisible();
  });

  it("does not claim that OpenRouter recheck enables Gemini AI profiles", async () => {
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

    fireEvent.click(screen.getByRole("button", { name: "再確認" }));

    expect(
      await screen.findByText(
        "OpenRouterとの接続を確認しました。使用中のモデルは「利用中のAI機能」で確認できます。",
      ),
    ).toBeVisible();
    expect(
      screen.queryByText("全てのAI機能を利用できます。"),
    ).not.toBeInTheDocument();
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
    connectionId: "connection-gemini",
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
