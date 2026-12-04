import { useRef, useState, type ChangeEvent, type DragEvent } from "react";
import { TemplateSeriesFields, seriesRoundLabel } from "../components/TemplateSeriesFields";
import type { SeriesItem } from "../components/TemplateSeriesManager";
import { GRADE_LABELS, SUBJECTS, TEST_TYPES } from "../lib/templateSeriesOptions";
import { Icon } from "../components/Icon";
import { Button, Card, Field, InlineAlert, PageHeader } from "../components/ui";
import { ApiError, newIdempotencyKey, uploadFile } from "../lib/api";
import {
  answerStyleLabel,
  deterministicPlanMessage,
  pageRangeLabel,
  templateGenerationApi,
  testTypeLabel,
  warningMessage,
} from "../lib/templateGeneration";
import { Link, useNavigate } from "../router";
import type {
  TemplateSeriesMetadata,
  TemplateGenerationAnswerStyle,
  TemplateGenerationBatch,
  TemplateGenerationGradeLevel,
  TemplateGenerationSubject,
  TemplateGenerationTestType,
  UploadFinalizeResponse,
} from "../types";

type TestTypeSelection = TemplateGenerationTestType | "";
type SubjectSelection = TemplateGenerationSubject | "";
type AnswerStyleSelection = TemplateGenerationAnswerStyle | "";
type CreatePhase =
  | "idle"
  | "uploading"
  | "planning"
  | "ready"
  | "starting"
  | "cancelling";

interface UploadedPdf {
  file: File;
  uploadId: string;
  sourceRowVersion?: number;
}

interface PendingBatchCancellation {
  batch: TemplateGenerationBatch;
  idempotencyKey: string;
}

interface GenerationSettings {
  testType: TestTypeSelection;
  subject: SubjectSelection;
  gradeLabel: string;
  answerStyle: AnswerStyleSelection;
  correctnessOnly: boolean;
}

const initialSettings: GenerationSettings = {
  testType: "", subject: "", gradeLabel: "", answerStyle: "", correctnessOnly: false,
};

export function TemplateCreatePage() {
  const navigate = useNavigate();
  const [series, setSeries] = useState<TemplateSeriesMetadata>({});
  const [addingSeries, setAddingSeries] = useState(false);
  const [settings, setSettings] = useState(initialSettings);
  const manualSettings = useRef(initialSettings);
  const { testType, subject, gradeLabel, answerStyle, correctnessOnly } = settings;
  const [uploaded, setUploaded] = useState<UploadedPdf>();
  const [batch, setBatch] = useState<TemplateGenerationBatch>();
  const [phase, setPhase] = useState<CreatePhase>("idle");
  const [uploadProgress, setUploadProgress] = useState(0);
  const [dragging, setDragging] = useState(false);
  const [needsReplan, setNeedsReplan] = useState(false);
  const [pendingCancellation, setPendingCancellation] =
    useState<PendingBatchCancellation>();
  const [error, setError] = useState<string>();

  const settingsValid =
    !addingSeries &&
    Boolean(testType && subject) &&
    (testType !== "other" || Boolean(answerStyle));
  const busy =
    ["uploading", "planning", "starting", "cancelling"].includes(phase) ||
    Boolean(pendingCancellation);

  function invalidatePlan() {
    if (!uploaded) return;
    const invalidatedBatch = batch;
    setBatch(undefined);
    setNeedsReplan(true);
    setError(undefined);
    if (invalidatedBatch) {
      queueBatchCancellation(invalidatedBatch);
    } else {
      setPhase("idle");
    }
  }

  function queueBatchCancellation(invalidatedBatch: TemplateGenerationBatch) {
    const pending = {
      batch: invalidatedBatch,
      idempotencyKey: newIdempotencyKey(),
    };
    setPendingCancellation(pending);
    setPhase("cancelling");
    void cancelInvalidatedBatch(pending);
  }

  async function cancelInvalidatedBatch(
    pending = pendingCancellation,
  ) {
    if (!pending) return;
    setPhase("cancelling");
    setError(undefined);
    try {
      await templateGenerationApi.cancelBatch(
        pending.batch.batchId,
        pending.batch.rowVersion,
        pending.idempotencyKey,
      );
      setPendingCancellation((current) =>
        current?.batch.batchId === pending.batch.batchId ? undefined : current,
      );
      setPhase("idle");
    } catch (reason) {
      setPhase("idle");
      setError(
        `変更前の作成予定を取り消せませんでした。${createErrorMessage(reason)}`,
      );
    }
  }

  function changeSettings(changes: Partial<GenerationSettings>) {
    const next = { ...settings, ...changes };
    if (next.testType !== "other") next.answerStyle = "";
    if (!series.testSeriesName) manualSettings.current = next;
    setSettings(next);
    invalidatePlan();
  }

  function changeSeries(next: TemplateSeriesMetadata, preset?: SeriesItem) {
    setSeries(next);
    const manual = manualSettings.current;
    const format = preset?.defaultTestType ?? manual.testType;
    setSettings({
      testType: format,
      subject: preset?.defaultSubject ?? manual.subject,
      gradeLabel: preset?.defaultGradeLabel ?? manual.gradeLabel,
      correctnessOnly: preset?.defaultCorrectnessOnly ?? manual.correctnessOnly,
      answerStyle: format === "other" ? (preset?.defaultAnswerStyle ?? manual.answerStyle) : "",
    });
    invalidatePlan();
  }

  function chooseFile(event: ChangeEvent<HTMLInputElement>) {
    const file = event.target.files?.[0];
    event.target.value = "";
    if (file) void beginUpload(file);
  }

  function dropFile(event: DragEvent<HTMLLabelElement>) {
    event.preventDefault();
    setDragging(false);
    if (busy) return;
    const file = event.dataTransfer.files?.[0];
    if (file) void beginUpload(file);
  }

  async function beginUpload(file: File) {
    if (!settingsValid || busy) return;
    if (!isPdf(file)) {
      setError("PDFファイルを1件選択してください。");
      return;
    }

    setError(undefined);
    setBatch(undefined);
    setUploaded(undefined);
    setNeedsReplan(false);
    setUploadProgress(0);
    setPhase("uploading");

    try {
      const finalized = await uploadFile(file, {
        purpose: "templateSource",
        onProgress: (uploadedBytes, totalBytes) =>
          setUploadProgress(
            totalBytes ? Math.round((uploadedBytes / totalBytes) * 100) : 0,
          ),
      });
      const source = uploadedPdf(file, finalized);
      setUploaded(source);
      setUploadProgress(100);
      await planSource(source);
    } catch (reason) {
      setPhase("idle");
      setError(createErrorMessage(reason));
    }
  }

  async function planSource(source = uploaded) {
    if (!source || !settingsValid || !testType || !subject) return;
    setError(undefined);
    setPhase("planning");

    try {
      const planned = await templateGenerationApi.createBatch({
        sourceId: source.uploadId,
        testType,
        subject,
        answerStyle: testType === "other" ? answerStyle || null : null,
        ...(series.testSeriesName ? { testSeriesName: series.testSeriesName, requireExistingSeries: true } : {}),
        ...(gradeLabel && { grade: `grade${GRADE_LABELS.indexOf(gradeLabel) + 1}` as Exclude<TemplateGenerationGradeLevel, "unknown"> }),
        ...(correctnessOnly ? { correctnessOnly: true } : {}),
        ...(source.sourceRowVersion !== undefined
          ? { expectedSourceRowVersion: source.sourceRowVersion }
          : {}),
      });
      setBatch(planned);
      setNeedsReplan(false);
      setPhase("ready");
    } catch (reason) {
      setPhase("idle");
      setNeedsReplan(true);
      setError(createErrorMessage(reason));
    }
  }

  async function startGeneration() {
    if (!batch || phase === "starting") return;
    setError(undefined);
    setPhase("starting");
    try {
      await templateGenerationApi.startGeneration(
        batch.batchId,
        batch.rowVersion,
      );
      navigate(
        `/templates/generation/${encodeURIComponent(batch.batchId)}`,
      );
    } catch (reason) {
      setPhase("ready");
      setError(createErrorMessage(reason));
    }
  }

  function removeSource() {
    const invalidatedBatch = batch;
    setUploaded(undefined);
    setBatch(undefined);
    setNeedsReplan(false);
    setUploadProgress(0);
    setError(undefined);
    if (invalidatedBatch) {
      queueBatchCancellation(invalidatedBatch);
    } else {
      setPhase("idle");
    }
  }

  return (
    <div className="page template-generation-page">
      <PageHeader
        title="問題用紙からひな形を作成"
        backAction={
          <Link className="back-link" to="/templates">
            <Icon name="arrowLeft" size={17} />
            ひな形一覧へ
          </Link>
        }
      />

      {error ? (
        <InlineAlert
          tone="danger"
          title="作成を続けられません"
          action={
            pendingCancellation ? (
              <Button
                size="small"
                onClick={() => void cancelInvalidatedBatch()}
                disabled={phase === "cancelling"}
              >
                変更前の計画を取り消す
              </Button>
            ) : undefined
          }
        >
          <p>{error}</p>
        </InlineAlert>
      ) : null}

      <ol className="template-generation-steps" aria-label="作成手順">
        <li className="is-active">1. テスト設定</li>
        <li className={settingsValid ? "is-active" : ""}>2. PDF</li>
        <li className={batch ? "is-active" : ""}>3. 作成予定</li>
        <li>4. 生成</li>
      </ol>

      <Card className="wizard-card template-generation-card">
        <div className="wizard-card__heading">
          <span className="wizard-number">1</span>
          <div>
            <h2>テスト設定</h2>
          </div>
        </div>

        <TemplateSeriesFields value={series} batch disabled={busy} adding={addingSeries} onAddingChange={setAddingSeries}
          presetDefaults={{ testType: testType || null, subject: subject || null, gradeLabel: gradeLabel || null,
            answerStyle: answerStyle || null, correctnessOnly }}
          onChange={changeSeries} />

        <div className="template-settings-grid">
          <Field
            label="問題用紙の形式"
            htmlFor="template-test-type"
            required
          >
            <select
              id="template-test-type"
              aria-label="問題用紙の形式"
              value={testType}
              disabled={busy}
              onChange={(event) =>
                changeSettings({ testType: event.target.value as TestTypeSelection })
              }
            >
              <option value="">選択してください</option>
              {TEST_TYPES.map((option) => (
                <option value={option.value} key={option.value}>
                  {option.label}
                </option>
              ))}
            </select>
          </Field>

          <Field label="教科" htmlFor="template-subject" required>
            <select
              id="template-subject"
              aria-label="教科"
              value={subject}
              disabled={busy}
              onChange={(event) =>
                changeSettings({ subject: event.target.value as SubjectSelection })
              }
            >
              <option value="">選択してください</option>
              {SUBJECTS.map((value) => (
                <option value={value} key={value}>
                  {value}
                </option>
              ))}
            </select>
          </Field>

          <Field label="学年" htmlFor="template-grade">
            <select id="template-grade" value={gradeLabel} disabled={busy}
              onChange={event => changeSettings({ gradeLabel: event.target.value })}>
              <option value="">自動判定</option>
              {GRADE_LABELS.map(label => <option value={label} key={label}>{label}</option>)}
            </select>
          </Field>

          <Field label="配点" htmlFor="template-scoring">
            <select
              id="template-scoring"
              value={correctnessOnly ? "binary" : "points"}
              disabled={busy}
              onChange={(event) => changeSettings({ correctnessOnly: event.target.value === "binary" })}
            >
              <option value="points">あり（点数で採点）</option>
              <option value="binary">なし（正誤のみ）</option>
            </select>
          </Field>
          {testType === "other" ? (
            <Field
              label="解答形式"
              htmlFor="template-answer-style"
              required
            >
              <select
                id="template-answer-style"
                aria-label="解答形式"
                value={answerStyle}
                disabled={busy}
                onChange={(event) =>
                  changeSettings({ answerStyle: event.target.value as AnswerStyleSelection })
                }
              >
                <option value="">選択してください</option>
                <option value="normal">通常</option>
                <option value="fillBlank">穴埋め</option>
              </select>
            </Field>
          ) : null}
        </div>

        {testType ? (
          <div className="template-setting-note">
            <span>
              {TEST_TYPES.find((option) => option.value === testType)?.description}
            </span>
          </div>
        ) : null}
      </Card>

      {settingsValid ? (
        <Card className="wizard-card template-generation-card">
          <div className="wizard-card__heading">
            <span className="wizard-number">2</span>
            <div>
              <h2>PDFをアップロード</h2>
            </div>
          </div>

          {!uploaded ? (
            <label
              className={`file-drop-zone${dragging ? " is-dragging" : ""}`}
              onDragEnter={(event) => {
                event.preventDefault();
                if (!busy) setDragging(true);
              }}
              onDragOver={(event) => event.preventDefault()}
              onDragLeave={() => setDragging(false)}
              onDrop={dropFile}
            >
              <input
                type="file"
                accept=".pdf,application/pdf"
                onChange={chooseFile}
                disabled={busy}
              />
              <span className="file-drop-zone__icon">
                <Icon name={phase === "uploading" ? "clock" : "upload"} size={27} />
              </span>
              <strong>
                {phase === "uploading"
                  ? "PDFをアップロードしています"
                  : "PDFを選択、またはここにドロップ"}
              </strong>
              {phase === "uploading" ? (
                <div
                  className="upload-progress template-upload-progress"
                  role="progressbar"
                  aria-label="PDFのアップロード"
                  aria-valuemin={0}
                  aria-valuemax={100}
                  aria-valuenow={uploadProgress}
                >
                  <span style={{ width: `${uploadProgress}%` }} />
                </div>
              ) : null}
            </label>
          ) : (
            <div className="template-source-summary">
              <span className="file-icon">
                <Icon name="file" />
              </span>
              <div>
                <strong>{uploaded.file.name}</strong>
                <small>{(uploaded.file.size / 1_000_000).toFixed(1)} MB</small>
              </div>
              {batch ? (
                <span>
                  {batch.sourcePageCount}ページ
                  <Icon name="check" size={16} />
                </span>
              ) : (
                <span>
                  {phase === "planning"
                    ? "ページを確認中"
                    : phase === "cancelling"
                      ? "変更前の計画を取消中"
                      : "計画待ち"}
                </span>
              )}
              <Button
                type="button"
                size="small"
                variant="quiet"
                disabled={busy}
                onClick={removeSource}
              >
                PDFを変更
              </Button>
            </div>
          )}

          {phase === "planning" ? (
            <div className="template-generation-working" role="status">
              <span className="spinner" aria-hidden="true" />
              <div>
                <strong>PDFを確認し、分割計画を作成しています</strong>
              </div>
            </div>
          ) : null}

          {phase === "cancelling" ? (
            <div className="template-generation-working" role="status">
              <span className="spinner" aria-hidden="true" />
              <div>
                <strong>変更前の作成予定を取り消しています</strong>
              </div>
            </div>
          ) : null}

          {uploaded && needsReplan && phase !== "planning" ? (
            <InlineAlert
              tone="warning"
              action={
                <Button
                  type="button"
                  size="small"
                  onClick={() => void planSource()}
                  disabled={!settingsValid || busy || Boolean(pendingCancellation)}
                >
                  この設定で再計画
                </Button>
              }
            >
              設定に合わせて作成予定を更新してください。
            </InlineAlert>
          ) : null}
        </Card>
      ) : null}

      {batch ? (
        <Card className="wizard-card template-generation-card">
          <div className="wizard-card__heading">
            <span className="wizard-number">3</span>
            <div>
              <h2>作成予定を確認</h2>
            </div>
          </div>

          <InlineAlert tone="success" title="分割計画を確認しました">
            <p>
              {deterministicPlanMessage(
                batch.testType,
                batch.expectedUnitCount,
              )}
            </p>
          </InlineAlert>

          <dl className="template-plan-summary">
            <div>
              <dt>問題用紙の形式</dt>
              <dd>{testTypeLabel(batch.testType)}</dd>
            </div>
            <div>
              <dt>教科</dt>
              <dd>{batch.subject}</dd>
            </div>
            {batch.testSeriesName && <div><dt>テストタイプ</dt><dd>{batch.testSeriesName}</dd></div>}
            <div>
              <dt>配点</dt>
              <dd>{correctnessOnly ? "なし（正誤のみ）" : "あり"}</dd>
            </div>
            {batch.testType === "other" ? (
              <div>
                <dt>解答形式</dt>
                <dd>{answerStyleLabel(batch.answerStyle)}</dd>
              </div>
            ) : null}
            <div>
              <dt>元PDF</dt>
              <dd>{batch.sourcePageCount}ページ</dd>
            </div>
            <div>
              <dt>作成予定</dt>
              <dd>{batch.expectedUnitCount}件</dd>
            </div>
          </dl>

          <div className="template-plan-units" aria-label="固定されたページ範囲">
            {batch.units.map((unit) => (
              <div key={`${unit.sequence}-${unit.firstPage}`}>
                <span>{unit.sequence}</span>
                <strong>{pageRangeLabel(unit)}{batch.seriesRound != null &&
                  <small className="series-round-sequence">{seriesRoundLabel(batch.seriesTerm, batch.seriesRound + (unit.stepSetIndex ?? unit.sequence) - 1)}</small>}</strong>
                {unit.stepSetIndex ? (
                  <small>セット {unit.stepSetIndex}</small>
                ) : null}
                {unit.deterministicSuffix ? (
                  <em>{unit.deterministicSuffix}</em>
                ) : null}
              </div>
            ))}
          </div>

          <div className="template-generation-actions">
            <p>
              開始後、各ひな形の向きを確認しながら問題・正答・配点を生成します。
            </p>
            <Button
              type="button"
              size="large"
              leadingIcon="spark"
              disabled={phase === "starting"}
              onClick={() => void startGeneration()}
            >
              {phase === "starting" ? "生成を開始しています" : "ひな形の作成を開始"}
            </Button>
          </div>
        </Card>
      ) : null}
    </div>
  );
}

function uploadedPdf(
  file: File,
  response: UploadFinalizeResponse,
): UploadedPdf {
  return {
    file,
    uploadId: response.uploadId,
    sourceRowVersion: response.rowVersion ?? response.revision,
  };
}

function isPdf(file: File) {
  return file.type === "application/pdf" || /\.pdf$/iu.test(file.name);
}

function createErrorMessage(reason: unknown) {
  if (reason instanceof ApiError) {
    const code =
      reason.problem.code || reason.problem.errors?.find((item) => item.code)?.code;
    if (code) return warningMessage(code);
    return (
      reason.problem.errors?.[0]?.message ||
      reason.message ||
      "ひな形の作成を開始できませんでした。"
    );
  }
  return reason instanceof Error
    ? reason.message
    : "ひな形の作成を開始できませんでした。";
}
