import { useState } from "react";
import { useRuntimeCapabilities } from "../hooks/useRuntimeCapabilities";
import { useSearchParams } from "../router";
import { SchoolManagerMessageTemplates } from "./SchoolManagerMessageTemplates";
import { SchoolManagerDeliveryPanel } from "./SchoolManagerDeliveryPanel";
import { Icon } from "../components/Icon";
import {
  Badge,
  Button,
  Card,
  EmptyState,
  ErrorState,
  Field,
  InlineAlert,
  LoadingState,
  Meter,
  Modal,
  PageHeader,
  SearchInput,
  StatusBadge,
  Tabs,
} from "../components/ui";
import { useApiQuery } from "../hooks/useApiQuery";
import { api, ApiError, asPaged, newIdempotencyKey } from "../lib/api";
import { aiFailureMessage } from "../lib/templateGeneration";
import {
  formatBytes,
  formatDateTime,
} from "../lib/format";
import type {
  AdminHealth,
  AdminStorage,
  AiProvider,
  DurableJob,
  HealthComponent,
  PagedResponse,
  StaffRole,
} from "../types";

type AdminTab = "health" | "ai" | "staff" | "storage" | "jobs" | "school-manager";

interface AiConnection {
  id: string;
  provider: AiProvider;
  configured: boolean;
  keyFingerprint?: string;
  modelId: string;
  initialGradingMediaResolution?: "high" | "medium" | null;
  state: string;
  timeoutSeconds: number;
  concurrencyLimit: number;
  revision: number;
  lastCapabilityProbe?: {
    state: string;
    checkedAt?: string;
    safeErrorCode?: string;
    imageInput?: boolean;
    structuredOutput?: boolean;
  };
  lastBatchCapabilityProbe?: {
    state: string;
    checkedAt?: string;
    safeErrorCode?: string;
  } | null;
}

interface AiCapabilityProbeResult {
  state: string;
  previousConfigurationRetained?: boolean;
  authentication: boolean;
  modelAvailable: boolean;
  imageInput: boolean;
  structuredOutput: boolean;
  usageMetadata: boolean;
  safeErrorCode?: string;
  checkedAt?: string;
}

const openRouterDefaultModel = "anthropic/claude-haiku-5.5";
const terraModel = "openai/gpt-6.1-terra";
const deepSeekV4FlashModel = "deepseek/deepseek-v4-flash";
interface AiTaskProfile {
  id: string;
  name: string;
  taskType: string;
  connectionId: string;
  modelId: string;
  processingStrategy: string;
  promptVersion: string;
  schemaVersion: string;
  thinkingLevel: string;
  mediaResolution: string;
  maxOutputTokens: number;
  concurrencyLimit: number;
  active: boolean;
  stale?: boolean;
  activatedAt?: string;
  revision: number;
}

interface AiBudget {
  id: string;
  defaults?: Pick<AiBudget, "dailyWarningUsdMicros" | "dailyHardUsdMicros" | "monthlyWarningUsdMicros" | "monthlyHardUsdMicros">;
  dailyWarningUsdMicros: number;
  dailyHardUsdMicros: number;
  monthlyWarningUsdMicros: number;
  monthlyHardUsdMicros: number;
  usdToJpyMicros: number;
  active: boolean;
  revision: number;
}

interface AiUsage {
  from: string;
  to: string;
  requestCount: number;
  estimatedUsdMicros: number;
  estimatedJpyMicros: number;
  byModel: {
    provider: string;
    model: string;
    requestCount: number;
    estimatedUsdMicros: number;
    estimatedJpyMicros: number;
    totalTokens: number;
  }[];
}

interface AiLatencyMetrics {
  sampleCount: number;
  averageMilliseconds?: number | null;
  p95Milliseconds?: number | null;
}

interface AiMetrics {
  window: {
    from: string;
    to: string;
    days: number;
    maximumDays: number;
  };
  totals: {
    requestCount: number;
    successCount: number;
    failureCount: number;
    ambiguousCount: number;
    dispatchAttemptCount: number;
    retriedRequestCount: number;
    retryAttemptCount: number;
    errors: {
      rateLimited429: number;
      provider5Xx: number;
      schemaOrOutputValidation: number;
    };
    tokens: {
      usageRecordCount: number;
      input: number;
      cached: number;
      output: number;
      thinking: number;
      total: number;
    };
    cost: {
      estimatedUsdMicros: number;
      estimatedJpyMicros: number;
    };
    queueWait: AiLatencyMetrics;
    providerLatency: AiLatencyMetrics;
    teacherCorrection: {
      available: boolean;
      reviewedQuestionCount: number;
      correctedQuestionCount: number;
      rateBasisPoints?: number | null;
    };
  };
  stateCounts: {
    state: string;
    count: number;
  }[];
  sampling: {
    latencySampleLimit: number;
    latencySamplesTruncated: boolean;
  };
}

interface BackupRecord {
  id: string;
  state: string;
  integrityResult?: string;
  requestedAt?: string;
  startedAt?: string;
  completedAt?: string;
  verifiedAt?: string;
  lastVerificationAt?: string;
  errorCode?: string;
  safeErrorDetail?: string;
}

interface BackupListResponse extends PagedResponse<BackupRecord> {
  configuration: {
    enabled: boolean;
    configured: boolean;
    encryptionConfirmed: boolean;
    destinationAccessible: boolean;
    destinationRootPath?: string;
    includeManagedScans: boolean;
    scheduleLocalTime: string;
    nextScheduledAt?: string;
    componentState: string;
    errorCode?: string;
    detail?: string;
  };
}

interface BackupRestorePlan {
  canRestore: boolean;
  backupId: string;
  checkedAt: string;
  integrityResult: string;
  requiresMigration: boolean;
  managedScansIncluded: boolean;
  requiredActions: string[];
}

interface StaffAccount {
  id: string;
  username: string;
  displayName: string;
  status: "active" | "disabled";
  roles: StaffRole[];
  lastLoginAt?: string;
  lockoutUntil?: string;
  credentialChangedAt: string;
  mustChangePassword: boolean;
  passwordSetupExpiresAt?: string;
  createdAt: string;
  updatedAt: string;
  revision: number;
}

interface RoleDefinition {
  name: StaffRole;
  displayName: string;
}

const staffRoleLabels: Record<StaffRole, string> = {
  administrator: "管理者",
  teacher: "先生",
  scanOperator: "スキャン担当",
  readOnlyReviewer: "閲覧担当",
};

export function AdminPage() {
  const [searchParams, setSearchParams] = useSearchParams();
  const requested = searchParams.get("tab") as AdminTab | null;
  const tab: AdminTab = ["health", "ai", "staff", "storage", "jobs", "school-manager"].includes(
    requested || "",
  )
    ? (requested as AdminTab)
    : "school-manager";
  const health = useApiQuery<AdminHealth>(
    "admin-health",
    (signal) => api.get("/admin/health", undefined, signal),
    tab === "health",
  );
  const storage = useApiQuery<AdminStorage>(
    "admin-storage",
    (signal) => api.get("/admin/storage", undefined, signal),
    tab === "storage",
  );
  const jobs = useApiQuery<PagedResponse<DurableJob>>(
    "admin-jobs",
    async (signal) =>
      asPaged(
        await api.get("/admin/jobs", { pageSize: 100 }, signal),
      ),
    tab === "jobs",
  );
  const connections = useApiQuery<PagedResponse<AiConnection>>(
    "admin-ai-connections",
    async (signal) =>
      asPaged(await api.get("/admin/ai-connections", undefined, signal)),
    tab === "health" || tab === "ai",
  );
  const aiProfiles = useApiQuery<PagedResponse<AiTaskProfile>>(
    "admin-ai-profiles",
    async (signal) =>
      asPaged(await api.get("/admin/ai-task-profiles", undefined, signal)),
    tab === "ai",
  );
  const aiBudget = useApiQuery<AiBudget>(
    "admin-ai-budget",
    (signal) => api.get("/admin/settings/budgets", undefined, signal),
    tab === "ai",
  );
  const aiUsage = useApiQuery<AiUsage>(
    "admin-ai-usage",
    (signal) => api.get("/admin/usage", undefined, signal),
    tab === "ai",
  );
  const aiMetrics = useApiQuery<AiMetrics>(
    "admin-ai-metrics",
    (signal) => api.get("/admin/ai-metrics", { days: 30, provider: "openRouter" }, signal),
    tab === "ai",
  );
  const backups = useApiQuery<BackupListResponse>(
    "admin-backups",
    (signal) =>
      api.get("/admin/backups", { pageSize: 10 }, signal),
    tab === "health",
  );
  const staff = useApiQuery<PagedResponse<StaffAccount>>(
    "admin-staff",
    async (signal) =>
      asPaged(await api.get("/staff", { pageSize: 200 }, signal)),
    tab === "staff",
  );
  const roles = useApiQuery<PagedResponse<RoleDefinition>>(
    "admin-roles",
    async (signal) => asPaged(await api.get("/roles", undefined, signal)),
    tab === "staff",
  );

  function setTab(value: AdminTab) {
    const next = new URLSearchParams(searchParams);
    next.set("tab", value);
    setSearchParams(next, { replace: true });
  }

  return (
    <div className="page admin-page">
      <PageHeader
        title="設定"
        actions={
          health.data?.maintenanceMode ? (
            <Badge tone="warning">メンテナンスモード</Badge>
          ) : undefined
        }
      />
      <Tabs
        value={tab}
        onChange={setTab}
        label="管理項目"
        tabs={[
          { value: "school-manager", label: "スクマネ配信" },
          { value: "staff", label: "職員アカウント", count: staff.data?.totalApproximate },
          { value: "ai", label: "AI設定" },
          { value: "health", label: "システム状態" },
          { value: "storage", label: "保存容量" },
          { value: "jobs", label: "処理状況" },
        ]}
      />
      {tab === "health" ? (
        <HealthView
          query={health}
          connections={connections}
          backups={backups}
        />
      ) : null}
      {tab === "ai" ? (
        <AiConfigurationView
          connections={connections}
          profiles={aiProfiles}
          budget={aiBudget}
          usage={aiUsage}
          metrics={aiMetrics}
        />
      ) : null}
      {tab === "staff" ? <StaffView query={staff} roles={roles} /> : null}
      {tab === "school-manager" ? (
        <div className="stack school-manager-settings">
          <SchoolManagerDeliveryPanel />
          <SchoolManagerMessageTemplates />
        </div>
      ) : null}
      {tab === "storage" ? <StorageView query={storage} /> : null}
      {tab === "jobs" ? <JobsView query={jobs} /> : null}
    </div>
  );
}

function StaffView({
  query,
  roles,
}: {
  query: ReturnType<typeof useApiQuery<PagedResponse<StaffAccount>>>;
  roles: ReturnType<typeof useApiQuery<PagedResponse<RoleDefinition>>>;
}) {
  const [search, setSearch] = useState("");
  const [editorOpen, setEditorOpen] = useState(false);
  const [editing, setEditing] = useState<StaffAccount>();
  const [username, setUsername] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [selectedRoles, setSelectedRoles] = useState<StaffRole[]>(["teacher"]);
  const [temporaryPassword, setTemporaryPassword] = useState("");
  const [resetTarget, setResetTarget] = useState<StaffAccount>();
  const [statusTarget, setStatusTarget] = useState<StaffAccount>();
  const [working, setWorking] = useState(false);
  const [error, setError] = useState<string>();
  const [message, setMessage] = useState<string>();

  const visible = query.data?.items.filter((account) => {
    const normalized = search.trim().toLocaleLowerCase("ja");
    return (
      !normalized ||
      account.displayName.toLocaleLowerCase("ja").includes(normalized) ||
      account.username.toLocaleLowerCase("ja").includes(normalized) ||
      account.roles.some((role) =>
        staffRoleLabels[role].toLocaleLowerCase("ja").includes(normalized),
      )
    );
  });

  function openCreate() {
    setEditing(undefined);
    setUsername("");
    setDisplayName("");
    setSelectedRoles(["teacher"]);
    setTemporaryPassword("");
    setError(undefined);
    setEditorOpen(true);
  }

  function openEdit(account: StaffAccount) {
    setEditing(account);
    setUsername(account.username);
    setDisplayName(account.displayName);
    setSelectedRoles(account.roles);
    setTemporaryPassword("");
    setError(undefined);
    setEditorOpen(true);
  }

  function toggleRole(role: StaffRole) {
    setSelectedRoles((current) =>
      current.includes(role)
        ? current.filter((value) => value !== role)
        : [...current, role],
    );
  }

  async function saveAccount() {
    setWorking(true);
    setError(undefined);
    try {
      if (editing) {
        await api.patch(`/staff/${encodeURIComponent(editing.id)}`, {
          revision: editing.revision,
          username: username.trim(),
          displayName: displayName.trim(),
          roles: selectedRoles,
        });
        setMessage("職員アカウントを更新しました。");
      } else {
        await api.post(
          "/staff",
          {
            username: username.trim(),
            displayName: displayName.trim(),
            initialPassword: temporaryPassword,
            roles: selectedRoles,
          },
          { idempotencyKey: newIdempotencyKey() },
        );
        setMessage(
          "職員アカウントを作成しました。一時パスワードは24時間以内に一度だけ使用できます。",
        );
      }
      setEditorOpen(false);
      query.reload();
    } catch (reason) {
      setError(
        reason instanceof Error
          ? reason.message
          : "職員アカウントを保存できませんでした。",
      );
    } finally {
      setWorking(false);
    }
  }

  async function resetPassword() {
    if (!resetTarget) return;
    setWorking(true);
    setError(undefined);
    try {
      await api.post(
        `/staff/${encodeURIComponent(resetTarget.id)}:resetPassword`,
        {
          revision: resetTarget.revision,
          newPassword: temporaryPassword,
          reasonCode: "administrator_reset",
        },
        { idempotencyKey: newIdempotencyKey() },
      );
      setMessage(
        `${resetTarget.displayName}さんの一時パスワードを更新しました。30分以内に一度だけ使用できます。`,
      );
      setResetTarget(undefined);
      setTemporaryPassword("");
      query.reload();
    } catch (reason) {
      setError(
        reason instanceof Error
          ? reason.message
          : "パスワードをリセットできませんでした。",
      );
    } finally {
      setWorking(false);
    }
  }

  async function changeStatus() {
    if (!statusTarget) return;
    const disabling = statusTarget.status === "active";
    setWorking(true);
    setError(undefined);
    try {
      await api.post(
        `/staff/${encodeURIComponent(statusTarget.id)}:${
          disabling ? "disable" : "enable"
        }`,
        {
          revision: statusTarget.revision,
          reasonCode: disabling ? "account_disabled" : "account_enabled",
        },
        { idempotencyKey: newIdempotencyKey() },
      );
      setMessage(
        `${statusTarget.displayName}さんのアカウントを${
          disabling ? "無効化" : "再有効化"
        }しました。`,
      );
      setStatusTarget(undefined);
      query.reload();
    } catch (reason) {
      setError(
        reason instanceof Error
          ? reason.message
          : "アカウント状態を変更できませんでした。",
      );
    } finally {
      setWorking(false);
    }
  }

  if (query.status === "loading" || roles.status === "loading") {
    return <LoadingState label="職員アカウントを読み込んでいます" />;
  }
  if (query.status === "error" || !query.data) {
    return <ErrorState error={query.error} onRetry={query.reload} />;
  }
  if (roles.status === "error" || !roles.data) {
    return <ErrorState error={roles.error} onRetry={roles.reload} />;
  }

  const canSave =
    username.trim() &&
    displayName.trim() &&
    selectedRoles.length > 0 &&
    (editing || temporaryPassword.length >= 12);

  return (
    <div className="stack">
      {message ? (
        <InlineAlert tone="success">
          <p>{message}</p>
        </InlineAlert>
      ) : null}
      {!editorOpen && !resetTarget && !statusTarget && error ? (
        <InlineAlert tone="danger">
          <p>{error}</p>
        </InlineAlert>
      ) : null}
      <Card>
        <div className="card__header staff-toolbar">
          <div>
            <h2>職員アカウント</h2>
            <p>役割、利用状態、パスワードの初回設定を管理します。</p>
          </div>
          <Button leadingIcon="plus" onClick={openCreate}>
            職員を追加
          </Button>
        </div>
        <div className="staff-filter">
          <SearchInput
            value={search}
            onChange={setSearch}
            placeholder="氏名、ユーザー名、役割で検索"
            label="職員を検索"
          />
          <span>{visible?.length ?? 0}件</span>
        </div>
        {visible?.length ? (
          <div className="table-scroll">
            <table>
              <thead>
                <tr>
                  <th>職員</th>
                  <th>役割</th>
                  <th>状態</th>
                  <th>最終ログイン</th>
                  <th>操作</th>
                </tr>
              </thead>
              <tbody>
                {visible.map((account) => (
                  <tr key={account.id}>
                    <td>
                      <strong>{account.displayName}</strong>
                      <small>{account.username}</small>
                    </td>
                    <td>
                      <div className="staff-role-list">
                        {account.roles.map((role) => (
                          <Badge key={role}>{staffRoleLabels[role]}</Badge>
                        ))}
                      </div>
                    </td>
                    <td>
                      <Badge
                        tone={
                          account.status === "active" ? "success" : "neutral"
                        }
                        dot
                      >
                        {account.status === "active" ? "有効" : "無効"}
                      </Badge>
                      {account.mustChangePassword ? (
                        <small className="staff-setup-state">
                          パスワード変更待ち
                        </small>
                      ) : null}
                    </td>
                    <td>{formatDateTime(account.lastLoginAt)}</td>
                    <td>
                      <div className="row-actions staff-account-actions">
                        <Button
                          size="small"
                          variant="secondary"
                          onClick={() => openEdit(account)}
                        >
                          編集
                        </Button>
                        <Button
                          size="small"
                          variant="quiet"
                          onClick={() => {
                            setTemporaryPassword("");
                            setError(undefined);
                            setResetTarget(account);
                          }}
                        >
                          パスワード再設定
                        </Button>
                        <Button
                          size="small"
                          variant={
                            account.status === "active" ? "danger" : "quiet"
                          }
                          onClick={() => {
                            setError(undefined);
                            setStatusTarget(account);
                          }}
                        >
                          {account.status === "active" ? "無効化" : "再有効化"}
                        </Button>
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          <EmptyState
            icon="students"
            title="該当する職員がいません"
            description="検索条件を変えるか、新しい職員アカウントを追加してください。"
          />
        )}
      </Card>

      <Modal
        open={editorOpen}
        onClose={() => !working && setEditorOpen(false)}
        title={editing ? "職員アカウントを編集" : "職員アカウントを追加"}
        description="ユーザー名は大文字・小文字を区別せず、一意である必要があります。"
        footer={
          <>
            <Button
              variant="secondary"
              onClick={() => setEditorOpen(false)}
              disabled={working}
            >
              キャンセル
            </Button>
            <Button
              onClick={() => void saveAccount()}
              disabled={working || !canSave}
            >
              {working ? "保存しています…" : "保存"}
            </Button>
          </>
        }
      >
        {error ? (
          <InlineAlert tone="danger">
            <p>{error}</p>
          </InlineAlert>
        ) : null}
        <div className="form-grid form-grid--2">
          <Field label="表示名" htmlFor="staff-display-name" required>
            <input
              id="staff-display-name"
              value={displayName}
              onChange={(event) => setDisplayName(event.target.value)}
              autoComplete="off"
            />
          </Field>
          <Field label="ユーザー名" htmlFor="staff-username" required>
            <input
              id="staff-username"
              value={username}
              onChange={(event) => setUsername(event.target.value)}
              autoCapitalize="none"
              autoComplete="off"
            />
          </Field>
        </div>
        {!editing ? (
          <Field
            label="一時パスワード"
            htmlFor="staff-initial-password"
            required
            hint="12文字以上。本人へ安全な方法で伝え、24時間以内に変更してもらいます。"
          >
            <input
              id="staff-initial-password"
              type="password"
              autoComplete="new-password"
              value={temporaryPassword}
              onChange={(event) => setTemporaryPassword(event.target.value)}
            />
          </Field>
        ) : null}
        <fieldset className="staff-role-picker">
          <legend>役割</legend>
          {roles.data.items.map((role) => (
            <label className="setting-check" key={role.name}>
              <input
                type="checkbox"
                checked={selectedRoles.includes(role.name)}
                onChange={() => toggleRole(role.name)}
              />
              <span>
                <strong>{staffRoleLabels[role.name]}</strong>
                <small>{roleDescription(role.name)}</small>
              </span>
            </label>
          ))}
        </fieldset>
      </Modal>

      <Modal
        open={Boolean(resetTarget)}
        onClose={() => !working && setResetTarget(undefined)}
        title="一時パスワードを再設定"
        description={`${resetTarget?.displayName ?? ""}さんの現在のセッションはすべて終了します。`}
        size="small"
        footer={
          <>
            <Button
              variant="secondary"
              onClick={() => setResetTarget(undefined)}
              disabled={working}
            >
              キャンセル
            </Button>
            <Button
              onClick={() => void resetPassword()}
              disabled={working || temporaryPassword.length < 12}
            >
              {working ? "再設定しています…" : "一時パスワードを再設定"}
            </Button>
          </>
        }
      >
        {error ? (
          <InlineAlert tone="danger">
            <p>{error}</p>
          </InlineAlert>
        ) : null}
        <Field
          label="新しい一時パスワード"
          htmlFor="staff-reset-password"
          required
          hint="30分以内に一度だけ使用できます。初回ログイン後に本人が変更します。"
        >
          <input
            id="staff-reset-password"
            type="password"
            autoComplete="new-password"
            value={temporaryPassword}
            onChange={(event) => setTemporaryPassword(event.target.value)}
          />
        </Field>
      </Modal>

      <Modal
        open={Boolean(statusTarget)}
        onClose={() => !working && setStatusTarget(undefined)}
        title={
          statusTarget?.status === "active"
            ? "職員アカウントを無効化"
            : "職員アカウントを再有効化"
        }
        description={`${statusTarget?.displayName ?? ""}さんの利用状態を変更します。`}
        size="small"
        footer={
          <>
            <Button
              variant="secondary"
              onClick={() => setStatusTarget(undefined)}
              disabled={working}
            >
              キャンセル
            </Button>
            <Button
              variant={
                statusTarget?.status === "active" ? "danger" : "primary"
              }
              onClick={() => void changeStatus()}
              disabled={working}
            >
              {working
                ? "変更しています…"
                : statusTarget?.status === "active"
                  ? "無効化する"
                  : "再有効化する"}
            </Button>
          </>
        }
      >
        <InlineAlert
          tone={statusTarget?.status === "active" ? "warning" : "info"}
        >
          <p>
            {statusTarget?.status === "active"
              ? "保存と同時に、この職員のログイン中セッションをすべて終了します。最後の有効な管理者は無効化できません。"
              : "再有効化後も、既存のセッションは復元されません。本人が改めてログインします。"}
          </p>
        </InlineAlert>
        {error ? (
          <InlineAlert tone="danger">
            <p>{error}</p>
          </InlineAlert>
        ) : null}
      </Modal>
    </div>
  );
}

function roleDescription(role: StaffRole) {
  switch (role) {
    case "administrator":
      return "職員、設定、保存、すべての採点機能を管理できます。";
    case "teacher":
      return "生徒やひな形を登録し、答案の採点・確定と結果PDFの出力ができます。";
    case "scanOperator":
      return "許可されたテスト実施で答案をアップロードできます。";
    case "readOnlyReviewer":
      return "確定済みの結果と進捗だけを閲覧できます。";
  }
}

function AiConfigurationView({
  connections,
  profiles,
  budget,
  usage,
  metrics,
}: {
  connections: ReturnType<
    typeof useApiQuery<PagedResponse<AiConnection>>
  >;
  profiles: ReturnType<
    typeof useApiQuery<PagedResponse<AiTaskProfile>>
  >;
  budget: ReturnType<typeof useApiQuery<AiBudget>>;
  usage: ReturnType<typeof useApiQuery<AiUsage>>;
  metrics: ReturnType<typeof useApiQuery<AiMetrics>>;
}) {
  const capabilities = useRuntimeCapabilities();
  const openRouterEnabled = capabilities.data?.ai.openRouterEnabled !== false;
  const connectionItems = connections.data?.items ?? [];
  const openRouterConnection = connectionItems.find(
    (item) => item.provider === "openRouter",
  );
  const [connectionEditor, setConnectionEditor] = useState<{
    provider: AiProvider;
    connection?: AiConnection;
  }>();
  const [apiKey, setApiKey] = useState("");
  const [modelId, setModelId] = useState(openRouterDefaultModel);
  const [initialGradingMediaResolution, setInitialGradingMediaResolution] = useState("medium");
  const [timeoutSeconds, setTimeoutSeconds] = useState("300");
  const [concurrencyLimit, setConcurrencyLimit] = useState("2");
  const [probingConnectionId, setProbingConnectionId] = useState<string>();
  const [working, setWorking] = useState(false);
  const [message, setMessage] = useState<string>();
  const [error, setError] = useState<string>();

  function openConnectionEditor(
    provider: AiProvider,
    connection?: AiConnection,
  ) {
    setApiKey("");
    setModelId(
      connection?.modelId || capabilities.data?.ai.modelId || openRouterDefaultModel,
    );
    setInitialGradingMediaResolution(connection?.initialGradingMediaResolution ?? "medium");
    setTimeoutSeconds(String(connection?.timeoutSeconds ?? 300));
    setConcurrencyLimit(String(connection?.concurrencyLimit ?? 2));
    setError(undefined);
    setConnectionEditor({ provider, connection });
  }

  function closeConnectionEditor() {
    if (working) return;
    setApiKey("");
    setConnectionEditor(undefined);
    setError(undefined);
  }

  async function saveConnection() {
    if (!connectionEditor) return;
    const provider = connectionEditor.provider;
    const connection = connectionEditor.connection;
    const selectedModelId = modelId.trim();
    const automaticSetup = !isDeepSeekV4Flash(selectedModelId);
    const replacingApiKey = apiKey.length > 0;
    setWorking(true);
    setMessage(undefined);
    setError(undefined);
    try {
      const body = {
        ...(replacingApiKey ? { apiKey } : {}),
        provider,
        modelId: selectedModelId,
        ...(supportsGradingResolution(provider, selectedModelId) ? { initialGradingMediaResolution } : {}),
        timeoutSeconds: Number(timeoutSeconds),
        concurrencyLimit: Number(concurrencyLimit),
        revision: connection?.revision,
        testAndEnable: automaticSetup,
      };
      if (connection) {
        await api.put(
          `/admin/ai-connections/${encodeURIComponent(connection.id)}`,
          body,
          { idempotencyKey: newIdempotencyKey() },
        );
      } else {
        await api.post("/admin/ai-connections", body, {
          idempotencyKey: newIdempotencyKey(),
        });
      }
      setApiKey("");
      setConnectionEditor(undefined);
      setMessage(
        automaticSetup
          ? replacingApiKey
            ? `${aiProviderLabel(provider)}の接続を確認して保存しました。ひな形作成と通常採点を利用できます。`
            : `${aiProviderLabel(provider)}のモデルと接続設定を確認して保存しました。ひな形作成と通常採点を利用できます。`
          : replacingApiKey
            ? "OpenRouterのAPIキーを保存しました。「再確認」を押して接続を確認してください。"
            : "OpenRouterのモデルと接続設定を保存しました。「再確認」を押して接続を確認してください。",
      );
      connections.reload();
      profiles.reload();
    } catch (reason) {
      setError(
        reason instanceof Error
          ? reason.message
          : `${aiProviderLabel(provider)}接続を保存できませんでした。`,
      );
    } finally {
      setWorking(false);
    }
  }

  async function probeConnection(connection: AiConnection) {
    setWorking(true);
    setProbingConnectionId(connection.id);
    setMessage(undefined);
    setError(undefined);
    try {
      const result = await api.post<AiCapabilityProbeResult>(
        `/admin/ai-connections/${encodeURIComponent(connection.id)}:test`,
        {},
        { idempotencyKey: newIdempotencyKey() },
      );
      if (
        result.state === "passed" &&
        result.authentication &&
        result.modelAvailable &&
        result.imageInput &&
        result.structuredOutput &&
        result.usageMetadata
      ) {
        setMessage("OpenRouterとの接続を確認しました。");
      } else {
        setError("接続を確認できませんでした。APIキーとモデルの画像入力対応を確認してください。");
      }
      connections.reload();
      profiles.reload();
    } catch (reason) {
      setError(
        reason instanceof Error
          ? reason.message
          : `${aiProviderLabel(connection.provider)}接続を確認できませんでした。`,
      );
      connections.reload();
      profiles.reload();
    } finally {
      setProbingConnectionId(undefined);
      setWorking(false);
    }
  }

  const connectionLoading = connections.status === "loading";
  const profileItems = profiles.data?.items ?? [];
  const aiTasks = [
    "templateExtraction",
    "nameTranscription",
    "initialGrading",
  ];

  return (
    <div className="stack ai-settings">
      {message ? (
        <InlineAlert tone="success">
          <p>{message}</p>
        </InlineAlert>
      ) : null}
      {!connectionEditor && error ? (
        <InlineAlert tone="danger">
          <p>{error}</p>
        </InlineAlert>
      ) : null}
      <div className="admin-two-column ai-overview">
        <AiConnectionCard connection={openRouterConnection} loading={connectionLoading}
          loadError={connections.status === "error" ? connections.error : undefined}
          working={working || !openRouterEnabled} probing={Boolean(probingConnectionId)}
          onRetry={connections.reload} onEdit={() => openConnectionEditor("openRouter", openRouterConnection)}
          onProbe={probeConnection} />

        <Card>
          <div className="card__header">
            <div>
              <h2>OpenRouterの使用量（直近30日）</h2>
            </div>
          </div>
          {usage.status === "loading" ? (
            <LoadingState compact />
          ) : usage.status === "error" || !usage.data ? (
            <ErrorState error={usage.error} onRetry={usage.reload} compact />
          ) : (
            <RecentAiUsage usage={usage.data} />
          )}
        </Card>
      </div>

      <Card>
        <div className="card__header">
          <div>
            <h2>利用中のAI機能</h2>
          </div>
        </div>
        {profiles.status === "loading" ? (
          <LoadingState compact />
        ) : profiles.status === "error" ? (
          <ErrorState error={profiles.error} onRetry={profiles.reload} />
        ) : (
          <div className="table-scroll">
            <table>
              <thead>
                <tr>
                  <th>AI機能</th>
                  <th>状態</th>
                  <th>使用モデル</th>
                </tr>
              </thead>
              <tbody>
                {aiTasks.map((taskType) => {
                  const available = profileItems.find(
                    (profile) => {
                      const owningConnection = connectionItems.find(
                        (connection) => connection.id === profile.connectionId,
                      );
                      return (
                        profile.taskType === taskType &&
                        profile.active &&
                        !profile.stale &&
                        owningConnection?.provider === "openRouter" &&
                        owningConnection.state === "active" &&
                        owningConnection.lastCapabilityProbe?.state === "passed"
                      );
                    },
                  );
                  return (
                    <tr key={taskType}>
                      <td>
                        <strong>{aiTaskLabel(taskType)}</strong>
                      </td>
                      <td>
                        <Badge tone={available ? "success" : "warning"}>
                          {available ? "利用できます" : "APIキーを再設定"}
                        </Badge>
                      </td>
                      <td>{available?.modelId ?? "—"}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
      </Card>

      <details className="admin-advanced-details">
        <summary>ひな形作成の詳細設定</summary>
        <TemplatePassSettings />
      </details>

      <details className="admin-advanced-details">
        <summary>利用量・費用の詳細設定</summary>
        <div className="stack">
          <AiMetricsPanel query={metrics} />
          {budget.status === "loading" ? (
            <LoadingState label="AI予算を読み込んでいます" />
          ) : budget.status === "error" || !budget.data ? (
            <ErrorState error={budget.error} onRetry={budget.reload} />
          ) : (
            <AiBudgetEditor
              key={budget.data.revision}
              value={budget.data}
              onSaved={() => {
                setMessage("AI予算の警告値と上限を保存しました。");
                budget.reload();
              }}
            />
          )}
        </div>
      </details>

      <Modal
        open={Boolean(connectionEditor)}
        onClose={closeConnectionEditor}
        title={
          connectionEditor?.connection
            ? `${aiProviderLabel(connectionEditor.provider)} 接続設定を変更`
            : "AI接続を追加"
        }
        description={
          isDeepSeekV4Flash(modelId)
            ? "このモデルはテキスト専用です。キーを保存しても、ひな形作成と採点には利用できません。"
            : connectionEditor?.connection
            ? "保存済みのAPIキーを使ってモデルを確認します。APIキーを交換する場合だけ、新しいキーも入力してください。"
            : "入力したキーをすぐに接続確認し、成功した場合だけ暗号化して保存します。"
        }
        size="small"
        footer={
          <>
            <Button
              variant="secondary"
              onClick={closeConnectionEditor}
              disabled={working}
            >
              キャンセル
            </Button>
            <Button
              onClick={saveConnection}
              leadingIcon={isDeepSeekV4Flash(modelId.trim()) ? undefined : "spark"}
              disabled={
                working ||
                !connectionEditor ||
                (!connectionEditor.connection && apiKey.length < 20) ||
                (apiKey.length > 0 && apiKey.length < 20) ||
                !isValidAiModelId(connectionEditor.provider, modelId.trim()) ||
                Number(timeoutSeconds) < 5 ||
                Number(timeoutSeconds) > 300 ||
                Number(concurrencyLimit) < 1 ||
                Number(concurrencyLimit) > 16
              }
            >
              {working ? "確認中…" : isDeepSeekV4Flash(modelId.trim()) ? "暗号化して保存" : "接続を確認して有効化"}
            </Button>
          </>
        }
      >
        <div className="stack">
            <Field
              label="AIモデルID"
              htmlFor="ai-connection-model"
              required
              hint="OpenRouterのモデル画面からモデルIDをコピーして入力してください。"
            >
              <input
                id="ai-connection-model"
                value={modelId}
                onChange={(event) => setModelId(event.target.value)}
                placeholder={openRouterDefaultModel}
                list="openrouter-model-options"
                autoCapitalize="none"
                autoCorrect="off"
                spellCheck={false}
              />
              <datalist id="openrouter-model-options">
                <option value={openRouterDefaultModel}>Claude Haiku 5.5</option>
                <option value={terraModel}>GPT-6.1 Terra</option>
              </datalist>
            </Field>
          {supportsGradingResolution(connectionEditor?.provider, modelId) ? (
            <Field
              label="初回採点の画像解像度"
              htmlFor="ai-initial-grading-resolution"
              hint="標準では画像入力のトークン数を抑えられる場合があります。細かな漢字や薄い筆跡を読むときは高精細を選んでください。"
            >
              <select
                id="ai-initial-grading-resolution"
                value={initialGradingMediaResolution}
                onChange={(event) => setInitialGradingMediaResolution(event.target.value)}
              >
                <option value="medium">標準（既定）</option>
                <option value="high">高精細</option>
              </select>
            </Field>
          ) : null}
          {connectionEditor?.provider === "openRouter" &&
          modelId.trim() &&
          !isValidAiModelId("openRouter", modelId.trim()) ? (
            <InlineAlert tone="danger">
              <p>
                モデルIDは省略せず、OpenRouterの正確な provider/model slugで入力してください。
              </p>
            </InlineAlert>
          ) : null}
          {connectionEditor?.provider === "openRouter" &&
          isDeepSeekV4Flash(modelId) ? (
            <InlineAlert tone="warning">
              <p>
                DeepSeek V4 Flash / 0731 はテキスト専用です。画像処理には使用できず、接続確認でも画像非対応としてブロックされます。
              </p>
            </InlineAlert>
          ) : null}
          <Field
            label={`${aiProviderLabel(connectionEditor?.provider)} APIキー${
              connectionEditor?.connection ? "（交換する場合のみ）" : ""
            }`}
            htmlFor="ai-connection-api-key"
            required={!connectionEditor?.connection}
            hint={
              connectionEditor?.connection
                ? "空欄のまま保存すると、現在のAPIキーを引き続き使用します。入力したキーは保存後に再表示されません。"
                : "送信後、この画面にAPIキーは保存・再表示されません。"
            }
          >
            <input
              id="ai-connection-api-key"
              type="password"
              autoComplete="new-password"
              value={apiKey}
              onChange={(event) => setApiKey(event.target.value)}
            />
          </Field>
          <details className="admin-advanced-details">
            <summary>詳細設定</summary>
            <div className="stack">
              <Field label="通常の応答待ち時間（秒）" htmlFor="ai-connection-timeout" hint="ひな形の読み取りは最大10分待ちます。">
                <input
                  id="ai-connection-timeout"
                  type="number"
                  min={5}
                  max={300}
                  value={timeoutSeconds}
                  onChange={(event) => setTimeoutSeconds(event.target.value)}
                />
              </Field>
              <Field label="最大同時処理数" htmlFor="ai-connection-concurrency">
                <input
                  id="ai-connection-concurrency"
                  type="number"
                  min={1}
                  max={16}
                  value={concurrencyLimit}
                  onChange={(event) => setConcurrencyLimit(event.target.value)}
                />
              </Field>
            </div>
          </details>
          {error ? (
            <InlineAlert tone="danger">
              <p>{error}</p>
            </InlineAlert>
          ) : null}
        </div>
      </Modal>

    </div>
  );
}

function RecentAiUsage({ usage }: { usage: AiUsage }) {
  const current = usage.byModel.filter(row => row.provider === "openRouter");
  return <div className="stack">
    <dl className="definition-grid definition-grid--compact">
      <div><dt>リクエスト</dt><dd>{current.reduce((sum, row) => sum + row.requestCount, 0)}件</dd></div>
      <div><dt>推定費用</dt><dd>{formatUsdMicros(current.reduce((sum, row) => sum + row.estimatedUsdMicros, 0))}</dd></div>
      <div><dt>円換算</dt><dd>{formatJpyMicros(current.reduce((sum, row) => sum + row.estimatedJpyMicros, 0))}</dd></div>
      <div><dt>集計期間</dt><dd>{usage.from}〜{usage.to}</dd></div>
    </dl>
    {current.map(row => <div className="ai-usage-model" key={row.model}>
      <strong>{row.model}</strong>
      <small>{row.requestCount}件・{row.totalTokens.toLocaleString()}トークン・{formatUsdMicros(row.estimatedUsdMicros)}（{formatJpyMicros(row.estimatedJpyMicros)}）</small>
    </div>)}
  </div>;
}

function AiConnectionCard({ connection, loading, loadError, working, probing, onRetry, onEdit, onProbe }: {
  connection?: AiConnection; loading: boolean; loadError?: Error; working: boolean; probing: boolean;
  onRetry: () => void; onEdit: () => void; onProbe: (connection: AiConnection) => void;
}) {
  const probe = connection?.lastCapabilityProbe;
  return (
    <Card>
      <div className="card__header"><h2>OpenRouter接続</h2>
        <Button variant="secondary" onClick={onEdit} disabled={loading || working}>
          {connection ? "モデル・接続設定を変更" : "APIキーを登録"}
        </Button>
      </div>
      {loading ? <LoadingState compact /> : loadError ? <ErrorState error={loadError} onRetry={onRetry} compact />
        : connection ? <div className="stack">
          <dl className="definition-grid definition-grid--compact">
            <div><dt>設定中のAIモデル</dt><dd>{connection.modelId}</dd></div>
            <div><dt>接続状態</dt><dd><StatusBadge status={probe?.state || connection.state} /></dd></div>
          </dl>
          <div className="ai-probe-actions"><small>最終確認　{formatDateTime(probe?.checkedAt)}</small>
            <Button variant="secondary" size="small" leadingIcon="spark" onClick={() => onProbe(connection)} disabled={working}>
              {probing ? "確認中…" : "再確認"}
            </Button>
          </div>
          {probe?.state === "failed" && <InlineAlert tone="warning">APIキーとモデルの画像入力対応を確認してください。</InlineAlert>}
        </div> : <p className="ai-setup-hint">ひな形作成と採点に使うOpenRouterのAPIキーを登録してください。</p>}
    </Card>
  );
}

function TemplatePassSettings() {
  const settings = useApiQuery<{ templatePassCount: number; revision: number }>(
    "admin-template-passes",
    (signal) => api.get("/admin/settings/site", undefined, signal),
  );
  const [selection, setSelection] = useState<number | null>(null);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  if (settings.status === "loading") {
    return <LoadingState label="ひな形の設定を読み込んでいます" />;
  }
  if (!settings.data || settings.status === "error") {
    return <ErrorState error={settings.error} onRetry={settings.reload} />;
  }
  const { templatePassCount, revision } = settings.data;

  async function save() {
    if (selection === null) return;
    setSaving(true);
    setError("");
    setMessage("");
    try {
      await api.patch("/admin/settings/site", { templatePassCount: selection, revision });
      setSelection(null);
      setMessage("ひな形の作成・照合回数を保存しました。");
      settings.reload();
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 412) {
        setSelection(null);
        settings.reload();
      }
      setError(cause instanceof Error ? cause.message : "設定を保存できませんでした。");
    } finally {
      setSaving(false);
    }
  }
  return (
    <div className="stack">
      <Field
        label="AIモデルの作成・照合回数"
        htmlFor="template-passes"
        hint="模範解答のない問題では、AIが作った解答を元の用紙と照合します。照合を増やすと料金と時間が増えます。"
      >
        <select
          id="template-passes"
          value={selection ?? templatePassCount}
          disabled={saving}
          onChange={(event) => {
            setSelection(Number(event.target.value));
            setMessage("");
            setError("");
          }}
        >
          <option value={1}>1回（作成のみ）</option>
          <option value={2}>2回（作成1回＋照合1回）</option>
          <option value={3}>3回（作成1回＋照合2回）</option>
        </select>
      </Field>
      <div>
        <Button
          onClick={save}
          disabled={saving || selection === null || selection === templatePassCount}
        >
          {saving ? "保存中…" : "回数を保存"}
        </Button>
      </div>
      {message && <InlineAlert tone="success">{message}</InlineAlert>}
      {error && <InlineAlert tone="danger">{error}</InlineAlert>}
    </div>
  );
}

function AiMetricsPanel({
  query,
}: {
  query: ReturnType<typeof useApiQuery<AiMetrics>>;
}) {
  const metrics = query.data;
  const totals = metrics?.totals;
  const categorizedErrors = totals
    ? totals.errors.rateLimited429 +
      totals.errors.provider5Xx +
      totals.errors.schemaOrOutputValidation
    : 0;

  return (
    <Card>
      <div className="card__header">
        <div>
          <h2>AIの処理状況（直近30日）</h2>
        </div>
        <Button
          variant="secondary"
          onClick={query.reload}
          disabled={query.status === "loading"}
        >
          更新
        </Button>
      </div>
      {query.status === "loading" ? (
        <LoadingState compact />
      ) : query.status === "error" || !metrics || !totals ? (
        <ErrorState error={query.error} onRetry={query.reload} compact />
      ) : totals.requestCount === 0 ? (
        <p className="ai-metrics-empty">この期間のAI利用はありません。</p>
      ) : (
        <div className="ai-metrics-body">
          <dl className="definition-grid definition-grid--compact">
            <div>
              <dt>リクエスト</dt>
              <dd>{totals.requestCount.toLocaleString()}件</dd>
            </div>
            <div>
              <dt>成功 / 失敗</dt>
              <dd>
                {totals.successCount.toLocaleString()} /{" "}
                {totals.failureCount.toLocaleString()}
              </dd>
            </div>
            <div>
              <dt>再試行</dt>
              <dd>
                {totals.retriedRequestCount.toLocaleString()}件・
                {totals.retryAttemptCount.toLocaleString()}回
              </dd>
            </div>
            <div>
              <dt>送信結果不明</dt>
              <dd>{totals.ambiguousCount.toLocaleString()}件</dd>
            </div>
            <div>
              <dt>キュー待ち 平均 / p95</dt>
              <dd>
                {formatDurationMilliseconds(
                  totals.queueWait.averageMilliseconds,
                )}{" "}
                /{" "}
                {formatDurationMilliseconds(
                  totals.queueWait.p95Milliseconds,
                )}
              </dd>
            </div>
            <div>
              <dt>プロバイダー処理 平均 / p95</dt>
              <dd>
                {formatDurationMilliseconds(
                  totals.providerLatency.averageMilliseconds,
                )}{" "}
                /{" "}
                {formatDurationMilliseconds(
                  totals.providerLatency.p95Milliseconds,
                )}
              </dd>
            </div>
            <div>
              <dt>トークン / 推定費用</dt>
              <dd>
                {totals.tokens.total.toLocaleString()} /{" "}
                {formatUsdMicros(totals.cost.estimatedUsdMicros)}
              </dd>
            </div>
            <div>
              <dt>先生による修正率</dt>
              <dd>
                {totals.teacherCorrection.available &&
                totals.teacherCorrection.rateBasisPoints != null
                  ? `${(totals.teacherCorrection.rateBasisPoints / 100).toFixed(
                      1,
                    )}%`
                  : "集計待ち"}
              </dd>
            </div>
          </dl>
          <div className="button-row" aria-label="AIリクエスト状態">
            {metrics.stateCounts.map((item) => (
              <span key={item.state}>
                <StatusBadge status={item.state} />{" "}
                {item.count.toLocaleString()}
              </span>
            ))}
          </div>
          {categorizedErrors > 0 ? (
            <InlineAlert tone="warning">
              <p>
                記録中のエラー分類: 429{" "}
                {totals.errors.rateLimited429.toLocaleString()}件、5xx{" "}
                {totals.errors.provider5Xx.toLocaleString()}件、構造・出力検証{" "}
                {totals.errors.schemaOrOutputValidation.toLocaleString()}件。
              </p>
            </InlineAlert>
          ) : null}
          {metrics.sampling.latencySamplesTruncated ? (
            <InlineAlert tone="info">
              <p>
                待ち時間は最新
                {metrics.sampling.latencySampleLimit.toLocaleString()}
                件を標本として表示しています。
              </p>
            </InlineAlert>
          ) : null}
        </div>
      )}
    </Card>
  );
}

function AiBudgetEditor({
  value,
  onSaved,
}: {
  value: AiBudget;
  onSaved: () => void;
}) {
  const [dailyWarning, setDailyWarning] = useState(
    String(value.dailyWarningUsdMicros / 1_000_000),
  );
  const [dailyHard, setDailyHard] = useState(
    String(value.dailyHardUsdMicros / 1_000_000),
  );
  const [monthlyWarning, setMonthlyWarning] = useState(
    String(value.monthlyWarningUsdMicros / 1_000_000),
  );
  const [monthlyHard, setMonthlyHard] = useState(
    String(value.monthlyHardUsdMicros / 1_000_000),
  );
  const [usdToJpy, setUsdToJpy] = useState(
    String(value.usdToJpyMicros / 1_000_000),
  );
  const [active, setActive] = useState(value.active);
  const [working, setWorking] = useState(false);
  const [error, setError] = useState<string>();

  async function save() {
    setWorking(true);
    setError(undefined);
    try {
      await api.post(
        "/admin/settings/budgets",
        {
          dailyWarningUsdMicros: toMicros(dailyWarning),
          dailyHardUsdMicros: toMicros(dailyHard),
          monthlyWarningUsdMicros: toMicros(monthlyWarning),
          monthlyHardUsdMicros: toMicros(monthlyHard),
          usdToJpyMicros: toMicros(usdToJpy),
          active,
          revision: value.revision,
        },
        { idempotencyKey: newIdempotencyKey() },
      );
      onSaved();
    } catch (reason) {
      setError(
        reason instanceof Error
          ? reason.message
          : "AI予算を保存できませんでした。",
      );
    } finally {
      setWorking(false);
    }
  }

  return (
    <Card>
      <div className="card__header">
        <div>
          <h2>AIの予算上限</h2>
          <p>見積額が上限を超える場合は、AIへの送信を止めます。</p>
        </div>
        <div className="button-row">
        {value.defaults && <Button variant="secondary" disabled={working} onClick={() => {
          const d = value.defaults!;
          setDailyWarning(String(d.dailyWarningUsdMicros / 1_000_000));
          setDailyHard(String(d.dailyHardUsdMicros / 1_000_000));
          setMonthlyWarning(String(d.monthlyWarningUsdMicros / 1_000_000));
          setMonthlyHard(String(d.monthlyHardUsdMicros / 1_000_000));
        }}>標準額に戻す</Button>}
        <Button onClick={save} disabled={working}>
          {working ? "保存中…" : "予算を保存"}
        </Button>
        </div>
      </div>
      <div className="form-grid form-grid--2">
        <Field label="日次警告（USD）" htmlFor="ai-daily-warning">
          <input
            id="ai-daily-warning"
            type="number"
            min={0}
            step="0.01"
            value={dailyWarning}
            onChange={(event) => setDailyWarning(event.target.value)}
          />
        </Field>
        <Field label="日次上限（USD）" htmlFor="ai-daily-hard">
          <input
            id="ai-daily-hard"
            type="number"
            min={0}
            step="0.01"
            value={dailyHard}
            onChange={(event) => setDailyHard(event.target.value)}
          />
        </Field>
        <Field label="月次警告（USD）" htmlFor="ai-monthly-warning">
          <input
            id="ai-monthly-warning"
            type="number"
            min={0}
            step="0.01"
            value={monthlyWarning}
            onChange={(event) => setMonthlyWarning(event.target.value)}
          />
        </Field>
        <Field label="月次上限（USD）" htmlFor="ai-monthly-hard">
          <input
            id="ai-monthly-hard"
            type="number"
            min={0}
            step="0.01"
            value={monthlyHard}
            onChange={(event) => setMonthlyHard(event.target.value)}
          />
        </Field>
        <Field label="USD/JPY換算" htmlFor="ai-usd-jpy">
          <input
            id="ai-usd-jpy"
            type="number"
            min={0.01}
            step="0.01"
            value={usdToJpy}
            onChange={(event) => setUsdToJpy(event.target.value)}
          />
        </Field>
        <label className="checkbox-row">
          <input
            type="checkbox"
            checked={active}
            onChange={(event) => setActive(event.target.checked)}
          />{" "}
          予算上限を有効にする
        </label>
      </div>
      {error ? (
        <InlineAlert tone="danger">
          <p>{error}</p>
        </InlineAlert>
      ) : null}
    </Card>
  );
}

function toMicros(value: string) {
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed >= 0
    ? Math.round(parsed * 1_000_000)
    : 0;
}

function formatUsdMicros(value: number) {
  return new Intl.NumberFormat("ja-JP", {
    style: "currency",
    currency: "USD",
    minimumFractionDigits: 2,
    maximumFractionDigits: 6,
  }).format(value / 1_000_000);
}

function formatJpyMicros(value: number) {
  return new Intl.NumberFormat("ja-JP", {
    style: "currency",
    currency: "JPY",
    maximumFractionDigits: 2,
  }).format(value / 1_000_000);
}

function formatDurationMilliseconds(value?: number | null) {
  if (value == null || !Number.isFinite(value) || value < 0) return "—";
  if (value < 1_000) return `${Math.round(value)}ms`;
  if (value < 60_000) return `${(value / 1_000).toFixed(1)}秒`;
  return `${(value / 60_000).toFixed(1)}分`;
}

function aiProviderLabel(provider?: AiProvider) {
  if (provider === "geminiDirect") return "Gemini";
  if (provider === "openRouter") return "OpenRouter";
  return "AI";
}

function supportsGradingResolution(provider: AiProvider | undefined, modelId: string) {
  return provider === "openRouter" && modelId.trim() === terraModel;
}

function isDeepSeekV4Flash(modelId: string) {
  const normalized = modelId.trim().toLocaleLowerCase("en-US");
  return (
    normalized === deepSeekV4FlashModel ||
    normalized.startsWith(`${deepSeekV4FlashModel}-`) ||
    normalized.startsWith(`${deepSeekV4FlashModel}:`)
  );
}

function isValidAiModelId(provider: AiProvider, modelId: string) {
  if (provider === "geminiDirect") {
    return /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(modelId);
  }
  return (
    /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\/[A-Za-z0-9][A-Za-z0-9._:@+-]{0,62}$/.test(
      modelId,
    ) &&
    !modelId.toLocaleLowerCase("en-US").startsWith("openrouter/") &&
    !modelId.toLocaleLowerCase("en-US").endsWith(":online")
  );
}

function aiTaskLabel(taskType: string) {
  switch (taskType) {
    case "templateExtraction":
      return "ひな形の作成";
    case "nameTranscription":
      return "氏名の読み取り";
    case "initialGrading":
      return "答案のAI採点";
    case "adjudication":
      return "採点結果の再確認";
    default:
      return "その他のAI処理";
  }
}

function HealthView({
  query,
  connections,
  backups,
}: {
  query: ReturnType<typeof useApiQuery<AdminHealth>>;
  connections: ReturnType<typeof useApiQuery<PagedResponse<AiConnection>>>;
  backups: ReturnType<typeof useApiQuery<BackupListResponse>>;
}) {
  const [backupWorking, setBackupWorking] = useState<string>();
  const [backupMessage, setBackupMessage] = useState<string>();
  const [backupError, setBackupError] = useState<string>();
  const [maintenanceWorking, setMaintenanceWorking] = useState(false);
  const [maintenanceError, setMaintenanceError] = useState<string>();

  async function setMaintenanceMode(enabled: boolean) {
    const confirmed = window.confirm(
      enabled
        ? "メンテナンスモードに入ると、更新が完了するまで新しいアップロードや変更操作が停止します。続行しますか？"
        : "更新と動作確認は完了しましたか？メンテナンスモードを終了しますか？",
    );
    if (!confirmed) return;

    setMaintenanceWorking(true);
    setMaintenanceError(undefined);
    try {
      await api.post(
        enabled ? "/admin/maintenance:enter" : "/admin/maintenance:exit",
        {},
        { idempotencyKey: newIdempotencyKey() },
      );
      query.reload();
    } catch (reason) {
      setMaintenanceError(
        reason instanceof Error
          ? reason.message
          : "メンテナンスモードを変更できませんでした。",
      );
    } finally {
      setMaintenanceWorking(false);
    }
  }

  async function createBackup() {
    setBackupWorking("create");
    setBackupMessage(undefined);
    setBackupError(undefined);
    try {
      await api.post(
        "/admin/backups",
        {},
        { idempotencyKey: newIdempotencyKey() },
      );
      setBackupMessage("手動バックアップを受け付けました。");
      backups.reload();
    } catch (reason) {
      setBackupError(
        reason instanceof Error
          ? reason.message
          : "バックアップを開始できませんでした。",
      );
    } finally {
      setBackupWorking(undefined);
    }
  }

  async function verifyBackup(backupId: string) {
    setBackupWorking("verify");
    setBackupMessage(undefined);
    setBackupError(undefined);
    try {
      await api.post(
        `/admin/backups/${encodeURIComponent(backupId)}:verify`,
        {},
        { idempotencyKey: newIdempotencyKey() },
      );
      setBackupMessage("バックアップの完全検証を受け付けました。");
      backups.reload();
    } catch (reason) {
      setBackupError(
        reason instanceof Error
          ? reason.message
          : "バックアップを検証できませんでした。",
      );
    } finally {
      setBackupWorking(undefined);
    }
  }

  async function validateRestorePlan(backupId: string) {
    setBackupWorking("restore-plan");
    setBackupMessage(undefined);
    setBackupError(undefined);
    try {
      const plan = await api.get<BackupRestorePlan>(
        `/admin/backups/${encodeURIComponent(backupId)}/restore-plan`,
      );
      setBackupMessage(
        plan.requiresMigration
          ? `復元可能です。オフライン復元後にDB移行が必要です（必要作業 ${plan.requiredActions.length}件）。`
          : `復元可能です（必要作業 ${plan.requiredActions.length}件）。実行はホスト停止後に OokiGrader.Tool を使用します。`,
      );
    } catch (reason) {
      setBackupError(
        reason instanceof Error
          ? reason.message
          : "復元計画を検証できませんでした。",
      );
    } finally {
      setBackupWorking(undefined);
    }
  }

  if (query.status === "loading") {
    return <LoadingState label="システム状態を確認しています" />;
  }
  if (query.status === "error" || !query.data) {
    return <ErrorState error={query.error} onRetry={query.reload} />;
  }
  const health = query.data;
  const actionableComponents = health.components.filter((component) =>
    ["degraded", "unavailable"].includes(component.state),
  );
  const healthyComponents = health.components.filter(
    (component) => component.state === "healthy",
  );
  const displayState = actionableComponents.some(
    (component) => component.state === "unavailable",
  )
    ? "unavailable"
    : actionableComponents.length
      ? "degraded"
      : "healthy";
  const lastBackup = backups.data?.items[0];
  const backupConfiguration = backups.data?.configuration;
  const lastBackupVerified =
    lastBackup?.integrityResult === "ok"
    && Boolean(lastBackup.verifiedAt);
  return (
    <div className="stack">
      <Card
        className={`health-hero health-hero--${displayState}`}
      >
        <span className="health-hero__icon">
          <Icon
            name={displayState === "healthy" ? "check" : "alert"}
            size={30}
          />
        </span>
        <div>
          <span>ホスト全体の状態</span>
          <h2>
            {displayState === "healthy"
              ? "正常に動作しています"
              : "確認が必要な項目があります"}
          </h2>
          <p>
            最終確認:{" "}
            {formatDateTime(
              health.components
                .map((component) => component.checkedAt)
                .filter(Boolean)
                .sort()
                .at(-1),
            )}
          </p>
        </div>
        <StatusBadge status={displayState} />
      </Card>

      <Card>
        <div className="card__header">
          <div>
            <h2>メンテナンスモード</h2>
            <p>
              {health.maintenanceMode
                ? "有効です。新しいアップロードや変更操作は停止しています。"
                : "ホストの更新・復元前に有効にし、操作中の先生がいないことを確認します。"}
            </p>
          </div>
          <Button
            variant={health.maintenanceMode ? "secondary" : "danger"}
            onClick={() => void setMaintenanceMode(!health.maintenanceMode)}
            disabled={maintenanceWorking}
          >
            {maintenanceWorking
              ? "変更中…"
              : health.maintenanceMode
                ? "メンテナンスを終了"
                : "メンテナンスに入る"}
          </Button>
        </div>
        {maintenanceError ? (
          <InlineAlert tone="danger">
            <p>{maintenanceError}</p>
          </InlineAlert>
        ) : null}
        {health.maintenanceMode ? (
          <InlineAlert tone="warning">
            <p>
              更新が完了し、ホストの動作を確認するまでこの状態を維持してください。
            </p>
          </InlineAlert>
        ) : null}
      </Card>

      {actionableComponents.length ? (
        <section aria-labelledby="components-title">
          <div className="section-heading">
            <div>
              <h2 id="components-title">対応が必要な項目</h2>
              <p>設定または接続を確認してください。</p>
            </div>
          </div>
          <div className="health-component-grid">
            {actionableComponents.map((component) => (
              <HealthComponentCard component={component} key={component.name} />
            ))}
          </div>
        </section>
      ) : null}

      {healthyComponents.length ? (
        <details className="health-components-details">
          <summary>正常な機能の詳細（{healthyComponents.length}項目）</summary>
          <div className="health-component-grid">
            {healthyComponents.map((component) => (
              <HealthComponentCard component={component} key={component.name} />
            ))}
          </div>
        </details>
      ) : null}

      <div className="admin-two-column">
        <Card>
          <div className="card__header">
            <div>
              <h2>AI接続</h2>
              <p>秘密鍵は表示せず、接続確認の結果だけを示します。</p>
            </div>
          </div>
          {connections.status === "loading" ? (
            <LoadingState compact />
          ) : connections.status === "error" ? (
            <ErrorState
              error={connections.error}
              onRetry={connections.reload}
              compact
            />
          ) : connections.data?.items.some(connection => connection.provider === "openRouter") ? (
            <div className="connection-list">
              {connections.data.items.filter(connection => connection.provider === "openRouter").map((connection) => (
                <div key={connection.id}>
                  <span className="connection-list__logo">
                    OR
                  </span>
                  <div>
                    <strong>
                      OpenRouter
                    </strong>
                    <small>
                      最終接続確認{" "}
                      {formatDateTime(
                        connection.lastCapabilityProbe?.checkedAt,
                      )}
                    </small>
                  </div>
                  <StatusBadge
                    status={
                      connection.lastCapabilityProbe?.state || "unknown"
                    }
                  />
                </div>
              ))}
            </div>
          ) : (
            <EmptyState
              icon="connection"
              title="AI接続が未設定です"
              description="接続を追加するまで、AI処理は安全に待機します。"
            />
          )}
        </Card>
        <Card>
          <div className="card__header">
            <div>
              <h2>バックアップ</h2>
              <p>最終バックアップ、完全検証、オフライン復元の準備状態です。</p>
            </div>
            {backupConfiguration?.enabled &&
            backupConfiguration.configured &&
            backupConfiguration.encryptionConfirmed &&
            backupConfiguration.destinationAccessible ? (
              <Button
                variant="secondary"
                leadingIcon="plus"
                onClick={() => void createBackup()}
                disabled={Boolean(backupWorking)}
              >
                手動バックアップ
              </Button>
            ) : null}
          </div>
          {backupMessage ? (
            <InlineAlert tone="success">
              <p>{backupMessage}</p>
            </InlineAlert>
          ) : null}
          {backupError ? (
            <InlineAlert tone="danger">
              <p>{backupError}</p>
            </InlineAlert>
          ) : null}
          {backups.status === "loading" ? (
            <LoadingState compact />
          ) : backups.status === "error" ? (
            <ErrorState
              error={backups.error}
              onRetry={backups.reload}
              compact
            />
          ) : lastBackup ? (
            <div className="backup-summary">
              <span
                className={
                  lastBackupVerified
                    ? "backup-summary__icon is-ok"
                    : "backup-summary__icon"
                }
              >
                <Icon name={lastBackupVerified ? "check" : "alert"} />
              </span>
              <div>
                <span>最終バックアップ</span>
                <strong>{formatDateTime(lastBackup.completedAt)}</strong>
                <small>
                  {lastBackupVerified
                    ? `完全検証済み ${formatDateTime(lastBackup.verifiedAt)}`
                    : "完全検証を確認してください"}
                  {backupConfiguration?.destinationAccessible === false
                    ? "・保存先に接続できません"
                    : ""}
                </small>
              </div>
              <StatusBadge status={lastBackup.state} />
            </div>
          ) : (
            <EmptyState
              icon="database"
              title="バックアップは未設定です"
              description="本番運用を始める前に、管理者が保存先を設定してください。"
            />
          )}
          {lastBackup ? (
            <div className="button-row">
              <Button
                size="small"
                variant="secondary"
                onClick={() => void verifyBackup(lastBackup.id)}
                disabled={
                  Boolean(backupWorking)
                  || !backupConfiguration?.destinationAccessible
                  || !["verified", "failed"].includes(lastBackup.state)
                }
              >
                完全検証
              </Button>
              <Button
                size="small"
                variant="quiet"
                onClick={() => void validateRestorePlan(lastBackup.id)}
                disabled={Boolean(backupWorking) || !lastBackupVerified}
              >
                復元計画を確認
              </Button>
            </div>
          ) : null}
          {backupConfiguration?.configured ? (
            <dl className="definition-grid definition-grid--compact">
              <div>
                <dt>保存先</dt>
                <dd>
                  {backupConfiguration.destinationAccessible
                    ? "接続済み"
                    : "未設定"}
                </dd>
              </div>
              <div>
                <dt>次回予定</dt>
                <dd>
                  {formatDateTime(backupConfiguration.nextScheduledAt)}
                </dd>
              </div>
            </dl>
          ) : null}
        </Card>
      </div>
    </div>
  );
}

function HealthComponentCard({ component }: { component: HealthComponent }) {
  return (
    <Card className="health-component">
      <span
        className={`health-component__icon health-component__icon--${component.state}`}
      >
        <Icon name={healthIcon(component.name)} />
      </span>
      <div>
        <span>{componentGroup(component.name)}</span>
        <h3>{component.displayName || "その他の機能"}</h3>
        <p>{component.detail || "問題は報告されていません。"}</p>
        <small>{formatDateTime(component.checkedAt)}</small>
      </div>
      <StatusBadge status={component.state} />
    </Card>
  );
}

function StorageView({ query }: { query: ReturnType<typeof useApiQuery<AdminStorage>> }) {
  const [selection, setSelection] = useState<{ months: number; revision: number }>();
  const [cleanupOpen, setCleanupOpen] = useState(false);
  const [working, setWorking] = useState<"save" | "cleanup">();
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  if (query.status === "loading") return <LoadingState label="保存容量を集計しています" />;
  if (query.status === "error" || !query.data) return <ErrorState error={query.error} onRetry={query.reload} />;
  const storage = query.data;
  const saved = storage.scanRetentionCalendarMonths;
  const months = selection?.revision === storage.siteSettingsRevision ? selection.months : undefined;
  const choices = Array.from(new Set([1, 3, 6, 12, saved])).sort((a, b) => a - b);
  const categories = [
    ["取り込んだ答案", storage.originalsBytes, "teal"],
    ["採点用の画像", storage.derivativesBytes, "blue"],
    ["テストひな形の原本", storage.templatesBytes, "purple"],
    ["採点結果のPDF", storage.reportsBytes, "green"],
    ["生徒・成績などのデータベース", storage.databaseBytes, "blue"],
    ["アップロード中のファイル", storage.temporaryBytes, "amber"],
    ["隔離中のファイル", storage.quarantineBytes, "red"],
    ["動作ログ", storage.logsBytes, "gray"],
  ] as const;

  async function save() {
    if (working || months == null || months === saved) return;
    setWorking("save"); setError(""); setMessage("");
    try {
      await api.patch("/admin/settings/site", { scanRetentionCalendarMonths: months, revision: storage.siteSettingsRevision });
      setMessage(`答案画像の保存期間を${months}か月に変更しました。`);
      query.reload();
    } catch (reason) {
      if (reason instanceof ApiError && reason.status === 412) {
        setSelection(undefined);
        setError("他の先生が設定を変更しました。最新の内容を確認して、もう一度選んでください。");
        query.reload();
      } else {
        setError(reason instanceof Error ? reason.message : "保存期間を変更できませんでした。");
      }
    } finally {
      setWorking(undefined);
    }
  }
  async function cleanup() {
    if (working) return;
    setWorking("cleanup"); setError(""); setMessage("");
    try {
      await api.post("/admin/retention:run", {}, { idempotencyKey: newIdempotencyKey() });
      setMessage("答案画像の整理を受け付けました。");
      setCleanupOpen(false);
      query.reload();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "答案画像を整理できませんでした。");
    } finally {
      setWorking(undefined);
    }
  }
  return (
    <div className="stack">
      {message && <InlineAlert tone="success">{message}</InlineAlert>}
      {error && !cleanupOpen && <InlineAlert tone="danger">{error}</InlineAlert>}
      <div className="storage-overview-grid">
        <Card className="storage-gauge-card">
          <div className="card__header"><div>
            <h2>答案画像の保存期間</h2>
            <p>取り込んだ日から保存期間を過ぎた答案画像を、毎日自動で削除します。採点結果は残ります。</p>
          </div></div>
          <form className="retention-settings-form" onSubmit={event => { event.preventDefault(); void save(); }}>
            <Field label="保存期間" htmlFor="scan-retention-months">
              <select id="scan-retention-months" value={months ?? saved} disabled={Boolean(working)}
                onChange={event => { setSelection({ months: Number(event.target.value), revision: storage.siteSettingsRevision }); setMessage(""); setError(""); }}>
                {choices.map(value => <option key={value} value={value}>{value}か月</option>)}
              </select>
            </Field>
            <Button type="submit" disabled={Boolean(working) || months == null || months === saved}>
              {working === "save" ? "保存中…" : "保存"}
            </Button>
          </form>
          {months != null && months < saved && <p className="storage-policy-note">すでに取り込んだ答案にも、この保存期間が適用されます。</p>}
          <Button variant="secondary" disabled={Boolean(working)} onClick={() => { setError(""); setCleanupOpen(true); }}>
            今すぐ整理
          </Button>
        </Card>
        <Card>
          <div className="card__header"><h2>保存容量</h2></div>
          <Meter label="答案画像の使用量" value={storage.managedBytes} max={storage.quotaBytes}
            displayValue={`${formatBytes(storage.managedBytes)} / ${formatBytes(storage.quotaBytes)}`}
            tone={storage.warningBytes != null && storage.managedBytes >= storage.warningBytes ? "warning" : "default"} />
          <dl className="definition-grid definition-grid--compact">
            <div><dt>ホストPCの空き容量</dt><dd>{formatBytes(storage.physicalFreeBytes)}
              {storage.physicalTotalBytes ? ` / ${formatBytes(storage.physicalTotalBytes)}` : ""}</dd></div>
            <div><dt>最も古い答案画像</dt><dd>{formatDateTime(storage.oldestRetainedAt)}</dd></div>
            <div><dt>次回の自動整理</dt><dd>{formatDateTime(storage.nextCleanupAt)}</dd></div>
            <div><dt>前回の削除件数</dt><dd>{storage.lastDeletionCount != null ? `${storage.lastDeletionCount}ファイル` : "—"}</dd></div>
          </dl>
          <p className="storage-policy-note">答案画像の使用量が上限に近づくと、保存期間内の画像も整理されます。</p>
        </Card>
      </div>
      <Card>
        <div className="card__header"><h2>使用量の内訳</h2></div>
        <div className="storage-breakdown">{categories.map(([label, bytes, color]) =>
          <div key={label}>
            <span aria-hidden="true" className={`storage-breakdown__swatch storage-breakdown__swatch--${color}`} />
            <span>{label}</span><strong>{formatBytes(bytes)}</strong>
          </div>)}
        </div>
      </Card>
      <Modal open={cleanupOpen} size="small" title="答案画像を今すぐ整理しますか？"
        onClose={() => { if (!working) { setCleanupOpen(false); setError(""); } }}
        footer={<>
          <Button variant="secondary" disabled={Boolean(working)} onClick={() => { setCleanupOpen(false); setError(""); }}>キャンセル</Button>
          <Button variant="danger" disabled={Boolean(working)} onClick={() => void cleanup()}>
            {working === "cleanup" ? "受け付けています…" : "整理を開始"}
          </Button>
        </>}>
        <p>保存期間（{saved}か月）を過ぎた答案画像を削除します。容量が不足しているときは、期間内の古い画像も対象になります。</p>
        <p>削除した画像は元に戻せません。採点結果は残ります。</p>
        {error && <InlineAlert tone="danger">{error}</InlineAlert>}
      </Modal>
    </div>
  );
}

const aiInferenceJobs = new Set([
  "gemini_initial_grade",
  "gemini_name_transcription",
  "gemini_template_extract",
  "gemini_template_generation_unit",
  "gemini_batch_submit",
]);

const jobNames: Record<string, string> = {
  gemini_template_generation_unit: "ひな形作成",
  gemini_template_extract: "設問と解答欄の読み取り",
  gemini_initial_grade: "答案の採点",
  gemini_initial_grade_apply: "採点結果の反映",
  gemini_name_transcription: "答案の氏名の読み取り",
  gemini_answer_adjudication: "採点結果の再確認",
  gemini_batch_prepare: "まとめ採点の準備",
  gemini_batch_submit: "まとめ採点の依頼",
  gemini_batch_poll: "まとめ採点の進み具合の確認",
  gemini_batch_reconcile: "まとめ採点の結果の照合",
  gemini_batch_cleanup: "まとめ採点の一時ファイルの整理",
  provider_free_grade: "手動採点の準備",
  "submission.preprocess": "答案画像の処理",
  "ordered_scan.assemble": "答案ページの組み合わせ",
  "result_pdf.render": "採点結果PDFの作成",
  "bulk_transcript_export.render": "生徒別結果PDFの一括出力",
  "retention.reconcile": "答案画像の整理",
  "backup.create": "バックアップの作成",
  "backup.verify": "バックアップの確認",
};

const jobStatesNeedingAttention = new Set([
  "failed", "blocked", "retry_waiting", "retrying", "reconcile_required", "reconcileRequired", "budget_blocked", "budgetBlocked",
]);
const retryableJobStates = new Set(["failed", "blocked", "cancelled"]);
const cancellableJobStates = new Set(["queued", "retry_waiting", "blocked"]);

function JobsView({
  query,
}: {
  query: ReturnType<typeof useApiQuery<PagedResponse<DurableJob>>>;
}) {
  const [filter, setFilter] = useState("actionable");
  const [workingId, setWorkingId] = useState<string>();
  const [message, setMessage] = useState<string>();
  const [error, setError] = useState<string>();
  const jobs =
    filter === "all"
      ? query.data?.items
      : query.data?.items.filter((job) => jobStatesNeedingAttention.has(job.state));

  async function action(job: DurableJob, name: "retry" | "cancel") {
    setWorkingId(job.id);
    setError(undefined);
    try {
      await api.post(
        `/admin/jobs/${encodeURIComponent(job.id)}:${name}`,
        {},
        { idempotencyKey: newIdempotencyKey() },
      );
      setMessage(
        name === "retry"
          ? "再試行を受け付けました。"
          : "処理を中止しました。",
      );
      query.reload();
    } catch (reason) {
      setError(
        reason instanceof Error ? reason.message : "操作を完了できませんでした。",
      );
    } finally {
      setWorkingId(undefined);
    }
  }

  return (
    <Card>
      <div className="card__header">
        <h2>処理履歴</h2>
        <select
          aria-label="表示する処理"
          className="job-state-filter"
          value={filter}
          onChange={(event) => setFilter(event.target.value)}
        >
          <option value="actionable">対応が必要</option>
          <option value="all">すべて</option>
        </select>
      </div>
      {message ? (
        <InlineAlert tone="success">
          <p>{message}</p>
        </InlineAlert>
      ) : null}
      {error ? (
        <InlineAlert tone="danger">
          <p>{error}</p>
        </InlineAlert>
      ) : null}
      {query.status === "loading" ? (
        <LoadingState label="処理状況を読み込んでいます" />
      ) : query.status === "error" ? (
        <ErrorState error={query.error} onRetry={query.reload} />
      ) : jobs?.length ? (
        <div className="table-scroll">
          <table>
            <thead>
              <tr>
                <th>処理</th>
                <th>状態</th>
                <th>試行回数</th>
                <th>次回の実行予定</th>
                <th>エラー</th>
                <th>操作</th>
              </tr>
            </thead>
            <tbody>
              {jobs.map((job) => (
                <tr key={job.id}>
                  <td>
                    <strong>{Object.hasOwn(jobNames, job.jobType) ? jobNames[job.jobType] : "その他の処理"}</strong>
                    {job.createdAt && <small>{formatDateTime(job.createdAt)}</small>}
                  </td>
                  <td>
                    <StatusBadge status={job.state === "blocked" ? "needsReview" : job.state} />
                  </td>
                  <td>{job.attempt}</td>
                  <td>{job.state === "queued" || job.state === "retry_waiting" ? formatDateTime(job.nextAttemptAt) : "—"}</td>
                  <td className="job-error">
                    {job.sanitizedError ? (
                      <>
                        {aiFailureMessage(job.sanitizedError) ||
                          (/[ぁ-んァ-ヿ一-龯]/.test(job.sanitizedError) ? job.sanitizedError : "処理を完了できませんでした。")}
                        <details><summary>詳細</summary><small className="mono">{job.sanitizedError}<br />処理ID　{job.id}</small></details>
                      </>
                    ) : "—"}
                  </td>
                  <td>
                    <div className="row-actions">
                      {retryableJobStates.has(job.state) && job.jobType !== "gemini_answer_adjudication" && (
                        <Button
                          size="small"
                          variant="secondary"
                          leadingIcon={aiInferenceJobs.has(job.jobType) ? "spark" : "retry"}
                          disabled={workingId === job.id}
                          onClick={() => void action(job, "retry")}
                        >
                          再試行
                        </Button>
                      )}
                      {cancellableJobStates.has(job.state) ? (
                        <Button
                          size="small"
                          variant="quiet"
                          disabled={workingId === job.id}
                          onClick={() => void action(job, "cancel")}
                        >
                          中止
                        </Button>
                      ) : null}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <EmptyState
          icon="check"
          title={filter === "all" ? "処理履歴はありません" : "対応が必要な処理はありません"}
          description={filter === "all" ? "ひな形の作成や答案の採点を始めると、ここに表示されます。" : "完了した処理は「すべて」で確認できます。"}
        />
      )}
    </Card>
  );
}

function healthIcon(name: string): "server" | "database" | "storage" | "connection" {
  const lower = name.toLowerCase();
  if (lower.includes("database")) return "database";
  if (lower.includes("file") || lower.includes("disk")) return "storage";
  if (
    lower.includes("internet") ||
    lower.includes("provider") ||
    lower.includes("gemini") ||
    lower.includes("openrouter")
  ) {
    return "connection";
  }
  return "server";
}

function componentGroup(name: string) {
  const lower = name.toLowerCase();
  return lower.includes("provider") ||
    lower.includes("internet") ||
    lower.includes("gemini") ||
    lower.includes("openrouter")
    ? "外部接続"
    : "学校内ホスト";
}
