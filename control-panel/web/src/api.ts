export type SprintSummary = { id: string; number: number; status: string; kind: string };
export type Runtime = { status: string; supervisorAlive: boolean; version: string | null; urls: string[]; links: { kind: string; name: string | null; url: string }[]; error: string | null };
export type Project = {
  name: string; displayName?: string; status: string; updatedAt: string; sprintCount: number; activeSprintId: string | null;
  latestSprint: SprintSummary | null; version: string | null; openBugs: number;
  taskCount: number; bugCount: number; usage: UsageTotals; usagePartial: boolean;
  canLaunch: boolean; lock: 'free' | 'held' | 'unknown'; runtime: Runtime;
};
export type FailedCheck = { at: string; command: string; exitCode: number; output: string | null };
export type Blocker = { id: string; title: string; failureKind: string | null; attempts: number; error: string | null; bugIds: string[]; failedChecks: FailedCheck[]; grantedTestPaths: string[] };
export type Bug = { id: string; title: string; description: string | null };
export type CleanupPreview = { previewId: string; removableAttempts: number; retainedAttempts: number; estimatedBytes: number };
export type CleanupResult = { deletedAttempts: number; failedAttempts: number };
export type ScopePreview = { requestId: string; sprintId: string; taskId: string; attempt: number; bugId: string; path: string; reason: string; denial: string };
export type AttemptHistory = { partial: boolean; items: {
  id: string; at: string; kind: 'task.failed' | 'task.scope.denied' | 'task.scope.operator_authorized'; taskId: string; attempt: number | null; message: string | null; paths: string[];
}[] };
export type Sprint = SprintSummary & {
  goal: string; summary: string | null; startedAt: string; finishedAt: string | null; version: string | null;
  bugIds: string[]; remainingBugIds: string[]; demoSteps: string[];
  deploymentError: string | null;
  failedChecks: FailedCheck[];
  tasks: { id: string; title: string | null; status: string | null; error: string | null; failedChecks: FailedCheck[] }[];
};
export type FeedbackKind = 'task' | 'bug';
export type BoardColumn = 'todo' | 'inProgress' | 'readyToTest' | 'testing' | 'closed';
export type CodeQuality = { path: string; at: string; findings: number; compilerErrors: number; highlights: string[];
  cSharpStatus?: string | null; snykStatus?: string | null };
export type TestCaseCounts = { passed: number; failed: number; notRun: number };
export type TestRequirement = { id: string; taskId: string; title: string; description: string };
export type TestScenario = {
  id: string; title: string; description: string | null; requirementId: string | null;
  file: string | null; project: string | null; status: 'passed' | 'failed' | 'flaky' | 'skipped';
  at: string; durationMs: number | null;
  attempts: { status: 'passed' | 'failed' | 'skipped'; at: string; durationMs: number | null }[];
};
export type TestMeasurements = {
  checks: number; failedChecks: number; checksWithCases: number; cases: TestCaseCounts | null;
  details: { command: string; workingDirectory: string; exitCode: number; at: string; cases: TestCaseCounts | null }[];
};
export type TestRun = TestMeasurements & {
  id: string; scope: 'final' | 'tasks' | 'qa' | 'deployment'; complete: boolean;
  sprintId: string | null; taskId: string | null; historical: boolean; at: string;
  unitIntegration: TestMeasurements | null;
  scenarios: TestScenario[];
};
export type TestReport = TestRun & { runs: TestRun[]; requirements: TestRequirement[]; historyPartial: boolean };
export type SnykSeverityCounts = { critical: number; high: number; medium: number; low: number; unspecified?: number };
export type QualityOverview = {
  projects: number; classes: number; methods: number; classDependencies: number; projectReferences: number;
  compilerWarnings: number | null;
  metrics: { id: string; maximum: number | null; findings: number }[];
  hotspots: { file: string; line: number; name: string; complexity: number }[];
  checks: number; failedChecks: number; checksWithCases: number; verificationScope: string;
  testDetails: { scope: string; command: string; workingDirectory: string; exitCode: number; at: string;
    cases: TestCaseCounts | null }[];
  snykCode?: { status: string; detail: string; findingCount: number; findings?: { id: string; severity: string; message: string; file?: string | null; line?: number | null }[] | null } | null;
  snykDetail: string | null; snykFindings: number | null;
  snykSeverityTotals: SnykSeverityCounts | null;
  snykProjects: { name: string; manifest: string | null; severity: SnykSeverityCounts }[];
  snykExamples: { id: string; title: string; severity: string; package: string }[];
  gateErrors: string[]; agentSummary: string | null;
};
export type SnykSettings = { enabled: boolean; mode: 'disabled' | 'report' | 'required';
  credential: { saved: boolean; savedReadable: boolean; source: 'factory' | 'environment' | 'cli' | 'unreadable' } };
export type UsageTotals = {
  records: number; totalTokens: number | null; inputTokens: number | null; outputTokens: number | null;
  cacheReadTokens: number | null; cacheWriteTokens: number | null; costUsd: number | null;
  tokenRecords: number; costRecords: number; providerCosts: number;
};
export type UsageReport = { total: UsageTotals; other: UsageTotals; partial: boolean };
export type TicketComment = { id: string; at: string | null; author: string; kind: string; body: string; attempt: number | null };
export type BoardCard = { id: string; number: string; kind: FeedbackKind; title: string; description: string | null;
  column: BoardColumn; author: string; sprintId: string | null; completed: boolean; note: string | null; error: string | null;
  acceptanceCriteria: string[]; dependencies: string[]; relatedIds: string[]; submissionIds: string[];
  codeQuality?: CodeQuality | null; usage: UsageTotals | null;
  startTask?: string | null; endTask?: string | null; sessionStart?: string | null; sessionEnd?: string | null;
  comments?: TicketComment[] | null; needsReply?: boolean };
export type BoardCounts = { open: number; total: number; completed: number };
export type ProjectBoard = { cards: BoardCard[]; tasks: BoardCounts; bugs: BoardCounts };
export type Submission = { id: string; kind: FeedbackKind; title: string; description: string; createdAt: string; hasScreenshot: boolean;
  outcome: 'accepted' | 'alreadyDone' | 'notRelevant' | 'needsClarification' | null; reason: string | null; taskIds: string[]; done: boolean; awaitingReply?: boolean };
export type RequirementArea = { key: string; analysis: string | null; goal: string | null };
export type ProjectDetail = { project: Project; goal: string; error: string | null; blockers: Blocker[]; bugs: Bug[]; sprints: Sprint[];
  requirements?: RequirementArea[];
  board: ProjectBoard; submissions: Submission[]; feedbackError: string | null; codeQuality?: CodeQuality | null; qualityOverview?: QualityOverview | null;
  publicAppOrigin?: string | null;
  stagePlanError?: string | null;
  stageRuntime?: { status: string; alive: boolean; version: string | null; error: string | null } | null;
  stagePlan?: { name: string; executable: string; workingDirectory: string; healthUrl: string; proxyHealthUrl?: string | null }[] | null;
  testReport: TestReport | null; usage: UsageReport };
export type Invocation = { id: string; project: string; taskId: string | null; sprintId: string | null; startedAt: string | null; lastAt: string };
export type Agent = { id: string; name: string; description: string; hasDefinition: boolean; invocations: Invocation[];
  profile: { provider: string | null; model: string | null; reasoning: string; roleOverride: boolean };
  lastRun: { provider: string; model: string; reasoning: string | null; at: string } | null;
};
export type AgentProfile = { provider: string | null; model: string | null; thinking: string | null };
export type AgentModelConfiguration = { revision: string; defaults: AgentProfile; reasoningLevels: string[]; selfFixGitHubSync: boolean;
  roles: { id: string; name: string; overrides: AgentProfile }[] };
export type Action = 'create' | 'start' | 'retry' | 'launch' | 'stop' | 'stage-launch' | 'stage-stop' | 'quality';
export type Job = { id: string; project: string; action: Action | 'createAndStart'; step: Action; status: string; startedAt: string; finishedAt: string | null; exitCode: number | null };
export type SelfFixStatus = {
  phase: string; mode: string; updatedAt: string; checkedAt: string | null; nextCheckAt: string | null;
  outcome: string | null; project: string | null; sprint: string | null; task: string | null; category: string | null;
};
export type SelfFixHistoryEntry = {
  at: string; project: string; sprint: string; task: string; attempts: number; outcome: string; summary: string; files: string[]; problem?: string | null;
  diagnosis?: string | null; plan?: string | null; owner?: 'factory' | 'project' | 'provider' | 'operator' | null;
};
export type Communication = { id: string; at: string; project: string; from: string; to: string; taskId: string | null };
export type Overview = {
  agentActivity?: import('./AgentWarnings').ActivitySnapshot;
  sampledAt: string; controlsEnabled: boolean; projects: Project[]; unavailable: string[];
  factoryUsage: UsageTotals; factoryUsagePartial: boolean;
  agents: Agent[]; communications?: Communication[]; jobs: Job[]; selfFix?: SelfFixStatus | null; selfFixHistoryCount?: number;
};

export type Account = { username: string; isAdmin: boolean; enabled: boolean };
export type Session = { account: Account | null };
export type AdminAccounts = { inviteAvailable: boolean; accounts: Account[] };
export const sessionEnded = 'factory-session-ended';

async function fetchResult(path: string, options: RequestInit = {}): Promise<Response> {
  const response = await fetch(`/api${path}`, { cache: 'no-store', ...options });
  if (!response.ok) {
    if (response.status === 401 && path !== '/auth/login' && !options.signal?.aborted)
      window.dispatchEvent(new Event(sessionEnded));
    const problem = await response.json().catch(() => null) as { title?: string } | null;
    throw new Error(problem?.title || `Błąd połączenia z panelem (HTTP ${response.status}).`);
  }
  return response;
}

export async function request<T>(path: string, options: RequestInit = {}): Promise<T> {
  return (await fetchResult(path, options)).json() as Promise<T>;
}

export async function downloadProjectCode(project: string, signal: AbortSignal): Promise<Blob> {
  const response = await fetchResult(`/projects/${encodeURIComponent(project)}/source.zip`, { signal });
  if (response.headers.get('content-type')?.split(';')[0].trim().toLowerCase() !== 'application/zip')
    throw new Error('Serwer nie zwrócił archiwum ZIP. Odśwież panel i spróbuj ponownie.');
  return response.blob();
}

export function postJson<T>(path: string, body: object = {}) {
  return request<T>(path, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Factory-Request': '1' }, body: JSON.stringify(body) });
}

export function renameProject(project: string, displayName: string) {
  return postJson<{ displayName: string }>(`/projects/${encodeURIComponent(project)}/display-name`, { displayName });
}

export function command(action: Action, name: string, goal: string, confirmExecution: boolean, startAfterCreate = false) {
  return postJson<Job>(action === 'create' ? '/projects' : `/projects/${encodeURIComponent(name)}/actions`,
    action === 'create' ? { name, goal, startAfterCreate, confirmExecution } : { action, confirmExecution });
}

export function updateSnykSettings(token: string | null) {
  return postJson<SnykSettings>('/settings/snyk', token === null ? { remove: true } : { token });
}

const cleanupPath = (project: string) => `/projects/${encodeURIComponent(project)}/workspaces/cleanup`;

export function previewWorkspaceCleanup(project: string, signal: AbortSignal) {
  return request<CleanupPreview>(cleanupPath(project), { signal });
}

export function cleanWorkspaces(project: string, previewId: string, confirmDelete: boolean) {
  return postJson<CleanupResult>(cleanupPath(project), { previewId, confirmDelete });
}

export function scopeReviewPath(project: string, task: string) {
  return `/projects/${encodeURIComponent(project)}/tasks/${encodeURIComponent(task)}/scope-review`;
}

export function approveScope(project: string, task: string, requestId: string, confirmScope: boolean) {
  return postJson<ScopePreview>(scopeReviewPath(project, task), { requestId, confirmScope });
}

export async function submitFeedback(project: string, kind: FeedbackKind, title: string, description: string,
  file: File | undefined, confirmImageSharing: boolean) {
  const screenshot = file ? { mimeType: file.type, data: await new Promise<string>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',', 2)[1] ?? '');
    reader.onerror = () => reject(new Error('Nie udało się odczytać zrzutu ekranu.'));
    reader.onabort = reader.onerror;
    reader.readAsDataURL(file);
  }) } : undefined;
  return postJson<{ id: string }>(`/projects/${encodeURIComponent(project)}/feedback`, { kind, title, description, screenshot, confirmImageSharing });
}

export function runtimeStatus(runtime: Runtime) {
  return !runtime.supervisorAlive && ['starting', 'running'].includes(runtime.status) ? 'unconfirmed' : runtime.status;
}
