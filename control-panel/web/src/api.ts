export type SprintSummary = { id: string; number: number; name?: string; status: string; kind: string };
export type Runtime = { status: string; supervisorAlive: boolean; version: string | null; urls: string[]; links: { kind: string; name: string | null; url: string }[]; error: string | null };
export type Project = {
  lastAgentActivityAt?: string | null;
  name: string; displayName?: string; status: string; updatedAt: string; sprintCount: number; activeSprintId: string | null;
  latestSprint: SprintSummary | null; version: string | null; openBugs: number;
  taskCount: number; bugCount: number; usage: UsageTotals; usagePartial: boolean;
  canLaunch: boolean; lock: 'free' | 'held' | 'unknown'; runtime: Runtime; awaitingDesign?: boolean;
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
export type ArchitectureMetrics = {
  nodes: number; edges: number; cyclicGroups: number; cyclicNodes: number; highFanOut: number; maxFanOut: number; maxFanIn: number;
};
export type ArchitectureLocation = { name: string; file: string; line: number; fanIn: number; fanOut: number };
export type ArchitectureAnalysis = {
  kind: 'csharp' | 'web'; status: 'complete' | 'partial' | 'notApplicable'; metrics: ArchitectureMetrics;
  unresolved: number; limitations: string[]; cycles: { size: number; members: ArchitectureLocation[] }[];
  outgoing: ArchitectureLocation[]; incoming: ArchitectureLocation[];
};
export type ArchitectureSnapshot = {
  at: string; fanOutThreshold: number; analyses: ArchitectureAnalysis[]; historyPartial: boolean;
  history: { at: string; kind: ArchitectureAnalysis['kind']; metrics: ArchitectureMetrics }[];
};
export type ModuleMetric = {
  name: string; path: string; size: number; ca: number; ce: number; instability: number | null;
  abstractness: number | null; distance: number | null; cohesion: number | null; publicApi: number | null;
  internalEdges: number; externalEdges: number; cycle: number | null;
};
export type ModuleAnalysis = {
  status: ArchitectureAnalysis['status']; modules: ModuleMetric[];
  links: { from: string; to: string; count: number; stableViolation: boolean; file: string; line: number }[];
  cyclicGroups: number; cyclicModules: number; stableViolations: number; density: number | null;
  propagationCost: number | null; depth: number | null; limitations: string[];
};
export type EvolutionAnalysis = {
  status: ArchitectureAnalysis['status']; tasks: number; churnTasks: number; added: number | null; deleted: number | null;
  changeImpact: number | null; reworkRate: number | null; defectDensity: number | null;
  files: { file: string; changes: number; complexity: number | null; hotspot: number | null }[];
  temporalCoupling: { first: string; second: string; sharedTasks: number; coupling: number }[];
  limitations: string[];
};
export type FitnessCheck = {
  id: string; title: string; kind: string; severity: 'warning' | 'error'; status: 'PASS' | 'FAIL' | 'WARNING' | 'NOT MEASURED';
  expectation: string; actual: string | null; evidence: string | null; advice: string | null;
};
export type FitnessPoint = {
  at: string; sprintId: string | null; score: number | null; violations: number | null; newViolations: number | null;
  passed: number; measured: number; total: number;
  cyclicGroups?: number | null; stableViolations?: number | null; churn?: number | null; reworkRate?: number | null;
  outcomes?: Record<string, FitnessCheck['status']> | null;
};
export type FitnessReport = {
  at: string; sprintId: string | null; source: 'architect' | 'baseline'; score: number | null;
  violations: number | null; newViolations: number | null; structure: ModuleAnalysis; evolution: EvolutionAnalysis;
  checks: FitnessCheck[]; history: FitnessPoint[]; limitations: string[];
  newDependencies?: number | null; removedDependencies?: number | null; driftExamples?: string[];
};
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
export type TaskSession = { taskId: string; startedAt: string; endedAt: string | null; durationMs: number };
export type ProjectTiming = {
  startedAt: string | null; endedAt: string | null; projectMs: number | null; taskMs: number | null; sessionMs: number | null;
  taskCount: number; totalTasks: number; sessionCount: number; attemptCount: number; runningCount: number; partial: boolean; sessions: TaskSession[];
};
export type UsageReport = { total: UsageTotals; other: UsageTotals; partial: boolean; timing?: ProjectTiming };
export type TicketComment = { id: string; at: string | null; author: string; kind: string; body: string; attempt: number | null };
export type TaskTiming = {
  activeMs: number | null; limitMs: number | null; transportMs: number | null; breakMs: number | null;
  partial: boolean; runningAt: string | null; waitingUntil: string | null; waitingForTransport: boolean;
};
export type BoardCard = { id: string; number: string; kind: FeedbackKind; title: string; description: string | null;
  column: BoardColumn; author: string; sprintId: string | null; completed: boolean; note: string | null; error: string | null;
  acceptanceCriteria: string[]; dependencies: string[]; relatedIds: string[]; submissionIds: string[];
  codeQuality?: CodeQuality | null; usage: UsageTotals | null;
  startTask?: string | null; endTask?: string | null; sessionStart?: string | null; sessionEnd?: string | null;
    timing?: TaskTiming | null;
  comments?: TicketComment[] | null; needsReply?: boolean };
export type BoardCounts = { open: number; total: number; completed: number };
export type ProjectBoard = { cards: BoardCard[]; tasks: BoardCounts; bugs: BoardCounts };
export type Submission = { id: string; kind: FeedbackKind; title: string; description: string; createdAt: string; hasScreenshot: boolean;
  outcome: 'accepted' | 'alreadyDone' | 'notRelevant' | 'needsClarification' | null; reason: string | null; taskIds: string[]; done: boolean; awaitingReply?: boolean };
export type ProjectNeed = Pick<Submission, 'id' | 'description' | 'createdAt' | 'outcome' | 'reason' | 'taskIds'> & {
  analysis?: string | null;
};
export type RequirementArea = { key: string; analysis: string | null; goal: string | null };
export type DesignQuestion = { requestId: string; question: string };
export type RuntimeRepair = { bugIds: string[]; phase: 'pending' | 'stopping' | 'starting' | 'failed' | 'manual'; canResume: boolean };
export type DomainTerm = { term: string; definition: string; aliases?: string[] | null };
export type DomainGlossary = { updatedAt: string; terms: DomainTerm[] };
export type DecisionRecord = {
  number: string; at: string; title: string; context: string | null; decision: string;
  pros: string[]; cons: string[]; consequences: string | null; taskIds: string[]; sprintId: string | null; archived: boolean;
  domainTerms?: string[] | null;
};
export type DeferredFinding = {
  id: string; taskId: string; at: string; author: string; attempt: number;
  severity: string; scope: string; criterion?: number | null; summary: string; evidence?: string | null;
};
export type ProjectDetail = { project: Project; goal: string; importAnalysis?: string | null; error: string | null; blockers: Blocker[]; bugs: Bug[]; sprints: Sprint[];
  reviewBacklog?: DeferredFinding[];
  architecture?: ArchitectureSnapshot | null;
  fitness?: FitnessReport | null;
  decisions?: DecisionRecord[];
  domainGlossary?: DomainGlossary | null;
  runtimeRepair?: RuntimeRepair | null;
  requirements?: RequirementArea[];
  needs?: ProjectNeed[];
  designQuestion?: DesignQuestion | null;
  board: ProjectBoard; submissions: Submission[]; feedbackError: string | null; codeQuality?: CodeQuality | null; qualityOverview?: QualityOverview | null;
  publicAppOrigin?: string | null;
  stagePlanError?: string | null;
  stageRuntime?: ReleaseRuntime | null;
  productionRuntime?: ReleaseRuntime | null;
  releases?: ApplicationRelease[];
  releaseError?: string | null;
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
export type ReleaseRuntime = { status: string; alive: boolean; version: string | null; releaseId?: string | null; error: string | null };
export type ApplicationRelease = {
  id: string; version: string | null; sprintId: string | null; description: string; createdAt: string;
  testScope: 'tasks' | 'final' | null;
  tests: { name: string; passed: number; failed: number; notRun: number }[];
};
export type Action = 'create' | 'start' | 'retry' | 'runtime-repair' | 'launch' | 'stop' | 'stage-launch' | 'stage-stop' | 'production-launch' | 'production-stop' | 'quality' | 'glossary';
export type Job = { id: string; project: string; action: Action | 'createAndStart' | 'owner-bug'; step: Action; status: string; startedAt: string; finishedAt: string | null; exitCode: number | null; releaseId?: string | null };
export type ImportJob = Job & { importedFiles?: number; skippedFiles?: number };
export const repairRoleNames = { selffix: 'Self Fix', devops: 'DevOps', factorydeveloper: 'Factory Developer' };
export type RepairRole = keyof typeof repairRoleNames;
export const isRepairRole = (id: string): id is RepairRole => Object.hasOwn(repairRoleNames, id);
export function agentTeams<T extends { id: string }>(roles: T[]) {
  return [
    { id: 'development', title: 'Rozwój aplikacji', roles: roles.filter(role => !isRepairRole(role.id)) },
    { id: 'repair', title: 'Naprawa fabryki', roles: roles.filter(role => isRepairRole(role.id)) },
  ] as const;
}
export type SelfFixStatus = {
  agent?: RepairRole | null;
  phase: string; mode: string; updatedAt: string; checkedAt: string | null; nextCheckAt: string | null;
  outcome: string | null; project: string | null; sprint: string | null; task: string | null; category: string | null;
};
export type SelfFixHistoryEntry = {
  agent?: RepairRole | null;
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

export class ApiError extends Error {
  readonly status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

async function fetchResult(path: string, options: RequestInit = {}): Promise<Response> {
  const response = await fetch(`/api${path}`, { cache: 'no-store', ...options });
  if (!response.ok) {
    if (response.status === 401 && path !== '/auth/login' && !options.signal?.aborted)
      window.dispatchEvent(new Event(sessionEnded));
    const problem = await response.json().catch(() => null) as { title?: string } | null;
    throw new ApiError(response.status, problem?.title || `Błąd połączenia z panelem (HTTP ${response.status}).`);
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

export function submitNeed(project: string, description: string) {
  return postJson<{ id: string }>(`/projects/${encodeURIComponent(project)}/needs`, { description });
}

export function resumeUsageLimit(project: string, waitId: string) {
  return postJson<{ accepted: true }>(`/projects/${encodeURIComponent(project)}/usage-limit/resume`, { waitId });
}

export function answerDesign(project: string, requestId: string, answer: string) {
  return postJson<{ saved: boolean }>(`/projects/${encodeURIComponent(project)}/design-answer`, { requestId, answer });
}

export function command(action: Action, name: string, goal: string, confirmExecution: boolean, startAfterCreate = false, releaseId?: string) {
  return postJson<Job>(action === 'create' ? '/projects' : `/projects/${encodeURIComponent(name)}/actions`,
    action === 'create' ? { name, goal, startAfterCreate, confirmExecution } : { action, confirmExecution, releaseId });
}

export function importProjectCode(name: string, goal: string, confirmExecution: boolean, startAfterCreate: boolean,
  file: File, onUpload: (percent: number) => void): Promise<ImportJob> {
  const form = new FormData();
  form.set('name', name);
  form.set('goal', goal);
  form.set('startAfterCreate', String(startAfterCreate));
  form.set('confirmExecution', String(confirmExecution));
  form.set('file', file);
  // XMLHttpRequest exposes real upload progress. The server still validates the archive after transfer.
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', '/api/projects/import');
    xhr.setRequestHeader('X-Factory-Request', '1');
    xhr.responseType = 'json';
    xhr.upload.onprogress = event => {
      if (event.lengthComputable && event.total) onUpload(Math.floor(100 * event.loaded / event.total));
    };
    xhr.upload.onload = () => onUpload(100);
    xhr.onload = () => {
      if (xhr.status === 401) window.dispatchEvent(new Event(sessionEnded));
      if (xhr.status < 200 || xhr.status >= 300) {
        const fallback = xhr.status === 413 ? 'Archiwum przekracza limit rozmiaru serwera.'
          : `Import nie powiódł się (HTTP ${xhr.status}).`;
        reject(new Error(xhr.response?.title || fallback));
      } else if (!xhr.response?.project || !xhr.response?.id) {
        reject(new Error('Brak potwierdzenia importu. Sprawdź listę projektów przed kolejną próbą.'));
      } else resolve(xhr.response);
    };
    xhr.onerror = xhr.onabort = xhr.ontimeout = () =>
      reject(new Error('Przerwano połączenie. Sprawdź listę projektów przed kolejną próbą.'));
    xhr.send(form);
  });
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
