import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { cp, mkdir, mkdtemp, open, readFile, readdir, rm, stat, symlink, writeFile, appendFile } from 'node:fs/promises';
import { get, request as httpRequest } from 'node:http';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { after, before, test } from 'node:test';

const v2 = fileURLToPath(new URL('../../../', import.meta.url));
const apiDll = resolve(process.env.PANEL_TEST_API_DLL || join(v2, '.artifacts/control-panel/panel/FactoryControl.Api.dll'));
const rawFetch = globalThis.fetch;
const adminCookies = new Map();
let adminPassword, bootstrapInvite;
const screenshot = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWioAAAAASUVORK5CYII=', 'base64');
let root, cliDll, api;
const instances = [];

async function until(read, predicate, timeout = 15000) {
  const deadline = Date.now() + timeout;
  let result, error;
  do {
    try { result = await read(); if (predicate(result)) return result; }
    catch (err) { error = err; }
    await delay(125);
  } while (Date.now() < deadline);
  assert.fail(`Timed out: ${JSON.stringify(result)} ${error ?? ''}`);
}

async function freePort() {
  const socket = createServer();
  await new Promise((accept, reject) => { socket.once('error', reject); socket.listen(0, '127.0.0.1', accept); });
  const port = socket.address().port;
  await new Promise((accept, reject) => socket.close(err => err ? reject(err) : accept()));
  return port;
}

async function openPanel(controls = true, cliOverride = cliDll, autoRecovery = false, autoRuntimeRepair = false) {
  const port = await freePort();
  const base = `http://127.0.0.1:${port}`;
  const env = { ...process.env, FACTORY_ROOT: root, FACTORY_CLI_DLL: cliOverride, FACTORY_PANEL_PORT: String(port), FACTORY_AUTO_RECOVERY: autoRecovery ? '1' : '0' };
  env.FACTORY_AUTO_RUNTIME_REPAIR = autoRuntimeRepair ? '1' : '0';
  env.FACTORY_SELF_FIX_STATE = join(root, 'self-fix-test');
  delete env.FACTORY_CONTROL_TOKEN;
  delete env.SNYK_TOKEN; // Test credential isolation; do not inherit a real operator's token.
  if (!controls) delete env.FACTORY_CLI_DLL;
  const child = spawn('dotnet', [apiDll], { cwd: dirname(apiDll), env, stdio: ['ignore', 'pipe', 'pipe'] });
  let output = '';
  const exited = new Promise(done => { child.once('exit', done); child.once('error', done); });
  child.on('error', err => { output += String(err); });
  for (const stream of [child.stdout, child.stderr]) stream.on('data', data => { output = (output + data.toString()).slice(-16000); });
  instances.push({ child, exited, base, output: () => output });
  try { await until(() => fetch(base + '/api/health'), response => response.ok, 9000); }
  catch (err) { throw new Error(`Could not start panel at ${base}`, { cause: err }); }
  if (!adminPassword) {
    adminPassword = output.match(/^Admin password: ([a-f0-9]{64})\r?$/m)?.[1];
    bootstrapInvite = output.match(/^One-time registration code: ([a-f0-9]{48})\r?$/m)?.[1];
    assert.ok(adminPassword && bootstrapInvite, 'expected initial credentials only on first launch');
  } else {
    assert.ok(!output.includes('Admin password:') && !output.includes('One-time registration code:'), 'credentials must not be reprinted');
  }
  const response = await post('/auth/login', { username: 'admin', password: adminPassword }, '', base);
  assert.equal(response.status, 200);
  const header = response.headers.get('set-cookie');
  assert.match(header, /httponly/i);
  assert.match(header, /samesite=strict/i);
  adminCookies.set(base, header.split(';')[0]);
  return base;
}

function fetch(url, options = {}) {
  const headers = new Headers(options.headers);
  const cookie = adminCookies.get(new URL(url).origin);
  if (cookie && !headers.has('Cookie')) headers.set('Cookie', cookie);
  return rawFetch(url, { ...options, headers });
}

async function gotoAsAdmin(page, url = api) {
  const [name, value] = adminCookies.get(api).split('=');
  await page.context().addCookies([{ name, value, domain: new URL(api).hostname, path: '/api', httpOnly: true, sameSite: 'Strict' }]);
  await page.goto(url);
}

const overview = async () => {
  const response = await fetch(api + '/api/overview');
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('cache-control'), 'no-store');
  return response.json();
};
const post = (route, body, cookie = adminCookies.get(api), base = api) => rawFetch(base + '/api' + route, {
  method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Factory-Request': '1', ...(cookie ? { Cookie: cookie } : {}) },
  body: typeof body === 'string' ? body : JSON.stringify(body),
});

const scopeTestPath = 'tests/browser/core.spec.ts';
async function seedScopeProject(name) {
  const requestId = randomBytes(16).toString('hex');
  const project = join(root, 'projects', name);
  const attempt = 'attempt-06-checkpoint';
  const workspace = join(root, 'workspaces', name, 'task-002', attempt);
  const source = 'test fixture – regression kept\n';
  const statePath = join(project, '.factory', 'state.json');
  const journalPath = join(project, '.factory', 'history', 'events.jsonl');
  const now = new Date().toISOString();
  const verification = [{ fileName: 'node', arguments: ['--version'] }];
  const task = (id, ownedPaths, dependsOn) => ({ id, ownedPaths, dependsOn, title: id, description: 'Test fixture', acceptanceCriteria: ['Coverage preserved'], verification });
  const state = {
    name, status: 'blocked', error: 'Developer blocked',
    plan: { architecture: 'Test fixture', verification, tasks: [
      { ...task('task-001', [scopeTestPath], []), status: 'done' },
      { ...task('task-002', ['src/frontend'], ['task-001']), status: 'failed', failureKind: 'developerBlocked', attempts: 6, reworkWorkspace: attempt },
      { ...task('task-003', [scopeTestPath], ['task-002']), status: 'pending' },
    ] },
    bugs: [{ id: 'bug-001', taskId: 'task-002', status: 'open' }],
    sprints: [{ id: 'sprint-0001', number: 1, kind: 'correction', status: 'blocked', taskIds: ['task-002'], finishedAt: now }],
  };
  await mkdir(dirname(journalPath), { recursive: true });
  for (const dir of [project, workspace]) {
    await mkdir(dirname(join(dir, scopeTestPath)), { recursive: true });
    await writeFile(join(dir, scopeTestPath), source);
  }
  await writeFile(`${workspace}.baseline.json`, JSON.stringify({ [scopeTestPath]: createHash('sha256').update(source).digest('hex').toUpperCase() }));
  await writeFile(statePath, JSON.stringify(state));
  const record = { at: now, taskId: 'task-002', agent: 'orchestrator', runId: 'fixture-run', sprintId: 'sprint-0001' };
  await writeFile(journalPath, [
    { ...record, id: requestId, kind: 'task.scope.denied', data: {
      scopeReporter: 'frontendDeveloper', scopeRejection: 'Only exact API contract, manifest, bootstrap or C#/TypeScript source files are eligible.',
      scopeRequest: { bugId: 'bug-001', paths: [scopeTestPath], reason: 'Update the obsolete browser assertion without dropping coverage.' },
    } },
    { ...record, kind: 'task.failed', data: { attempts: 6 } },
  ].map(event => JSON.stringify(event)).join('\n') + '\n');
  return { route: `/projects/${name}/tasks/task-002/scope-review`, statePath, journalPath, project, workspace, source, state, requestId };
}

async function seedCleanupProject(name) {
  const project = join(root, 'projects', name);
  const metadata = join(project, '.factory');
  const workspace = join(root, 'workspaces', name);
  const attempt = async (stage, number, baseline = true) => {
    const path = join(workspace, stage, `attempt-${String(number).padStart(2, '0')}-${randomBytes(16).toString('hex')}`);
    await mkdir(join(path, 'node_modules'), { recursive: true });
    await writeFile(join(path, 'node_modules', 'dependency.js'), '123456');
    if (baseline) await writeFile(path + '.baseline.json', '{}');
    return path;
  };
  const stale = [await attempt('task-001', 1), await attempt('task-001', 2), await attempt('deployment', 2)];
  const checkpoint = await attempt('deployment', 1);
  const protectedAttempts = [checkpoint, await attempt('deployment', 3), await attempt('deployment', 5)];
  const untouched = [await attempt('task-001', 2, false), await attempt('unknown-task', 1)];
  const state = JSON.stringify({ name, status: 'running', activeSprintId: 'sprint-0001',
    plan: { tasks: [{ id: 'task-001', title: 'Accepted', status: 'done', attempts: 2 }] },
    deployment: { status: 'running', attempts: 4, reworkWorkspace: checkpoint.split(/[\\/]/).at(-1) },
    sprints: [{ id: 'sprint-0001', number: 1, status: 'running' }],
  });
  await mkdir(join(metadata, 'history'), { recursive: true });
  await mkdir(join(project, 'src'));
  await writeFile(join(metadata, 'state.json'), state);
  await writeFile(join(metadata, 'history', 'events.jsonl'), 'journal kept');
  await writeFile(join(project, 'src', 'app.txt'), 'source kept');
  return { project, metadata, state, attempt, stale, protectedAttempts, untouched, route: `/projects/${name}/workspaces/cleanup` };
}

before(async () => {
  cliDll = process.env.PANEL_TEST_CLI_DLL || execFileSync(process.execPath, [join(v2, 'factory/cli-bootstrap.mjs')], { encoding: 'utf8' }).trim();
  root = await mkdtemp(join(tmpdir(), 'factory-panel-smoke-'));
  const fakePi = join(root, 'fake-pi.mjs');
  await writeFile(fakePi, "process.stdin.once('data', () => setTimeout(() => process.exit(21), 7000));\n");
  await writeFile(join(root, 'factory.json'), JSON.stringify({ piCliPath: fakePi, nodeExecutable: process.execPath, agentTimeoutSeconds: 20, maxLogAnalysesPerRun: 0,
    agentProfiles: { frontendDeveloper: { provider: 'example', model: 'react-model', thinking: 'medium' } },
    codeQuality: { enabled: true, agentEnabled: false, snykMode: 'disabled' } }));
  await mkdir(join(root, 'agents'));
  await writeFile(join(root, 'agents', 'developer.md'), '# Developer fixture\n');
  await writeFile(join(root, 'agents', 'designsystem.md'), '# Design System fixture\n');
  await writeFile(join(root, 'agents', 'frontenddeveloper.md'), '# Frontend Developer fixture\n');
  const legacy = join(root, 'projects', 'sample-app', '.factory', 'history');
  await mkdir(legacy, { recursive: true });
  const now = new Date().toISOString();
  const blocked = 'Developer blocked: test needs an update outside ownedPaths.';
  const checks = [{ command: { fileName: 'node', arguments: ['do-not-expose-command-arguments'] }, at: now, exitCode: 1, output: 'Fixture: assertion failed' }];
  const finalTestCommand = { fileName: 'dotnet', arguments: ['test', 'private-final-test-argument'] };
  const finalChecks = [
    { command: finalTestCommand, at: new Date(Date.parse(now) - 1000).toISOString(), exitCode: 1, cases: { passed: 500, failed: 1, notRun: 0 } },
    { command: finalTestCommand, at: now, exitCode: 0, output: 'Passed! - Failed: 0, Passed: 9, Skipped: 1, Total: 10\nprivate-final-test-output' },
    { command: { fileName: 'npm', arguments: ['test'], workingDirectory: 'src/frontend' }, at: now, exitCode: 1, cases: { passed: 5, failed: 2, notRun: 0 } },
    { command: { fileName: 'npm', arguments: ['run', 'build'], workingDirectory: 'src/frontend' }, at: now, exitCode: 0, output: 'Build succeeded' },
  ];
  const quality = { path: 'docs/quality/code-quality.md', at: now, findings: 1, compilerErrors: 0, cSharpStatus: 'complete', snykStatus: 'error', highlights: ['CQ001 Example.cs:10'] };
  const sample = join(root, 'projects', 'sample-app');
  await mkdir(join(sample, 'docs', 'tasks'), { recursive: true });
  await mkdir(join(sample, 'docs', 'quality'), { recursive: true });
  await writeFile(join(sample, 'docs', 'tasks', 'task-050.quality.md'), '# Raport zadania testowego\n');
  await writeFile(join(sample, 'docs', 'quality', 'code-quality.md'), '# Raport projektu testowego\n');
  await writeFile(join(sample, 'docs', 'quality', 'code-quality.json'), JSON.stringify({
    at: now, projects: [{ path: 'src/Example.csproj', references: ['src/Lib.csproj'] }], classes: [{ lines: 25 }],
    methods: [{ file: 'Example.cs', line: 10, name: 'Calculate', complexity: 12, lines: 18, parameters: 2, nesting: 3 }],
    findings: [{ id: 'CQ001' }], compilerWarnings: 2,
    verification: [{ scope: 'history-final', command: 'dotnet', workingDirectory: '.', at: now, exitCode: 0, cases: { passed: 9, failed: 0, notRun: 1 } }],
    snyk: { status: 'error', detail: 'Nie ukończono skanu Snyk.' }, agentSummary: 'Najpierw uprość Calculate.'
  }));
  await writeFile(join(legacy, '..', 'state.json'), JSON.stringify({
    name: 'sample-app', status: 'blocked', goal: 'Aplikacja testowa', error: 'Task attempts exhausted', codeQuality: quality,
    plan: { tasks: [
      { id: 'task-001', title: 'Przepływ logowania', status: 'failed', failureKind: 'developerBlocked', attempts: 6, error: blocked },
      { id: 'task-050', title: 'Eksport danych', description: 'Formularz eksportu', status: 'done',
        execution: { codeQuality: { ...quality, path: 'docs/tasks/task-050.quality.md' } } },
    ] },
    bugs: [{ id: 'bug-001', taskId: 'task-001', title: 'Błąd scenariusza', description: 'Opis z QA', status: 'open' }],
    runtime: { status: 'running', supervisorProcessId: process.pid, supervisorStartedAt: '2000-01-01T00:00:00Z',
      urls: ['http://127.0.0.1:5080/api/health', 'http://127.0.0.1:5173/', 'https://example.com', 'javascript:void(0)'] },
    sprints: [
      { id: 'sprint-0001', number: 1, name: 'Logowanie i eksport danych', kind: 'mvp', status: 'completed', goal: 'Pierwsza wersja', taskIds: ['task-001', 'task-050'], taskResults: { 'task-001': 'done', 'task-050': 'done' },
        checks: finalChecks, report: { deploymentExecution: { checks: [{ ...checks[0], exitCode: 0, cases: { passed: 999, failed: 0, notRun: 0 } }] } } },
      { id: 'sprint-0002', number: 2, kind: 'correction', status: 'blocked', goal: 'Poprawki jakości', bugIds: ['bug-001'], taskIds: ['task-001'],
        report: { tasks: [{ id: 'task-001', title: 'Przepływ logowania', status: 'failed', error: blocked, execution: { checks } }] } },
    ],
  }));
  await writeFile(join(legacy, '..', 'project.lock'), '');
  const events = [
    { id: 'ev-0', sprintId: 'sprint-0001', kind: 'task.failed', data: { error: 'Unrelated historical sprint' } },
    { id: 'ev-1', sprintId: 'sprint-0002', kind: 'agent.prompt', agent: 'Developer', invocationId: 'stale', data: { prompt: 'do-not-expose-raw-prompt' } },
    { id: 'ev-2', sprintId: 'sprint-0002', kind: 'task.scope.denied', data: { scopeRequest: { paths: ['tests/browser/core.spec.ts'] }, scopeRejection: 'Path not eligible' } },
    { id: 'ev-3', sprintId: 'sprint-0002', kind: 'task.failed', data: { error: blocked, attempts: 6 } },
  ];
  events.push({ id: 'usage-1', taskId: 'task-050', agent: 'FrontendDeveloper', kind: 'token.usage', data: {
    accountingVersion: 1, source: 'assistant', provider: 'example', model: 'previous-react-model', effectiveReasoning: 'low',
    inputTokens: 80, outputTokens: 10, cacheReadTokens: 20, cacheWriteTokens: 0, totalTokens: 110, costUsd: 0.025,
  } }, { id: 'usage-2', taskId: 'planning', agent: 'Architect', kind: 'pi.event', data: { type: 'message_end', message: {
    role: 'assistant', provider: 'example', model: 'planning-model', usage: { totalTokens: 39_660_747, cost: { total: 17.7737332 } },
  } } });
  await writeFile(join(legacy, 'events.jsonl'), events.map(ev => JSON.stringify({ at: now, taskId: 'task-001', runId: 'stale-run', ...ev })).join('\n') + '\n{"partial":');
  api = await openPanel();
});
after(async () => {
  for (const { child, exited } of instances) {
    child.kill(); await exited;
    child.stdout.destroy(); child.stderr.destroy();
  }
  if (root) await rm(root, { recursive: true, force: true, maxRetries: 4 });
});

test('projects and reports require login, invites are single-use, admin can revoke access, and password change revokes sessions', async () => {
  for (const path of ['/overview', '/evals?mode=online&days=7', '/projects/sample-app', '/projects/sample-app/stage-admin', '/projects/sample-app/code-quality',
    '/projects/sample-app/fitness', '/projects/sample-app/fitness-policy', '/projects/sample-app/tasks/task-050/code-quality',
    '/admin/accounts', '/settings/snyk', '/admin/agent-models', '/admin/public-origin']) {
    assert.equal((await rawFetch(api + '/api' + path, { headers: { 'X-Factory-Token': 'discarded-legacy-token' } })).status, 401);
  }
  assert.deepEqual(await (await rawFetch(api + '/api/auth/session')).json(), { account: null });
  const missingCsrfHeader = await rawFetch(api + '/api/admin/invite', {
    method: 'POST', headers: { Cookie: adminCookies.get(api), 'Content-Type': 'application/json' }, body: '{}',
  });
  assert.equal(missingCsrfHeader.status, 403);
  const invite = await (await post('/admin/invite', {})).json();
  assert.match(invite.code, /^[a-f0-9]{48}$/);
  const password = 'fixture-' + randomBytes(24).toString('hex');
  const register = (username, code) => post('/auth/register', { username, password, invite: code }, '');
  assert.equal((await register('expired-invite', bootstrapInvite)).status, 409);
  const users = ['first-user', 'second-user'];
  const race = await Promise.all(users.map(username => register(username, invite.code)));
  assert.deepEqual(race.map(response => response.status).sort(), [200, 409]);
  const index = race.findIndex(response => response.ok);
  const cookie = race[index].headers.get('set-cookie').split(';')[0];
  const username = users[index];
  assert.deepEqual((await race[index].json()).account, { username, isAdmin: false, enabled: true });
  const readAs = (path, session = cookie) => rawFetch(api + '/api' + path, { headers: { Cookie: session } });
  assert.equal((await readAs('/projects/sample-app/code-quality')).status, 200);
  assert.equal((await readAs('/evals?mode=online&days=7')).status, 200);
  assert.equal((await readAs('/projects/sample-app/stage-admin')).status, 403);
  assert.equal((await post('/projects/sample-app/display-name', { displayName: 'Nieautoryzowana zmiana' }, cookie)).status, 403);
  assert.equal((await readAs('/admin/accounts')).status, 403);
  assert.equal((await post('/admin/invite', {}, cookie)).status, 403);
  assert.equal((await post('/settings/snyk', { token: 'not-saved' }, cookie)).status, 403);
  assert.equal((await readAs('/admin/agent-models')).status, 403);
  assert.equal((await readAs('/admin/agent-skills')).status, 403);
  assert.equal((await post('/admin/agent-skills/create', {}, cookie)).status, 403);
  assert.equal((await readAs('/admin/public-origin')).status, 403);
  assert.equal((await post('/admin/public-origin', {}, cookie)).status, 403);
  assert.equal((await post('/admin/agent-models/defaults', {}, cookie)).status, 403);
  assert.equal((await post('/projects/sample-app/actions', { action: 'quality', confirmExecution: false }, cookie)).status, 400); // reached normal command validation
  const state = await readFile(join(root, '.secrets', 'panel-accounts.json'), 'utf8');
  for (const secret of [adminPassword, bootstrapInvite, invite.code, password, cookie.split('=')[1]]) assert.ok(!state.includes(secret));
  assert.equal((await (await fetch(api + '/api/admin/accounts')).json()).inviteAvailable, false);
  assert.equal((await post(`/admin/accounts/${username}/status`, { enabled: false })).status, 200);
  assert.equal((await readAs('/overview')).status, 401);
  assert.equal((await post('/auth/login', { username, password }, '')).status, 401);
  assert.equal((await post('/admin/accounts/admin/status', { enabled: false })).status, 404);
  await post(`/admin/accounts/${username}/status`, { enabled: true });
  assert.equal((await readAs('/overview')).status, 401, 'unblocking must not restore old sessions');
  const login = (value) => post('/auth/login', { username, password: value }, '');
  const loginResponse = await login(password);
  const renewed = loginResponse.headers.get('set-cookie').split(';')[0];
  const newPassword = 'fixture-changed-' + randomBytes(24).toString('hex');
  const changed = await post('/auth/password', { oldPassword: password, newPassword }, renewed);
  assert.equal(changed.status, 200);
  const current = changed.headers.get('set-cookie').split(';')[0];
  assert.equal((await readAs('/overview', renewed)).status, 401);
  assert.equal((await login(password)).status, 401);
  assert.equal((await login(newPassword)).status, 200);
  await post('/auth/logout', {}, current);
  assert.equal((await readAs('/overview', current)).status, 401);
});

test('agent evals CLI replay arrives in the panel without mixing project or live model results', async () => {
  for (const role of ['reviewer', 'qa']) await writeFile(join(root, 'agents', role + '.md'), 'Read-only fixture');
  execFileSync('dotnet', [cliDll, 'eval', '--root', root], { encoding: 'utf8' });
  const report = await (await fetch(api + '/api/evals?mode=test')).json();
  assert.ok(report.roles.includes('DesignSystem'));
  assert.equal(report.partial, false);
  assert.equal(report.recent.length, 6);
  assert.equal(report.trend.reduce((total, day) => total + day.passed, 0), 6);
  assert.ok(report.recent.every(row => row.project === null && row.outcome === 'pass' && row.id));
  assert.equal((await (await fetch(api + '/api/evals?mode=live')).json()).recent.length, 0);
  assert.equal((await fetch(api + '/api/evals?mode=live&project=sample-app')).status, 400);
  assert.equal((await fetch(api + '/api/evals?mode=test&model=invalid')).status, 400);
  assert.equal((await fetch(api + '/api/evals?mode=live&model=bad%20model')).status, 400);
  assert.equal((await fetch(api + '/api/evals?days=365')).status, 400);
});

test('agent evals dashboard separates modes, renders daily trends and exposes criteria on desktop and phone',
  { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  const sample = (days, outcome, role = 'Reviewer') => ({
    id: randomBytes(16).toString('hex'), at: new Date(Date.now() - days * 86400000).toISOString(),
    role, taskId: 'task-001', purpose: role === 'Qa' ? 'qa' : 'code-review', outcome, model: 'model-v2',
    checks: [{ label: 'Poprawna struktura odpowiedzi', passed: outcome === 'pass' }],
  });
  const lines = rows => rows.map(row => JSON.stringify(row)).join('\n') + '\n';
  const history = join(root, 'projects', 'sample-app', '.factory', 'history', 'agent-evals.jsonl');
  await writeFile(history, lines([sample(0, 'fail'), sample(1, 'pass'), sample(2, 'error'), sample(3, 'skip'),
    { ...sample(4, 'pass', 'Qa'), model: 'vendor/other+v1' }, sample(20, 'pass')]));
  await mkdir(join(root, 'evals', 'results'), { recursive: true });
  await writeFile(join(root, 'evals', 'results', 'test.jsonl'), lines([sample(0, 'pass')]) + '{"partial":');
  try {
    for (const width of [1440, 360]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 360 ? 'dark' : 'light' });
      page.setDefaultTimeout(5000);
      await gotoAsAdmin(page, api);
      await page.getByRole('navigation').getByRole('link', { name: 'Oceny agentów' }).click();
      const score = page.locator('.eval-score strong');
      await page.locator('.eval-score strong', { hasText: '75%' }).waitFor();
      assert.equal(await page.locator('.eval-point').count(), 4);
      assert.ok(await page.locator('.eval-tick span').evaluateAll(ticks =>
        ticks.every(label => label.getBoundingClientRect().height < 20)));
      const day = page.getByRole('slider', { name: 'Dzienny wynik ocen' });
      await day.press('End');
      assert.match(await day.getAttribute('aria-valuetext'), /, 0%,/);
      await day.press('ArrowLeft');
      assert.match(await day.getAttribute('aria-valuetext'), /, 100%,/);
      await page.getByRole('button', { name: '90 dni', exact: true }).click();
      await page.locator('.eval-plot input[max="89"]').waitFor();
      await day.press('End');
      await page.getByRole('button', { name: '7 dni', exact: true }).click();
      await page.locator('.eval-score strong', { hasText: '66,7%' }).waitFor();
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await page.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'evals-' + width + '.png'), fullPage: true });
      await page.getByRole('combobox', { name: 'Projekt' }).selectOption('sample-app');
      const models = page.getByRole('combobox', { name: 'Model' });
      await models.selectOption('vendor/other+v1');
      await page.locator('.eval-score strong', { hasText: '100%' }).waitFor();
      assert.equal(await page.locator('.eval-point').count(), 1);
      assert.equal(await page.locator('.eval-recent details').count(), 1);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await models.selectOption('');
      await page.locator('.eval-score strong', { hasText: '66,7%' }).waitFor();
      await page.locator('.eval-role', { hasText: 'Reviewer' }).click();
      await page.locator('.eval-score strong', { hasText: '50%' }).waitFor();
      await page.getByLabel('Tylko niezaliczone i błędy').check();
      assert.equal(await page.locator('.eval-recent details').count(), 2);
      await page.locator('.eval-recent summary', { hasText: 'Nie zaliczono' }).click();
      await page.locator('.eval-recent details[open]').getByText(/Poprawna struktura odpowiedzi/).waitFor();
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await page.getByRole('button', { name: 'Testy offline' }).click();
      await page.getByText(/Historia jest niepełna/).waitFor();
      assert.equal(await score.innerText(), '100%');
      await page.getByRole('button', { name: 'Testy z modelem' }).click();
      await page.getByText('Brak ocen w wybranym okresie').waitFor();
      await page.getByRole('button', { name: 'Wyczyść filtry' }).click();
      await page.getByText(/--live --allow-exec/).waitFor();
      await page.close();
    }
  } finally { await browser.close(); }
});

test('server metrics require login and report actual capacity and CPU samples', async () => {
  assert.equal((await rawFetch(api + '/api/server-metrics')).status, 401);
  const first = await fetch(api + '/api/server-metrics');
  assert.equal(first.status, 200);
  const initial = await first.json();
  assert.ok(initial.cpu.cores >= 1);
  for (const resource of [initial.memory, initial.disk]) {
    assert.ok(resource && resource.totalBytes > 0);
    assert.ok(resource.usedBytes >= 0 && resource.usedBytes <= resource.totalBytes);
    assert.ok(resource.percent >= 0 && resource.percent <= 100);
  }
  await delay(1100);
  const next = await (await fetch(api + '/api/server-metrics')).json();
  assert.ok(next.cpu.percent >= 0 && next.cpu.percent <= 100);
});

test('Self Fix feedback is saved once before resuming the blocked task', async () => {
  const project = 'self-fix-feedback';
  const fixture = await seedScopeProject(project);
  const directory = join(root, 'self-fix-test', 'resume');
  await mkdir(directory, { recursive: true });
  const feedback = 'Build the API URL under the preview prefix.';
  const request = { project, sprint: 'sprint-0001', task: 'task-002', attempts: 6, feedback };
  async function send(id, data) {
    await writeFile(join(directory, id + '.json'), JSON.stringify(data));
    return until(() => readFile(join(directory, id + '.done'), 'utf8'), Boolean);
  }
  assert.equal(await send('self-fix-feedback-stale', { ...request, attempts: 5 }), 'superseded');
  assert.equal(await send('self-fix-feedback-first', request), 'queued');
  const state = JSON.parse(await readFile(fixture.statePath, 'utf8'));
  const saved = state.plan.tasks.find(task => task.id === request.task);
  assert.deepEqual(saved.revisionFeedback, [feedback]);
  assert.equal(saved.comments.filter(comment => comment.author === 'selfFix').length, 1);
  assert.equal(state.bugs[0].comments[0].id, saved.comments[0].id);
  await until(overview, data => data.jobs.some(job => job.project === project && job.status !== 'running'));
  const observation = id => until(async () => JSON.parse(await readFile(join(directory, id + '.result'), 'utf8')), Boolean);
  const result = await observation('self-fix-feedback-first');
  assert.equal(result.outcome, 'resumeBlocked', 'the synthetic CLI failed before a sprint started');
  assert.equal(result.task, request.task);
  assert.equal(await readFile(join(directory, 'self-fix-feedback-first.done'), 'utf8'), 'queued');

  // An admission with no surviving in-memory job must never be resubmitted after panel restart.
  const orphan = 'self-fix-feedback-interrupted';
  await writeFile(join(directory, orphan + '.pending'), JSON.stringify({ project, sprint: request.sprint,
    task: request.task, attempts: request.attempts, jobId: null }));
  assert.equal(await send(orphan, request), 'interrupted');
  assert.equal((await observation(orphan)).outcome, 'resumeInterrupted');
  assert.equal((await overview()).jobs.filter(job => job.project === project).length, 1);
  fixture.state.sprints.push({ ...fixture.state.sprints[0], id: 'sprint-0002', number: 2 });
  const later = fixture.state.plan.tasks.find(task => task.id === request.task);
  later.attempts = 7;
  later.comments = saved.comments;
  later.revisionFeedback = saved.revisionFeedback;
  fixture.state.bugs[0].comments = state.bugs[0].comments;
  await writeFile(fixture.statePath, JSON.stringify(fixture.state));
  assert.equal(await send('self-fix-feedback-later', { ...request, sprint: 'sprint-0002', attempts: 7 }), 'already-forwarded');

  const conflict = { ...request, sprint: 'sprint-0002', attempts: 7, feedback: 'Reconcile the rejected workspace with the accepted changes.' };
  const checkpoint = later.reworkWorkspace;
  later.error = 'Rework conflict: src/frontend/App.tsx changed in the accepted project. Inspect the rejected workspace before retrying.';
  later.reworkWorkspace = null;
  await writeFile(fixture.statePath, JSON.stringify(fixture.state));
  assert.equal(await send('self-fix-conflict-missing', conflict), 'already-forwarded');

  later.reworkWorkspace = checkpoint;
  await writeFile(fixture.statePath, JSON.stringify(fixture.state));
  assert.equal(await send('self-fix-conflict', conflict), 'queued');
  await until(overview, data => data.jobs.filter(job => job.project === project && job.status !== 'running').length === 2);
  const recovered = JSON.parse(await readFile(fixture.statePath, 'utf8'));
  const recoveredTask = recovered.plan.tasks.find(task => task.id === request.task);
  const handoffs = recoveredTask.comments.filter(comment => comment.author === 'selfFix');
  assert.deepEqual(handoffs.map(comment => comment.id), [saved.comments[0].id, 'self-fix-rework-sprint-0002-7']);
  assert.equal(handoffs[1].body, conflict.feedback);
  assert.equal(recovered.bugs[0].comments.filter(comment => comment.id === handoffs[1].id).length, 1);

  // Simulate a pending request after saving the handoff but before the queue accepted it.
  later.comments = handoffs;
  later.revisionFeedback = [feedback, conflict.feedback];
  fixture.state.bugs[0].comments = handoffs;
  await writeFile(fixture.statePath, JSON.stringify(fixture.state));
  assert.equal(await send('self-fix-conflict-pending', conflict), 'queued');
  await until(overview, data => data.jobs.filter(job => job.project === project && job.status !== 'running').length === 3);
  const replay = JSON.parse(await readFile(fixture.statePath, 'utf8'));
  assert.equal(replay.plan.tasks.find(task => task.id === request.task).comments.filter(comment => comment.author === 'selfFix').length, 2);
  assert.equal(replay.bugs[0].comments.filter(comment => comment.id === handoffs[1].id).length, 1);
  later.attempts = 8;
  await writeFile(fixture.statePath, JSON.stringify(fixture.state));
  assert.equal(await send('self-fix-conflict-loop', { ...conflict, attempts: 8 }), 'already-forwarded');
});

test('Self Fix queues only the verified exhausted deployment attempt', async () => {
  const project = 'self-fix-deployment';
  const fixture = await seedScopeProject(project);
  const state = fixture.state;
  state.error = 'Automatic sprint limit reached (5 per start).';
  state.bugs = [];
  state.plan.tasks.forEach(task => { task.status = 'done'; });
  state.sprints[0].status = 'needsRework';
  state.deployment = { status: 'failed', attempts: 4, failureKind: 'quality' };
  await writeFile(fixture.statePath, JSON.stringify(state));
  const cache = join(root, 'self-fix-test');
  const requests = join(cache, 'resume');
  const revision = 'a'.repeat(64);
  const release = join(cache, 'releases', revision);
  await mkdir(requests, { recursive: true });
  await mkdir(release, { recursive: true });
  await cp(dirname(cliDll), release, { recursive: true });
  const request = { project, sprint: state.sprints[0].id, task: 'deployment', attempts: 4 };
  async function send(id, data) {
    const path = join(requests, id);
    await writeFile(path + '.json', JSON.stringify(data));
    return until(() => readFile(path + '.done', 'utf8'), Boolean);
  }
  try {
    assert.equal(await send('deployment-unverified', request), 'rejected');
    assert.equal(await send('deployment-stale', { ...request, revision, attempts: 3 }), 'superseded');
    state.sprints[0].automaticDeploymentRecovery = true;
    await writeFile(fixture.statePath, JSON.stringify(state));
    assert.equal(await send('deployment-spent', { ...request, revision }), 'superseded');
    state.sprints[0].automaticDeploymentRecovery = false;
    await writeFile(fixture.statePath, JSON.stringify(state));
    assert.equal(await send('deployment-verified', { ...request, revision }), 'queued');
    await until(overview, data => data.jobs.some(job => job.project === project && job.action === 'retry'));
  } finally {
    await rm(join(cache, 'active-revision'), { force: true });
  }
});

test('project requirements show owner, BA and task evidence in order on desktop and mobile', async () => {
  const name = 'requirements-sample';
  const project = join(root, 'projects', name, '.factory');
  await mkdir(project, { recursive: true });
  const headings = ['Wizja projektu', 'Problem biznesowy', 'Cele biznesowe', 'Użytkownicy i role', 'Zakres projektu',
    'Procesy biznesowe', 'Wymagania funkcjonalne', 'Reguły biznesowe', 'Wymagania niefunkcjonalne', 'Kryteria akceptacji'];
  const answers = ['Wspólna lista spraw zespołu.', 'Zlecenia giną w korespondencji.', 'Mniej zaległych spraw.',
    'Kierownik i pracownik.', 'Lista i szczegóły spraw.', 'Kierownik przypisuje sprawę.', 'Filtrowanie według terminu.',
    '**Tylko kierownik zmienia termin.**', 'Obsługa klawiaturą.', 'Nowa sprawa jest widoczna po odświeżeniu.'];
  const context = headings.map((title, i) => '## ' + String(i + 1).padStart(2, '0') + '. ' + title + '\n' + answers[i]).join('\n\n')
    + '\n<!--\nUkryty komentarz\n-->\n## Porównanie produktów\nPomijamy\n### Zakres\nPorównanie\n## Ryzyka i założenia\nRyzyko';
  const state = { name, status: 'planned', goal: '# Cel projektu\n\n' + answers[0] + '\n\n## Użytkownicy i role\nOpiekun <em>klienta</em>',
    business: { status: 'done', research: { context } },
    plan: { tasks: [{ id: 'task-101', title: 'Rejestracja sprawy', description: 'Formularz zgłoszenia.',
      acceptanceCriteria: ['Zapis wymaga tytułu.'] },
      { id: 'repair-0001', isRepair: true, title: 'Naprawa techniczna', acceptanceCriteria: ['Kontrola hosta'] }] } };
  const url = api + '/api/projects/' + name;
  const read = async () => {
    await writeFile(join(project, 'state.json'), JSON.stringify(state));
    const response = await fetch(url);
    assert.equal(response.status, 200);
    return (await response.json()).requirements;
  };
  try {
    assert.equal((await rawFetch(url)).status, 401);
    const rows = await read();
    assert.deepEqual(rows.map(row => row.key), ['vision', 'problem', 'goals', 'users', 'scope', 'processes', 'functional', 'rules', 'nonFunctional', 'acceptance']);
    assert.deepEqual(rows.map(row => row.analysis), answers);
    assert.ok(!rows[0].goal);
    assert.equal(rows[3].goal, 'Opiekun <em>klienta</em>');
    if (process.env.PANEL_TEST_BROWSER === '1') {
      const { chromium } = await import('playwright');
      const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
      try {
        for (const width of [1440, 390]) {
          const page = await browser.newPage({ viewport: { width, height: 900 } });
          page.setDefaultTimeout(6000);
          await gotoAsAdmin(page, api + '/#/projects/' + name);
          const panel = page.locator('.requirements-panel');
          await panel.waitFor();
          assert.equal(await page.locator('.project-grid + .goal + .requirements-panel + .kanban').count(), 1);
          assert.equal(await page.locator('.kanban + .quality-panel + .architecture + .scenario-report + .test-report + .stage-plan + .usage-panel').count(), 1);
          const scenarios = page.locator('.scenario-report');
          await scenarios.locator(':scope > summary').press('Enter');
          await scenarios.getByText('Brak wykonanych scenariuszy').waitFor();
          assert.equal(await scenarios.locator('.test-pass-rate').textContent(), '—');
          await scenarios.locator('.test-criteria > summary').click();
          await scenarios.getByText('Zapis wymaga tytułu.', {exact: true}).waitFor();
          assert.doesNotMatch(await scenarios.innerText(), /repair-0001/);
          await scenarios.locator(':scope > summary').click();
          await panel.locator(':scope > summary').press('Enter');
          const toggles = panel.locator('.req-toggle');
          assert.equal(await toggles.count(), headings.length);
          assert.equal(await panel.locator('.req-question').count(), headings.length);
          await toggles.first().press('Space');
          assert.equal(await panel.locator('#requirement-vision p').innerText(), answers[0]);
          assert.equal(await panel.locator('.req-answer:visible').count(), 1);
          if (process.env.PANEL_TEST_SCREENSHOTS)
            await panel.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'requirements-' + width + '.png') });
          await panel.getByRole('button', { name: 'Rozwiń wszystkie' }).click();
          assert.equal(await panel.locator('.req-answer:visible').count(), 10);
          assert.equal(await panel.locator('#requirement-users em').count(), 0);
          assert.match(await panel.locator('#requirement-users').innerText(), /Opiekun <em>klienta<\/em>/);
          assert.match(await panel.locator('#requirement-scope').innerText(), /Formularz zgłoszenia/);
          assert.doesNotMatch(await panel.innerText(), /repair-0001/);
          assert.match(await panel.locator('#requirement-acceptance').innerText(), /task-101#1\s*Zapis wymaga tytułu/);
          assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
          await panel.getByRole('button', { name: 'Zwiń wszystkie' }).click();
          assert.equal(await panel.locator('.req-answer:visible').count(), 0);
          await page.close();
        }
      } finally { await browser.close(); }
    }
    state.goal = 'Prosty rejestr spraw.\n\n**Technologie:**\n.NET\n**Wymagania:**\nEksport do CSV.';
    state.business.research.context = '## 1. Użytkownicy i wartość\nPracownicy.\n**Funkcjonalności:**\nLista.\n## 2. Priorytety MVP\nWyszukiwanie.';
    const legacy = await read();
    assert.equal(legacy[0].goal, 'Prosty rejestr spraw.');
    assert.equal(legacy[8].goal, '.NET');
    assert.equal(legacy[6].goal, 'Eksport do CSV.');
    assert.equal(legacy[3].analysis, 'Pracownicy.');
    assert.equal(legacy[4].analysis, 'Wyszukiwanie.');
    assert.equal(legacy[6].analysis, 'Lista.');
    state.business.research.context = '## Użytkownik i wartość\nOpiekun.\n## Zakres i kolejność wdrożenia\nLista.\n## Mierzalny odbiór\nZapis.\n5. Proponowany cel pilotażu: 4 z 5 prób udanych.';
    const pilot = await read();
    assert.equal(pilot[3].analysis, 'Opiekun.');
    assert.equal(pilot[4].analysis, 'Lista.');
    assert.equal(pilot[9].analysis, 'Zapis.');
    assert.match(pilot[2].analysis, /Proponowany cel pilotażu[\s\S]+4 z 5/);
    delete state.business;
    assert.ok((await read()).every(row => !row.analysis));
  } finally { await rm(dirname(project), { recursive: true, force: true }); }
});

test('design system asks once, stores the operator answer and displays the generated guidelines separately from BA', async () => {
  const name = 'design-sample';
  const project = join(root, 'projects', name);
  const statePath = join(project, '.factory', 'state.json');
  const route = '/projects/' + name;
  const endpoint = route + '/design-answer';
  const details = async () => (await fetch(api + '/api' + route)).json();
  const requestId = randomBytes(16).toString('hex');
  const question = 'Jakich kolorów użyć? Możesz też napisać „wybierz za mnie”.';
  const goal = 'Zbuduj minimalistyczny kalendarz.';
  const answer = 'Turkus #009988 i granat';
  const state = { name, goal, status: 'blocked', error: question,
    business: { status: 'done', research: { context: '## Wizja projektu\nKalendarz wizyt.' } },
    design: { question, requestId, status: 'pending', attempts: 1 } };
  await mkdir(join(project, '.factory', 'history'), { recursive: true });
  await writeFile(join(project, 'goal.md'), goal);
  await writeFile(statePath, JSON.stringify(state));
  let browser;
  try {
    const pending = await details();
    assert.deepEqual(pending.designQuestion, { question, requestId });
    assert.equal(pending.project.awaitingDesign, true);
    assert.equal((await post(endpoint, { requestId, answer }, '')).status, 401);
    assert.equal((await post(endpoint, { requestId, answer: '  ' })).status, 400);
    assert.equal((await post(endpoint, { requestId, answer: 'x'.repeat(2001) })).status, 400);
    assert.equal((await post(endpoint, { requestId: randomBytes(16).toString('hex'), answer })).status, 409);

    // A non-interactive CLI invocation should finish without running a model or losing the question.
    const job = await (await post(route + '/actions', { action: 'start', confirmExecution: true })).json();
    const result = await until(async () => (await overview()).jobs.find(item => item.id === job.id), item => item && item.status !== 'running');
    assert.equal(result.exitCode, 2);
    assert.equal(result.status, 'awaitingDesign');
    let page;
    if (process.env.PANEL_TEST_BROWSER === '1') {
      const { chromium } = await import('playwright');
      browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
      page = await browser.newPage({ viewport: { width: 390, height: 900 } });
      page.setDefaultTimeout(8000);
      await gotoAsAdmin(page, api + '/#' + route);
      const form = page.getByRole('form', { name: 'Design system' });
      await form.getByText(question).waitFor();
      const start = page.getByRole('button', { name: 'Start sprintu' });
      assert.equal(await start.isDisabled(), true);
      const submit = form.getByRole('button', { name: 'Zapisz odpowiedź' });
      assert.equal(await submit.isDisabled(), true);
      await form.getByLabel('Twoja odpowiedź').fill('  ' + answer + '  ');
      assert.ok(await form.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await form.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'design-question.png') });
      await submit.click();
      await form.waitFor({ state: 'detached' });
      await page.getByText('Zapisano odpowiedź', { exact: true }).waitFor();
      assert.equal(await start.isEnabled(), true);
    } else {
      assert.equal((await post(endpoint, { requestId, answer: '  ' + answer + '  ' })).status, 200);
    }

    assert.equal((await post(endpoint, { requestId, answer: 'Inny kolor' })).status, 409);
    const saved = JSON.parse(await readFile(statePath, 'utf8'));
    assert.equal(saved.design.answer, answer);
    assert.equal(saved.status, 'created');
    assert.equal((await details()).designQuestion, null);
    const description = '## Paleta kolorów\n\n- primary — #009988\n\n## Typografia\n\nKrój <b>Inter</b>.';
    await writeFile(statePath, JSON.stringify({ ...saved, design: { ...saved.design, status: 'done', description } }));
    const report = await details();
    assert.equal(report.project.awaitingDesign, false);
    assert.equal(report.requirements.find(area => area.key === 'designSystem').analysis, description);
    assert.equal(report.requirements.find(area => area.key === 'vision').analysis, 'Kalendarz wizyt.');
    if (page) {
      await page.reload();
      const panel = page.locator('.requirements-panel');
      await panel.locator(':scope > summary').click();
      await panel.getByRole('button', { name: /Design system/ }).click();
      const design = panel.locator('#requirement-designSystem');
      assert.match(await design.innerText(), /Agent Design System/);
      assert.doesNotMatch(await design.innerText(), /Analiza BA/);
      assert.equal(await design.locator('b').count(), 0);
      assert.equal(await design.locator('.req-swatch rect').getAttribute('fill'), '#009988');
      assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await design.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'design-requirement.png') });
    }
  } finally {
    await browser?.close();
    await rm(project, { recursive: true, force: true });
  }
});

test('Self Fix history exposes intervention details and counts old and new entries', async () => {
  const directory = join(root, 'self-fix-test');
  await mkdir(directory, { recursive: true });
  const entries = Array.from({ length: 10 }, (_, index) => ({
    at: new Date(2026, 11, 5, 12, 0, 10 - index).toISOString(),
    project: 'sample-app', sprint: 'sprint-0002', task: 'task-001', attempts: index + 1,
    outcome: 'verified', summary: `Naprawa ${index + 1}`, files: ['factory/agents/deployer.md'],
  }));
  entries[0] = {
    ...entries[0], outcome: 'noChange', files: [], problem: 'Podgląd QA odrzucił adres testowego CSV.',
    owner: 'factory', diagnosis: 'Konfiguracja QA wskazuje nieaktualny adres.',
    plan: 'Popraw konfigurację podglądu i powtórz test. ' + 'x'.repeat(100),
  };
  entries[1] = { ...entries[1], outcome: 'failed' };
  entries[2] = { ...entries[2], outcome: 'handedOff', owner: 'project', diagnosis: 'Błąd aplikacji', plan: 'Napraw import.' };
  entries[3] = { ...entries[3], outcome: 'handedOff' };
  entries[4] = { ...entries[4], diagnosis: 'Diagnoza bez planu' };
  entries[5] = { ...entries[5], agent: 'devops', owner: 'factory' };
  const file = join(directory, 'history.json');
  await writeFile(file, JSON.stringify(entries));
  try {
    assert.equal((await rawFetch(api + '/api/self-fix/history')).status, 401);
    const summary = await overview();
    assert.equal(summary.selfFixHistoryCount, entries.length);
    assert.equal(summary.selfFixHistory, undefined);
    const response = await fetch(api + '/api/self-fix/history');
    assert.equal(response.status, 200);
    const history = await response.json();
    assert.equal(history.length, entries.length);
    assert.equal(history[0].summary, entries[0].summary);
    assert.equal(history[0].problem, entries[0].problem);
    assert.equal(history[5].agent, 'devops');
    assert.equal(history[1].problem ?? null, null);
    for (const field of ['diagnosis', 'plan', 'owner']) {
      assert.equal(history[0][field], entries[0][field]);
      assert.equal(history[1][field] ?? null, null);
    }
    assert.deepEqual(history.at(-1).files, entries.at(-1).files);
    if (process.env.PANEL_TEST_BROWSER === '1') {
      const { chromium } = await import('playwright');
      const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
      try {
        const page = await browser.newPage({ viewport: { width: 360, height: 900 } });
        await page.addInitScript(() => {
          Object.defineProperty(navigator, 'clipboard', {
            value: { writeText: async text => { window.copiedSelfFixLog = text; } },
          });
        });
        await gotoAsAdmin(page, api + '/#/self-fix/history');
        const intervention = page.locator('.self-fix-entry-intervention').first();
        await intervention.getByText('Wymaga interwencji', { exact: true }).waitFor();
        await intervention.getByText(entries[0].problem, { exact: true }).waitFor();
        assert.equal(await page.locator('.self-fix-entry-intervention').count(), 2);
        await intervention.getByText('Diagnoza i plan naprawy', { exact: true }).click();
        await intervention.getByText(entries[0].diagnosis, { exact: true }).waitFor();
        await intervention.getByText(entries[0].plan, { exact: true }).waitFor();
        await intervention.getByText('Self Fix · kod fabryki').waitFor();
        const cards = page.locator('.self-fix-entry');
        await cards.nth(5).getByText(/Próba 6 · DevOps/).waitFor();
        await cards.nth(2).getByText(/Zlecono naprawę Architektowi.*decyzja BA/).waitFor();
        await cards.nth(3).getByText('Zlecono wznowienie z uwagami Self Fix').waitFor();
        assert.equal(await cards.nth(3).locator('.self-fix-path').count(), 0);
        await cards.nth(4).getByText('Szczegóły decyzji').click();
        await cards.nth(4).getByText(entries[4].diagnosis).waitFor();
        assert.equal(await cards.nth(4).locator('dt').count(), 1);
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
        await intervention.getByRole('button', { name: 'Kopiuj log' }).click();
        const copied = await page.evaluate(() => window.copiedSelfFixLog);
        assert.ok(copied.includes(entries[0].problem));
        assert.ok(copied.includes(entries[0].diagnosis));
        assert.ok(copied.includes(entries[0].plan));
        assert.ok(copied.includes('Self Fix · kod fabryki'));
        assert.ok(copied.includes(history[0].at));
        assert.ok(copied.includes('Wymaga interwencji'));
      } finally { await browser.close(); }
    }
  } finally { await rm(file, { force: true }); }
});

test('overview, project history, and stale status without a live supervisor', async () => {
  const data = await overview();
  assert.deepEqual(data.agents.map(agent => agent.id).sort(), [
    'architect', 'ba', 'codequality', 'deployer', 'designsystem', 'developer', 'devops', 'factorydeveloper', 'frontenddeveloper', 'loganalyst', 'qa', 'reviewer', 'selffix',
  ]);
  const design = data.agents.find(agent => agent.id === 'designsystem');
  assert.equal(design.name, 'Design System');
  assert.equal(design.hasDefinition, true);
  const frontend = data.agents.find(agent => agent.id === 'frontenddeveloper');
  assert.equal(frontend.hasDefinition, true);
  assert.deepEqual(frontend.profile, { provider: 'example', model: 'react-model', reasoning: 'medium', roleOverride: true });
  assert.deepEqual(frontend.lastRun, { provider: 'example', model: 'previous-react-model', reasoning: 'low', at: frontend.lastRun.at });
  const architect = data.agents.find(agent => agent.id === 'architect');
  assert.equal(architect.profile.model, null);
  assert.equal(architect.profile.reasoning, 'low');
  assert.equal(architect.lastRun.model, 'planning-model');
  assert.equal(architect.lastRun.reasoning, null);
  assert.equal(data.agents.flatMap(a => a.invocations).length, 0);
  assert.equal(data.controlsEnabled, true);
  const listed = data.projects.find(p => p.name === 'sample-app');
  assert.equal(listed.lock, 'free');
  assert.equal(listed.runtime.supervisorAlive, false);
  assert.deepEqual([listed.taskCount, listed.bugCount, listed.sprintCount], [2, 1, 2]);
  assert.equal(listed.usage.totalTokens, 39_660_857);
  assert.equal(listed.usage.costUsd, 17.7987332);
  assert.equal(listed.usagePartial, false);
  const response = await fetch(api + '/api/projects/sample-app');
  assert.equal(response.status, 200);
  const detail = await response.json();
  assert.equal(detail.project.sprintCount, 2);
  assert.deepEqual(detail.usage.total, listed.usage);
  assert.deepEqual(detail.sprints.map(s => s.kind), ['correction', 'mvp']);
  assert.deepEqual(detail.sprints.map(s => s.name), ['Poprawki · Przepływ logowania', 'Logowanie i eksport danych']);
  assert.equal(detail.sprints[0].name, listed.latestSprint.name);
  assert.equal(detail.project.latestSprint.name, listed.latestSprint.name);
  assert.equal(detail.sprints[1].tasks[0].status, 'done');
  assert.deepEqual(detail.board.cards.filter(t => t.column === 'closed').map(t => [t.id, t.title, t.sprintId, t.author]),
    [['task-050', 'Eksport danych', 'sprint-0001', 'Architect']]);
  assert.deepEqual(detail.board.tasks, { open: 1, total: 2, completed: 1 });
  assert.deepEqual(detail.board.bugs, { open: 1, total: 1, completed: 0 });
  assert.deepEqual(detail.project.runtime.links.map(l => [l.kind, l.url]), [
    ['application', 'http://127.0.0.1:5173/'], ['api', 'http://127.0.0.1:5080/api/health'],
  ]);
  assert.equal((await fetch(api + '/api/projects/missing')).status, 404);
  assert.equal((await fetch(api + '/api/missing')).status, 404);
  for (const headers of [{ Host: 'other.example' }, { 'Sec-Fetch-Site': 'cross-site' }]) {
    // fetch() can replace browser-managed headers; use raw HTTP for these checks.
    const status = await new Promise((accept, reject) => get(api + '/api/overview', { headers }, response => {
      response.resume();
      accept(response.statusCode);
    }).once('error', reject));
    assert.equal(status, 403);
  }
});

test('code quality is available on the project and the measured task without exposing other files', async () => {
  const base = api + '/api/projects/sample-app';
  const detail = await (await fetch(base)).json();
  assert.equal(detail.codeQuality.cSharpStatus, 'complete');
  assert.equal(detail.qualityOverview.compilerWarnings, 2);
  assert.equal(detail.architecture, null, 'legacy quality reports do not fabricate measurements');
  assert.equal(detail.qualityOverview.projectReferences, 1);
  assert.deepEqual(detail.qualityOverview.metrics[0], { id: 'CQ001', maximum: 12, findings: 1 });
  assert.equal(detail.qualityOverview.verificationScope, 'history');
  assert.equal(detail.qualityOverview.testDetails[0].cases.passed, 9);
  assert.equal(detail.qualityOverview.snykFindings, null, 'scan error is not zero vulnerabilities');
  assert.equal(detail.qualityOverview.snykSeverityTotals, null);
  assert.deepEqual(detail.qualityOverview.snykProjects, []);
  assert.equal(detail.board.cards.find(card => card.id === 'task-050').codeQuality.findings, 1);
  assert.equal(detail.board.cards.find(card => card.id === 'task-001').codeQuality, null);
  for (const [route, heading] of [['/code-quality', 'Raport projektu'], ['/tasks/task-050/code-quality', 'Raport zadania']]) {
    const response = await fetch(base + route);
    assert.equal(response.status, 200);
    assert.match(response.headers.get('content-type'), /^text\/plain/);
    assert.ok((await response.text()).includes(heading));
  }
  assert.equal((await fetch(base + '/tasks/task-001/code-quality')).status, 404);
});

test('token and cost accounting combines historical Pi and current records once, preserves partial data, and follows appends', async () => {
  const name = 'usage-fixture';
  const dir = join(root, 'projects', name, '.factory');
  const file = join(dir, 'history', 'events.jsonl');
  await mkdir(dirname(file), { recursive: true });
  await writeFile(join(dir, 'state.json'), JSON.stringify({ name, status: 'created', plan: { tasks: [
    { id: 'task-010', title: 'One' }, { id: 'task-011', title: 'Two' }, { id: 'task-012', title: 'No recorded usage' },
  ] }, sprints: [{ id: 'sprint-0001', number: 1, taskIds: ['task-010', 'repair-0001'] }, { id: 'sprint-0002', number: 2, taskIds: ['task-010'] }],
    bugs: [{ id: 'bug-001', taskId: 'task-010', status: 'open' }, { id: 'bug-002', taskId: 'repair-0001', status: 'resolved' }]
  }));
  const get = async () => (await (await fetch(`${api}/api/projects/${name}`)).json());
  const listed = async () => (await overview()).projects.find(p => p.name === name);
  const initial = await listed();
  assert.deepEqual([initial.taskCount, initial.bugCount, initial.sprintCount], [4, 2, 2]);
  assert.equal(initial.openBugs, 1);
  assert.equal(initial.usage.totalTokens, null);
  assert.equal(initial.usage.costUsd, null);
  const row = (kind, taskId, data, invocationId = 'old') => JSON.stringify({ kind, invocationId, taskId, data }) + '\n';
  const raw = (taskId, usage, factoryUsageRecorded, content) => row('pi.event', taskId, { type: 'message_end', factoryUsageRecorded,
    message: { role: 'assistant', usage, content } });
  const current = (taskId, data) => row('token.usage', taskId, { accountingVersion: 1, ...data }, 'retry');
  assert.equal((await get()).usage.total.totalTokens, null);
  const oldUsage = { input: 80, output: 10, cacheRead: 20, cacheWrite: 0, reasoning: 6, totalTokens: 110, cost: { total: 0.0025 } };
  await writeFile(file, row('token.usage', 'task-010', { totalTokens: 110 }) + raw('task-010', oldUsage, undefined, 'private-prompt-output'.repeat(6000))
    + current('task-010', { inputTokens: 4, outputTokens: 6, cacheReadTokens: 10, cacheWriteTokens: 0, reasoningTokens: 3, costUsd: 0.001, costFromProvider: true })
    + raw('task-010', oldUsage, true)
    + current('task-010', { totalTokens: 7 })
    + current('task-011', { totalTokens: 12, costUsd: 0 })
    + raw('planning', { totalTokens: 20, cost: { total: 0.04 } }));
  const result = await get();
  const { total, other, partial } = result.usage;
  assert.deepEqual(total, { records: 5, totalTokens: 169, inputTokens: 84, outputTokens: 16, cacheReadTokens: 30, cacheWriteTokens: 0,
    costUsd: 0.0435, tokenRecords: 5, costRecords: 4, providerCosts: 1 });
  assert.equal(other.costUsd, 0.04);
  assert.equal(other.totalTokens, 20);
  assert.equal(partial, false);
  const cards = Object.fromEntries(result.board.cards.map(c => [c.id, c.usage]));
  assert.equal(cards['task-010'].totalTokens, 137);
  assert.equal(cards['task-010'].costUsd, 0.0035);
  assert.equal(cards['task-010'].costRecords, 2);
  assert.equal(cards['task-011'].costUsd, 0);
  assert.equal(cards['task-012'], null);
  assert.doesNotMatch(JSON.stringify(result), /private-prompt-output/);
  const next = current('task-011', { totalTokens: 5, costUsd: 0.003, costFromProvider: false });
  await appendFile(file, next.slice(0, -4));
  assert.deepEqual((await get()).usage, result.usage);
  await appendFile(file, next.slice(-4));
  const [overviewUpdate, detailUpdate] = await Promise.all([listed(), get()]);
  assert.deepEqual(overviewUpdate.usage, detailUpdate.usage.total);
  assert.equal(overviewUpdate.usage.totalTokens, 174);
  assert.equal(overviewUpdate.usage.costUsd, 0.0465);
  await appendFile(file, '{"kind":"token.usage", malformed}\n');
  assert.equal((await listed()).usagePartial, true);
  assert.equal((await get()).usage.partial, true);
  await writeFile(file, current('task-010', { totalTokens: 44, costUsd: 0.5 }));
  assert.equal((await get()).usage.total.totalTokens, 44);
  assert.equal((await get()).usage.partial, false);
});

async function seedAdr(name) {
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(join(dir, 'history'), { recursive: true });
  await writeFile(join(dir, 'state.json'), JSON.stringify({ name, goal: 'Import danych', status: 'completed', plan: {
    tasks: [{ id: 'task-101', title: 'Import danych', status: 'done' }],
  } }));
  const log = join(dir, 'history', 'events.jsonl');
  const entry = { title: 'Import w tle', context: 'Duże pliki', decision: 'Użyj kolejki', pros: ['Szybsza odpowiedź'],
    cons: ['Dodatkowa usługa'], consequences: 'Monitoruj kolejkę', taskIds: ['task-101', 'unknown'] };
  const row = { agent: 'Architect', kind: 'agent.response', taskId: 'task-101', sprintId: 'sprint-0001',
    at: '2026-12-15T17:02:43Z', invocationId: 'example', data: { status: 'complete', summary: 'private-summary',
      architectureDecisions: [entry, { title: 'incomplete' }, { ...entry, title: 'Kolejność zleceń', decision: 'FIFO', taskIds: [] }] } };
  await writeFile(log, [
    { ...row, invocationId: 'old', taskId: 'planning', data: { status: 'complete', plan: { architecture: 'Pierwszy plan' } } },
    { ...row, agent: 'Developer' }, { ...row, data: { ...row.data, status: 'blocked' } },
    { ...row, data: { ...row.data, messages: [{ to: 'Ba' }] } }, row, row,
  ].map(item => JSON.stringify(item)).join('\n') + '\n');
  return { log, row };
}

test('ADR preserves numbering, projects completed Architect decisions only and links real tasks', async () => {
  const name = 'adr-api';
  const { log, row } = await seedAdr(name);
  const read = async () => (await (await fetch(api + '/api/projects/' + name)).json()).decisions;
  const records = await read();
  assert.deepEqual(records.map(x => x.number), ['ADR-0003', 'ADR-0002', 'ADR-0001']);
  assert.equal(records[0].decision, 'FIFO');
  assert.deepEqual(records[0].taskIds, ['task-101']);
  assert.deepEqual(records[1].taskIds, ['task-101']);
  assert.deepEqual(records[1].pros, ['Szybsza odpowiedź']);
  assert.equal(records[2].archived, true);
  assert.equal(records[2].context, null);
  assert.equal(records[2].decision, 'Pierwszy plan');
  assert.doesNotMatch(JSON.stringify(records), /private-summary|unknown|incomplete/);
  await appendFile(log, JSON.stringify({ ...row, invocationId: 'later', taskId: 'planning',
    data: { status: 'complete', architectureDecisions: [row.data.architectureDecisions[0]] } }) + '\n');
  const updated = await read();
  assert.deepEqual(updated.slice(1), records);
  assert.equal(updated[0].number, 'ADR-0004');
  assert.deepEqual(updated[0].taskIds, ['task-101']);
});

test('review backlog exposes deferred findings without reopening work', async () => {
  const name = 'deferred-ui';
  await seedAdr(name);
  const detail = async () => (await fetch(api + '/api/projects/' + name)).json();
  assert.deepEqual((await detail()).reviewBacklog, []);
  const path = join(root, 'projects', name, '.factory', 'state.json');
  const state = JSON.parse(await readFile(path, 'utf8'));
  state.plan.tasks[0].deferredFindings = [
    { id: 'one', author: 'qa', attempt: 2, at: '2026-12-15T17:02:43Z',
      finding: { severity: 'minor', scope: 'improvement', summary: 'Sortowanie wpisów', evidence: 'Lista ma stałą kolejność.' } },
    { id: 'two', author: 'reviewer', attempt: 3, at: '2026-12-15T17:16:17Z',
      finding: { severity: 'minor', scope: 'outOfScope', summary: 'Eksport danych', evidence: 'Cel obejmuje tylko import <CSV>.' } },
  ];
  await writeFile(path, JSON.stringify(state));
  const result = await detail();
  assert.deepEqual(result.reviewBacklog.map(item => [item.id, item.taskId, item.author, item.attempt]),
    [['two', 'task-101', 'Reviewer', 3], ['one', 'task-101', 'Qa', 2]]);
  assert.equal(result.board.bugs.total, 0);
  assert.equal(result.board.tasks.open, 0);
  if (process.env.PANEL_TEST_BROWSER !== '1') return;
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage({ viewport: { width: 360, height: 900 }, colorScheme: 'dark' });
    await gotoAsAdmin(page, api + '/#/projects/' + name);
    const panel = page.locator('.kanban + .review-backlog');
    await panel.waitFor();
    assert.equal(await panel.evaluate(el => el.open), false);
    await panel.locator(':scope > summary').press('Enter');
    const entry = panel.getByRole('listitem').first();
    for (const label of ['Drobna', 'Poza zakresem', 'próba 3', 'Eksport danych'])
      assert.ok((await entry.innerText()).includes(label));
    await entry.locator('summary').click();
    assert.ok((await entry.innerText()).includes('Cel obejmuje tylko import <CSV>.'));
    assert.ok(await entry.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
    await entry.getByRole('button', { name: 'task-101' }).click();
    await page.locator('.kanban-dialog[open]').waitFor();
    assert.match(await page.locator('#kanban-card-title').innerText(), /Import danych/);
  } finally { await browser.close(); }
});

test('ADR detail after usage, task dialog and mobile layout', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'adr-ui';
  await seedAdr(name);
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const width of [1440, 360]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 360 ? 'dark' : 'light' });
      page.setDefaultTimeout(7500);
      await gotoAsAdmin(page, api + '/#/projects/' + name);
      await page.locator('.usage-panel + .adr-panel > summary').click();
      const item = page.locator('.adr-entry').first();
      await item.locator('summary').click();
      const text = await item.innerText();
      for (const label of ['ADR-0003', 'Kontekst', 'Decyzja', 'Plusy', 'Minusy', 'Konsekwencje', 'Monitoruj kolejkę'])
        assert.ok(text.includes(label), text);
      assert.match(text, /\d\d:\d\d:43/);
      assert.ok(await item.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      await item.getByRole('button', { name: /task-101/ }).click();
      await page.locator('.kanban-dialog[open]').waitFor();
      assert.match(await page.locator('#kanban-card-title').innerText(), /Import danych/);
      await page.keyboard.press('Escape');
      assert.equal(await item.locator('.adr-terms').count(), 0);
      const glossary = page.locator('.domain-glossary');
      await glossary.locator('summary').click();
      assert.match(await glossary.innerText(), /Architekt przygotuje pierwsze pojęcia/);
      assert.equal(await glossary.locator('a').count(), 0);
      await page.close();
    }
  } finally { await browser.close(); }
});

async function seedGlossary(name) {
  const { log, row } = await seedAdr(name);
  const project = join(root, 'projects', name);
  const glossary = { updatedAt: '2026-12-19T13:45:00Z', terms: [
    { term: 'Przesyłka', definition: 'Archiwum plików przekazanych do importu.', aliases: [] },
    { term: 'Zlecenie importu', definition: 'Wniosek o przetworzenie przesyłki.', aliases: ['Import wsadowy'] },
  ] };
  await writeFile(join(project, '.factory', 'history', 'domain-glossary.json'), JSON.stringify(glossary));
  await mkdir(join(project, 'docs'), { recursive: true });
  await writeFile(join(project, 'docs', 'domain-glossary.md'), '# Słownik domenowy\n\n## Zlecenie importu\n');
  await appendFile(log, JSON.stringify({ ...row, invocationId: 'with-term', data: { status: 'complete',
    architectureDecisions: [{ ...row.data.architectureDecisions[0], title: 'Zlecenie importu w tle',
      decision: 'Zlecenie importu trafia do kolejki.', domainTerms: ['Zlecenie importu'] }] } }) + '\n');
  return glossary;
}

test('domain glossary exposes project terms, protected Markdown and ADR references, requires consent', async () => {
  const name = 'domain-api';
  const glossary = await seedGlossary(name);
  const url = api + '/api/projects/' + name;
  assert.equal((await rawFetch(url + '/domain-glossary')).status, 401);
  assert.equal((await fetch(api + '/api/projects/sample-app/domain-glossary')).status, 404);
  const detail = await (await fetch(url)).json();
  assert.deepEqual(detail.domainGlossary.terms, glossary.terms);
  assert.equal(Date.parse(detail.domainGlossary.updatedAt), Date.parse(glossary.updatedAt));
  assert.deepEqual(detail.decisions[0].domainTerms, ['Zlecenie importu']);
  assert.equal(detail.decisions[1].domainTerms, undefined);
  const report = await fetch(url + '/domain-glossary');
  assert.equal(report.status, 200);
  assert.match(report.headers.get('content-type'), /text\/plain/);
  assert.match(await report.text(), /## Zlecenie importu/);
  const denied = await post('/projects/' + name + '/actions', { action: 'glossary', confirmExecution: false });
  assert.equal(denied.status, 400);
  assert.match((await denied.json()).title, /zgoda/);
});

test('domain glossary search, links to decisions and update dialog on desktop and mobile', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'domain-ui';
  const { terms } = await seedGlossary(name);
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const width of [1440, 360]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 360 ? 'dark' : 'light' });
      page.setDefaultTimeout(7500);
      await gotoAsAdmin(page, api + '/#/projects/' + name);
      const panel = page.locator('.domain-glossary');
      await panel.locator('summary').click();
      const search = panel.getByRole('searchbox', { name: 'Szukaj w słowniku' });
      assert.deepEqual(await panel.locator('dt').allTextContents(), terms.map(t => t.term));
      assert.equal(await panel.getByRole('link', { name: 'Otwórz Markdown' }).getAttribute('href'), '/api/projects/' + name + '/domain-glossary');
      assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      if (process.env.PANEL_TEST_SCREENSHOTS) await panel.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'domain-glossary-' + width + '.png') });
      for (const [query, result] of [['przesylka', 'Przesyłka'], ['WNIOSEK', 'Zlecenie importu'], ['wsadowy', 'Zlecenie importu']]) {
        await search.fill(query);
        assert.deepEqual(await panel.locator('dt').allTextContents(), [result]);
        assert.match(await panel.getByRole('status').innerText(), /1 z 2/);
      }
      await search.fill('nieznane');
      assert.match(await panel.getByRole('status').innerText(), /Brak pasujących pojęć/);
      await search.clear();
      await panel.getByRole('button', { name: 'ADR-0004' }).click();
      const entry = page.locator('#decision-ADR-0004');
      await entry.locator('.adr-terms').getByText(terms[1].definition).waitFor();
      assert.equal(await entry.locator('.adr-terms dt').innerText(), terms[1].term);
      assert.ok(await entry.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      if (process.env.PANEL_TEST_SCREENSHOTS) await entry.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'domain-adr-' + width + '.png') });
      await panel.getByRole('button', { name: 'Aktualizuj słownik' }).click();
      const dialog = page.getByRole('dialog', { name: 'Aktualizuj słownik' });
      assert.match(await dialog.innerText(), /nie uruchamia sprintu/);
      const consent = dialog.getByRole('checkbox', { name: /płatne użycie modeli przez Architekta i analityka/ });
      assert.ok(await consent.evaluate(el => el.required && !el.checked));
      await dialog.getByRole('button', { name: 'Anuluj' }).click();
      await page.close();
    }
  } finally { await browser.close(); }
});

const timingMinute = 60_000;
const timingAt = minute => new Date(Date.UTC(2026, 11, 12, 9) + minute * timingMinute).toISOString();

async function seedProjectTiming(name, legacy = false) {
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(join(dir, 'history'), { recursive: true });
  const task = (id, first, last, end, attempts) => ({
    id, title: 'Próba ' + id, status: 'done', attempts,
    ...(!legacy && { startTask: timingAt(first), sessionStart: timingAt(last), sessionEnd: timingAt(end), endTask: timingAt(end) }),
  });
  await writeFile(join(dir, 'state.json'), JSON.stringify({
    name, status: 'completed', plan: { tasks: [
      task('task-101', 0, 60, 75, 2), task('task-102', 10, 10, 40, 1), { id: 'task-103', title: 'Bez startu', status: 'pending' },
    ] },
    bugs: [{ id: 'bug-001', taskId: 'task-101', status: 'resolved', startTask: timingAt(-5), endTask: timingAt(85),
      sessionStart: timingAt(60), sessionEnd: timingAt(75) }],
    sprints: [{ id: 'sprint-0001', number: 1, status: 'completed', taskIds: ['task-101', 'task-102'] },
      { id: 'sprint-0002', number: 2, status: 'completed', taskIds: ['task-101'] }],
  }));
  const event = (minute, taskId, kind, attempts) => JSON.stringify({
    at: timingAt(minute), taskId, kind, agent: 'orchestrator', runId: 'test',
    sprintId: minute < 60 ? 'sprint-0001' : 'sprint-0002', data: { attempts, root: 'private-workspace-path' },
  });
  await writeFile(join(dir, 'history', 'events.jsonl'), [
    event(0, 'task-101', 'task.started', 1), event(10, 'task-102', 'task.started', 1),
    event(20, 'task-101', 'task.failed', 1), event(40, 'task-102', 'task.done'),
    event(60, 'task-101', 'task.started', 2), event(75, 'task-101', 'task.done'),
  ].join('\n') + '\n');
}

async function projectTiming(name) {
  const response = await fetch(api + '/api/projects/' + name);
  assert.equal(response.status, 200);
  return (await response.json()).usage.timing;
}

async function seedCardTiming(name) {
  await seedProjectTiming(name);
  const file = join(root, 'projects', name, '.factory', 'history', 'events.jsonl');
  const rows = (await readFile(file, 'utf8')).trim().split('\n').map(line => JSON.parse(line));
  const event = (minute, kind, data, taskId = 'task-101') => rows.push({
    at: timingAt(minute), taskId, kind, data, invocationId: 'invocation-' + taskId,
    sprintId: minute < 60 ? 'sprint-0001' : 'sprint-0002',
  });
  event(5, 'agent.usage_limit.retry', { retryAt: timingAt(65), waitId: 'first' });
  event(10, 'agent.usage_limit.resumed', { manual: true, waitId: 'first' });
  event(12, 'agent.rate_limit.retry', { delaySeconds: 300 }, 'task-102');
  event(61, 'agent.transport.retry', { delaySeconds: 60 });
  event(62, 'agent.transport.resumed', {});
  event(65, 'agent.usage_limit.retry', { delaySeconds: 3600, waitId: 'second' });
  event(66, 'agent.usage_limit.resumed', { manual: true, waitId: 'first' });
  rows.sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
  await writeFile(file, rows.map(row => JSON.stringify(row)).join('\n') + '\n');
}

test('task timing separates work, breaks, quota and connection waits across attempts', async () => {
  const name = 'timing-cards';
  await seedCardTiming(name);
  const response = await fetch(api + '/api/projects/' + name);
  assert.equal(response.status, 200);
  const { board } = await response.json();
  const one = board.cards.find(c => c.id === 'task-101').timing;
  assert.deepEqual([one.activeMs, one.limitMs, one.transportMs, one.breakMs], [19, 15, 1, 40].map(n => n * timingMinute));
  assert.equal(one.partial, false);
  assert.equal(one.runningAt, null);
  const two = board.cards.find(c => c.id === 'task-102').timing;
  assert.deepEqual([two.activeMs, two.limitMs, two.transportMs, two.breakMs], [25, 5, 0, 0].map(n => n * timingMinute));
  assert.ok(!board.cards.find(c => c.id === 'task-103').timing);
});

test('task timing stops the active clock during a live quota wait, then clips it on interruption', async () => {
  const name = 'timing-pause';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(join(dir, 'history'), { recursive: true });
  const now = Date.now();
  const at = minute => new Date(now + minute * timingMinute).toISOString();
  const task = { id: 'task-101', startTask: at(-3), sessionStart: at(-3), status: 'running', attempts: 1 };
  const save = status => writeFile(join(dir, 'state.json'), JSON.stringify({ name, status, plan: { tasks: [task] } }));
  await save('running');
  const row = (minute, kind, data = {}) => JSON.stringify({ at: at(minute), taskId: task.id, kind, data }) + '\n';
  const file = join(dir, 'history', 'events.jsonl');
  await writeFile(file, row(-3, 'task.started') + row(-2, 'agent.usage_limit.retry', { delaySeconds: 1800, waitId: 'quota' }));
  const clock = async () => (await (await fetch(api + '/api/projects/' + name)).json()).board.cards.find(c => c.id === task.id).timing;
  const active = await clock();
  assert.equal(active.activeMs, timingMinute);
  assert.ok(active.limitMs >= 2 * timingMinute && active.waitingUntil && active.runningAt);
  await appendFile(file, row(0, 'sprint.interrupted', { stoppedAt: at(-1) }));
  Object.assign(task, { status: 'failed', endTask: at(-1), sessionEnd: at(-1) });
  await save('blocked');
  const stopped = await clock();
  assert.equal(stopped.activeMs, timingMinute);
  assert.equal(stopped.limitMs, timingMinute);
  assert.equal(stopped.runningAt, null);
  assert.equal(stopped.waitingUntil, null);
});

test('task timing shown on cards and task details at mobile and desktop widths', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'timing-kanban';
  await seedCardTiming(name);
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const width of [1440, 360]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 360 ? 'dark' : 'light' });
      await gotoAsAdmin(page, api + '/#/projects/' + name);
      const button = page.getByRole('button', { name: 'Więcej o task-101', exact: true });
      const card = page.locator('.kanban-card').filter({ has: button });
      const summary = await card.locator('.kanban-timing').innerText();
      for (const label of ['Czas pracy', 'Limity modelu', 'Łączność', 'Od startu', 'Ostatnia sesja', '00:19:00', '00:01:00', '01:15:00'])
        assert.ok(summary.includes(label), label);
      await button.click();
      const overview = page.locator('.kanban-dialog .ticket-overview');
      assert.match(await overview.innerText(), /00:40:00/);
      assert.ok(await overview.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      await page.close();
    }
  } finally { await browser.close(); }
});

test('project timing counts parallel tasks and retries once, including projects with journal-only timing', async () => {
  for (const legacy of [false, true]) {
    const name = legacy ? 'timing-legacy' : 'timing-current';
    await seedProjectTiming(name, legacy);
    const timing = await projectTiming(name);
    assert.equal(Date.parse(timing.startedAt), Date.parse(timingAt(0)));
    assert.equal(Date.parse(timing.endedAt), Date.parse(timingAt(75)));
    assert.equal(timing.projectMs, 75 * timingMinute);
    assert.equal(timing.sessionMs, (20 + 30 + 15) * timingMinute);
    assert.equal(timing.taskMs, (75 + 30) * timingMinute);
    assert.deepEqual([timing.taskCount, timing.sessionCount, timing.runningCount], [2, 3, 0]);
    assert.equal(timing.partial, false);
    assert.deepEqual(timing.sessions.map(s => [s.taskId, Date.parse(s.startedAt), Date.parse(s.endedAt), s.durationMs]), [
      ['task-101', Date.parse(timingAt(60)), Date.parse(timingAt(75)), 15 * timingMinute],
      ['task-102', Date.parse(timingAt(10)), Date.parse(timingAt(40)), 30 * timingMinute],
      ['task-101', Date.parse(timingAt(0)), Date.parse(timingAt(20)), 20 * timingMinute],
    ]);
    assert.doesNotMatch(JSON.stringify(timing), /private-workspace-path/);
    assert.deepEqual(await projectTiming(name), timing);
  }
});

test('project timing distinguishes missing dates from an active session and stops after completion', async () => {
  const name = 'timing-active';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(dir, { recursive: true });
  const save = (status, task) => writeFile(join(dir, 'state.json'), JSON.stringify({
    name, status, plan: { tasks: [{ id: 'task-101', title: 'Praca', ...task }] },
  }));
  await save('created', { status: 'pending' });
  const empty = await projectTiming(name);
  assert.deepEqual([empty.startedAt, empty.endedAt, empty.projectMs, empty.taskMs, empty.sessionMs], [null, null, null, null, null]);
  assert.deepEqual([empty.taskCount, empty.sessionCount, empty.runningCount, empty.sessions], [0, 0, 0, []]);
  const start = Date.now() - 2 * timingMinute;
  const times = { startTask: new Date(start).toISOString(), sessionStart: new Date(start).toISOString(), attempts: 1 };
  await save('running', { ...times, status: 'running' });
  const active = await projectTiming(name);
  assert.equal(active.runningCount, 1);
  assert.equal(active.sessions[0].endedAt, null);
  for (const value of [active.projectMs, active.taskMs, active.sessionMs, active.sessions[0].durationMs])
    assert.ok(value >= 2 * timingMinute - 1000 && value <= Date.now() - start + 1000, String(value));
  const end = new Date(start + 2 * timingMinute).toISOString();
  await save('completed', { ...times, status: 'done', endTask: end, sessionEnd: end });
  const done = await projectTiming(name);
  assert.equal(done.runningCount, 0);
  assert.deepEqual([done.projectMs, done.taskMs, done.sessionMs], [120000, 120000, 120000]);
});

test('project timing follows interrupted, appended and archived attempts and flags incomplete history', async () => {
  const name = 'timing-archive';
  const dir = join(root, 'projects', name, '.factory');
  const file = join(dir, 'history', 'events.jsonl');
  await mkdir(dirname(file), { recursive: true });
  const state = { name, status: 'blocked', plan: { tasks: [] }, retiredTasks: [
    { task: { id: 'task-101', attempts: 2, status: 'failed' }, retiredAt: timingAt(1550), replacedBy: 'deployment', reason: 'Moved' },
  ] };
  await writeFile(join(dir, 'state.json'), JSON.stringify(state));
  const row = (kind, minute, data = {}) => JSON.stringify({ taskId: 'task-101', kind, at: timingAt(minute), data }) + '\n';
  await writeFile(file, row('task.started', 0) + row('sprint.interrupted', 40, { stoppedAt: timingAt(30) }));
  const partial = await projectTiming(name);
  assert.equal(partial.partial, true);
  assert.equal(partial.attemptCount, 2);
  assert.equal(partial.sessionMs, 30 * timingMinute);
  await appendFile(file, row('task.started', 1500) + row('task.failed', 1510));
  const full = await projectTiming(name);
  assert.equal(full.partial, false);
  assert.deepEqual([full.taskCount, full.sessionCount, full.projectMs, full.taskMs, full.sessionMs],
    [1, 2, 1510 * timingMinute, 1510 * timingMinute, 40 * timingMinute]);
  await writeFile(file, row('task.started', 2) + row('task.done', 12));
  const rotated = await projectTiming(name);
  assert.equal(rotated.sessionCount, 1);
  assert.equal(rotated.projectMs, 10 * timingMinute);
});

test('project timing shows durations and session history on desktop and phone without token records', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'timing-browser';
  await seedProjectTiming(name);
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const width of [1440, 360]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 360 ? 'dark' : 'light' });
      page.setDefaultTimeout(7500);
      await gotoAsAdmin(page, api + '/#/projects/' + name);
      const usage = page.locator('.usage-panel');
      await usage.locator(':scope > summary').click();
      const timing = usage.locator('.usage-timing');
      await timing.waitFor();
      const text = await timing.innerText();
      for (const label of ['Czas projektu', 'Ostatnia sesja', 'Suma sesji', 'Łączny czas zadań'])
        assert.ok(text.includes(label), label);
      for (const value of ['01:15:00', '00:15:00', '01:05:00', '01:45:00']) assert.ok(text.includes(value), value);
      const toggle = usage.getByText(/Historia sesji/).first();
      await toggle.click();
      const history = usage.locator('.usage-sessions');
      await history.waitFor();
      const rows = await history.innerText();
      for (const value of ['task-101', 'task-102', '00:20:00', '00:30:00', '00:15:00']) assert.ok(rows.includes(value), value);
      assert.ok(await usage.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
      await toggle.click();
      await page.close();
    }
    const empty = await browser.newPage();
    await gotoAsAdmin(empty, api + '/#/projects/sample-app');
    await empty.locator('.usage-panel > summary').click();
    await empty.locator('.usage-timing').getByText(/Brak zapisanych czasów zadań/).waitFor({ timeout: 7500 });
  } finally { await browser.close(); }
});

test('factory usage sums project histories once, with separate missing costs and partial reads', async () => {
  const before = await overview();
  const name = 'factory-usage-fixture';
  const dir = join(root, 'projects', name, '.factory');
  const file = join(dir, 'history', 'events.jsonl');
  await mkdir(dirname(file), { recursive: true });
  await writeFile(join(dir, 'state.json'), JSON.stringify({ name, status: 'completed' }));
  assert.deepEqual((await overview()).factoryUsage, before.factoryUsage);
  const row = (taskId, data) => JSON.stringify({ kind: 'token.usage', taskId, data: { accountingVersion: 1, ...data } }) + '\n';
  await writeFile(file, row('planning', { totalTokens: 2000, costUsd: 0.0061 })
    + row('task-001', { totalTokens: 50, costUsd: 0.0061 }) + row('task-001', { totalTokens: 4 }));
  const { factoryUsage: sum } = await overview();
  assert.equal(sum.totalTokens, before.factoryUsage.totalTokens + 2054);
  assert.ok(Math.abs(sum.costUsd - before.factoryUsage.costUsd - 0.0122) < 1e-10);
  assert.equal(sum.records, before.factoryUsage.records + 3);
  assert.equal(sum.tokenRecords, before.factoryUsage.tokenRecords + 3);
  assert.equal(sum.costRecords, before.factoryUsage.costRecords + 2);
  await appendFile(file, '{"kind":"token.usage", malformed}\n');
  assert.equal((await overview()).factoryUsagePartial, true);
  await writeFile(file, row('planning', { totalTokens: 2000, costUsd: 0 }));
  const restored = await overview();
  assert.equal(restored.factoryUsage.costUsd, before.factoryUsage.costUsd);
  assert.equal(restored.factoryUsage.costRecords, before.factoryUsage.costRecords + 1);
  assert.equal(restored.factoryUsagePartial, before.factoryUsagePartial);
});

test('application test report uses the latest final run only, counts the last attempt, and falls back to task evidence without guessing', async () => {
  const { testReport, board } = await (await fetch(api + '/api/projects/sample-app')).json();
  assert.equal(testReport.scope, 'final');
  assert.equal(testReport.sprintId, 'sprint-0001');
  assert.equal(testReport.historical, true);
  assert.equal(testReport.checks, 3);
  assert.equal(testReport.failedChecks, 1);
  assert.equal(testReport.checksWithCases, 2);
  assert.deepEqual(testReport.cases, { passed: 14, failed: 2, notRun: 1 });
  assert.deepEqual(testReport.details.map(c => [c.command, c.workingDirectory, c.exitCode]), [['dotnet', '.', 0], ['npm', 'src/frontend', 1]]);
  assert.doesNotMatch(JSON.stringify(testReport), /private-final-test|assertion failed/);
  assert.deepEqual(board.bugs, { open: 1, total: 1, completed: 0 });

  const name = 'test-evidence-only';
  const project = join(root, 'projects', name, '.factory');
  await mkdir(project, { recursive: true });
  const stub = { name, status: 'created' };
  await writeFile(join(project, 'state.json'), JSON.stringify(stub));
  const get = async () => (await (await fetch(`${api}/api/projects/${name}`)).json()).testReport;
  assert.equal(await get(), null);
  const check = { command: { fileName: 'dotnet', arguments: ['test'], workingDirectory: '.' }, at: testReport.at, exitCode: 1, output: 'Process interrupted' };
  await writeFile(join(project, 'state.json'), JSON.stringify({ ...stub, sprints: [{ id: 'sprint-0001', number: 1, status: 'blocked', kind: 'correction',
    report: { tasks: [{ id: 'task-001', status: 'failed', execution: { checks: [check] } }] } }] }));
  const fallback = await get();
  assert.equal(fallback.scope, 'tasks');
  assert.equal(fallback.sprintId, 'sprint-0001');
  assert.equal(fallback.historical, false);
  assert.equal(fallback.failedChecks, 1);
  assert.equal(fallback.cases, null);
  assert.equal(fallback.details[0].cases, null);
});

async function seedScenarioReport() {
  const name = 'scenario-report';
  const base = join(root, 'projects', name, '.factory');
  const history = join(base, 'history');
  await mkdir(history, { recursive: true });
  const criteria = ['Zapisane zadanie pozostaje po odświeżeniu listy.', 'Lista pokazuje wyłącznie otwarte zadania.',
    'Pusta nazwa nie pozwala dodać zadania.', 'Użytkownik może usunąć zadanie.', 'Można zmienić kolejność zadań.'];
  const checkAt = '2026-12-10T10:20:30Z';
  await writeFile(join(base, 'state.json'), JSON.stringify({
    name, status: 'planned', goal: 'Lista zadań', plan: { architecture: 'Demo', tasks: [
      { id: 'task-101', title: 'Zarządzanie zadaniami', status: 'done', acceptanceCriteria: criteria },
    ] },
    sprints: [{ id: 'sprint-0001', number: 1, status: 'completed', taskIds: ['task-101'], checks: [
      { testRunId: 'regression', testRunComplete: true, command: {fileName: 'node', arguments: ['private-argument']}, at: checkAt, output: 'private-output', exitCode: 0 },
    ] }, {id: 'sprint-0002', number: 2, status: 'blocked', taskIds: []}],
  }));
  const names = ['Dodanie zadania', 'Filtrowanie według statusu', 'Walidacja pustej nazwy', 'Usunięcie zadania'];
  const descriptions = ['Użytkownik dodaje zadanie i po odświeżeniu widzi je na liście.',
    'Po wybraniu filtra „Otwarte” ukończone zadania znikają z listy.', 'Formularz z pustą nazwą wyświetla komunikat o błędzie.',
    'Po potwierdzeniu usunięcia zadanie znika z listy.'];
  const scenario = (i, status, at) => ({
    id: 'pw-' + i, status, at, title: names[i], description: descriptions[i], file: 'tests/browser/tasks.spec.ts',
    project: 'chromium', requirementId: 'task-101#' + (i + 1), durationMs: [1380, 2250, 552, 0][i],
    attempts: (status === 'flaky' ? ['failed','passed'] : [status]).map((outcome, index) =>
      ({ at: new Date(Date.parse(at) - (status === 'flaky' && !index ? 1800 : 0)).toISOString(), status: outcome, durationMs: 412 })),
    error: 'private-exception', attachments: ['private-token'],
  });
  const run = (id, scope, complete, at, statuses) => ({
    id, scope, complete, at, sprintId: id === 'partial' || id === 'recent-qa' ? 'sprint-0002' : 'sprint-0001',
    taskId: scope === 'qa' ? 'task-101' : null,
    checks: [
      ...(id === 'regression' ? [{ command: 'dotnet', workingDirectory: '.', at, exitCode: 0, cases: { passed: 5, failed: 0, notRun: 0 }, scenarios: [] }] : []),
      { command: 'npm', arguments: ['private-argument'], workingDirectory: 'tests/browser', at, exitCode: statuses.includes('failed') ? 1 : 0,
        scenarios: statuses.map((s, i) => scenario(i, s, at)), output: 'private-output' },
    ],
  });
  const full = run('regression', 'final', true, checkAt, ['passed','flaky','failed','skipped']);
  await writeFile(join(history, 'last-full-test-run.json'), JSON.stringify(full));
  await writeFile(join(history, 'test-runs.jsonl'), [
    run('prior-qa', 'qa', true, '2026-12-08T09:30:02Z', ['failed','passed']),
    full,
    run('recent-qa', 'qa', true, '2026-12-11T13:08:59Z', ['passed', 'passed', 'passed']),
    run('partial', 'final', false, '2026-12-11T13:21:17Z', ['passed']),
  ].map(row => JSON.stringify(row)).join('\n') + '\n');
  return name;
}

test('scenario report retains last full run, links requirements and shows failed attempts without private logs', async () => {
  const name = await seedScenarioReport();
  const url = api + '/api/projects/' + name;
  const { testReport: report } = await (await fetch(url)).json();
  assert.equal(report.id, 'regression');
  assert.deepEqual(report.runs.map(run => run.id), ['partial','recent-qa','regression','prior-qa']);
  assert.deepEqual(report.cases, {passed:7, failed:1, notRun:1});
  assert.deepEqual(report.unitIntegration.cases, {passed:5, failed:0, notRun:0});
  assert.equal(report.unitIntegration.checks, 1);
  assert.equal(report.unitIntegration.failedChecks, 0);
  assert.deepEqual(report.unitIntegration.details.map(check => check.command), ['dotnet']);
  assert.equal(report.runs[0].unitIntegration, null);
  assert.equal(report.runs[1].unitIntegration, null);
  assert.equal(report.requirements.length, 5);
  assert.equal(report.requirements[1].id, report.scenarios[1].requirementId);
  assert.deepEqual(report.scenarios[1].attempts.map(item => item.status), ['failed','passed']);
  assert.equal(report.runs[1].scope, 'qa');
  assert.equal(report.runs[1].checks, 0);
  assert.doesNotMatch(JSON.stringify(report), /private-/);
  const history = join(root, 'projects', name, '.factory/history');
  await writeFile(join(history, 'test-runs.jsonl'), '{invalid}\n');
  const {testReport: recovered} = await (await fetch(url)).json();
  assert.equal(recovered.id, 'regression');
  assert.equal(recovered.historyPartial, true);
  assert.equal(recovered.scenarios.length, 4);
  const recent = report.runs.find(run => run.id === 'recent-qa');
  const other = Array.from({length: 35}, (_, i) => {
    const at = new Date(Date.UTC(2026, 11, 12, 12, i)).toISOString();
    return { id: 'check-' + i, at, scope: 'tasks', complete: true, taskId: 'task-101',
      checks: [{ command: 'dotnet', workingDirectory: '.', exitCode: 0, at, cases: { passed: 5, failed: 0, notRun: 0 }, scenarios: [] }] };
  });
  const qa = { ...recent, checks: [{ command: 'Playwright', workingDirectory: '.', exitCode: 0, at: recent.at, scenarios: recent.scenarios }] };
  await writeFile(join(history, 'test-runs.jsonl'), [qa, ...other].map(row => JSON.stringify(row)).join('\n') + '\n');
  const {testReport: longHistory} = await (await fetch(url)).json();
  assert.equal(longHistory.historyPartial, true);
  assert.equal(longHistory.runs.length, 30);
  assert.equal(longHistory.id, 'regression');
  assert.equal(longHistory.runs[0].id, 'check-34');
  assert.deepEqual(longHistory.runs.slice(-2).map(run => run.id), ['recent-qa', 'regression']);
  const mixed = {id:'mixed-run', scope:'tasks', at:recent.at, complete:true, checks:[
    {command:'npm', workingDirectory:'.', at:recent.at, exitCode:1, cases:{passed:8, failed:1, notRun:1}, hasPlaywright:true,
      unitIntegrationCases:{passed:5, failed:1, notRun:1}, scenarios:recent.scenarios},
    {command:'npm', workingDirectory:'.', at:recent.at, exitCode:0, cases:{passed:3, failed:0, notRun:0}, hasPlaywright:true, scenarios:[]},
  ]};
  await writeFile(join(history, 'test-runs.jsonl'), JSON.stringify(mixed) + '\n');
  const {testReport: separated} = await (await fetch(url)).json();
  const split = separated.runs.find(run => run.id === 'mixed-run').unitIntegration;
  assert.equal(split.checks, 1);
  assert.equal(split.failedChecks, 1);
  assert.deepEqual(split.cases, {passed:5, failed:1, notRun:1});
});

test('projects follow last agent activity in the table, search and five recent links', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const data = await overview();
    const sample = data.projects.find(p => p.name === 'sample-app');
    const project = (name, day) => ({
      ...sample, name, displayName: name,
      updatedAt: new Date(Date.UTC(2026, 0, 10 - day)).toISOString(),
      lastAgentActivityAt: day ? new Date(Date.UTC(2026, 0, day)).toISOString() : null,
    });
    data.projects = [
      project('alpha', 0), project('team-b', 5), project('old', 1), project('team-c', 2),
      project('zeta', 6), project('team-a', 5), project('omega', 3),
    ];
    const page = await browser.newPage({ viewport: { width: 1440, height: 950 } });
    page.setDefaultTimeout(7500);
    await page.route('**/api/overview', route => route.fulfill({ json: data }));
    await gotoAsAdmin(page, api + '/#/projects');
    const rows = page.locator('.project-table tbody .project-name');
    const recent = page.locator('.recent-projects .recent-name');
    const ordered = ['zeta', 'team-a', 'team-b', 'omega', 'team-c', 'old', 'alpha'];
    await rows.first().waitFor();
    assert.deepEqual(await rows.allTextContents(), ordered);
    assert.deepEqual(await recent.allTextContents(), ordered.slice(0, 5));

    const search = page.getByRole('searchbox', { name: 'Szukaj projektu' });
    await search.fill('team-');
    assert.deepEqual(await rows.allTextContents(), ['team-a', 'team-b', 'team-c']);
    assert.deepEqual(await recent.allTextContents(), ordered.slice(0, 5));
    await search.clear();
    data.projects[0].lastAgentActivityAt = '2026-01-07T00:00:00Z';
    await page.locator('.refresh').click();
    await rows.first().filter({ hasText: 'alpha' }).waitFor();
    assert.deepEqual(await rows.allTextContents(), ['alpha', ...ordered.slice(0, -1)]);
    assert.deepEqual(await recent.allTextContents(), ['alpha', ...ordered.slice(0, 4)]);
  } finally { await browser.close(); }
});

test('project progress combines board tasks and bugs in the table and sidebar', async () => {
  const name = 'progress-sample';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(dir, { recursive: true });
  const state = { name, status: 'planned', updatedAt: new Date().toISOString(),
    plan: { tasks: Array.from({length:17}, (_,i) => ({id:'task-'+(100+i),title:'Task '+i,status:i<11?'done':'pending'})) },
    bugs: Array.from({length:12}, (_,i) => ({id:'bug-'+(100+i),title:'Bug '+i,taskId:'task-100',description:'Issue',status:i<11?'resolved':'open'})) };
  state.bugs.push({...state.bugs[0], id:'bug-999', mergedIntoBugId:'bug-100'});
  const write = () => writeFile(join(dir,'state.json'), JSON.stringify(state));
  await write();
  const data = await overview();
  assert.deepEqual(data.agentActivity.progress[name], {completed:22,total:29});
  const board = (await (await fetch(api+'/api/projects/'+name)).json()).board;
  assert.equal(board.tasks.completed+board.bugs.completed,22);
  assert.equal(board.tasks.total+board.bugs.total,29);
  state.plan.tasks = []; state.bugs = []; await write();
  assert.deepEqual((await overview()).agentActivity.progress[name], {completed:0,total:0});
  if (process.env.PANEL_TEST_BROWSER !== '1') return;
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({executablePath:process.env.PANEL_TEST_CHROMIUM || undefined});
  try {
    const page = await browser.newPage({viewport:{width:1440,height:950}});
    page.setDefaultTimeout(7500);
    data.projects.find(p=>p.name===name).lastAgentActivityAt='2099-01-01T00:00:00Z';
    await page.route('**/api/overview',route=>route.fulfill({json:data}));
    await gotoAsAdmin(page,api+'/#/projects');
    const table = page.locator('.project-table tr').filter({hasText:name}).locator('.project-progress');
    const side = page.locator('.recent-projects a').filter({hasText:name}).locator('.project-progress');
    for (const [completed,total,label] of [[22,29,'75,9%'],[0,29,'0%'],[29,29,'100%'],[0,0,'—']]) {
      data.agentActivity.progress[name]={completed,total};
      await page.locator('.refresh').click();
      await table.getByText(label,{exact:true}).waitFor();
      assert.equal(await side.textContent(),label);
      assert.ok(await side.evaluate(e=>e.scrollWidth<=e.clientWidth+1));
    }
  } finally {await browser.close();}
});

test('project disk usage is independent, expandable and scoped to the current project', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage({ viewport: {width: 1440, height: 900} });
    page.setDefaultTimeout(15000);
    await page.clock.install();
    const detail = await (await fetch(api + '/api/projects/sample-app')).json();
    const sample = { totalBytes: 1536 * 1024 ** 2, projectBytes: 512 * 1024 ** 2, workspaceBytes: 1024 ** 3,
      sampledAt: '2026-12-28T12:23:00Z', estimated: false, partial: false };
    let response = { json: sample }, count = 0;
    await page.route('**/api/projects/sample-app/disk-usage', route => {
      count++;
      return route.fulfill(response);
    });
    await page.route('**/api/projects/other-app', route => route.fulfill({ json: {
      ...detail, project: {...detail.project, name:'other-app'} } }));
    await page.route('**/api/projects/other-app/disk-usage', route => route.fulfill({status:503, json:{title:'Unavailable'}}));
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    const state = page.locator('section').filter({ has: page.getByRole('heading', {name:'Stan projektu'}) });
    const row = state.locator('.project-disk');
    const summary = row.locator('summary');
    await summary.getByText('1,5 GiB').waitFor();
    assert.match(await summary.innerText(), /Miejsce na dysku/);
    assert.equal(await row.locator('dl').isVisible(), false);
    await summary.press('Enter');
    await row.getByText('Pliki projektu i historia').waitFor();
    assert.deepEqual(await row.locator('dd').allTextContents(), ['512 MiB', '1 GiB']);
    assert.equal(await row.locator('time').getAttribute('datetime'), sample.sampledAt);
    assert.match(await row.innerText(), /Bez wolumenów zewnętrznych/);
    await page.clock.fastForward(10_000);
    assert.equal(count, 1, 'regular project polling must not scan the disk');
    response = { json: { ...sample, partial:true, estimated:true } };
    await page.clock.fastForward(60_000);
    await summary.getByText('Niepełne dane').waitFor();
    assert.match(await summary.innerText(), /Szacunek/);
    await page.setViewportSize({width:320, height:850});
    await page.getByRole('button', {name:'Motyw ciemny',exact:true}).click();
    assert.ok(await row.evaluate(el => el.scrollWidth <= el.clientWidth + 1 && el.getBoundingClientRect().right <= innerWidth));
    response = { status:503, json:{title:'Unavailable'} };
    await page.clock.fastForward(60_000);
    await summary.getByText('Poprzedni pomiar').waitFor();
    assert.match(await summary.innerText(), /1,5 GiB/);
    await page.goto(api + '/#/projects/other-app');
    await row.getByText('Dane niedostępne').waitFor();
    assert.doesNotMatch(await row.innerText(), /1,5 GiB|0 B/);
  } finally { await browser.close(); }
});

test('agent waits replace misleading retry status and clear on recovery', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const data = await overview();
    assert.ok(Array.isArray(data.agentActivity.projects), 'native overview must include agent activity');
    const project = data.projects.find(p => p.name === 'sample-app');
    const now = '2026-12-13T23:12:14.000Z';
    Object.assign(project, {lock: 'held', status: 'planned', activeSprintId: null, updatedAt: now});
    data.jobs = [{project: project.name, action: 'retry', status: 'running', startedAt: now, id: 'testing', step: 'retry'}];
    const wait = {id: 'i1', role: 'architect', reason: 'usageLimit', taskId: 'sprint-planning', at: now,
      retryAt: '2026-12-14T00:12:14.000Z', retry: 1, maxRetries: 1};
    const activity = {project: project.name, active: [], lastAt: now, waits: [wait]};
    data.agentActivity = {sampledAt: now, unavailable: [], projects: [activity]};
    const page = await browser.newPage({ viewport: {width: 1440, height: 900} });
    page.setDefaultTimeout(7500);
    await page.route('**/api/overview', route => route.fulfill({ json: data }));
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    const warning = page.locator('.agent-warning');
    await warning.waitFor();
    assert.match(await warning.innerText(), /Architekt · Planowanie sprintu/);
    assert.equal(await warning.locator('time').innerText(), '01:12:14');
    assert.match(await page.locator('.project-head-actions').innerText(), /Czeka na limit/);
    const resume = warning.getByRole('button', {name:'Wznów teraz', exact:true});
    assert.equal(await resume.count(), 0, 'legacy waits have no signal token');
    assert.match(await warning.innerText(), /Ręczne wznowienie będzie dostępne od następnego uruchomienia fabryki/);
    const first = 'a'.repeat(32), second = 'b'.repeat(32);
    Object.assign(wait, {waitId:first, retryAt:'2026-12-13T23:42:14.000Z', maxRetries:24});
    data.controlsEnabled = false;
    await page.locator('.refresh').click();
    await warning.getByText('za 30 min 0 s').waitFor();
    assert.equal(await resume.count(), 0, 'read-only controls');
    assert.doesNotMatch(await warning.innerText(), /Ręczne wznowienie/);
    data.controlsEnabled = true;
    await page.locator('.refresh').click();
    await resume.waitFor();
    assert.ok(await warning.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
    await page.setViewportSize({width: 360, height: 820});
    await page.getByRole('button', {name:'Motyw ciemny',exact:true}).click();
    assert.ok(await warning.evaluate(el => el.scrollWidth <= el.clientWidth + 1 && el.getBoundingClientRect().right <= innerWidth));
    const requests = [];
    await page.route('**/api/projects/sample-app/usage-limit/resume', async route => {
      const request = route.request();
      requests.push([request.method(), request.headers()['x-factory-request'], request.postDataJSON()]);
      await route.fulfill(requests.length === 1 ? {status:202, json:{accepted:true}} : {status:409, json:{title:'Nieaktualne'}});
    });
    await resume.evaluate(button => {button.click(); button.click();});
    await page.getByText('Zlecono ponowienie wywołania').waitFor();
    assert.ok(await warning.getByRole('button', {name:'Zlecono'}).isDisabled());
    assert.deepEqual(requests, [['POST', '1', {waitId:first}]]);
    await page.setViewportSize({width: 1440, height: 900});
    Object.assign(wait, {waitId:second, retry:2});
    await page.locator('.refresh').click();
    await resume.click();
    await page.getByText('Oczekiwanie już się zakończyło').waitFor();
    assert.ok(await warning.getByRole('button', {name:'Nieaktualne'}).isDisabled());
    assert.deepEqual(requests, [['POST', '1', {waitId:first}], ['POST', '1', {waitId:second}]]);
    data.agentActivity.sampledAt = '2026-12-14T00:13:14.000Z';
    await page.locator('.refresh').click();
    await page.getByText('Termin próby minął.', {exact: false}).waitFor();
    assert.equal(await warning.getByRole('button').count(), 0);
    activity.waits = [];
    await page.locator('.refresh').click();
    await page.getByText('Brak aktywności agentów od', {exact: false}).waitFor();
    activity.lastAt = data.agentActivity.sampledAt;
    await page.locator('.refresh').click();
    await warning.waitFor({state:'detached'});
    activity.active = [{role:'architect', id:'p1', project:project.name, taskId:'sprint-planning',
      startedAt:'2026-12-14T00:12:04.000Z', lastAt:activity.lastAt}];
    await page.locator('.refresh').click();
    await page.getByText('Architekt · 1 min 10 s').waitFor();
    assert.match(await page.locator('.project-head-actions').innerText(), /Planowanie sprintu/);
    activity.waits = [{...wait, reason:'rateLimit', role:'qa', taskId:'task-101', retryAt:'2026-12-14T00:13:44.000Z'}];
    activity.active = [{role:'developer',id:'i2',project:project.name,lastAt:activity.lastAt}];
    await page.goto(api + '/#/projects');
    await page.locator('.refresh').click();
    await warning.getByText('sample-app').waitFor();
    await warning.getByText(/HTTP 429/).waitFor();
    assert.match(await warning.innerText(), /HTTP 429/);
    assert.match(await warning.innerText(), /QA · task-101/);
    await page.getByText('Część agentów czeka', {exact:true}).waitFor();
    activity.waits[0].reason = 'providerOverloaded';
    await page.locator('.refresh').click();
    await warning.getByText(/Dostawca modelu jest chwilowo przeciążony/).waitFor();
    assert.doesNotMatch(await warning.innerText(), /HTTP 429/);
    await warning.getByRole('link').click();
    assert.ok(page.url().endsWith('#/projects/sample-app'));
    await warning.getByText(/Dostawca modelu jest chwilowo przeciążony/).waitFor();
    assert.equal(await warning.getByRole('button').count(), 0);
  } finally { await browser.close(); }
});

test('portal themes follow system until selected and persist across login, navigation, reload and other tabs', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  const button = (page, mode) => page.getByRole('button', { name: mode === 'dark' ? 'Motyw ciemny' : 'Motyw jasny', exact: true });
  const check = async (page, mode) => {
    await page.waitForFunction(mode => document.documentElement.dataset.theme === mode && getComputedStyle(document.documentElement).colorScheme === mode, mode);
    assert.equal(await button(page, mode).getAttribute('aria-pressed'), 'true');
    assert.equal(await button(page, mode === 'dark' ? 'light' : 'dark').getAttribute('aria-pressed'), 'false');
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
  };
  const capture = async (page, name) => {
    if (!process.env.PANEL_THEME_PREVIEW) return;
    await page.evaluate(() => document.fonts.ready);
    await page.screenshot({path:join(process.env.PANEL_THEME_PREVIEW, name + '-' + page.viewportSize().width + '.png')});
  };
  try {
    const name = await seedScenarioReport();
    for (const width of [1440, 390, 320]) {
      const context = await browser.newContext({ viewport: {width, height: 900}, colorScheme: 'dark', reducedMotion:'reduce' });
      const page = await context.newPage();
      const errors = [];
      page.on('pageerror', err => errors.push(err.message));
      page.setDefaultTimeout(6500);
      await page.goto(api);
      await page.locator('#auth-title').waitFor();
      await check(page, 'dark');
      await capture(page, 'login');
      await page.emulateMedia({colorScheme:'light'});
      await check(page, 'light');
      await button(page, 'dark').press('Enter');
      await check(page, 'dark');
      await gotoAsAdmin(page);
      await page.locator('.stats').waitFor();
      await check(page, 'dark');
      await capture(page, 'overview');
      const surface = elem => elem.evaluate(node => getComputedStyle(node).backgroundColor);
      const dark = await surface(page.locator('.sidebar'));
      assert.equal(dark, 'rgb(21, 31, 48)');
      await page.getByRole('button', {name:'Nowy projekt', exact:true}).click();
      await page.getByRole('dialog').waitFor();
      assert.equal(await surface(page.getByRole('dialog')), dark);
      await page.keyboard.press('Escape');
      await page.getByRole('dialog').waitFor({state:'hidden'});
      await page.goto(api + '/#/projects/' + name);
      await page.locator('.kanban').waitFor();
      await check(page, 'dark');
      assert.equal(await surface(page.locator('.quality-panel')), dark);
      await page.locator('.requirements-panel > summary').click();
      await page.locator('.req-toggle').first().click();
      await page.locator('.scenario-report > summary').click();
      await page.locator('.test-scenario').first().waitFor();
      await page.locator('.scenario-report').evaluate(el => el.scrollIntoView({block:'start'}));
      await capture(page, 'scenarios');
      await button(page, 'light').click();
      await check(page, 'light');
      assert.equal(await surface(page.locator('.quality-panel')), 'rgb(255, 255, 255)');
      assert.equal(await page.locator('.test-scenario').count(), 4);
      assert.equal(await page.locator('.req-toggle').first().getAttribute('aria-expanded'), 'true');
      await page.emulateMedia({colorScheme:'dark'});
      await page.reload();
      await page.locator('.kanban').waitFor();
      await check(page, 'light');
      const other = await context.newPage();
      await other.goto(api + '/#/agents');
      await other.locator('.network').waitFor();
      await check(other, 'light');
      await button(other, 'dark').click();
      await check(page, 'dark');
      await capture(other, 'agents');
      await page.goto(api + '/#/settings');
      await page.locator('.settings-panel').first().waitFor();
      await check(page, 'dark');
      await page.goto(api + '/#/self-fix/history');
      await page.getByRole('heading', { name:'Historia Self Fix' }).waitFor();
      await check(page, 'dark');
      assert.deepEqual(errors, []);
      await context.close();
    }
    const blocked = await browser.newPage({colorScheme:'light'});
    await blocked.addInitScript(() => Object.defineProperty(window, 'localStorage', { get() { throw new DOMException('Denied', 'SecurityError'); } }));
    await blocked.goto(api);
    await button(blocked, 'dark').click();
    await check(blocked, 'dark');
  } finally { await browser.close(); }
});

test('scenario report browser: full regression, QA, history, filters, percentages and requirement gaps', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const name = await seedScenarioReport();
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const width of [1440,390,320]) {
      const page = await browser.newPage({viewport: {width,height:1000}});
      const errors = [];
      page.on('pageerror', err => errors.push(err.message));
      page.setDefaultTimeout(7500);
      await gotoAsAdmin(page, api + '/#/projects/' + name);
      const panel = page.locator('.scenario-report');
      const unit = page.locator('.test-report');
      await unit.locator(':scope > summary').click();
      await unit.getByRole('heading', { name: 'Ostatni pełny przebieg' }).waitFor();
      assert.equal(await unit.locator('.test-pass-rate').textContent(), '100%');
      assert.equal(await unit.locator('.test-report-table').evaluate(el => el.scrollWidth <= el.clientWidth + 1), true);
      assert.equal(await unit.locator('tbody tr').count(), 1);
      assert.match(await unit.locator('tbody').innerText(),/dotnet/);
      assert.equal(await unit.locator('.test-scenario').count(), 0);
      await panel.locator(':scope > summary').press('Enter');
      await panel.getByRole('heading', { name: 'Ostatnie wyniki scenariuszy' }).waitFor();
      const selector = panel.getByLabel('Wybierz przebieg E2E');
      assert.equal(await selector.inputValue(), '');
      assert.equal(await panel.locator('.test-pass-rate').textContent(), '100%');
      const rows = panel.locator('.test-scenario');
      await rows.first().waitFor();
      assert.equal(await rows.count(), 4);
      assert.equal(Date.parse(await rows.first().locator('.test-scenario-name time').getAttribute('datetime')), Date.parse('2026-12-11T13:21:17Z'));
      assert.equal(await rows.first().locator('.test-spark i').count(), 4);
      await selector.selectOption('regression');
      await panel.getByRole('heading', { name: 'Ostatni pełny przebieg' }).waitFor();
      assert.equal(await panel.locator('.test-pass-rate').textContent(), '66,7%');
      assert.equal(await panel.locator('.scenario-outcomes .scenario-bar span').count(), 4);
      assert.equal(await rows.first().locator('.test-spark [data-selected="true"]').count(), 1);
      assert.match(await panel.locator('.scenario-coverage').innerText(), /3 z 5/);
      assert.equal(await unit.locator('.test-pass-rate').textContent(), '100%');
      assert.equal(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1), true);
      await rows.nth(1).locator('summary').click();
      await panel.getByText('Próba 1').waitFor();
      await panel.getByText('Próba 2').waitFor();
      await panel.getByText('Lista pokazuje wyłącznie otwarte zadania.', {exact:true}).waitFor();
      assert.equal(await panel.locator('.test-timeline > li').count(), 3);
      if (process.env.PANEL_REPORT_PREVIEW) {
        await page.evaluate(() => document.fonts.ready);
        await panel.screenshot({path:join(process.env.PANEL_REPORT_PREVIEW, 'raport-' + width + '.png')});
      }
      await panel.getByRole('button',{name:'Niezaliczone',exact:true}).click();
      assert.equal(await rows.count(), 1);
      await rows.first().getByText('Walidacja pustej nazwy').waitFor();
      await panel.getByRole('button',{name:'Z historią błędów'}).click();
      assert.equal(await rows.count(), 3);
      await panel.getByRole('searchbox').fill('task-101#1');
      assert.equal(await rows.count(), 1);
      await rows.first().locator('summary').click();
      await panel.locator('.test-timeline time[datetime^="2026-12-08"]').first().waitFor();
      await panel.locator('.test-criteria > summary').click();
      await panel.getByText('Można zmienić kolejność zadań.', {exact:true}).waitFor();
      await selector.selectOption('recent-qa');
      assert.equal(await panel.locator('.test-pass-rate').textContent(), '100%');
      assert.equal(await panel.locator('.test-checks').count(), 0);
      await selector.selectOption('partial');
      assert.match(await panel.locator('.test-run-head h3').textContent(),/niepełny/);
      assert.equal(await rows.count(), 1);
      await selector.selectOption('');
      assert.equal(await rows.count(), 4);
      assert.equal(await unit.locator('tbody tr').count(), 1);
      assert.deepEqual(errors, []);
      await page.close();
    }
  } finally { await browser.close(); }
});

const severityCounts = (critical, high, medium, low) => ({ critical, high, medium, low, unspecified: 0 });
const scanProjects = [
  { name: 'backend-api', manifest: 'src/backend/Backend.csproj', severity: severityCounts(1, 2, 0, 0) },
  { name: 'web-app', manifest: 'src/frontend/package-lock.json', severity: severityCounts(1, 0, 3, 4) },
  { name: 'worker', manifest: 'src/worker/Worker.csproj', severity: severityCounts(0, 0, 0, 0) },
];
async function seedSnykReport(name, snyk) {
  const project = join(root, 'projects', name);
  const at = new Date().toISOString();
  await mkdir(join(project, '.factory'), { recursive: true });
  await mkdir(join(project, 'docs', 'quality'), { recursive: true });
  await writeFile(join(project, '.factory', 'state.json'), JSON.stringify({ name, status: 'created',
    codeQuality: { path: 'docs/quality/code-quality.md', at, findings: 0, compilerErrors: 0, cSharpStatus: 'notApplicable', snykStatus: snyk.status } }));
  await writeFile(join(project, 'docs', 'quality', 'code-quality.json'), JSON.stringify({ at, snyk }));
  const response = await fetch(api + '/api/projects/' + name);
  assert.equal(response.status, 200);
  return (await response.json()).qualityOverview;
}

test('bug usage counts only Pi records uniquely attributable to one active bug', async () => {
  const project = 'bug-usage';
  const directory = join(root, 'projects', project, '.factory', 'history');
  await mkdir(directory, { recursive: true });
  await writeFile(join(directory, '..', 'state.json'), JSON.stringify({ name: project, status: 'blocked',
    plan: { tasks: [{ id: 'task-101', title: 'Fix', status: 'failed' }] },
    bugs: [{ id: 'bug-0001', taskId: 'task-101', title: 'First', status: 'open' },
      { id: 'bug-0002', taskId: 'task-101', title: 'Second', status: 'open' }] }));
  const event = (kind, data) => ({ kind, taskId: 'task-101', data });
  const usage = (totalTokens, costUsd) => event('token.usage', { accountingVersion: 1, source: 'assistant', totalTokens, costUsd });
  const rows = [usage(100, 0.1), event('bug.inprogress', { id: 'bug-0001' }), usage(200, 0.2),
    event('bug.inprogress', { id: 'bug-0002' }), usage(300, 0.3),
    event('bug.open', { id: 'bug-0001' }), usage(400, 0.4), event('bug.open', { id: 'bug-0002' })];
  await writeFile(join(directory, 'events.jsonl'), rows.map(row => JSON.stringify(row)).join('\n') + '\n');
  const response = await fetch(api + '/api/projects/' + project);
  assert.equal(response.status, 200);
  const data = await response.json();
  const first = data.board.cards.find(card => card.id === 'bug-0001');
  const second = data.board.cards.find(card => card.id === 'bug-0002');
  assert.equal(first.usage.totalTokens, 200);
  assert.equal(first.usage.costUsd, 0.2);
  assert.equal(second.usage.totalTokens, 400);
  assert.equal(second.usage.costUsd, 0.4);
  assert.equal(data.usage.total.totalTokens, 1000);
  assert.equal(data.board.cards.find(card => card.id === 'task-101').usage.totalTokens, 1000);
  if (process.env.PANEL_TEST_BROWSER === '1') {
    const { chromium } = await import('playwright');
    const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
    try {
      const page = await browser.newPage({ viewport: { width: 360, height: 900 } });
      await gotoAsAdmin(page, api + '/#/projects/' + project);
      const card = page.locator('.kanban-card.bug').filter({ hasText: 'bug-0001' });
      await card.getByText('200 tokenów', { exact: true }).waitFor();
      await card.getByRole('button', { name: /Więcej/ }).click();
      const dialog = page.getByRole('dialog');
      await dialog.getByRole('heading', { name: 'Zużycie tokenów i koszt błędu' }).waitFor();
      await dialog.getByText(/jedynym aktywnym błędem/).waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
    } finally { await browser.close(); }
  }
});

test('merged bug appears as one card with findings and accounted historical usage', async () => {
  const project = 'merged-bugs';
  const directory = join(root, 'projects', project, '.factory', 'history');
  await mkdir(directory, { recursive: true });
  const comment = { id: 'original-bug-0002', at: new Date().toISOString(),
    author: null, kind: 'changesRequested', body: 'Stage still returns 404.', attempt: 2 };
  await writeFile(join(directory, '..', 'state.json'), JSON.stringify({ name: project, status: 'blocked',
    bugs: [
      { id: 'bug-0001', taskId: 'deployment', title: 'Deploy', description: 'First failure', reportedBy: null, status: 'open', comments: [comment] },
      { id: 'bug-0002', taskId: 'deployment', title: 'Duplicate', status: 'resolved', mergedIntoBugId: 'bug-0001' },
    ] }));
  const event = (kind, data) => ({ kind, taskId: 'deployment', data });
  const usage = totalTokens => event('token.usage', { accountingVersion: 1, source: 'assistant', totalTokens });
  const rows = [event('bug.inprogress', { id: 'bug-0002' }), usage(100),
    event('bug.merged', { id: 'bug-0002', mergedIntoBugId: 'bug-0001' }), usage(200)];
  await writeFile(join(directory, 'events.jsonl'), rows.map(row => JSON.stringify(row)).join('\n') + '\n');
  const response = await fetch(api + '/api/projects/' + project);
  assert.equal(response.status, 200);
  const data = await response.json();
  const cards = data.board.cards.filter(card => card.kind === 'bug');
  assert.equal(cards.length, 1);
  assert.equal(cards[0].id, 'bug-0001');
  assert.equal(cards[0].usage.totalTokens, 300);
  assert.deepEqual(cards[0].comments.map(c => [c.body, c.author, c.attempt]), [[comment.body, 'Host', 2]]);
});

test('Snyk breakdown reports distinct totals, per-project rows, and no fabricated breakdown for old scans', async () => {
  const totals = severityCounts(1, 2, 3, 4);
  const summary = await seedSnykReport('snyk-breakdown', { status: 'findings', findingCount: 10, severityTotals: totals, scannedProjects: scanProjects });
  assert.deepEqual(summary.snykSeverityTotals, totals);
  assert.deepEqual(summary.snykProjects, scanProjects);
  const legacy = await seedSnykReport('snyk-legacy', { status: 'clean', findingCount: 0 });
  assert.deepEqual(legacy.snykSeverityTotals, severityCounts(0, 0, 0, 0));
  assert.deepEqual(legacy.snykProjects, []);
  const examples = [{ id: 'SNYK-FIXTURE', title: 'Fixture', severity: 'high', package: 'fixture' }];
  const oldComplete = await seedSnykReport('snyk-old-complete', { status: 'findings', findingCount: 1, findings: examples });
  assert.deepEqual(oldComplete.snykSeverityTotals, severityCounts(0, 1, 0, 0));
  const oldPartial = await seedSnykReport('snyk-old-partial', { status: 'findings', findingCount: 105, findings: examples });
  assert.equal(oldPartial.snykSeverityTotals, null);
});

test('agent skills require admin access, enforce revisions and update immutable role assignments', async () => {
  const route = '/admin/agent-skills';
  const url = api + '/api' + route;
  assert.equal((await rawFetch(url)).status, 401);
  assert.equal((await rawFetch(url + '/create', { method:'POST', headers: { Cookie:adminCookies.get(api), 'Content-Type':'application/json' }, body:'{}' })).status, 403);
  const before = await (await fetch(url)).json();
  for (const id of ['selffix', 'factorydeveloper', 'devops']) assert.ok(before.roles.some(r => r.id === id));
  assert.ok(before.roles.some(r => r.id === 'designsystem'));
  const name = 'review-specs';
  const skill = { name, description:'Check each spec', instructions:'Read acceptance criteria.', roles:['qa','selffix'], enabled:true };
  const create = s => post(route + '/create', { name:s.name, revision:before.revision, skill:s });
  assert.equal((await create({ ...skill, name:'../unsafe' })).status, 400);
  assert.equal((await create({ ...skill, roles:['wrong'] })).status, 400);
  const created = await create(skill);
  assert.equal(created.status, 200);
  const data = await created.json();
  const current = data.items.find(s => s.name === name);
  assert.deepEqual(current.roles, skill.roles);
  const doc = await readFile(join(root,'.agent-skills','versions',current.version,name,'SKILL.md'),'utf8');
  assert.ok(doc.includes('name: review-specs') && doc.includes(skill.instructions));
  assert.equal((await create(skill)).status, 409);
  const updated = await (await post(route + '/update', {revision:data.revision, name, skill:{ ...skill, enabled:false }})).json();
  assert.equal(updated.items.find(s => s.name === name).enabled, false);
  assert.equal((await post(route + '/remove', { revision:updated.revision, name })).status, 200);
  assert.deepEqual((await (await fetch(url)).json()).items, before.items);
});

test('agent skills editor imports, assigns, filters and removes a skill on desktop and phone',
  { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const width of [1440,390]) {
      const page = await browser.newPage({ viewport:{width,height:950}, colorScheme:width === 390 ? 'dark' : 'light' });
      page.setDefaultTimeout(7500);
      await gotoAsAdmin(page, api + '/#/settings');
      const panel = page.locator('.skills-panel');
      await panel.getByRole('heading', { name:'Nowy skill' }).waitFor();
      await panel.locator('[type=file]').setInputFiles({ name:'SKILL.md', mimeType:'text/markdown',
        buffer:Buffer.from('---\nname: qa-review\ndescription: Check critical flows\n---\nVerify the user journey.') });
      await panel.locator('.skill-editor input[value="qa-review"]').waitFor();
      await panel.getByLabel('QA',{exact:true}).check();
      await panel.getByLabel('Reviewer',{exact:true}).check();
      await panel.getByRole('button',{name:'Zapisz skill'}).click();
      await panel.getByRole('status').waitFor();
      await page.reload();
      await panel.getByRole('heading',{name:'Edycja skilla'}).waitFor();
      assert.equal(await panel.getByLabel('QA',{exact:true}).isChecked(), true);
      assert.equal(await panel.getByLabel('Reviewer',{exact:true}).isChecked(), true);
      await panel.getByLabel('Filtruj po roli').selectOption('ba');
      assert.equal(await panel.locator('.skill-list button').count(),0);
      await panel.getByLabel('Filtruj po roli').selectOption('qa');
      assert.equal(await panel.locator('.skill-list button').count(),1);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth));
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await panel.screenshot({path:join(process.env.PANEL_TEST_SCREENSHOTS,'skills-' + width + '.png')});
      page.once('dialog', d => d.accept());
      await panel.getByRole('button',{name:'Usuń skill'}).click();
      await panel.getByRole('heading',{name:'Nowy skill'}).waitFor();
      await page.close();
    }
  } finally { await browser.close(); }
});

test('agent model settings update factory defaults and role overrides without losing other configuration', async () => {
  const route = '/admin/agent-models';
  const path = join(root, 'factory.json');
  const original = await readFile(path, 'utf8');
  const fixture = JSON.parse(original);
  fixture.extra = { keep: ['value', 42] };
  fixture.agentProfiles.frontendDeveloper.extra = 'keep';
  await writeFile(path, JSON.stringify(fixture));
  try {
    assert.equal((await post(`${route}/defaults`, {}, '')).status, 401);
    const loaded = await fetch(api + '/api' + route);
    assert.equal(loaded.status, 200);
    const before = await loaded.json();
    assert.deepEqual(before.defaults, { provider: null, model: null, thinking: 'low' });
    assert.ok(before.roles.some(role => role.id === 'designsystem'));
    assert.deepEqual(before.roles.find(role => role.id === 'frontenddeveloper').overrides,
      { provider: 'example', model: 'react-model', thinking: 'medium' });
    assert.equal(before.extra, undefined);

    const defaults = { provider: 'factory-provider', model: 'family/default-model', thinking: 'high' };
    const update = { revision: before.revision, ...defaults };
    assert.equal((await post(`${route}/defaults`, { ...update, model: null })).status, 400);
    assert.equal((await post(`${route}/defaults`, { ...update, model: '--extension' })).status, 400);
    assert.equal((await post(`${route}/defaults`, { ...update, thinking: 'invalid' })).status, 400);
    assert.equal((await post(`${route}/defaults`, { revision: before.revision, thinking: 'low' })).status, 400);
    assert.deepEqual(JSON.parse(await readFile(path, 'utf8')), fixture);

    const saved = await post(`${route}/defaults`, update);
    assert.equal(saved.status, 200);
    const current = await saved.json();
    assert.deepEqual(current.defaults, defaults);
    assert.equal((await post(`${route}/frontenddeveloper`, update)).status, 409);

    const role = { provider: 'frontend-provider', model: 'frontend-model', thinking: 'max' };
    const overridden = await post(`${route}/frontenddeveloper`, { revision: current.revision, ...role });
    assert.equal(overridden.status, 200);
    const updated = await overridden.json();
    const config = JSON.parse(await readFile(path, 'utf8'));
    assert.deepEqual(config.agentProfiles, { frontendDeveloper: { extra: 'keep', ...role } });
    const { provider, model, thinking, agentProfiles, ...rest } = config;
    assert.deepEqual(rest, Object.fromEntries(Object.entries(fixture).filter(([key]) => key !== 'agentProfiles')));
    const cliProfiles = execFileSync('dotnet', [cliDll, 'agents', '--root', root], { encoding: 'utf8' });
    assert.match(cliProfiles, /FrontendDeveloper\s+model=frontend-model provider=frontend-provider reasoning=max/);
    assert.match(cliProfiles, /Architect\s+model=family\/default-model provider=factory-provider reasoning=high/);

    const reset = await post(`${route}/frontenddeveloper`, { revision: updated.revision, provider: null, model: null, thinking: null });
    assert.equal(reset.status, 200);
    const frontend = (await overview()).agents.find(agent => agent.id === 'frontenddeveloper');
    assert.deepEqual(frontend.profile, { provider: defaults.provider, model: defaults.model, reasoning: defaults.thinking, roleOverride: false });
    assert.equal(frontend.lastRun.model, 'previous-react-model');
  } finally { await writeFile(path, original); }
});

test('admin manages the Self Fix model and GitHub publishing independently', async () => {
  const route = '/admin/agent-models';
  const file = join(root, 'factory.json');
  const original = await readFile(file, 'utf8');
  try {
    const before = await (await fetch(api + '/api' + route)).json();
    assert.equal(before.selfFixGitHubSync, false);
    for (const id of ['selffix', 'factorydeveloper', 'devops']) assert.ok(before.roles.some(role => role.id === id));
    const profile = { provider: 'fix-provider', model: 'fix-model', thinking: 'high' };
    const model = await post(`${route}/selffix`, { revision: before.revision, ...profile });
    assert.equal(model.status, 200);
    const saved = await model.json();
    assert.equal((await post(`${route}/self-fix-github`, { revision: before.revision, enabled: true })).status, 409);
    assert.equal((await post(`${route}/self-fix-github`, { revision: saved.revision, enabled: true }, '')).status, 401);
    const sync = await post(`${route}/self-fix-github`, { revision: saved.revision, enabled: true });
    assert.equal(sync.status, 200);
    const updated = await sync.json();
    assert.equal(updated.selfFixGitHubSync, true);
    assert.deepEqual(updated.roles.find(role => role.id === 'selffix').overrides, profile);
    const stored = JSON.parse(await readFile(file, 'utf8'));
    assert.equal(stored.selfFixGitHubSync, true);
    assert.deepEqual(stored.agentProfiles.selfFix, profile);
  } finally { await writeFile(file, original); }
});

test('admin configures a validated public origin without overwriting other settings', async () => {
  const route = '/admin/public-origin';
  const initial = await (await fetch(api + '/api' + route)).json();
  assert.equal(initial.origin, null);
  assert.equal((await post(route, { revision: initial.revision, origin: 'https://factory.example.com/app/' })).status, 400);
  assert.equal((await post(route, { revision: initial.revision, origin: 'http://example.com' })).status, 400);
  const saved = await post(route, { revision: initial.revision, origin: 'https://factory.example.com/' });
  assert.equal(saved.status, 200);
  const result = await saved.json();
  assert.equal(result.origin, 'https://factory.example.com');
  assert.equal(result.source, 'settings');
  assert.equal((await post(route, { revision: initial.revision, origin: 'https://other.example.com' })).status, 409);
  const config = JSON.parse(await readFile(join(root, 'factory.json'), 'utf8'));
  assert.equal(config.publicAppOrigin, 'https://factory.example.com');
  assert.ok(config.nodeExecutable);
  const detail = await (await fetch(api + '/api/projects/sample-app')).json();
  assert.equal(detail.publicAppOrigin, 'https://factory.example.com');
});

test('Snyk settings requires admin authorization, never echoes the token, and supports replacement/removal', async () => {
  const url = api + '/api/settings/snyk';
  const initial = await fetch(url);
  assert.equal(initial.headers.get('cache-control'), 'no-store');
  assert.deepEqual((await initial.json()).credential, { saved: false, savedReadable: false, source: 'cli' });
  const token = 'fixture-' + randomBytes(16).toString('hex');
  assert.equal((await post('/settings/snyk', { token }, '')).status, 401);
  assert.equal((await post('/settings/snyk', { token: 'two words' })).status, 400);
  for (const value of [token, 'replacement-' + token]) {
    const saved = await post('/settings/snyk', { token: value });
    assert.equal(saved.status, 200);
    const text = await saved.text();
    assert(!text.includes(token));
    assert.deepEqual(JSON.parse(text).credential, { saved: true, savedReadable: true, source: 'factory' });
  }
  assert(!(await (await fetch(url)).text()).includes(token));
  assert(!(await readFile(join(root, 'factory.json'), 'utf8')).includes(token));
  const removed = await post('/settings/snyk', { remove: true });
  assert.equal(removed.status, 200);
  assert.equal((await removed.json()).credential.saved, false);
  assert(!instances.some(i => i.output().includes(token)));
});

test('operator can refresh project quality without starting the app or rerunning tests', async () => {
  const name = 'quality-refresh';
  const created = await post('/projects', { name, goal: 'Odśwież raport jakości bez uruchamiania.' });
  assert.equal(created.status, 202);
  let job = await created.json();
  await until(overview, value => value.jobs.some(item => item.id === job.id && item.status === 'succeeded'));
  assert.equal((await post(`/projects/${name}/actions`, { action: 'quality', confirmExecution: false })).status, 400);
  const src = join(root, 'projects', name, 'src');
  await writeFile(join(src, 'orders.ts'), "import './pricing';");
  await writeFile(join(src, 'pricing.ts'), "export * from './orders';");
  const refresh = await post(`/projects/${name}/actions`, { action: 'quality', confirmExecution: true });
  assert.equal(refresh.status, 202);
  job = await refresh.json();
  await until(overview, value => value.jobs.some(item => item.id === job.id && item.status === 'succeeded'));
  const record = await (await fetch(api + `/api/projects/${name}`)).json();
  assert.equal(record.project.status, 'created');
  assert.equal(record.project.runtime.status, 'stopped');
  assert.equal(record.codeQuality.cSharpStatus, 'notApplicable');
  assert.equal(record.qualityOverview.checks, 0);
  assert.equal(record.architecture.history.length, 1);
  assert.equal(record.fitness.source, 'baseline');
  assert.ok(record.fitness.checks.length > 0);
  assert.equal(record.fitness.history.length, 1);
  assert.equal((await fetch(api + `/api/projects/${name}/fitness`)).status, 200);
  assert.equal((await fetch(api + `/api/projects/${name}/fitness-policy`)).status, 200);
  assert.equal(record.architecture.history[0].kind, 'web');
  assert.equal(record.architecture.history[0].metrics.cyclicNodes, 2);
  assert.deepEqual(record.architecture.analyses.find(a => a.kind === 'web').cycles[0].members.map(m => m.file),
    ['src/orders.ts', 'src/pricing.ts']);
  const report = await (await fetch(api + `/api/projects/${name}/code-quality`)).text();
  assert.ok(report.includes('Grupy cykliczne: 1'));
  const history = await readFile(join(root, 'projects', name, '.factory', 'history', 'events.jsonl'), 'utf8');
  assert.ok(history.includes('code_quality.finished'));
  assert.ok(!history.includes('verification.started'));
});

test('Kanban separates five phases and does not double-count promoted owner reports', async () => {
  const name = 'board-phases';
  const project = join(root, 'projects', name, '.factory');
  await mkdir(project, { recursive: true });
  const task = (id, status, phase, feedbackId) => ({ id, title: id, status, execution: { phase }, feedbackId });
  const ownerTask = randomBytes(16).toString('hex');
  const ownerBug = randomBytes(16).toString('hex');
  const submission = (id, kind) => ({ id, kind, title: `Owner ${kind}`, description: 'Owner evidence', createdAt: new Date().toISOString() });
  await writeFile(join(project, 'state.json'), JSON.stringify({
    name, status: 'running', activeSprintId: 'sprint-0003',
    plan: { tasks: [task('task-a', 'failed', 'testing'), task('task-b', 'running'), task('task-c', 'running', 'readyToTest', 'feedback-0001'),
      task('task-d', 'running', 'testing'), task('task-e', 'done')] },
    bugs: [
      { id: 'bug-0001', taskId: 'task-d', status: 'inProgress', reportedBy: 'qa' },
      { id: 'bug-0002', taskId: 'task-d', status: 'open', reportedBy: 'developer' },
      { id: 'bug-0003', taskId: 'task-e', status: 'resolved', reportedBy: 'architect' },
      { id: 'bug-0004', taskId: 'task-c', status: 'inProgress', reportedBy: null, description: `Błąd [zgłoszenie ${ownerBug}]` },
    ],
    feedback: { receipts: [{ id: 'feedback-0001', notes: [
      { id: 'note-001', text: 'Owner request', submission: submission(ownerTask, 'task') },
      { id: 'note-002', text: 'Owner bug', submission: submission(ownerBug, 'bug') },
    ], decisions: [
      { noteId: 'note-001', outcome: 'accepted', taskIds: ['task-c'], reason: 'New task' },
      { noteId: 'note-002', outcome: 'accepted', taskIds: ['task-c'], reason: 'Linked issue' },
    ] }] },
    sprints: [{ id: 'sprint-0003', number: 3, status: 'running', taskIds: ['task-b', 'task-c', 'task-d'], bugIds: ['bug-0001', 'bug-0004'] }],
  }));
  const detail = await (await fetch(api + '/api/projects/' + name)).json();
  assert.deepEqual(detail.board.tasks, { open: 4, total: 5, completed: 1 });
  assert.deepEqual(detail.board.bugs, { open: 3, total: 4, completed: 1 });
  const items = Object.fromEntries(detail.board.cards.map(card => [card.id, card]));
  assert.deepEqual(['task-a', 'task-b', 'task-c', 'task-d', 'task-e'].map(id => items[id].column),
    ['todo', 'inProgress', 'readyToTest', 'testing', 'closed']);
  assert.deepEqual(['bug-0001', 'bug-0002', 'bug-0003', 'bug-0004'].map(id => [items[id].column, items[id].author]),
    [['testing', 'QA'], ['todo', 'Developer'], ['closed', 'Architect'], ['readyToTest', 'Owner']]);
  assert.equal(items['task-c'].author, 'Owner');
  assert.equal(items['task-c'].sprintId, 'sprint-0003');
  assert.deepEqual(items['bug-0004'].submissionIds, [ownerBug]);
  assert.deepEqual([...items['task-c'].submissionIds].sort(), [ownerTask, ownerBug].sort());
});

test('blockers, historical task evidence and scoped attempts without raw journal data', async () => {
  const response = await fetch(api + '/api/projects/sample-app');
  const detail = await response.json();
  assert.equal(detail.blockers[0].failureKind, 'developerBlocked');
  assert.equal(detail.blockers[0].attempts, 6);
  assert.deepEqual(detail.blockers[0].bugIds, ['bug-001']);
  assert.equal(detail.bugs[0].description, 'Opis z QA');
  assert.match(detail.sprints[0].tasks[0].error, /outside ownedPaths/);
  assert.equal(detail.sprints[0].tasks[0].failedChecks[0].output, 'Fixture: assertion failed');
  assert.equal(detail.sprints[1].tasks[0].error, null); // No backfill of a historical sprint from the current task.
  assert(!JSON.stringify(detail).includes('do-not-expose-command-arguments'));
  const route = '/api/projects/sample-app/sprints/';
  const read = await fetch(api + route + 'sprint-0002/diagnostics');
  assert.equal(read.status, 200);
  const history = await read.json();
  assert.deepEqual(history.items.map(item => item.kind), ['task.failed', 'task.scope.denied']);
  assert.equal(history.items[0].attempt, 6);
  assert.deepEqual(history.items[1].paths, ['tests/browser/core.spec.ts']);
  assert.equal(history.items[1].message, 'Path not eligible');
  assert(!JSON.stringify(history).includes('do-not-expose-raw-prompt'));
  assert.equal((await fetch(api + route + 'missing/diagnostics')).status, 404);
});

test('project writes require a session, enabled controls, supported command and explicit execution consent', async () => {
  const readOnly = await openPanel(false);
  const data = await (await fetch(readOnly + '/api/overview')).json();
  assert.equal(data.controlsEnabled, false);
  assert.equal((await post('/projects', {}, adminCookies.get(readOnly), readOnly)).status, 403);
  assert.equal((await post('/projects/sample-app/design-answer', {}, adminCookies.get(readOnly), readOnly)).status, 403);
  assert.equal((await post('/projects', {}, '')).status, 401);
  assert.equal((await post('/projects', '{')).status, 400);
  assert.equal((await post('/projects', { name: '../outside', goal: 'no' })).status, 400);
  assert.equal((await post('/projects', { name: 'no-consent', goal: 'Nie uruchamiaj', startAfterCreate: true })).status, 400);
  assert.equal((await fetch(api + '/api/projects/no-consent')).status, 404);
  assert.equal((await post('/projects/sample-app/actions', { action: 'arbitrary', confirmExecution: true })).status, 400);
  assert.equal((await post('/projects/sample-app/actions', { action: 'start', confirmExecution: false })).status, 400);
});

async function seedDeletionProject(name) {
  const project = join(root, 'projects', name);
  const metadata = join(project, '.factory');
  const statePath = join(metadata, 'state.json');
  const displayName = 'Projekt do usunięcia ' + name;
  const route = `/admin/projects/${name}/delete`;
  const save = extra => writeFile(statePath, JSON.stringify({ name, status: 'created', ...extra }));
  await mkdir(join(metadata, 'history'), { recursive: true });
  await save({});
  await writeFile(join(metadata, 'display-name.txt'), displayName);
  const preview = async () => {
    const response = await fetch(api + '/api' + route);
    assert.equal(response.status, 200);
    return response.json();
  };
  return { project, metadata, statePath, displayName, route, save, preview };
}

async function deletionOperator(username) {
  const { code } = await (await post('/admin/invite', {})).json();
  const response = await post('/auth/register', { username, invite: code, password: randomBytes(24).toString('hex') }, '');
  assert.equal(response.status, 200);
  return response.headers.get('set-cookie').split(';')[0];
}

test('admin project deletion requires admin rights, enabled controls, CSRF and the exact technical ID', async () => {
  const name = 'Delete-Auth';
  const { displayName, route, preview, statePath } = await seedDeletionProject(name);
  const initial = await readFile(statePath, 'utf8');
  const plan = await preview();
  assert.equal(plan.project, name);
  assert.equal(plan.displayName, displayName);
  assert.equal(plan.hasWorkspaces, false);
  assert.match(plan.revision, /^[a-f0-9]{64}$/);
  const body = { confirmation: name, revision: plan.revision };
  const disabled = await openPanel(false);
  const operator = await deletionOperator('delete-api-operator');
  for (const [base, cookie, expected] of [[api, '', 401], [api, operator, 403], [disabled, adminCookies.get(disabled), 403]]) {
    assert.equal((await rawFetch(base + '/api' + route, { headers: { Cookie: cookie } })).status, expected);
    assert.equal((await post(route, body, cookie, base)).status, expected);
  }
  const noCsrf = await fetch(api + '/api' + route, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
  });
  assert.equal(noCsrf.status, 403);
  for (const confirmation of ['', displayName, name.toLowerCase(), name + ' '])
    assert.equal((await post(route, { ...body, confirmation })).status, 400);
  assert.equal((await post(route, { confirmation: name })).status, 400);
  assert.equal((await post(route, '{')).status, 400);
  assert.equal((await fetch(api + '/api/admin/projects/invalid.id/delete')).status, 400);
  assert.equal(await readFile(statePath, 'utf8'), initial);
});

test('admin project deletion rechecks the revision, active sprint and Dev and Stage status at confirmation', async () => {
  const name = 'delete-busy';
  const { metadata, route, save, preview, statePath } = await seedDeletionProject(name);
  const body = { confirmation: name, revision: (await preview()).revision };
  const conflict = async () => {
    assert.equal((await fetch(api + '/api' + route)).status, 409);
    assert.equal((await post(route, body)).status, 409);
    assert.equal(JSON.parse(await readFile(statePath, 'utf8')).name, name);
  };
  for (const state of [{ status: 'running', activeSprintId: 'sprint-0001' }, { autoResumePending: true },
    { runtime: { status: 'running' } }]) {
    await save(state);
    await conflict();
  }
  await save({});
  const stage = join(metadata, 'stage-runtime.json');
  await writeFile(stage, JSON.stringify({ project: name, runtime: { status: 'starting' }, services: [] }));
  await conflict();
  await rm(stage);
  await save({ goal: 'Zmiana po wyświetleniu potwierdzenia.' });
  assert.notEqual((await preview()).revision, body.revision);
  assert.equal((await post(route, body)).status, 409);
  assert.ok((await stat(statePath)).isFile());

  // The root of a project workspace must not redirect deletion into another directory.
  const workspace = join(root, 'workspaces', name);
  const outside = join(root, 'delete-busy-neighbor');
  await mkdir(dirname(workspace), { recursive: true });
  await mkdir(outside);
  await writeFile(join(outside, 'keep.txt'), 'Keep');
  const current = await preview();
  await symlink(outside, workspace, process.platform === 'win32' ? 'junction' : 'dir');
  try {
    assert.equal((await fetch(api + '/api' + route)).status, 409);
    assert.equal((await post(route, { ...body, revision: current.revision })).status, 409);
    assert.equal(await readFile(join(outside, 'keep.txt'), 'utf8'), 'Keep');
  } finally { await rm(workspace, { force: true }); }
});

test('admin project deletion rolls back workspaces and PostgreSQL metadata if Windows blocks the final move',
  { skip: process.platform !== 'win32' }, async () => {
    const name = 'delete-rollback';
    const { project, route, preview, statePath } = await seedDeletionProject(name);
    const workspace = join(root, 'workspaces', name);
    const pg = join(root, '.secrets', 'postgres');
    await mkdir(workspace, { recursive: true });
    await mkdir(pg, { recursive: true, mode: 0o700 });
    await writeFile(join(workspace, 'draft.txt'), 'Keep draft');
    await writeFile(join(pg, name + '.bin'), 'Keep metadata');
    await writeFile(join(project, 'held.txt'), 'Open file');
    const { revision } = await preview();
    const handle = await open(join(project, 'held.txt'), 'r');
    try {
      assert.equal((await post(route, { confirmation: name, revision })).status, 409);
    } finally { await handle.close(); }
    assert.equal(JSON.parse(await readFile(statePath, 'utf8')).name, name);
    assert.equal(await readFile(join(workspace, 'draft.txt'), 'utf8'), 'Keep draft');
    assert.equal(await readFile(join(pg, name + '.bin'), 'utf8'), 'Keep metadata');
    assert.equal((await preview()).revision, revision);
  });

test('admin project deletion removes only the chosen project and workspaces, isolates database metadata and allows ID reuse', async () => {
  const name = 'delete-api';
  const { project, route, preview } = await seedDeletionProject(name);
  const neighbor = await seedDeletionProject(name + '-other');
  const workspace = join(root, 'workspaces', name);
  const pg = join(root, '.secrets', 'postgres');
  await mkdir(workspace, { recursive: true });
  await mkdir(pg, { recursive: true, mode: 0o700 });
  await writeFile(join(project, 'goal.md'), 'Old project');
  await writeFile(join(workspace, 'draft.txt'), 'Old workspace');
  await writeFile(join(neighbor.project, 'untouched.txt'), 'Keep');
  await symlink(neighbor.project, join(workspace, 'linked'), process.platform === 'win32' ? 'junction' : 'dir');
  const secrets = [name + '.bin', name + '.stage.bin'];
  for (const file of secrets) await writeFile(join(pg, file), 'fixture-' + file, { mode: 0o600 });
  await writeFile(join(pg, name + '-other.bin'), 'Other project');
  const plan = await preview();
  assert.equal(plan.hasWorkspaces, true);
  assert.equal(plan.hasDatabase, true);
  const body = { confirmation: name, revision: plan.revision };
  const result = await post(route, body);
  assert.equal(result.status, 200);
  assert.deepEqual(await result.json(), { deleted: true, cleanupIncomplete: false });
  assert.equal((await fetch(api + '/api/projects/' + name)).status, 404);
  assert.equal((await fetch(api + '/api' + route)).status, 404);
  assert.equal((await post(route, body)).status, 404);
  assert.equal((await overview()).projects.some(item => item.name === name), false);
  for (const path of [project, workspace, ...secrets.map(file => join(pg, file))])
    await assert.rejects(stat(path), { code: 'ENOENT' });
  assert.equal(await readFile(join(neighbor.project, 'untouched.txt'), 'utf8'), 'Keep');
  assert.equal(await readFile(join(pg, name + '-other.bin'), 'utf8'), 'Other project');
  const archived = await readdir(join(pg, 'deleted'), { recursive: true, withFileTypes: true });
  const saved = await Promise.all(archived.filter(file => file.isFile()).map(file => readFile(join(file.parentPath, file.name), 'utf8')));
  for (const file of secrets) assert.ok(saved.includes('fixture-' + file));

  const create = await post('/projects', { name, goal: 'New project' });
  assert.equal(create.status, 202);
  const job = await create.json();
  const recreated = await until(overview, data => data.jobs.some(item => item.id === job.id && item.status !== 'running'));
  assert.equal(recreated.jobs.find(item => item.id === job.id).exitCode, 0);
  assert.equal((await post(route, body)).status, 409);
  assert.equal((await readFile(join(project, 'goal.md'), 'utf8')).trim(), 'New project');
});

test('manual workspace cleanup previews only old copies and preserves resumable work and project history', async () => {
  const f = await seedCleanupProject('cleanup-api');
  // A nested dependency link must not lead recursive cleanup into the accepted project.
  await symlink(join(f.project, 'src'), join(f.stale[0], 'external'), process.platform === 'win32' ? 'junction' : 'dir');
  const preview = async () => {
    const response = await fetch(api + '/api' + f.route);
    assert.equal(response.status, 200);
    return response.json();
  };
  const first = await preview();
  assert.equal(first.removableAttempts, 3);
  assert.equal(first.retainedAttempts, 3);
  assert.equal(first.estimatedBytes, 24); // data + sidecars, not the symlink target
  assert.equal((await post(f.route, { previewId: first.previewId, confirmDelete: true }, '')).status, 401);
  assert.equal((await post(f.route, { previewId: first.previewId, confirmDelete: false })).status, 400);
  const newlyEligible = await f.attempt('task-001', 1);
  assert.equal((await post(f.route, { previewId: first.previewId, confirmDelete: true })).status, 409);
  assert.equal(await readFile(f.stale[0] + '.baseline.json', 'utf8'), '{}');
  const current = await preview();
  assert.equal(current.removableAttempts, 4);
  await writeFile(join(f.metadata, 'integration.json'), '{}');
  assert.equal((await fetch(api + '/api' + f.route)).status, 409);
  assert.equal((await post(f.route, { previewId: current.previewId, confirmDelete: true })).status, 409);
  await rm(join(f.metadata, 'integration.json'));
  const response = await post(f.route, { previewId: current.previewId, confirmDelete: true });
  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), { deletedAttempts: 4, failedAttempts: 0 }, instances.find(instance => instance.base === api)?.output());
  for (const path of [...f.stale, newlyEligible]) {
    await assert.rejects(readFile(join(path, 'node_modules', 'dependency.js')), { code: 'ENOENT' });
    await assert.rejects(readFile(path + '.baseline.json'), { code: 'ENOENT' });
  }
  for (const path of [...f.protectedAttempts, ...f.untouched])
    assert.equal(await readFile(join(path, 'node_modules', 'dependency.js'), 'utf8'), '123456');
  for (const path of f.protectedAttempts) assert.equal(await readFile(path + '.baseline.json', 'utf8'), '{}');
  assert.equal(await readFile(join(f.metadata, 'state.json'), 'utf8'), f.state);
  assert.equal(await readFile(join(f.metadata, 'history', 'events.jsonl'), 'utf8'), 'journal kept');
  assert.equal(await readFile(join(f.project, 'src', 'app.txt'), 'utf8'), 'source kept');
  assert.equal((await preview()).removableAttempts, 0);
});

test('operator can append a bug with a private screenshot and a task without starting agents', async () => {
  const path = '/projects/sample-app/feedback';
  const project = join(root, 'projects', 'sample-app');
  const statePath = join(project, '.factory', 'state.json');
  const state = await readFile(statePath, 'utf8');
  const description = '1. Zaloguj się.\n2. Sprawdź komunikat.';
  const draft = { kind: 'bug', title: 'Błąd przy logowaniu', description, screenshot: { mimeType: 'image/png', data: screenshot.toString('base64') } };
  assert.equal((await post(path, draft, '')).status, 401);
  assert.equal((await post(path, draft)).status, 400); // no consent to send the screenshot to the model
  assert.equal((await post(path, { ...draft, screenshot: { ...draft.screenshot, mimeType: 'image/jpeg' }, confirmImageSharing: true })).status, 400);
  // Ask the server before streaming an oversized body; it should reject the upload on headers alone.
  const oversized = await new Promise((accept, reject) => {
    const req = httpRequest(api + '/api' + path, { method: 'POST', headers: { Cookie: adminCookies.get(api), 'X-Factory-Request': '1',
      'Content-Type': 'application/json', 'Content-Length': 3 * 1024 * 1024, Expect: '100-continue' } }, response => {
      response.resume();
      accept(response.statusCode);
    });
    req.once('error', reject);
    req.once('continue', () => req.destroy(new Error('Server accepted an oversized upload.')));
    req.setTimeout(5000, () => req.destroy(new Error('Server did not reject the oversized upload.')));
    req.end();
  });
  assert.equal(oversized, 413);
  const [bug, task] = await Promise.all([
    post(path, { ...draft, confirmImageSharing: true }),
    post(path, { kind: 'task', title: 'Dodaj sortowanie', description: 'Sortuj najnowsze wpisy.' }),
  ]);
  assert.equal(bug.status, 201);
  assert.equal(task.status, 201);
  const item = await bug.json();
  assert.match(item.id, /^[0-9a-f]{32}$/);
  assert.deepEqual(await readFile(join(project, '.factory', 'feedback-images', `${item.id}.png`)), screenshot);
  assert.equal(await readFile(statePath, 'utf8'), state);
  assert.equal((await overview()).jobs.filter(job => job.project === 'sample-app').length, 0);
  const record = await (await fetch(api + '/api/projects/sample-app')).json();
  const row = record.submissions.find(x => x.id === item.id);
  assert.equal(record.submissions.length, 2);
  assert.deepEqual([row.kind, row.description, row.hasScreenshot, row.outcome], ['bug', description, true, null]);
  const card = record.board.cards.find(c => c.submissionIds.includes(item.id));
  assert.deepEqual([card.kind, card.author, card.column, card.sprintId], ['bug', 'Owner', 'todo', null]);
  assert.deepEqual(record.board.bugs, { open: 2, total: 2, completed: 0 });
  assert(!JSON.stringify(record).includes(draft.screenshot.data));
});

test('operator approves only the exact rejected browser test, leaving gates and checkpoints intact', async () => {
  const fx = await seedScopeProject('scope-app');
  const approve = { requestId: fx.requestId, confirmScope: true };
  const previewResponse = await fetch(api + '/api' + fx.route);
  assert.equal(previewResponse.status, 200);
  const preview = await previewResponse.json();
  assert.equal(preview.path, scopeTestPath);
  assert.equal(preview.bugId, 'bug-001');
  assert.equal((await post(fx.route, approve, '')).status, 401);
  assert.equal((await post(fx.route, { ...approve, confirmScope: false })).status, 400);
  assert.equal((await post(fx.route, { ...approve, requestId: randomBytes(16).toString('hex') })).status, 409);
  await writeFile(join(fx.workspace, scopeTestPath), 'unowned changes in a saved candidate');
  assert.equal((await post(fx.route, approve)).status, 409);
  await writeFile(join(fx.workspace, scopeTestPath), fx.source);
  const changed = structuredClone(fx.state);
  changed.plan.tasks[2].dependsOn = [];
  await writeFile(fx.statePath, JSON.stringify(changed));
  assert.equal((await post(fx.route, approve)).status, 409);
  await writeFile(fx.statePath, JSON.stringify(fx.state));
  assert.equal((await post(fx.route, { ...approve, path: 'tests/browser/unrelated.spec.ts' })).status, 200); // Path is derived from the stored request only.
  assert.equal((await post(fx.route, approve)).status, 409); // No duplicate grant or audit entry.
  const afterState = JSON.parse(await readFile(fx.statePath, 'utf8'));
  const task = afterState.plan.tasks[1];
  assert.deepEqual(task.ownedPaths, ['src/frontend', scopeTestPath]);
  assert.deepEqual(task.autoGrantedPaths, [scopeTestPath]);
  assert.equal(task.status, 'failed');
  assert.equal(task.attempts, 6);
  assert.equal(task.reworkWorkspace, fx.state.plan.tasks[1].reworkWorkspace);
  assert.equal(afterState.status, 'blocked');
  assert.equal(afterState.bugs[0].status, 'open');
  assert.equal(afterState.sprints[0].status, 'blocked');
  assert.deepEqual(afterState.plan.tasks[2].dependsOn, ['task-002']);
  assert.deepEqual(afterState.plan.verification[0].arguments, fx.state.plan.verification[0].arguments);
  for (const dir of [fx.project, fx.workspace]) assert.equal(await readFile(join(dir, scopeTestPath), 'utf8'), fx.source);
  const audit = (await readFile(fx.journalPath, 'utf8')).trim().split('\n').map(line => JSON.parse(line)).filter(e => e.kind === 'task.scope.operator_authorized');
  assert.equal(audit.length, 1);
  assert.equal(audit[0].data.requestId, fx.requestId);
});

test('real CLI create, background jobs, lock and activity correlation with a fake Pi agent', async () => {
  const name = 'via-panel';
  const goal = 'Wiarygodny cel "bez powłoki" 🛠️\nKolejna linia ze znakami $(test).';
  const createResponse = await post('/projects', { name, goal });
  assert.equal(createResponse.status, 202);
  const createJob = await createResponse.json();
  const created = await until(overview, d => d.jobs.some(j => j.id === createJob.id && j.status !== 'running'));
  assert.equal(created.jobs.find(j => j.id === createJob.id).exitCode, 0);
  assert.equal((await readFile(join(root, 'projects', name, 'goal.md'), 'utf8')).trim(), goal);
  assert.equal((await post('/projects', { name, goal })).status, 409);

  const secondPanel = await openPanel(); // independent queue; must see the filesystem lock
  const start = await post(`/projects/${name}/actions`, { action: 'start', confirmExecution: true });
  assert.equal(start.status, 202);
  const job = await start.json();
  const hasActivity = d => d.agents.some(a => a.id === 'ba' && a.invocations.some(i => i.project === name));
  const running = await until(overview, d => hasActivity(d) || d.jobs.some(j => j.id === job.id && j.status === 'failed'));
  assert.ok(hasActivity(running), `Start ended before any BA activity: ${JSON.parse(await readFile(join(root, 'projects', name, '.factory', 'state.json'), 'utf8')).error}`);
  assert.equal(running.projects.find(p => p.name === name).lock, 'held');
  assert(!JSON.stringify(running.agents).includes('Wiarygodny'));
  const cleanup = `/projects/${name}/workspaces/cleanup`;
  assert.equal((await fetch(`${secondPanel}/api${cleanup}`)).status, 409);
  assert.equal((await fetch(`${secondPanel}/api/admin/projects/${name}/delete`)).status, 409);
  assert.equal((await post(cleanup, { previewId: '0'.repeat(64), confirmDelete: true }, adminCookies.get(secondPanel), secondPanel)).status, 409);
  assert.equal((await post(`/projects/${name}/actions`, { action: 'start', confirmExecution: true })).status, 409);
  const finished = await until(overview, d => d.jobs.some(j => j.id === job.id && j.status === 'failed'));
  assert.equal(finished.agents.flatMap(a => a.invocations).length, 0);
  assert.equal(finished.projects.find(p => p.name === name).lock, 'free');
  await appendFile(join(root, 'projects', name, '.factory', 'history', 'events.jsonl'), '{"partial":');
  assert.equal((await overview()).agents.flatMap(a => a.invocations).length, 0);
});

test('ZIP import validates authorization and consent, preserves source and starts only when requested', async () => {
  const seed = join(root, 'projects', 'zip-seed');
  await mkdir(join(seed, '.factory'), { recursive: true });
  await mkdir(join(seed, 'src'), { recursive: true });
  await writeFile(join(seed, '.factory/state.json'), JSON.stringify({ name: 'zip-seed', status: 'created' }));
  const source = '// ' + randomBytes(96 * 1024).toString('hex');
  await writeFile(join(seed, 'src/index.js'), source);
  const download = await fetch(api + '/api/projects/zip-seed/source.zip');
  assert.equal(download.status, 200);
  const archive = Buffer.from(await download.arrayBuffer());
  assert.ok(archive.length > 65536);
  const goal = 'Rozszerz istniejącą aplikację o wyszukiwanie';
  const upload = (name, { data = archive, start = false, confirm = false, auth = true, csrf = true } = {}) => {
    const body = new FormData();
    body.set('name', name);
    body.set('goal', goal);
    body.set('file', new Blob([data], { type: 'application/zip' }), 'source.zip');
    body.set('startAfterCreate', String(start));
    body.set('confirmExecution', String(confirm));
    const headers = { ...(csrf && { 'X-Factory-Request': '1' }), ...(auth && { Cookie: adminCookies.get(api) }) };
    return rawFetch(api + '/api/projects/import', { method: 'POST', headers, body });
  };
  const name = 'zip-copy';
  assert.equal((await upload(name, { auth: false, data: 'invalid' })).status, 401);
  assert.equal((await upload(name, { csrf: false, data: 'invalid' })).status, 403);
  assert.equal((await upload(name, { start: true })).status, 400);
  assert.equal((await upload(name, { data: 'invalid' })).status, 400);
  const response = await upload(name);
  const job = await response.json();
  assert.equal(response.status, 202, JSON.stringify(job));
  assert.equal(job.status, 'succeeded');
  assert.equal(job.importedFiles, 1);
  assert.equal((await upload(name)).status, 409);
  const path = join(root, 'projects', name);
  assert.equal(await readFile(join(path, 'src/index.js'), 'utf8'), source);
  assert.equal((await readFile(join(path, 'goal.md'), 'utf8')).trim(), goal);
  assert.equal(JSON.parse(await readFile(join(path, '.factory/import.json'), 'utf8')).fileCount, 1);
  const summary = 'Zidentyfikowane wymagania dla wersji źródłowej';
  await writeFile(join(path, '.factory/import-analysis.json'), JSON.stringify({ summary }));
  assert.equal((await (await fetch(api + '/api/projects/' + name)).json()).importAnalysis, summary);

  if (process.env.PANEL_TEST_BROWSER === '1') {
    const { chromium } = await import('playwright');
    const browser = await chromium.launch();
    try {
      const page = await browser.newPage();
      await gotoAsAdmin(page);
      await page.getByRole('button', { name: 'Nowy projekt', exact: true }).click();
      await page.locator('input[name=name]').fill('zip-browser');
      await page.locator('textarea[name=goal]').fill(goal);
      await page.locator('input[type=file]').setInputFiles({ name: 'source.zip', mimeType: 'application/zip', buffer: archive });
      await page.getByRole('button', { name: 'Utwórz projekt', exact: true }).click();
      await page.getByText('Zaimportowano kod').first().waitFor({ timeout: 10000 });
      assert.equal(await readFile(join(root, 'projects/zip-browser/src/index.js'), 'utf8'), source);
    } finally { await browser.close(); }
  }
  const run = await upload('zip-start', { start: true, confirm: true });
  assert.equal(run.status, 202);
  const started = await run.json();
  assert.equal(started.action, 'createAndStart');
  assert.equal(started.step, 'start');
  await until(overview, d => d.agents.some(a => a.id === 'ba' && a.invocations.some(i => i.project === 'zip-start')));
  await until(overview, d => d.jobs.some(j => j.id === started.id && j.status === 'failed'));
  assert.equal(await readFile(join(root, 'projects/zip-start/src/index.js'), 'utf8'), source);
});

test('create and start is one job, keeping the project when the fake agent fails', async () => {
  const name = 'create-and-start';
  const goal = 'Cel dla przebiegu uruchomionego z formularza';
  const response = await post('/projects', { name, goal, startAfterCreate: true, confirmExecution: true });
  assert.equal(response.status, 202);
  const job = await response.json();
  assert.equal(job.action, 'createAndStart');
  assert.equal(job.step, 'create');
  const running = await until(overview, d => d.agents.some(a => a.id === 'ba' && a.invocations.some(i => i.project === name)));
  assert.equal(running.jobs.find(j => j.id === job.id).step, 'start');
  assert.equal((await readFile(join(root, 'projects', name, 'goal.md'), 'utf8')).trim(), goal);
  assert.equal((await post(`/projects/${name}/actions`, { action: 'start', confirmExecution: true })).status, 409);
  const finished = await until(overview, d => d.jobs.some(j => j.id === job.id && j.status === 'failed'));
  assert.equal(finished.jobs.find(j => j.id === job.id).step, 'start');
  assert.equal((await fetch(api + `/api/projects/${name}`)).status, 200);
});

async function seedRunnableProject(name, extra = {}) {
  const dir = join(root, 'projects', name);
  const url = `http://127.0.0.1:${await freePort()}`;
  await mkdir(join(dir, '.factory'), { recursive: true });
  await mkdir(join(dir, 'docs'));
  await mkdir(join(dir, 'scripts'));
  for (const file of ['scripts/start.ps1', 'scripts/test.ps1', 'scripts/start.sh', 'scripts/test.sh', 'docs/run.md'])
    await writeFile(join(dir, file), '# Fixture (not executed)\n');
  await writeFile(join(dir, 'service.mjs'), `import {createServer} from 'node:http';
    const ready = process.env.CRM__BootstrapEmail === 'factory-stage-admin@example.test' && !!process.env.CRM__BootstrapPassword;
    createServer((_, res) => res.end(ready ? 'ready' : 'missing bootstrap')).listen(${new URL(url).port}, '127.0.0.1');\n`);
  const verification = process.platform === 'win32'
    ? { fileName: 'powershell', arguments: ['-File', 'scripts/test.ps1'] }
    : { fileName: 'bash', arguments: ['scripts/test.sh'] };
  await writeFile(join(dir, '.factory', 'state.json'), JSON.stringify({
    name, status: 'completed', ...extra, deployment: { status: 'done', plan: { verification: [verification],
      probeBootstrap: { loginEnvironment: 'CRM__BootstrapEmail', passwordEnvironment: 'CRM__BootstrapPassword', loginFormat: 'email' },
      services: [
      { name: 'service', command: { fileName: process.execPath, arguments: ['service.mjs'] }, healthUrl: url, startupTimeoutSeconds: 8 },
    ] } },
  }));
  return { dir, url };
}


async function seedReleaseProject(name) {
  const { dir } = await seedRunnableProject(name, { plan: { tasks: [] } });
  const meta = join(dir, '.factory'), statePath = join(meta, 'state.json');
  const state = JSON.parse(await readFile(statePath, 'utf8'));
  const server = join(dir, 'scripts', 'server.mjs');
  const stage = await freePort();
  state.deployment.plan.stageServices = [{ name: 'frontend', browserEntryPoint: true, healthUrl: 'http://127.0.0.1:' + stage + '/',
    startupTimeoutSeconds: 10, command: { fileName: 'node', arguments: ['scripts/server.mjs', '--port', String(stage)] } }];
  state.sprints = [];
  for (const [number, goal, passed] of [[1, 'Rezerwacja miejsc i podsumowanie koszyka', 57], [2, 'Wybór terminu i filtrowanie wydarzeń', 75]]) {
    const version = '0.1.' + number;
    await writeFile(server, "import http from 'node:http';http.createServer((q,s)=>s.end('" + version +
      "|'+process.env.FACTORY_DATA_DIR+'|'+(process.env.NODE_ENV??'stage'))).listen(Number(process.argv[3]),'127.0.0.1');");
    const digests = [];
    for (const path of (await readdir(join(dir, 'scripts'))).sort()) {
      digests.push('scripts/' + path + ':' + createHash('sha256').update(await readFile(join(dir, 'scripts', path))).digest('hex').toUpperCase());
    }
    const fingerprint = createHash('sha256').update(digests.join('\n')).digest('hex');
    state.applicationVersion = { version, revision: number, fingerprint };
    const now = new Date().toISOString();
    state.sprints.push({ id: 'sprint-000' + number, number, status: 'completed', startedAt: now, finishedAt: now, goal,
      checks: [{ command: { fileName: 'dotnet', arguments: ['test', 'private-suite-arg'] }, exitCode: 0, at: now,
        cases: { passed, failed: 0, notRun: 1 }, output: 'private-test-output' }], report: { version: state.applicationVersion, capturedAt: now } });
    await writeFile(statePath, JSON.stringify(state));
    execFileSync('dotnet', [cliDll, 'stage-prepare', name, '--root', root], { cwd: root, timeout: 30000, stdio: 'pipe' });
  }
  state.status = 'running';
  state.activeSprintId = 'sprint-0003';
  state.sprints.push({ id: state.activeSprintId, number: 3, goal: 'Nowe prace', status: 'running' });
  state.deployment = { status: 'pending' };
  await writeFile(server, "throw Error('Dev must not be executed');");
  await writeFile(statePath, JSON.stringify(state));
  const detail = async () => (await fetch(api + '/api/projects/' + name)).json();
  return { meta, statePath, detail, action: '/projects/' + name + '/actions' };
}

test('release promotion starts Stage and Prod on different versions during an active sprint and stops each independently', async () => {
  const name = 'release-api';
  const { meta, detail, statePath, action } = await seedReleaseProject(name);
  const original = await readFile(statePath, 'utf8');
  const { releases } = await detail();
  assert.deepEqual(releases.map(x => x.version), ['0.1.2', '0.1.1']);
  assert.doesNotMatch(JSON.stringify(releases), /private-|server\.mjs|[Pp]assword|sourcePath/);
  const [recent, previous] = releases;
  assert.equal(previous.tests[0].passed, 57);
  const deploy = { action: 'production-launch', releaseId: recent.id, confirmExecution: true };
  const operator = await deletionOperator('release-operator');
  assert.equal((await post(action, deploy, operator)).status, 403);
  assert.equal((await post(action, { action: 'production-stop' }, operator)).status, 403);
  assert.equal((await post(action, { ...deploy, confirmExecution: false })).status, 400);
  assert.equal((await post(action, { ...deploy, releaseId: undefined })).status, 400);
  assert.equal((await post(action, { ...deploy, releaseId: '../release-api' })).status, 400);
  assert.equal((await post(action, { ...deploy, releaseId: randomBytes(16).toString('hex') })).status, 404);
  const run = async (target, releaseId) => {
    const response = await post(action, { action: target + (releaseId ? '-launch' : '-stop'), releaseId, confirmExecution: !!releaseId });
    assert.equal(response.status, 202);
    const job = await response.json();
    const data = await until(overview, d => d.jobs.some(j => j.id === job.id && j.status !== 'running'), 60000);
    assert.equal(data.jobs.find(j => j.id === job.id).exitCode, 0, target + ' operation failed');
  };
  const runtime = async target => JSON.parse(await readFile(join(meta, target + '-runtime.json'), 'utf8')).runtime;
  try {
    await Promise.all([run('stage', recent.id), run('production', previous.id)]);
    const [stage, prod] = await Promise.all([runtime('stage'), runtime('production')]);
    assert.notEqual(stage.urls[0], prod.urls[0]);
    assert.equal(stage.releaseId, recent.id);
    assert.equal(prod.releaseId, previous.id);
    assert.match(await (await fetch(stage.urls[0])).text(), /^0\.1\.2\|.*stage-data\|/);
    assert.match(await (await fetch(prod.urls[0])).text(), /^0\.1\.1\|.*production-data\|production$/);
    assert.equal((await detail()).productionRuntime.alive, true);
    await run('stage');
    assert.equal((await fetch(prod.urls[0])).status, 200);
    await run('production');
    assert.equal(await readFile(statePath, 'utf8'), original);
  } finally {
    for (const target of ['stage', 'production']) {
      const session = await runtime(target).catch(() => null);
      if (session?.sessionId && ['running', 'starting'].includes(session.status)) {
        await writeFile(join(meta, 'runtime', session.sessionId, 'stop.request'), session.sessionId);
        await until(() => runtime(target), r => ['failed', 'stopped'].includes(r.status));
      }
    }
  }
});

test('release selector and promotion dialogs stay available while sprint is running on desktop and mobile', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'release-ui';
  const { meta, detail } = await seedReleaseProject(name);
  const [recent, previous] = (await detail()).releases;
  await writeFile(join(meta, 'stage-runtime.json'), JSON.stringify({ project: name, runtime:
    { status: 'stopped', version: previous.version, releaseId: previous.id }, services: [] }));
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const viewport of [{ width: 1440, height: 1000 }, { width: 390, height: 844 }]) {
      const page = await browser.newPage({ viewport, colorScheme: viewport.width > 600 ? 'dark' : 'light' });
      const errors = [];
      page.on('pageerror', e => errors.push(e.message));
      await gotoAsAdmin(page, api + '/#/projects/' + name);
      const panel = page.getByRole('region', { name: 'Wersje aplikacji' });
      const toggle = panel.locator(':scope > details > summary');
      assert.ok(await panel.evaluate(el => el.previousElementSibling.matches('.kanban')));
      assert.equal(await toggle.evaluate(el => el.parentElement.open), false);
      await toggle.click();
      await panel.getByText('75/75 (100%)').waitFor();
      const env = page.locator('.environment-row');
      for (const row of await env.all()) {
        await row.locator('summary strong').click();
        await row.locator('.environment-content').waitFor();
      }
      await env.nth(0).getByRole('button', { name: 'Wdróż na Stage' }).click();
      await page.getByRole('dialog').getByText('Wersja ' + recent.version).waitFor();
      await page.keyboard.press('Escape');
      await env.nth(1).getByRole('button', { name: 'Wdróż na Prod' }).click();
      await page.getByRole('dialog').getByText('Wersja ' + previous.version).waitFor();
      await page.keyboard.press('Escape');
      await panel.getByRole('radio').last().check();
      await toggle.press('Enter');
      await panel.locator('input[type="radio"]').last().waitFor({ state: 'hidden' });
      await toggle.click();
      assert.ok(await panel.getByRole('radio').last().isChecked());
      await panel.getByText('57/57 (100%)').waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      if (process.env.PANEL_RELEASE_SCREENSHOTS) {
        await panel.screenshot({ path: join(process.env.PANEL_RELEASE_SCREENSHOTS, 'release-' + viewport.width + '.png') });
        await page.locator('.environment-list').screenshot({ path: join(process.env.PANEL_RELEASE_SCREENSHOTS, 'environments-' + viewport.width + '.png') });
      }
      await panel.getByRole('button', { name: 'Wdróż na Prod' }).click();
      const dialog = page.getByRole('dialog');
      await dialog.getByText('Wersja ' + previous.version).waitFor();
      assert.equal(await dialog.getByRole('checkbox').isChecked(), false);
      await page.route('**/api/projects/release-ui/actions', route => route.fulfill({ status: 409, json: { error: 'Test' } }));
      const submitted = page.waitForRequest(r => r.url().endsWith('/release-ui/actions'));
      await dialog.getByRole('checkbox').check();
      await dialog.getByRole('button', { name: 'Potwierdź' }).click();
      assert.deepEqual((await submitted).postDataJSON(), { action: 'production-launch', confirmExecution: true, releaseId: previous.id });
      assert.deepEqual(errors, []);
      await page.close();
    }
  } finally { await browser.close(); }
});

test('launch and session-scoped stop use the actual factory supervisor', async () => {
  const name = 'runnable';
  const { dir, url } = await seedRunnableProject(name);
  const action = `/projects/${name}/actions`;
  const run = async name => {
    const response = await post(action, { action: name, confirmExecution: name === 'launch' });
    assert.equal(response.status, 202);
    const job = await response.json();
    const data = await until(overview, d => d.jobs.some(j => j.id === job.id && j.status !== 'running'), 48000);
    const result = data.jobs.find(j => j.id === job.id);
    assert.equal(result.exitCode, 0, `CLI ${name}: ${JSON.stringify(result)}`);
    return data.projects.find(p => p.name === job.project);
  };
  try {
    const started = await run('launch');
    assert.equal(started.runtime.status, 'running');
    if (!started.runtime.supervisorAlive)
      await until(overview, snapshot => snapshot.projects.find(p => p.name === name)?.runtime.supervisorAlive, 3000);
    assert.equal(await (await fetch(url)).text(), 'ready');
    const account = await fetch(api + `/api/projects/${name}/stage-admin`);
    assert.equal(account.status, 200);
    assert.equal((await account.json()).login, 'factory-stage-admin@example.test');
    const stopped = await run('stop');
    assert.equal(stopped.runtime.status, 'stopped');
    assert.equal(stopped.runtime.supervisorAlive, false);
    await assert.rejects(fetch(url));
  } finally {
    // Emergency cleanup of this disposable fixture even when a supervisor identity assertion fails.
    // Never use this fallback on real projects; it bypasses CLI's PID/start-time check.
    const read = async () => JSON.parse(await readFile(join(dir, '.factory', 'state.json'), 'utf8')).runtime;
    const runtime = await read();
    if (/^[a-f0-9]{32}$/.test(runtime?.sessionId ?? '') && ['starting', 'running'].includes(runtime.status)) {
      await writeFile(join(dir, '.factory', 'runtime', runtime.sessionId, 'stop.request'), runtime.sessionId);
      await until(read, value => value?.status === 'stopped' || value?.status === 'failed');
    }
  }
});

test('runtime repair stops only the reported Dev session, starts once, and allows a confirmed manual retry', async () => {
  // The host and Dev service are real. Only the subsequent sprint uses a failing stub, never an agent.
  const stub = join(root, 'runtime-repair-cli');
  await mkdir(stub);
  await writeFile(join(stub, 'stub.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><AssemblyName>SoftwareFactory.Cli</AssemblyName></PropertyGroup></Project>');
  await writeFile(join(stub, 'Program.cs'), `
    using System.IO;
    using System.Text.Json;
    var file = Path.Combine(args[3], "projects", args[1], ".factory", "state.json");
    using var state = JsonDocument.Parse(File.ReadAllText(file));
    var runtime = state.RootElement.GetProperty("runtime");
    File.AppendAllText(Path.Combine(args[3], "repair.jsonl"), JsonSerializer.Serialize(new { args, runtime }) + System.Environment.NewLine);
    return 19;`);
  execFileSync('dotnet', ['build', join(stub, 'stub.csproj'), '-o', join(stub, 'out'), '--nologo'], { stdio: 'pipe' });
  const name = 'repair-dev';
  const session = randomBytes(16).toString('hex');
  const plan = { architecture: 'fixture', tasks: [{ id: 'task-101', title: 'Dev fixture', status: 'done', ownedPaths: ['service.mjs'] }] };
  const bug = { id: 'bug-0001', taskId: 'task-101', reportedBy: 'logAnalyst', title: 'Dev error', status: 'open',
    logFingerprint: 'A'.repeat(64), logEvidenceIds: [randomBytes(16).toString('hex')], description: `Runtime session: ${session}; version: unknown.` };
  const { dir, url } = await seedRunnableProject(name, { plan, bugs: [bug] });
  await seedRunnableProject('repair-stopped', { plan, bugs: [bug], runtime: { sessionId: session, status: 'stopped' } });
  await seedRunnableProject('repair-stale', { plan, bugs: [bug], runtime: { sessionId: randomBytes(16).toString('hex'), status: 'failed' } });
  await seedRunnableProject('repair-closed', { plan, bugs: [{ ...bug, status: 'resolved' }], runtime: { sessionId: session, status: 'failed' } });
  const host = spawn('dotnet', [cliDll, 'runtime-host', name, '--root', root, '--session', session, '--allow-exec'],
    { cwd: root, windowsHide: true, stdio: 'ignore' });
  const route = `/projects/${name}`;
  const detail = async base => (await fetch(base + '/api' + route)).json();
  const stop = join(dir, '.factory', 'runtime', session, 'stop.request');
  let panel;
  try {
    const active = await until(() => detail(api), d => d.project.runtime.status === 'running' && d.project.runtime.supervisorAlive);
    assert.equal(active.project.lock, 'held');
    assert.deepEqual(active.runtimeRepair.bugIds, [bug.id]);
    assert.equal(active.runtimeRepair.canResume, true);
    assert.equal((await post(route + '/actions', { action: 'runtime-repair', confirmExecution: false })).status, 400);
    assert.equal((await post(route + '/actions', { action: 'runtime-repair', confirmExecution: true }, '')).status, 401);
    assert.equal(await (await fetch(url)).text(), 'ready');

    const base = await openPanel(true, join(stub, 'out', 'SoftwareFactory.Cli.dll'), false, true);
    panel = instances.find(instance => instance.base === base);
    const jobs = async () => (await (await fetch(base + '/api/overview')).json()).jobs.filter(job => job.action === 'runtime-repair');
    const first = await until(jobs, list => list.some(job => job.project === name && job.status === 'failed'), 30000);
    assert.equal(first.length, 1);
    assert.equal(first[0].step, 'start');
    assert.equal(first[0].exitCode, 19);
    assert.equal((await readFile(stop, 'utf8')).trim(), session);
    await assert.rejects(fetch(url));
    const failed = await until(() => detail(base), d => d.runtimeRepair?.phase === 'failed');
    assert.equal(failed.runtimeRepair.canResume, true);
    assert.equal(failed.project.lock, 'free');
    const retry = await post(route + '/actions', { action: 'runtime-repair', confirmExecution: true }, adminCookies.get(base), base);
    assert.equal(retry.status, 202);
    const manual = await retry.json();
    assert.equal(manual.action, 'runtime-repair');
    const all = await until(jobs, list => list.some(job => job.id === manual.id && job.status === 'failed'));
    assert.equal(all.length, 2);
    const calls = (await readFile(join(root, 'repair.jsonl'), 'utf8')).trim().split(/\r?\n/).map(line => JSON.parse(line));
    assert.equal(calls.length, 2);
    for (const { args, runtime } of calls) {
      assert.deepEqual(args.slice(0, 2), ['start', name]);
      assert.ok(args.includes('--allow-exec'));
      assert.ok(!args.includes('--retry-failed'));
      assert.equal(runtime.sessionId, session);
      assert.equal(runtime.status, 'stopped');
    }
    panel.child.kill();
    await panel.exited;
    const crashed = { ...bug, logSessionId: session, description: 'Evidence from the final runtime review' };
    const failedDev = { sessionId: session, status: 'failed' };
    await seedRunnableProject('repair-crash', { plan, bugs: [crashed], runtime: failedDev });
    await seedRunnableProject('repair-no-evidence', { plan, bugs: [{ ...crashed, logEvidenceIds: [] }], runtime: failedDev });
    await seedRunnableProject('repair-wrong-role', { plan, bugs: [{ ...crashed, reportedBy: 'qa' }], runtime: failedDev });
    await seedRunnableProject('repair-blocked', { plan, status: 'blocked', bugs: [crashed], runtime: failedDev });
    await seedRunnableProject('repair-prior', { plan, bugs: [crashed], runtime: failedDev });
    await writeFile(join(root, 'projects', 'repair-prior', '.factory', 'runtime-repair.json'),
      JSON.stringify([{ at: new Date(0).toISOString(), bugIds: [bug.id], fingerprints: [bug.logFingerprint] }]));
    const reboot = await openPanel(true, join(stub, 'out', 'SoftwareFactory.Cli.dll'), false, true);
    panel = instances.find(instance => instance.base === reboot);
    const restarted = await until(async () => (await (await fetch(reboot + '/api/overview')).json()).jobs,
      list => list.some(job => job.project === 'repair-crash' && job.status === 'failed'));
    assert.deepEqual(restarted.filter(job => job.action === 'runtime-repair').map(job => job.project), ['repair-crash']);
    assert.equal((await detail(reboot)).runtimeRepair.phase, 'failed');
    assert.equal((await post('/projects/repair-stale/actions', { action: 'runtime-repair', confirmExecution: true },
      adminCookies.get(reboot), reboot)).status, 409);
  } finally {
    if (panel) { panel.child.kill(); await panel.exited; }
    if (host.exitCode === null) {
      await writeFile(stop, session);
      await until(() => host.exitCode, code => code !== null);
    }
  }
});

test('runtime repair view explains Dev downtime and requires consent even when Dev holds the project lock', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    const requests = [];
    await page.route('**/api/projects/sample-app', async route => {
      const response = await route.fetch();
      const data = await response.json();
      Object.assign(data.project, { status: 'completed', lock: 'held' });
      data.runtimeRepair = { bugIds: ['bug-0910', 'bug-0911'], phase: requests.length ? 'stopping' : 'manual', canResume: !requests.length };
      await route.fulfill({ response, json: data });
    });
    await page.route('**/api/projects/sample-app/actions', async route => {
      requests.push(route.request().postDataJSON());
      await route.fulfill({ status: 202, json: { id: 'repair-ui', project: 'sample-app', action: 'runtime-repair', step: 'stop',
        status: 'running', startedAt: new Date().toISOString(), finishedAt: null, exitCode: null } });
    });
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    const repair = page.locator('.runtime-repair');
    await repair.getByText(/bug-0910, bug-0911/).first().waitFor();
    assert.equal(await page.getByRole('button', { name: 'Wznów po błędzie' }).isDisabled(), true);
    const resume = repair.getByRole('button', { name: 'Wznów naprawę' });
    await resume.click();
    const dialog = page.getByRole('dialog');
    assert.match(await dialog.innerText(), /zatrzyma.*Dev/);
    const confirm = dialog.getByRole('button', { name: 'Potwierdź' });
    await confirm.click();
    assert.equal(requests.length, 0);
    await dialog.getByRole('checkbox', { name: /koszty/ }).check();
    await confirm.click();
    await repair.getByText(/zatrzymuje Dev przed naprawą/).waitFor();
    assert.deepEqual(requests, [{ action: 'runtime-repair', confirmExecution: true }]);
    assert.equal(await resume.count(), 0);
  } finally { await browser.close(); }
});

test('factory usage remains global when filtering projects, handles missing data and fits on phones', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const data = await overview();
    const page = await browser.newPage();
    page.setDefaultTimeout(7500);
    await page.route('**/api/overview', route => route.fulfill({ json: data }));
    await gotoAsAdmin(page);
    const stats = page.getByRole('region', { name: 'Podsumowanie fabryki' });
    const tokens = stats.locator('.metric-tokens');
    const cost = stats.locator('.metric-cost');
    await stats.waitFor();
    assert.equal(await tokens.locator('strong').textContent(), Math.round(data.factoryUsage.totalTokens / 1_000_000).toLocaleString('pl-PL') + ' mln');
    assert.ok((await tokens.getAttribute('title')).includes(data.factoryUsage.totalTokens.toLocaleString('pl-PL')));
    assert.equal(await stats.getByText('Aktywne wywołania').count(), 0);
    const original = await stats.innerText();
    await page.getByRole('searchbox', { name: 'Szukaj projektu' }).fill('sample-app');
    await page.getByLabel('Projekt na mapie').selectOption('sample-app');
    assert.equal(await stats.innerText(), original);

    data.factoryUsagePartial = false;
    data.factoryUsage = { ...data.factoryUsage, totalTokens: 1_283_409_512, costUsd: 1234.56789, records: 5, costRecords: 5, tokenRecords: 5 };
    await page.reload();
    await tokens.getByText('1283 mln', { exact: true }).waitFor();
    assert.match(await tokens.getAttribute('title'), /1\s283\s409\s512/);
    await cost.getByText(/1234,57\sUSD/).waitFor();
    assert.match(await cost.getAttribute('title'), /1234,56789\sUSD/);
    await page.evaluate(() => document.fonts.ready);
    for (const width of [1800, 1440, 1201, 960, 600, 390, 320]) {
      await page.setViewportSize({ width, height: 900 });
      assert.equal(await stats.evaluate(el => el.scrollWidth <= el.clientWidth + 1), true, 'width ' + width);
      assert.equal(await stats.locator('strong').evaluateAll(nodes => nodes.every(node =>
        node.scrollWidth <= node.clientWidth + 1 && node.clientHeight < 1.5 * parseFloat(getComputedStyle(node).lineHeight))), true, 'width ' + width);
      if (process.env.PANEL_FACTORY_PREVIEW) {
        const head = await page.locator('.page-head').boundingBox();
        const row = await stats.boundingBox();
        await page.screenshot({path:join(process.env.PANEL_FACTORY_PREVIEW, 'fabryka-' + width + '.png'),
          clip: { x: head.x - 12, y: head.y - 12, width: head.width + 24, height: row.y + row.height - head.y + 24 }});
      }
    }
    data.factoryUsage = { ...data.factoryUsage, costRecords: 4, totalTokens: 39_660_857 };
    await page.reload();
    await cost.getByText('Dane częściowe').waitFor();
    await tokens.getByText('40 mln', { exact: true }).waitFor();
    assert.equal(await tokens.locator('small').count(), 0);
    data.factoryUsage.totalTokens = 420_000;
    await page.reload();
    await tokens.getByText('< 1 mln', { exact: true }).waitFor();
    data.factoryUsage = { ...data.factoryUsage, totalTokens: null, costUsd: 0, tokenRecords: 0, costRecords: 5 };
    await page.reload();
    await tokens.getByText('—').waitFor();
    await cost.getByText(/^0,00\sUSD$/).waitFor();
    assert.equal(await cost.locator('small').count(), 0);
  } finally { await browser.close(); }
});

test('overview shows CPU, RAM and disk on desktop and mobile', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    for (const width of [1440, 360]) {
      const page = await browser.newPage({ viewport: { width, height: 900 } });
      await page.route('**/api/server-metrics', route => route.fulfill({ json: {
        cpu: { percent: 31, cores: 4 }, memory: { percent: 50, usedBytes: 4 * 1024 ** 3, totalBytes: 8 * 1024 ** 3 },
        disk: { percent: 25, usedBytes: 20 * 1024 ** 3, totalBytes: 80 * 1024 ** 3 },
      } }));
      await gotoAsAdmin(page, api + '/#/');
      const section = page.getByRole('region', { name: 'Stan serwera' });
      await section.getByText('31%', { exact: true }).waitFor();
      await section.getByText('4 vCPU', { exact: true }).waitFor();
      await section.getByText('4 / 8 GB', { exact: true }).waitFor();
      await section.getByText('20 / 80 GB', { exact: true }).waitFor();
      assert.equal(await section.getByRole('progressbar').count(), 3);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      await page.close();
    }
  } finally { await browser.close(); }
});

test('interrupted sprint waits 30 seconds, preserves workspace and schedules one retry', async () => {
  const stub = join(root, 'stub-cli');
  await mkdir(stub, { recursive: true });
  await writeFile(join(stub, 'stub.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><AssemblyName>SoftwareFactory.Cli</AssemblyName></PropertyGroup></Project>');
  await writeFile(join(stub, 'Program.cs'), 'System.IO.File.WriteAllText(System.Environment.GetEnvironmentVariable("FACTORY_TEST_RETRY_MARKER")!, string.Join(" ", args));');
  execFileSync('dotnet', ['build', join(stub, 'stub.csproj'), '-o', join(stub, 'out'), '--nologo'], { stdio: 'pipe', env: { ...process.env, DOTNET_CLI_TELEMETRY_OPTOUT: '1' } });
  const name = 'interrupted-monitor';
  const project = join(root, 'projects', name);
  const history = join(project, '.factory', 'history');
  const attempt = 'attempt-01-1234567890abcdef1234567890abcdef';
  const workspace = join(root, 'workspaces', name, 'task-101', attempt);
  await mkdir(history, { recursive: true });
  await mkdir(join(workspace, 'src', 'task-101'), { recursive: true });
  await writeFile(join(workspace, 'src', 'task-101', 'work.txt'), 'unfinished work');
  await writeFile(workspace + '.baseline.json', '{}');
  const start = new Date(Date.now() - 120000).toISOString();
  const activity = new Date(Date.now() - 60000).toISOString();
  await writeFile(join(project, '.factory', 'state.json'), JSON.stringify({
    name, goal: 'test', status: 'running', activeSprintId: 'sprint-0001',
    plan: { architecture: 'test', tasks: [{ id: 'task-101', status: 'running', attempts: 1, ownedPaths: ['src/task-101'], startTask: start, sessionStart: start }] },
    sprints: [{ id: 'sprint-0001', number: 1, status: 'running', taskIds: ['task-101'] }],
  }));
  await writeFile(join(history, 'events.jsonl'), JSON.stringify({ at: activity, kind: 'pi.event', taskId: 'task-101', sprintId: 'sprint-0001', data: {} }) + '\n');
  const marker = join(stub, 'invoked.txt');
  process.env.FACTORY_TEST_RETRY_MARKER = marker;
  try {
    await openPanel(true, join(stub, 'out', 'SoftwareFactory.Cli.dll'), true);
    await delay(25000);
    assert.equal(await readFile(marker, 'utf8').then(() => true, () => false), false);
    await until(() => readFile(marker, 'utf8'), text => text.includes('--retry-failed') && text.includes(name), 20000);
    const saved = JSON.parse(await readFile(join(project, '.factory', 'state.json'), 'utf8'));
    assert.equal(saved.sprints[0].status, 'interrupted');
    assert.equal(saved.plan.tasks[0].status, 'failed');
    assert.equal(Date.parse(saved.plan.tasks[0].sessionEnd), Date.parse(activity));
    assert.equal(saved.plan.tasks[0].reworkWorkspace, attempt);
    assert.equal(saved.autoResumePending, false);
  } finally { delete process.env.FACTORY_TEST_RETRY_MARKER; }
});

test('retry status changes to running when the sprint starts and returns after failure', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    const page = await browser.newPage();
    let running = false;
    let finished = false;
    let sprintStarted = false;
    const job = { id: 'retry-ui-test', project: 'sample-app', action: 'retry', step: 'retry', status: 'running', startedAt: new Date().toISOString(), finishedAt: null, exitCode: null };
    await page.route('**/api/overview', async route => {
      const response = await route.fetch();
      const data = await response.json();
      if (running) data.jobs.unshift({ ...job, status: finished ? 'failed' : 'running' });
      if (sprintStarted && !finished) {
        const project = data.projects.find(item => item.name === 'sample-app');
        Object.assign(project, { status: 'running', lock: 'held', activeSprintId: 'sprint-0099', latestSprint: { id: 'sprint-0099', number: 99, status: 'running', kind: 'correction' } });
      }
      await route.fulfill({ response, json: data });
    });
    await page.route('**/api/projects/sample-app', async route => {
      const response = await route.fetch();
      const data = await response.json();
      if (sprintStarted && !finished) Object.assign(data.project, { status: 'running', lock: 'held', activeSprintId: 'sprint-0099', latestSprint: { id: 'sprint-0099', number: 99, status: 'running', kind: 'correction' } });
      await route.fulfill({ response, json: data });
    });
    await page.route('**/api/projects/sample-app/actions', async route => {
      await route.fulfill({ status: 202, json: job });
    });
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    await page.getByRole('button', { name: 'Wznów po błędzie' }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('checkbox', { name: /Zezwalam/ }).check();
    await dialog.getByRole('button', { name: 'Potwierdź' }).click();
    await page.locator('.project-head-actions').getByText('Wznawianie', { exact: true }).waitFor();
    assert.equal(await page.getByRole('button', { name: 'Wznów po błędzie' }).isDisabled(), true);
    running = true;
    await delay(5500);
    await page.locator('.project-head-actions').getByText('Wznawianie', { exact: true }).waitFor();
    sprintStarted = true;
    await page.locator('.project-head-actions').getByText('W toku', { exact: true }).waitFor({ timeout: 10000 });
    finished = true;
    await page.locator('.project-head-actions').getByText('Zablokowany', { exact: true }).waitFor({ timeout: 10000 });
  } finally { await browser.close(); }
});

test('ordinary accounts can download a ZIP of the accepted project and exclude workspace and private files', async () => {
  const name = 'source-zip';
  const writeFixture = async (relative, text) => {
    const path = join(root, relative);
    await mkdir(dirname(path), { recursive: true });
    await writeFile(path, text);
  };
  const prefix = `projects/${name}`;
  for (const [file, text] of Object.entries({
    '.factory/state.json': JSON.stringify({ name, status: 'running' }),
    '.factory/runtime.json': 'private runtime',
    '.secrets/login.txt': 'private',
    '.git/config': 'private repository config',
    '.github/workflows/build.yml': 'name: Build',
    '.env': 'PRIVATE_KEY=secret',
    '.env.development.local': 'PRIVATE_KEY=secret',
    '.env.example': 'PRIVATE_KEY=',
    'docs/feedback.md': 'operator notes',
    'docs/run.md': 'run the application',
    'src/.vite/deps/cached.js': 'generated',
    'tests/browser/playwright/.auth/user.json': 'session',
    'src/secrets.json': 'private',
    'src/local.db-journal': 'runtime data',
    'src/service.log': 'application log',
    'src/test.key': 'private key',
    'src/app.js': 'export const accepted = true;',
    'src/app.db': 'runtime data',
    'src/node_modules/lib/index.js': 'installed library',
    'tests/app.test.js': 'console.log("test");',
  })) await writeFixture(`${prefix}/${file}`, text);
  await writeFixture(`workspaces/${name}/task-001/attempt-01/src/unfinished.js`, 'work in progress');
  // Excluded runtime files must not hit the source-file size limit during hashing.
  const { truncate } = await import('node:fs/promises');
  await truncate(join(root, prefix, 'src/app.db'), 33 * 1024 * 1024);

  const url = `${api}/api/projects/${name}/source.zip`;
  assert.equal((await rawFetch(url)).status, 401);
  const invite = await (await post('/admin/invite', {})).json();
  const registration = await post('/auth/register', { username: 'zip-reader',
    password: 'fixture-' + randomBytes(24).toString('hex'), invite: invite.code }, '');
  assert.equal(registration.status, 200);
  const cookie = registration.headers.get('set-cookie').split(';')[0];
  assert.equal((await registration.json()).account.isAdmin, false);
  const options = { headers: { Cookie: cookie } };
  const response = await rawFetch(url, options);
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('content-type'), 'application/zip');
  assert.match(response.headers.get('content-disposition'), /attachment;.*source-zip-main\.zip/);
  assert.equal(response.headers.get('cache-control'), 'no-store');
  const zip = Buffer.from(await response.arrayBuffer());
  const end = zip.length - 22;
  assert.equal(zip.readUInt32LE(end), 0x06054b50);
  const count = zip.readUInt16LE(end + 10);
  let offset = zip.readUInt32LE(end + 16);
  const paths = [];
  for (let i = 0; i < count; i++) {
    assert.equal(zip.readUInt32LE(offset), 0x02014b50);
    const length = zip.readUInt16LE(offset + 28);
    paths.push(zip.toString('utf8', offset + 46, offset + 46 + length));
    offset += 46 + length + zip.readUInt16LE(offset + 30) + zip.readUInt16LE(offset + 32);
  }
  assert.deepEqual(paths.sort(), ['.env.example', '.github/workflows/build.yml', 'docs/run.md', 'src/app.js', 'tests/app.test.js']);
  await writeFixture(`${prefix}/.factory/integration.json`, '{}');
  assert.equal((await rawFetch(url, options)).status, 409);
  await rm(join(root, prefix, '.factory/integration.json'));
  assert.equal((await rawFetch(`${api}/api/projects/missing-test-project/source.zip`, options)).status, 404);
  assert.equal((await rawFetch(`${api}/api/projects/bad%20name/source.zip`, options)).status, 400);
  await writeFixture('projects/empty-zip/.factory/state.json', JSON.stringify({name:'empty-zip',status:'created'}));
  assert.equal((await rawFetch(`${api}/api/projects/empty-zip/source.zip`, options)).status, 409);

  if (process.env.PANEL_TEST_BROWSER === '1') {
    const { chromium } = await import('playwright');
    const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
    try {
      const page = await browser.newPage({ acceptDownloads: true });
      const separator = cookie.indexOf('=');
      await page.context().addCookies([{ name: cookie.slice(0, separator), value: cookie.slice(separator + 1),
        domain: new URL(api).hostname, path: '/api', httpOnly: true, sameSite: 'Strict' }]);
      await page.goto(`${api}/#/projects/${name}`);
      const received = page.waitForEvent('download');
      await page.getByRole('button', { name: 'Pobierz kod ZIP' }).click();
      const download = await received;
      assert.equal(download.suggestedFilename(), 'source-zip-main.zip');
      assert.equal(await download.failure(), null);
      assert.equal((await readFile(await download.path())).readUInt32LE(0), 0x04034b50);
      await page.route('**/source.zip', route => route.fulfill({ contentType: 'text/html', body: '<html></html>' }));
      await page.getByRole('button', { name: 'Pobierz kod ZIP' }).click();
      await page.getByText('Serwer nie zwrócił archiwum ZIP.', { exact: false }).waitFor({ timeout: 5000 });
    } finally { await browser.close(); }
  }
});

test('project display name is optional, validated and stored separately from the project state', async () => {
  const name = 'project-name-api';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(dir, { recursive: true });
  const snapshot = JSON.stringify({ name, status: 'running', activeSprintId: 'sprint-0001' });
  const statePath = join(dir, 'state.json');
  await writeFile(statePath, snapshot);
  const project = async () => (await (await fetch(`${api}/api/projects/${name}`)).json()).project;
  const route = `/projects/${name}/display-name`;
  assert.equal((await project()).displayName, name);
  assert.equal((await post(route, { displayName: 'Nazwa' }, '')).status, 401);
  for (const displayName of ['', '  ', 'a'.repeat(101), 'Pierwsza\nDruga']) {
    assert.equal((await post(route, { displayName })).status, 400);
  }
  const displayName = 'Łódź i okolice';
  const saved = await post(route, { displayName: `  ${displayName}  ` });
  assert.equal(saved.status, 200);
  assert.deepEqual(await saved.json(), { displayName });
  assert.equal(await readFile(statePath, 'utf8'), snapshot);
  assert.equal((await project()).name, name);
  assert.equal((await project()).displayName, displayName);
  assert.equal((await overview()).projects.find(item => item.name === name).displayName, displayName);
});

test('admin can rename a project in the panel without changing its link', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'project-name-ui';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(dir, { recursive: true });
  await writeFile(join(dir, 'state.json'), JSON.stringify({ name, status: 'created' }));
  const displayName = 'Nowa nazwa projektu';
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    await gotoAsAdmin(page, `${api}/#/projects/${name}`);
    await page.getByRole('button', { name: 'Zmień nazwę' }).click();
    const dialog = page.getByRole('dialog', { name: 'Zmień nazwę projektu' });
    const input = dialog.getByLabel('Nazwa wyświetlana');
    assert.equal(await input.inputValue(), name);
    await input.fill(displayName);
    await dialog.getByRole('button', { name: 'Zapisz nazwę' }).click();
    await dialog.waitFor({ state: 'hidden' });
    await page.getByRole('heading', { name: displayName, exact: true }).waitFor();
    assert.equal(new URL(page.url()).hash, `#/projects/${name}`);
    await page.getByRole('link', { name: 'Wszystkie projekty' }).click();
    await page.getByRole('searchbox', { name: 'Szukaj projektu' }).fill('Nowa nazwa');
    const link = page.getByRole('link', { name: displayName });
    await link.waitFor();
    assert.equal(await link.getAttribute('href'), `#/projects/${name}`);
    await link.click();
    await page.getByRole('heading', { name: displayName, exact: true }).waitFor();
  } finally { await browser.close(); }
});

test('admin project deletion hides the control for operators and confirms removal on a phone', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'delete-ui';
  const { displayName, statePath } = await seedDeletionProject(name);
  const url = `${api}/#/projects/${name}`;
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const operator = await browser.newPage();
    const [key, value] = (await deletionOperator('delete-ui-operator')).split('=');
    await operator.context().addCookies([{ name: key, value, domain: new URL(api).hostname, path: '/api', httpOnly: true, sameSite: 'Strict' }]);
    await operator.goto(url);
    await operator.getByRole('heading', { name: displayName, exact: true }).waitFor();
    const button = { name: 'Usuń projekt', exact: true };
    assert.equal(await operator.getByRole('button', button).count(), 0);
    await operator.close();

    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    await gotoAsAdmin(page, url);
    const open = page.getByRole('button', button);
    const dialog = page.getByRole('dialog', button);
    const input = dialog.getByLabel('Identyfikator projektu', { exact: true });
    const submit = dialog.getByRole('button', { name: 'Usuń trwale' });
    await open.click();
    await input.fill(displayName);
    assert.ok(await submit.isDisabled());
    await input.fill(name);
    assert.ok(await submit.isEnabled());
    await dialog.getByRole('button', { name: 'Anuluj' }).click();
    await dialog.waitFor({ state: 'hidden' });
    assert.ok((await stat(statePath)).isFile());
    await open.click();
    await input.waitFor();
    assert.equal(await input.inputValue(), '');
    assert.ok(await submit.isDisabled());
    assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
    await input.fill(name);
    if (process.env.PANEL_TEST_SCREENSHOTS)
      await dialog.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'delete-project-390.png') });
    await submit.click();
    await page.waitForURL(`${api}/#/projects`);
    await page.getByText('Usunięto projekt', { exact: true }).waitFor();
    const removed = page.locator(`a[href="#/projects/${name}"]`);
    await removed.first().waitFor({ state: 'detached' });
    await page.reload();
    await page.getByRole('searchbox', { name: 'Szukaj projektu' }).waitFor();
    assert.equal(await removed.count(), 0);
    await assert.rejects(stat(statePath), { code: 'ENOENT' });
  } finally { await browser.close(); }
});

test('sprint names use archived labels without changing state or overriding planned names', async () => {
  const name = 'archived-sprints';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(dir, { recursive: true });
  const state = JSON.stringify({ name, status: 'completed', sprints: [
    { id: 'sprint-0001', number: 1, name: 'Logowanie pracowników' },
    { id: 'sprint-0002', number: 2, goal: 'Dodawanie konta' },
  ] });
  await writeFile(join(dir, 'state.json'), state);
  const path = join(dir, 'sprint-names.json');
  await writeFile(path, JSON.stringify({ 'sprint-0001': 'Inna nazwa', 'sprint-0002': 'Rejestracja nowego handlowca' }));
  const read = async () => (await (await fetch(api + '/api/projects/' + name)).json()).sprints.map(s => s.name);
  assert.deepEqual(await read(), ['Rejestracja nowego handlowca', 'Logowanie pracowników']);
  assert.equal((await overview()).projects.find(p => p.name === name).latestSprint.name, 'Rejestracja nowego handlowca');
  await writeFile(path, '{');
  assert.deepEqual(await read(), ['Dodawanie konta', 'Logowanie pracowników']);
  assert.equal(await readFile(join(dir, 'state.json'), 'utf8'), state);
});

test('project sprint status follows the saved sprint as it finishes', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'sprint-status';
  const dir = join(root, 'projects', name, '.factory');
  await mkdir(dir, { recursive: true });
  const path = join(dir, 'state.json');
  const id = 'sprint-0002';
  const state = {
    name, status: 'running', activeSprintId: id,
    sprints: [{ id: 'sprint-0001', number: 1, status: 'blocked' }, { id, number: 2, status: 'running' }],
  };
  await writeFile(path, JSON.stringify(state));
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage();
    await gotoAsAdmin(page, `${api}/#/projects/${name}`);
    const row = page.locator('.sprint-state-row');
    await row.getByText('W toku', { exact: true }).waitFor();
    assert.equal(await row.locator('dt').textContent(), 'Aktywny sprint (zapis)');
    await row.getByText(id, { exact: true }).waitFor();

    state.status = 'completed';
    state.activeSprintId = null;
    state.sprints[1].status = 'completed';
    await writeFile(path, JSON.stringify(state));
    // The project page should reflect completion without a reload or opening the history.
    await row.getByText('Gotowy', { exact: true }).waitFor({ timeout: 10000 });
    assert.equal(await row.locator('dt').textContent(), 'Ostatni sprint');
    await row.getByText(id, { exact: true }).waitFor();
  } finally { await browser.close(); }
});

test('workspace cleanup dialog previews and confirms deletion without starting agents', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const name = 'cleanup-ui';
  const f = await seedCleanupProject(name);
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    await gotoAsAdmin(page, `${api}/#/projects/${name}`);
    const button = page.getByRole('button', { name: 'Wyczyść stare próby' });
    await button.click();
    const dialog = page.getByRole('dialog', { name: 'Wyczyść stare próby' });
    await dialog.getByText(/Próby do usunięcia: 3/).waitFor();
    await dialog.getByText(/24 B/).waitFor();
    await dialog.getByRole('button', { name: 'Anuluj' }).click();
    assert.equal(await readFile(f.stale[0] + '.baseline.json', 'utf8'), '{}');
    await button.click();
    assert.equal(await dialog.getByRole('checkbox').isChecked(), false);
    await dialog.getByRole('checkbox').check();
    await dialog.getByRole('button', { name: 'Usuń stare próby' }).click();
    await dialog.getByRole('status').getByText(/Usunięte próby: 3/).waitFor();
    assert.equal((await overview()).jobs.some(job => job.project === name), false);
    assert.equal(await readFile(join(f.metadata, 'state.json'), 'utf8'), f.state);
  } finally { await browser.close(); }
});

test('browser login, invite generation, registration and logout preserve the selected project', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    const url = `${api}/#/projects/sample-app`;
    const page = await browser.newPage({ viewport: { width: 360, height: 800 } });
    await page.goto(url);
    await page.getByRole('heading', { name: 'Zaloguj się' }).waitFor();
    await page.getByLabel('Login', { exact: true }).fill('admin');
    await page.getByLabel('Hasło', { exact: true }).fill(adminPassword);
    await page.getByRole('button', { name: 'Zaloguj się' }).click();
    await page.getByRole('heading', { name: 'sample-app', exact: true }).waitFor();
    await page.getByRole('link', { name: 'Ustawienia', exact: true }).click();
    await page.getByRole('button', { name: 'Wygeneruj nowy kod' }).click();
    const invite = await page.getByLabel('Nowy kod rejestracyjny').inputValue();
    assert.match(invite, /^[a-f0-9]{48}$/);
    await page.getByRole('button', { name: 'Wyloguj' }).click();
    await page.goto(url);
    await page.getByRole('button', { name: 'Zarejestruj się' }).click();
    await page.getByLabel('Login', { exact: true }).fill('browser-operator');
    const password = 'fixture-browser-' + randomBytes(24).toString('hex');
    await page.getByLabel('Hasło', { exact: true }).fill(password);
    await page.getByLabel('Powtórz hasło').fill(password);
    await page.getByLabel('Kod rejestracyjny').fill(invite);
    await page.getByRole('button', { name: 'Utwórz konto' }).click();
    await page.getByRole('heading', { name: 'sample-app', exact: true }).waitFor();
    await page.reload();
    await page.getByRole('button', { name: 'Zgłoś błąd' }).click();
    const dialog = page.getByRole('dialog');
    assert.equal(await dialog.getByLabel('Token operatora').count(), 0);
    await dialog.getByRole('button', { name: 'Anuluj' }).click();
    await page.getByRole('link', { name: 'Ustawienia', exact: true }).click();
    await page.getByRole('heading', { name: 'Moje konto' }).waitFor();
    assert.equal(await page.getByRole('heading', { name: 'Konta i rejestracja' }).count(), 0);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
    await page.getByRole('button', { name: 'Wyloguj' }).click();
    await page.getByRole('heading', { name: 'Zaloguj się' }).waitFor();
  } finally { await browser.close(); }
});

test('admin edits an agent model from the portal and sees it after reload', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  const path = join(root, 'factory.json');
  const original = await readFile(path, 'utf8');
  try {
    const page = await browser.newPage({ viewport: { width: 360, height: 800 } });
    await gotoAsAdmin(page, api + '/#/agents');
    await page.getByRole('link', { name: 'Ustawienia modeli' }).click();
    const settings = page.getByRole('region', { name: 'Modele agentów' });
    await settings.getByLabel('Profil').selectOption('frontenddeveloper');
    assert.equal(await settings.getByLabel('Model', { exact: true }).inputValue(), 'react-model');
    await settings.getByLabel('Dostawca').fill('browser-provider');
    await settings.getByLabel('Model', { exact: true }).fill('browser-model');
    await settings.getByLabel('Poziom rozumowania').selectOption('high');
    await settings.getByRole('button', { name: 'Zapisz ustawienia modeli' }).click();
    await settings.getByRole('status').getByText(/Zapisano konfigurację modeli/).waitFor();
    await page.reload();
    await settings.getByLabel('Profil').selectOption('frontenddeveloper');
    assert.equal(await settings.getByLabel('Dostawca').inputValue(), 'browser-provider');
    assert.equal(await settings.getByLabel('Model', { exact: true }).inputValue(), 'browser-model');
    assert.equal(await settings.getByLabel('Poziom rozumowania').inputValue(), 'high');
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
  } finally {
    await browser.close();
    await writeFile(path, original);
  }
});

test('GitHub sync has a separate admin panel, setup guide and independent save feedback', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  const file = join(root, 'factory.json');
  const original = await readFile(file, 'utf8');
  try {
    const page = await browser.newPage({ viewport: { width: 1440, height: 1000 }, colorScheme: 'dark' });
    page.setDefaultTimeout(7500);
    await gotoAsAdmin(page, api + '/#/settings');
    const models = page.getByRole('region', { name: 'Modele agentów' });
    const github = page.getByRole('region', { name: 'Synchronizacja z GitHubem' });
    const enable = github.getByRole('button', { name: 'Włącz synchronizację' });
    const pause = github.getByRole('button', { name: 'Wstrzymaj synchronizację' });
    await enable.waitFor();
    assert.equal(await models.getByLabel('Profil').inputValue(), 'defaults');
    assert.equal(await github.evaluate(panel => panel.previousElementSibling?.getAttribute('aria-labelledby')), 'agent-model-settings-title');
    assert.equal(await github.getByRole('link', { name: 'Historia Self Fix' }).getAttribute('href'), '#/self-fix/history');
    const instructions = github.locator(':scope > details');
    await instructions.locator(':scope > summary').click();
    const guide = await instructions.innerText();
    assert.match(guide, /Settings → Deploy keys → Add deploy key/);
    assert.match(guide, /SELF_FIX_LOCAL=1/);
    for (const setting of ['SELF_FIX_GITHUB_OUTBOX=1', 'SELF_FIX_GITHUB_REPO', 'SELF_FIX_GITHUB_BRANCH', 'SELF_FIX_ENABLED=1', 'SELF_FIX_VERIFY', 'SELF_FIX_DEPLOY'])
      assert.ok(guide.includes(setting), setting);
    await instructions.locator('details summary').click();
    for (const setting of ['SELF_FIX_REPO', 'SELF_FIX_BRANCH', 'SELF_FIX_LOCAL=0', 'SELF_FIX_PREFLIGHT'])
      assert.ok((await instructions.innerText()).includes(setting), setting);
    await instructions.locator('details summary').click();
    for (const width of [1440, 320]) {
      await page.setViewportSize({ width, height: 1000 });
      await page.emulateMedia({ colorScheme: width === 320 ? 'light' : 'dark' });
      assert.ok(await github.evaluate(panel => panel.scrollWidth <= panel.clientWidth + 1));
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await github.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'github-sync-' + width + '.png') });
    }

    await models.getByLabel('Profil').selectOption('selffix');
    assert.equal(await models.getByText('Synchronizacja z GitHubem').count(), 0);
    const model = models.getByLabel('Model', { exact: true });
    await model.fill('pending-self-fix-model');
    await enable.click();
    await pause.waitFor();
    await github.getByRole('status').waitFor();
    assert.equal(await models.getByRole('status').count(), 0);
    assert.equal(await model.inputValue(), 'pending-self-fix-model');
    assert.deepEqual(JSON.parse(await readFile(file, 'utf8')).agentProfiles, JSON.parse(original).agentProfiles);
    await models.getByRole('button', { name: 'Zapisz ustawienia modeli' }).click();
    await models.getByRole('status').waitFor();
    assert.doesNotMatch(await github.innerText(), /Zapisano konfigurację modeli/);
    await page.reload();
    await pause.waitFor();
    await appendFile(file, '\n');
    await pause.click();
    await github.getByRole('alert').waitFor();
    assert.equal(await models.getByRole('alert').count(), 0);
    await github.getByRole('button', { name: 'Wczytaj ponownie' }).click();
    await pause.click();
    await enable.waitFor();
    const stored = JSON.parse(await readFile(file, 'utf8'));
    assert.equal(stored.selfFixGitHubSync, false);
    assert.equal(stored.agentProfiles.selfFix.model, 'pending-self-fix-model');
  } finally {
    await browser.close();
    await writeFile(file, original);
  }
});

test('admin can configure Snyk from settings without any secret being shown after save', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    const page = await browser.newPage({ viewport: { width: 360, height: 800 } });
    await gotoAsAdmin(page);
    await page.getByRole('link', { name: 'Ustawienia', exact: true }).click();
    await page.getByRole('heading', { name: 'Ustawienia', exact: true }).waitFor();
    const token = 'fixture-browser-' + randomBytes(12).toString('hex');
    await page.getByLabel('Token Snyk', { exact: true }).fill(token);
    await page.getByRole('button', { name: 'Zapisz token Snyk' }).click();
    await page.getByText('Token zapisany dla fabryki', { exact: true }).waitFor();
    assert.equal(await page.getByLabel('Nowy token Snyk').inputValue(), '');
    assert.ok(!(await page.locator('main').innerText()).includes(token));
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
    await page.reload();
    await page.getByText('Token zapisany dla fabryki', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Usuń zapisany token' }).click();
    await page.getByText('Usunięto token zapisany dla fabryki.', { exact: true }).waitFor();
  } finally { await browser.close(); }
});

test('quality collapses by keyboard and Snyk lists severity counts by project on mobile', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage({ viewport: { width: 360, height: 800 } });
    await gotoAsAdmin(page, `${api}/#/projects/snyk-breakdown`);
    const quality = page.getByRole('region', { name: 'Jakość kodu projektu' });
    const table = quality.getByRole('table', { name: 'Podatności Snyk według projektu i ważności' });
    await table.waitFor();
    assert.deepEqual(await table.getByRole('columnheader').allTextContents(), ['Projekt / manifest', 'Critical', 'High', 'Medium', 'Low']);
    for (const [name, expected] of [['snyk-breakdown', ['1', '2', '3', '4']], ['backend-api', ['1', '2', '0', '0']],
      ['web-app', ['1', '0', '3', '4']], ['worker', ['0', '0', '0', '0']]]) {
      const row = table.getByRole('row').filter({ has: page.getByRole('rowheader', { name: new RegExp(`^${name}`) }) });
      assert.deepEqual(await row.getByRole('cell').allTextContents(), expected);
    }
    const toggle = quality.getByRole('button', { name: 'Jakość kodu projektu' });
    assert.equal(await toggle.getAttribute('aria-expanded'), 'true');
    await toggle.press('Enter');
    await table.waitFor({ state: 'hidden' });
    assert.equal(await toggle.getAttribute('aria-expanded'), 'false');
    assert.ok(await quality.getByRole('link', { name: 'Otwórz pełny raport projektu' }).isVisible());
    assert.ok(await quality.getByRole('button', { name: 'Zgłoś błąd' }).isVisible());
    await toggle.click();
    await table.waitFor();
    await checkMetricHelp(page, quality.getByRole('button', { name: /Wyjaśnij.*Przekroczenia progów/ }), /limitów metryk Roslyn/, 'keyboard');
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
  } finally { await browser.close(); }
});

async function checkMetricHelp(page, button, expected, input, screenshotName) {
  const tip = page.getByRole('tooltip');
  if (input === 'touch') await button.tap();
  else if (input === 'keyboard') await button.focus();
  else await button.hover();
  await tip.waitFor();
  assert.equal(await button.getAttribute('aria-describedby'), await tip.getAttribute('id'));
  assert.match(await tip.innerText(), expected);
  assert.ok(await tip.evaluate(el => {
    const r = el.getBoundingClientRect();
    return r.left >= 0 && r.top >= 0 && r.right <= innerWidth && r.bottom <= innerHeight;
  }), 'metric description stays within the viewport');
  if (screenshotName && process.env.PANEL_TEST_SCREENSHOTS)
    await page.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, screenshotName) });
  if (input === 'touch') await page.touchscreen.tap(1, 1);
  else if (input === 'keyboard') await page.keyboard.press('Escape');
  else await page.mouse.move(1, 1);
  await tip.waitFor({ state: 'hidden' });
  assert.equal(await button.getAttribute('aria-describedby'), null);
}

test('architecture dashboard matches the published report and separates C# trends from partial web analysis', async () => {
  const name = 'architecture-dashboard';
  const project = join(root, 'projects', name);
  const dashboardPath = join(project, '.factory', 'history', 'architecture.json');
  const quality = join(project, 'docs', 'quality');
  const at = new Date().toISOString();
  await mkdir(dirname(dashboardPath), { recursive: true });
  await mkdir(quality, { recursive: true });
  await writeFile(join(project, '.factory', 'state.json'), JSON.stringify({ name, status: 'created',
    codeQuality: { path: 'docs/quality/code-quality.md', at, findings: 0, compilerErrors: 0, highlights: [], cSharpStatus: 'complete' } }));
  await writeFile(join(quality, 'code-quality.json'), JSON.stringify({ at, projects: [{ path: 'src/Orders.csproj', references: [] }] }));

  const metrics = { nodes: 48, edges: 91, cyclicGroups: 1, cyclicNodes: 2, highFanOut: 1, maxFanOut: 9, maxFanIn: 13 };
  const orders = { name: 'global::Orders.OrderService', file: 'src/Orders/OrderService.cs', line: 12, fanIn: 4, fanOut: 9 };
  const prices = { name: 'global::Orders.PricingService', file: 'src/Orders/PricingService.cs', line: 8, fanIn: 13, fanOut: 3 };
  const analyses = [
    { kind: 'csharp', status: 'complete', metrics, unresolved: 0, limitations: [],
      cycles: [{ size: 2, members: [orders, prices] }], outgoing: [orders, prices], incoming: [prices, orders] },
    { kind: 'web', status: 'partial', unresolved: 1, limitations: ['Nie udało się rozpoznać jednego importu.'],
      metrics: { nodes: 3, edges: 0, cyclicGroups: 0, cyclicNodes: 0, highFanOut: 0, maxFanOut: 0, maxFanIn: 0 },
      cycles: [], outgoing: [], incoming: [] },
  ];
  const history = [5, 6, 4, 2].map((cyclicNodes, i) => ({
    at: new Date(Date.parse(at) - (3 - i) * 86400000).toISOString(), kind: 'csharp',
    metrics: { ...metrics, cyclicNodes, maxFanOut: 12 - i },
  }));
  const dashboard = { at, fanOutThreshold: 8, analyses, history, historyPartial: false };
  const read = async () => {
    const response = await fetch(api + '/api/projects/' + name);
    assert.equal(response.status, 200);
    return response.json();
  };
  await writeFile(dashboardPath, JSON.stringify({ ...dashboard, at: history[0].at }));
  assert.equal((await read()).architecture, null, 'never mix different report versions');
  await writeFile(dashboardPath, JSON.stringify(dashboard));
  const detail = await read();
  assert.equal(detail.qualityOverview.projects, 1);
  assert.deepEqual(detail.architecture.analyses, analyses);
  assert.deepEqual(detail.architecture.history.map(point => point.metrics.cyclicNodes), [5, 6, 4, 2]);

  if (process.env.PANEL_TEST_BROWSER !== '1') return;
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const [view, width, height] of [['desktop', 1440, 960], ['mobile', 390, 844]]) {
      const mobile = view === 'mobile';
      const page = await browser.newPage({ viewport: { width, height }, hasTouch: mobile });
      page.setDefaultTimeout(7500);
      await gotoAsAdmin(page, `${api}/#/projects/${name}`);
      const qualityPanel = page.getByRole('region', { name: 'Jakość kodu projektu' });
      const panel = page.getByRole('region', { name: 'Architektura projektu' });
      const csharp = panel.getByRole('button', { name: 'Klasy C#' });
      const web = panel.getByRole('button', { name: 'Moduły JS/TS' });
      const trend = panel.getByLabel('Metryka trendu');
      const summary = panel.locator('summary').filter({ hasText: /^Historia pomiarów/ });
      await panel.getByRole('heading', { name: 'Architektura projektu' }).waitFor();
      assert.equal(await qualityPanel.locator('.architecture').count(), 0);
      await qualityPanel.getByRole('button', { name: 'Jakość kodu projektu' }).click();
      assert.equal(await csharp.getAttribute('aria-pressed'), 'true');
      assert.equal(await web.getAttribute('aria-pressed'), 'false');
      const cards = panel.locator('.arch-metrics > div');
      const info = (hasText, hasNotText) => cards.filter({ hasText, hasNotText }).getByRole('button');
      assert.equal(await cards.getByRole('button').count(), 4);
      await info(/Grupy cykliczne/).waitFor();
      assert.equal(await trend.inputValue(), 'cyclicNodes');
      await panel.getByText('4 → 2', { exact: true }).waitFor();
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await panel.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'architecture-' + view + '.png') });
      await checkMetricHelp(page, info(/Efferent Coupling/i), /fan-out/i, mobile ? 'touch' : 'hover', `architecture-help-${width}.png`);
      await checkMetricHelp(page, info(/Afferent Coupling/i), /fan-in/i, mobile ? 'touch' : 'keyboard');
      await checkMetricHelp(page, info(/\bCe\b/, /Efferent Coupling/i),
        new RegExp('\\b' + dashboard.fanOutThreshold + '\\b'), mobile ? 'touch' : 'hover');
      await trend.selectOption('maxFanOut');
      assert.equal(await trend.inputValue(), 'maxFanOut');
      await checkMetricHelp(page, panel.locator('.arch-trend h4 .metric-info'), /fan-out/, mobile ? 'touch' : 'hover');
      await panel.getByText('10 → 9', { exact: true }).waitFor();
      const files = panel.locator('summary').filter({ hasText: 'Pliki i zależności' });
      await files.click();
      await panel.getByText('src/Orders/OrderService.cs:12', { exact: true }).first().waitFor();
      assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      await files.click();
      await summary.click();
      assert.ok(await summary.evaluate(el => el.parentElement.open));
      assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
      await summary.click();
      await trend.selectOption('cyclicNodes');
      await web.click();
      await panel.getByText('Pomiar częściowy', { exact: true }).waitFor();
      assert.equal(await trend.count(), 0, 'partial web measurements are not compared to C#');
      await checkMetricHelp(page, info(/Efferent Coupling/i), /plików/, mobile ? 'touch' : 'hover');
      assert.equal(await web.getAttribute('aria-pressed'), 'true');
      assert.equal(await csharp.getAttribute('aria-pressed'), 'false');
      assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1));
      await csharp.click();
      await panel.getByText('Pomiar częściowy', { exact: true }).waitFor({ state: 'hidden' });
      await page.close();
    }
  } finally { await browser.close(); }
});

test('fitness dashboard separates rules, module analytics, DSM and change history on phone and desktop',
  { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
    const data = await (await fetch(api + '/api/projects/sample-app')).json();
    const at = new Date().toISOString();
    const modules = [
      ['Orders', 35, 2, 1, .333, .28, .387, .7, 9, 21, 9, 1],
      ['Payments', 19, 1, 2, .667, .37, .037, .76, 8, 19, 6, 1],
      ['Pricing', 22, 1, 0, 0, .8, .2, 1, 11, 12, 0, null],
      ['Storefront', 8, 0, 1, 1, null, null, .63, null, 5, 3, null],
    ].map(([name, size, ca, ce, instability, abstractness, distance, cohesion, publicApi, internalEdges, externalEdges, cycle]) =>
      ({ name, size, ca, ce, instability, abstractness, distance, cohesion, publicApi, internalEdges, externalEdges, cycle, path: 'src/' + name }));
    const links = [['Orders','Payments',9,true], ['Payments','Orders',4,false], ['Payments','Pricing',2,false], ['Storefront','Orders',3,false]]
      .map(([from, to, count, stableViolation]) => ({ from, to, count, stableViolation, file: 'src/' + from + '/Checkout.cs', line: 42 }));
    const checks = [
      ['FF-01', 'Brak cykli między modułami', 'FAIL', 'error', 'Brak grup cyklicznych', '1 grupa', 'Orders ↔ Payments', 'Wydziel współdzielony kontrakt.'],
      ['FF-02', 'Ograniczony dostęp do infrastruktury', 'WARNING', 'warning', 'Bez zależności od EF Core', '2 odwołania', 'Orders', null],
      ['FF-03', 'Czas odpowiedzi P95', 'NOT MEASURED', 'warning', 'Poniżej 300 ms', null, null, 'Potrzebny jest pomiar z aplikacji.'],
      ['FF-04', 'Zasięg propagacji zmian', 'PASS', 'warning', 'Do 70%', '58%', null, null],
      ['FF-05', 'Stabilność warstwy domenowej', 'PASS', 'warning', 'I ≤ 0,5', '0,33', null, null],
      ['FF-06', 'Odległość od Main Sequence', 'PASS', 'warning', 'D ≤ 0,7', '0,387', null, null],
    ].map(([id,title,status,severity,expectation,actual,evidence,advice]) => ({ id,title,status,severity,expectation,actual,evidence,advice,kind:'check' }));
    data.architecture = null;
    data.fitness = {
      at, sprintId: 'sprint-006', source: 'architect', score: 60, violations: 2, newViolations: 1, checks, limitations: [],
      newDependencies: 1, removedDependencies: 0, driftExamples: ['+ Orders → Payments'],
      history: [40,60,40,60,80,60].map((score, i) => ({
        at: new Date(Date.parse(at) - (5-i) * 86400000).toISOString(), sprintId: 'sprint-00' + (i + 1), score, passed: score / 20,
        measured: 5, total: 6, violations: 5 - score / 20, newViolations: i ? 1 : null, outcomes: { 'FF-01': i === 5 ? 'FAIL' : 'PASS' },
        cyclicGroups: i === 5 ? 1 : 0, stableViolations: 1, churn: i * 20, reworkRate: .1,
      })),
      structure: { modules, links, status: 'complete', cyclicGroups: 1, cyclicModules: 2, stableViolations: 1, density: .333, propagationCost: .583, depth: 2, limitations: [] },
      evolution: { status: 'partial', tasks: 18, churnTasks: 5, added: 547, deleted: 146, changeImpact: 2.4, reworkRate: .109, defectDensity: null,
        files: [{ file: 'src/Orders/OrderService.cs', changes: 8, complexity: 3, hotspot: 24 },
          { file: 'src/Payments/CheckoutService.cs', changes: 5, complexity: 11, hotspot: 55 }],
        temporalCoupling: [{ first: 'Orders', second: 'Payments', sharedTasks: 6, coupling: .6 }],
        limitations: ['Nie wszystkie starsze zadania zawierają liczbę zmienionych linii.'] },
    };
    const { chromium } = await import('playwright');
    const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
    try {
      for (const width of [1440,390]) {
        const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 1440 ? 'dark' : 'light' });
        const errors = [];
        page.on('pageerror', e => errors.push(e.message));
        page.setDefaultTimeout(7500);
        await page.route('**/api/projects/sample-app', route => route.fulfill({ json: data }));
        await gotoAsAdmin(page, api + '/#/projects/sample-app');
        const panel = page.getByRole('region', { name: 'Architektura projektu' });
        const button = name => panel.getByRole('button', { name, exact: true });
        const check = async step => {
          assert.ok(await panel.evaluate(el => el.scrollWidth <= el.clientWidth + 1), step);
          assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), step);
          if (process.env.PANEL_TEST_SCREENSHOTS)
            await panel.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'fitness-' + step + '-' + width + '.png') });
        };
        await panel.getByText('Ocena architektury', { exact: true }).waitFor();
        await check('rules');
        await panel.locator('summary').filter({ hasText: 'Historia ocen' }).click();
        await panel.getByRole('columnheader', { name: 'Code churn' }).waitFor();
        await panel.locator('summary').filter({ hasText: 'Historia ocen' }).click();
        await panel.locator('summary').filter({ hasText: 'Przykłady zmian' }).click();
        await panel.getByText('+ Orders → Payments', { exact: true }).waitFor();
        await panel.locator('summary').filter({ hasText: 'Przykłady zmian' }).click();
        await button('Błąd · 1').click();
        assert.equal(await panel.locator('.fitness-checks > details').count(), 1);
        await panel.locator('.fitness-checks summary').click();
        await panel.getByText('Wydziel współdzielony kontrakt.', { exact: true }).waitFor();
        await panel.getByText('sprint-006 · FAIL', { exact: true }).waitFor();
        await button('Brak pomiaru · 1').click();
        await panel.locator('.fitness-checks summary').click();
        await panel.getByText('Brak danych do oceny', { exact: true }).waitFor();
        await button('Moduły').click();
        await panel.getByRole('button', { name: /^Payments · A/ }).click();
        assert.equal(await panel.getByLabel('Wybrany moduł', { exact: true }).inputValue(), 'Payments');
        await check('modules');
        const table = panel.getByRole('region', { name: 'Metryki modułów' });
        for (const [label, expected] of [['Ca', /Afferent Coupling/i], ['Ce', /Efferent Coupling/i]]) {
          const field = table.getByRole('columnheader').filter({ hasText: label });
          await checkMetricHelp(page, field.getByRole('button'), expected, 'hover');
        }
        await panel.getByLabel('Wybrany moduł', { exact: true }).selectOption('Storefront');
        await panel.getByText('Do pokazania punktu', { exact: false }).waitFor();
        await button('Macierz DSM').click();
        await button('Payments → Pricing · 2').click();
        await panel.getByText('src/Payments/Checkout.cs:42', { exact: true }).waitFor();
        await check('matrix');
        await button('Ewolucja').click();
        await panel.getByLabel('Sortowanie plików').selectOption('hotspot');
        assert.match(await panel.getByRole('region', { name: 'Zmiany plików' }).locator('tbody tr').first().innerText(), /CheckoutService/);
        await panel.getByText('Orders ↔ Payments', { exact: true }).waitFor();
        await check('evolution');
        await button('Klasy i pliki').click();
        await panel.getByText('Brak pomiaru klas i plików', { exact: false }).waitFor();
        await button('Architektura projektu').press('Enter');
        await button('Fitness functions').waitFor({ state: 'hidden' });
        assert.equal(await page.getByRole('button', { name: 'Jakość kodu projektu' }).getAttribute('aria-expanded'), 'true');
        assert.deepEqual(errors, []);
        await page.close();
      }
    } finally { await browser.close(); }
  });

test('agent communication uses journal metadata, supports replay and respects reduced motion', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  const journal = join(root, 'projects', 'sample-app', '.factory', 'history', 'agent-messages.jsonl');
  const send = async (id, from, to) => {
    const row = { id, kind: 'message.sent', at: new Date().toISOString(), taskId: 'task-050',
      data: { id, from, to, body: 'private-test-content' } };
    await appendFile(journal, JSON.stringify(row) + '\n');
  };
  await send('first', 'developer', 'qa');
  await send('first', 'developer', 'qa');
  try {
    const messages = (await overview()).communications.filter(m => m.project === 'sample-app');
    assert.equal(messages.filter(m => m.id === 'first').length, 1);
    assert.equal(JSON.stringify(messages).includes('private-test-content'), false);
    const page = await browser.newPage();
    await gotoAsAdmin(page, api + '/#/agents');
    const map = page.getByRole('region', { name: 'Komunikacja agentów' });
    await map.getByText('Developer → QA').waitFor();
    await send('second', 'qa', 'reviewer');
    await page.getByRole('button', { name: 'Odśwież dane' }).click();
    await map.getByText('Nowa wiadomość').waitFor();
    await map.getByRole('button', { name: 'Wstrzymaj animacje' }).click();
    await map.getByText('QA → Reviewer').waitFor();
    assert.equal(await map.locator('.travel .pulse').count(), 1);
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await map.locator('.travel').waitFor({ state: 'detached' });
    await map.getByRole('button', { name: 'Historia wiadomości' }).click();
    await map.getByRole('listitem').filter({ hasText: 'Developer → QA' }).getByRole('button').click();
    await map.getByText('Powtórka').waitFor();
    assert.equal(await map.locator('.travel').count(), 0);
  } finally { await browser.close(); }
});

test('agent communication isolates repairs, shows active repair notice and switches specialists without double counting', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    const data = await overview();
    const now = new Date().toISOString();
    const project = 'sample-app';
    const sprint = 'sprint-0002';
    data.selfFix = { phase: 'devops', mode: 'repair', project, sprint, task: 'task-051', agent: 'devops',
      updatedAt: now, checkedAt: now, nextCheckAt: null, outcome: null, category: null };
    data.communications = [
      { id: 'to-tech', at: now, project, from: 'architect', to: 'devops', taskId: 'private-repair' },
      { id: 'to-project', at: now, project, from: 'selffix', to: 'architect', taskId: 'private-repair' },
      { id: 'to-qa', at: now, project, from: 'developer', to: 'qa', taskId: 'task-051' },
    ];
    const page = await browser.newPage({ viewport: { width: 390, height: 900 }, colorScheme: 'dark', reducedMotion: 'reduce' });
    page.setDefaultTimeout(10000);
    await page.route('**/api/overview', route => route.fulfill({ json: data }));
    await gotoAsAdmin(page);
    const map = page.getByRole('region', { name: 'Komunikacja agentów' });
    const notice = page.getByText('Fabryka w naprawie', { exact: true });
    await notice.waitFor();
    await map.getByText('Developer → QA').waitFor();
    assert.equal(await map.locator('.map-active-count').textContent(), '0');
    assert.equal(await page.locator('.directory').count(), 0);
    assert.equal(await page.locator('main').getByText(/DevOps|Factory Developer|Self Fix|private-repair/).count(), 0);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
    await map.getByRole('link', { name: /Zobacz agenty/ }).click();
    const development = page.getByRole('region', { name: 'Rozwój aplikacji' });
    const repair = page.getByRole('region', { name: 'Naprawa fabryki' });
    await repair.waitFor();
    assert.equal(await development.locator('.agent').count(), 10);
    assert.deepEqual((await repair.locator('.agent h3').allTextContents()).sort(), ['DevOps', 'Factory Developer', 'Self Fix']);
    await repair.getByRole('button', { name: 'Aktywne' }).click();
    assert.deepEqual(await repair.locator('.agent h3').allTextContents(), ['DevOps']);
    assert.equal(await development.locator('.agent').count(), 10);
    await map.getByRole('button', { name: 'Historia wiadomości' }).click();
    assert.equal(await map.getByRole('listitem').count(), 1);
    assert.equal(await map.getByText(/private-repair/).count(), 0);
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.emulateMedia({ colorScheme: 'light' });
    const refresh = () => page.getByRole('button', { name: 'Odśwież dane' }).click();
    data.selfFix.agent = 'factorydeveloper';
    data.selfFix.phase = 'repairing';
    await refresh();
    await repair.getByRole('heading', { name: 'Factory Developer' }).waitFor();
    assert.equal(await repair.locator('.agent').count(), 1);
    assert.equal(await map.locator('.map-active-count').textContent(), '0');
    data.selfFix.phase = 'waiting';
    data.selfFix.outcome = 'noChange';
    await refresh();
    await notice.waitFor({ state: 'detached' });
    assert.equal(await repair.locator('.agent').count(), 0);
    await repair.getByRole('button', { name: 'Wszystkie' }).click();
    assert.equal(await repair.locator('.agent').count(), 3);
  } finally { await browser.close(); }
});

test('agent communication counts concurrent work per project and honors pause and reduced motion', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM });
  try {
    const data = await overview();
    const sample = data.projects.find(project => project.name === 'sample-app');
    data.projects = [sample, { ...sample, name: 'other-app', displayName: 'Other app' }];
    data.communications = []; // Work and ambient animation must not depend on message traffic.
    const now = new Date().toISOString();
    const call = (project, taskId) => ({ id: project + '-' + taskId, project, taskId, sprintId: 'sprint-0002', startedAt: now, lastAt: now });
    for (const agent of data.agents) {
      agent.hasDefinition = true;
      agent.invocations = agent.id === 'developer' ? [call('sample-app', 'task-051'), call('other-app', 'task-052')]
        : agent.id === 'designsystem' ? [call('sample-app', 'design-system')]
        : agent.id === 'qa' ? [call('sample-app', 'task-050')] : [];
    }
    data.selfFix = { phase: 'repairing', mode: 'repair', project: 'sample-app', sprint: 'sprint-0002', task: 'task-001',
      updatedAt: now, checkedAt: now, nextCheckAt: null, outcome: null, category: null };
    const page = await browser.newPage({ viewport: { width: 1440, height: 960 }, reducedMotion: 'no-preference' });
    page.setDefaultTimeout(7500);
    await page.route('**/api/overview', route => route.fulfill({ json: data }));
    await gotoAsAdmin(page, api + '/#/agents');
    const map = page.getByRole('region', { name: 'Komunikacja agentów' });
    const project = map.getByLabel('Projekt na mapie');
    const workers = map.locator('.agent-node.is-working');
    const check = async (count, roles) => {
      await until(() => map.locator('.map-active-count').textContent(), text => text.trim() === String(count));
      assert.equal(await workers.count(), roles);
      assert.equal(await workers.locator('.bot-laptop').count(), roles);
      assert.equal(await map.locator('.wire.working').count(), roles);
    };
    const motion = () => map.evaluate(el => el.getAnimations({ subtree: true })
      .filter(anim => anim.playState === 'running' && anim.effect.getTiming().iterations === Infinity).length);
    await check(4, 3);
    const notice = page.getByText('Fabryka w naprawie', { exact: true });
    await notice.waitFor();
    assert.equal(await map.locator('.map-toolbar .factory-core .map-active-count').count(), 1);
    assert.equal(await map.locator('.map-plot .factory-core').count(), 0);
    const mappedRoles = await map.locator('.agent-node').evaluateAll(nodes => nodes.map(node => node.dataset.role));
    assert.deepEqual(mappedRoles.sort(), data.agents.map(agent => agent.id).filter(id => !['devops', 'factorydeveloper', 'selffix'].includes(id)).sort());
    assert.equal(mappedRoles.length, 10);
    assert.ok(await map.locator('.flow-link').count() > 0);
    assert.ok(await map.locator('.flow-stage:visible').count() > 0);
    assert.equal(await workers.filter({ hasText: 'Design System' }).count(), 1);
    const developer = workers.filter({ has: page.getByText('Developer', { exact: true }) });
    assert.match(await developer.locator('.node-activity').textContent(), /^Pracuje\s*×\s*2$/);
    await until(motion, count => count > 0);
    for (const [width, colorScheme] of [[1920, 'dark'], [1440, 'light'], [1040, 'light'], [768, 'dark'], [320, 'dark'], [390, 'dark']]) {
      await page.setViewportSize({ width, height: 960 });
      await page.emulateMedia({ colorScheme });
      await page.evaluate(() => document.fonts.ready);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
      await until(() => map.evaluate(region => {
        const plot = region.querySelector('.map-plot');
        const frame = plot.getBoundingClientRect();
        const core = region.querySelector('.factory-core').getBoundingClientRect();
        if (!core.width || !core.height || core.bottom > frame.top + 1) return 'Counter overlaps the flow';
        const architect = plot.querySelector('[data-role="architect"]').getBoundingClientRect();
        if (Math.abs(architect.left + architect.width / 2 - frame.left - frame.width / 2) > 1)
          return 'Architect should be centered';
        const occupied = [...plot.querySelectorAll('.flow-stage')].map(stage =>
          ({ label: stage.textContent, other: stage.getBoundingClientRect() }));
        for (let i = 1; i < occupied.length; i++) {
          const prev = occupied[i - 1].other, next = occupied[i].other;
          if (plot.classList.contains('compact-plot') ? next.top <= prev.bottom : next.left <= prev.right)
            return 'Stages overlap or are out of sequence';
        }
        for (const node of plot.querySelectorAll('.agent-node')) {
          const role = node.dataset.role;
          const box = node.getBoundingClientRect();
          if (role !== 'architect' && box.top <= architect.top) return role + ' should be below Architect';
          const parts = ['.node-avatar', '.node-name'];
          if (node.classList.contains('is-working')) parts.push('.node-activity');
          for (const selector of parts) {
            const part = node.querySelector(selector);
            const rect = part.getBoundingClientRect();
            const label = role + ' ' + selector;
            if (!rect.width || !rect.height || !part.checkVisibility({ visibilityProperty: true, opacityProperty: true })
              || (selector !== '.node-avatar' && (!part.textContent.trim() || part.scrollWidth > part.clientWidth + 1)))
              return label + ' is hidden or truncated';
            if (rect.left < frame.left - 1 || rect.top < frame.top - 1 || rect.right > frame.right + 1 || rect.bottom > frame.bottom + 1)
              return label + ' exceeds the plot at width ' + innerWidth;
            const collision = occupied.find(({ other }) => rect.left < other.right && rect.right > other.left
              && rect.top < other.bottom && rect.bottom > other.top);
            if (collision) return label + ' overlaps ' + collision.label + ' at width ' + innerWidth;
            occupied.push({ label, other: rect });
          }
        }
        return null;
      }), issue => issue === null);
      if (process.env.PANEL_MAP_PREVIEW) {
        await map.screenshot({ path: join(process.env.PANEL_MAP_PREVIEW, 'agents-' + width + '.png') });
      }
    }
    await map.getByRole('button', { name: 'Wstrzymaj animacje' }).click();
    await until(motion, count => count === 0);
    await project.selectOption('sample-app');
    await check(3, 3);
    assert.equal(await developer.locator('.node-activity').textContent(), 'Pracuje');
    await project.selectOption('other-app');
    await check(1, 1);
    assert.equal(await developer.count(), 1);
    assert.equal(await motion(), 0);
    await project.selectOption('');
    await map.getByRole('button', { name: 'Wznów animacje' }).click();
    await until(motion, count => count > 0);
    await page.setViewportSize({ width: 1440, height: 960 }); // The manual refresh button is desktop-only.
    data.selfFix.updatedAt = new Date(Date.now() - 86_400_000).toISOString();
    await page.getByRole('button', { name: 'Odśwież dane' }).click();
    await notice.waitFor({ state: 'detached' });
    await check(4, 3);
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await until(motion, count => count === 0);
    for (const agent of data.agents) agent.invocations = [];
    await page.getByRole('button', { name: 'Odśwież dane' }).click();
    await check(0, 0);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    await until(motion, count => count > 0);

    // On a phone the Architect's work badge must clear the first stage even during a replay.
    data.agents.find(agent => agent.id === 'architect').invocations = [call('sample-app', 'planning')];
    data.communications = [{ id: 'to-architect', from: 'designsystem', to: 'architect',
      project: 'sample-app', taskId: 'planning', at: now }];
    await page.getByRole('button', { name: 'Odśwież dane' }).click();
    await check(1, 1);
    await map.getByRole('button', { name: 'Wstrzymaj animacje' }).click();
    await page.setViewportSize({ width: 390, height: 844 });
    await map.locator('.compact-plot .travel .pulse').waitFor();
    const badge = await map.locator('[data-role="architect"] .node-activity').boundingBox();
    const first = await map.locator('.flow-stage').first().boundingBox();
    assert.ok(badge.y + badge.height < first.y);
    await map.getByRole('button', { name: /Architect · Pracuje/ }).click();
    await map.locator('.node-detail').getByText('Architect', { exact: true }).waitFor();
    await map.getByRole('button', { name: 'Zamknij szczegóły agenta' }).click();
    await map.locator('.node-detail').waitFor({ state: 'detached' });
  } finally { await browser.close(); }
});

test('desktop and mobile frontend: projects, sprint details, agents, operator dialog', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const viewport of [{ width: 1440, height: 960 }, { width: 390, height: 844 }]) {
      const page = await browser.newPage({ viewport });
      const errors = [];
      page.on('pageerror', error => errors.push(error.message));
      await gotoAsAdmin(page);
      await page.getByRole('heading', { name: 'Centrum operacyjne' }).waitFor();
      if (process.env.VITE_FACTORY_GRAFANA === '1') {
        const grafana = page.getByRole('navigation').getByRole('link', { name: 'Grafana', exact: true });
        await grafana.waitFor();
        assert.equal(await grafana.getAttribute('href'), '/api/grafana/');
        assert.equal(await grafana.getAttribute('target'), '_blank');
      }
      await page.getByRole('searchbox').fill('sample');
      const projectTable = page.getByRole('region', { name: 'Tabela projektów' });
      await projectTable.getByRole('columnheader', { name: 'Zadania / błędy / sprinty' }).waitFor();
      await projectTable.getByRole('columnheader', { name: 'Tokeny / koszt wg Pi' }).waitFor();
      const projectRow = projectTable.getByRole('row').filter({ has: page.getByRole('link', { name: 'sample-app', exact: true }) });
      await projectRow.getByText('2 / 1 / 2', { exact: true }).waitFor();
      await projectRow.getByText('#2 · Poprawki · Przepływ logowania', { exact: true }).waitFor();
      await projectRow.getByText('39,660 M tokenów', { exact: true }).waitFor();
      await projectRow.getByText(/17,80\s+USD/).waitFor();
      if (viewport.width < 800) {
        await projectTable.evaluate(el => { el.scrollLeft = el.scrollWidth; });
        assert.ok(await projectTable.evaluate(el => el.scrollLeft > 0));
      }
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      await projectRow.getByRole('link', { name: 'sample-app', exact: true }).click();
      const board = page.getByRole('region', { name: 'Tablica Kanban' });
      const history = page.locator('.sprint-history');
      const historyToggle = history.locator(':scope > summary');
      await board.waitFor();
      assert.deepEqual(await page.locator('main h2').allTextContents(), ['Sterowanie', 'Stan projektu', 'Środowiska aplikacji', 'Potrzeby projektu', 'Wymagania projektu', 'Zadania i błędy', 'Wersje aplikacji', 'Jakość kodu projektu', 'Architektura projektu', 'Raport testowy · Scenariusze E2E', 'Testy jednostkowe i integracyjne', 'Zużycie tokenów i koszt projektu', 'Decyzje architektoniczne (ADR) 0', 'Słownik domenowy 0', 'Historia sprintów 2']);
      const quality = page.getByRole('region', { name: 'Jakość kodu projektu' });
      const metrics = quality.getByRole('table', { name: 'Roslyn metrics' });
      await metrics.getByRole('row').filter({ hasText: 'Cyclomatic Complexity' }).getByText('12', { exact: true }).waitFor();
      assert.deepEqual(await metrics.getByRole('columnheader').allTextContents(), ['Metric', 'Max', 'Threshold Breaches']);
      assert.deepEqual(await metrics.locator('tbody tr td:first-child').allTextContents(),
        ['Cyclomatic Complexity', 'Method LOC', 'Class LOC', 'Method Parameter Count', 'Nesting Depth']);
      const usage = page.locator('.usage-panel');
      const summary = usage.locator('summary');
      await summary.getByText('39,660 M tokenów', { exact: true }).waitFor();
      await summary.getByText(/17,80\s+USD/).waitFor();
      assert.equal(await usage.getAttribute('open'), null);
      await summary.press('Enter');
      const totals = usage.locator('.usage-totals');
      const details = usage.locator('.usage-details');
      await totals.getByText(/39\s+660\s+857/).waitFor();
      await totals.getByText(/17,798733\s+USD/).waitFor();
      assert.deepEqual(await details.locator('dt').allTextContents(), ['Wejście', 'Wyjście', 'Odczyt z cache', 'Zapis do cache']);
      const totalBox = await totals.boundingBox();
      assert.ok((await details.boundingBox()).y > totalBox.y + totalBox.height);
      const detailRows = await details.locator(':scope > div').evaluateAll(cells => new Set(cells.map(cell => cell.getBoundingClientRect().top)).size);
      assert.equal(detailRows, viewport.width <= 480 ? 2 : 1);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
      await summary.click();
      await details.waitFor({ state: 'hidden' });
      const tests = page.locator('.test-report');
      assert.equal(await tests.getAttribute('open'), null);
      await tests.locator(':scope > summary').press('Enter');
      const stats = tests.locator('.quality-indicator');
      await stats.filter({ hasText: 'Testy wykonane' }).getByText('16', { exact: true }).waitFor();
      await stats.filter({ hasText: 'Testy zaliczone' }).getByText('14', { exact: true }).waitFor();
      await stats.filter({ hasText: 'Testy niezaliczone' }).getByText('2', { exact: true }).waitFor();
      await stats.filter({ hasText: 'Zgłoszone błędy' }).getByText(/W całym projekcie · otwarte:/).waitFor();
      await tests.getByText(/To wynik z wcześniejszego sprintu/).waitFor();
      const testTable = tests.getByRole('table', { name: 'Wyniki testów według polecenia' });
      assert.deepEqual(await testTable.getByRole('row').filter({ hasText: 'src/frontend' }).getByRole('cell').allTextContents(), ['7', '5', '2', '0', '1']);
      await tests.locator(':scope > summary').click();
      await testTable.waitFor({ state: 'hidden' });
      await quality.getByText('Błąd skanu', { exact: true }).waitFor();
      assert.equal(await quality.getByRole('table', { name: 'Podatności Snyk według projektu i ważności' }).count(), 0);
      const sprintState = page.locator('.sprint-state-row');
      await sprintState.getByText('sprint-0002', { exact: true }).waitFor();
      await sprintState.getByText('Poprawki · Przepływ logowania', { exact: true }).waitFor();
      assert.equal(await sprintState.locator('dt').textContent(), 'Ostatni sprint');
      assert.equal(await sprintState.locator('.badge').textContent(), 'Zablokowany');
      const marker = toggle => toggle.evaluate(el => {
        const style = getComputedStyle(el, '::before');
        return [style.clipPath, style.transform];
      });
      const goal = page.locator('.goal').filter({ has: page.getByText('Cel projektu', { exact: true }) });
      assert.equal(await goal.getAttribute('open'), null);
      assert.equal(await history.getAttribute('open'), null);
      const goalArrow = await marker(goal.locator(':scope > summary'));
      assert.match(goalArrow[0], /^polygon/);
      assert.deepEqual(await marker(historyToggle), goalArrow);
      const qualityArrow = await marker(quality.getByRole('button', { name: 'Jakość kodu projektu' }));
      assert.equal(qualityArrow[0], goalArrow[0]);
      assert.notEqual(qualityArrow[1], goalArrow[1]);
      const task = board.getByRole('region', { name: 'Closed' }).locator('.kanban-card.task').filter({ hasText: 'Eksport danych' });
      await task.getByText('Architect', { exact: true }).waitFor();
      await task.getByText('110 tokenów').waitFor();
      await task.getByText(/0,03\s+USD/).waitFor();
      await task.getByRole('button', { name: 'Więcej o task-050' }).click();
      const taskDialog = page.getByRole('dialog', { name: 'Eksport danych' });
      await taskDialog.getByText('Formularz eksportu', { exact: true }).waitFor();
      await taskDialog.getByRole('heading', { name: 'Jakość kodu', exact: true }).waitFor();
      await taskDialog.getByText('Zużycie tokenów i koszt', { exact: true }).waitFor();
      await taskDialog.getByText('Szczegóły zużycia tokenów i kosztu', { exact: true }).click();
      await taskDialog.locator('.usage-totals').getByText(/0,025\s+USD/).waitFor();
      await taskDialog.locator('.usage-details').getByText('Wejście', { exact: true }).waitFor();
      assert.match(await taskDialog.getByRole('link', { name: 'Otwórz raport jakości zadania' }).getAttribute('href'), /task-050\/code-quality$/);
      await page.keyboard.press('Escape');
      await page.getByRole('dialog').waitFor({ state: 'hidden' });
      for (const environment of ['dev', 'stage']) {
        const path = '/app/sample-app/' + environment + '/';
        const link = page.getByRole('link', { name: path });
        assert.equal(new URL(await link.getAttribute('href')).pathname, path);
        assert.equal(await link.getAttribute('target'), '_blank');
      }
      const qualityBugTitle = `Uprość metodę Calculate (${viewport.width})`;
      const qualityBugDescription = 'Podziel metodę Calculate w Example.cs, aby obniżyć Cyclomatic Complexity.';
      await quality.getByRole('button', { name: 'Zgłoś błąd' }).click();
      const qualityBug = page.getByRole('dialog', { name: 'Zgłoś błąd' });
      await qualityBug.getByLabel('Tytuł').fill(qualityBugTitle);
      assert.equal(await qualityBug.getByLabel('Typ zgłoszenia').count(), 0);
      await qualityBug.getByLabel('Co chcesz poprawić?').fill(qualityBugDescription);
      assert.equal(await qualityBug.getByLabel('Token operatora').count(), 0);
      await qualityBug.getByRole('button', { name: 'Zapisz zgłoszenie' }).click();
      await qualityBug.waitFor({ state: 'hidden' });
      const qualityBugCard = board.getByRole('region', { name: 'To Do' }).locator('.kanban-card.bug').filter({ hasText: qualityBugTitle });
      await qualityBugCard.getByText('Owner', { exact: true }).waitFor();
      await qualityBugCard.getByRole('button', { name: /Więcej o OWNER-/ }).click();
      await page.getByRole('dialog', { name: qualityBugTitle }).getByText(qualityBugDescription, { exact: true }).first().waitFor();
      await page.keyboard.press('Escape');
      await page.getByRole('dialog').waitFor({ state: 'hidden' });
      await page.getByRole('button', { name: 'Dodaj zgłoszenie' }).click();
      const feedback = page.getByRole('dialog', { name: 'Dodaj zadanie lub błąd' });
      await feedback.getByLabel('Typ zgłoszenia').selectOption('bug');
      await feedback.getByLabel('Tytuł').fill(`Zrzut z widoku ${viewport.width}`);
      await feedback.getByLabel('Opis').fill('Ekran po zalogowaniu.');
      await feedback.getByLabel(/Zrzut ekranu/).setInputFiles({ name: 'test.png', mimeType: 'image/png', buffer: screenshot });
      assert(await feedback.getByRole('button', { name: 'Zapisz zgłoszenie' }).isDisabled());
      await feedback.getByRole('checkbox').check();
      await feedback.getByRole('button', { name: 'Zapisz zgłoszenie' }).click();
      const bug = board.getByRole('region', { name: 'To Do' }).locator('.kanban-card.bug').filter({ hasText: `Zrzut z widoku ${viewport.width}` });
      await bug.getByText('Owner', { exact: true }).waitFor();
      await bug.getByRole('button', { name: /Więcej o OWNER-/ }).click();
      await page.getByRole('dialog', { name: `Zrzut z widoku ${viewport.width}` }).getByText(/Dołączono zrzut ekranu/).waitFor();
      await page.keyboard.press('Escape');
      await page.getByRole('dialog').waitFor({ state: 'hidden' });
      await historyToggle.press('Enter');
      assert.notEqual(await history.getAttribute('open'), null);
      assert.deepEqual(await marker(historyToggle), qualityArrow);
      const sprint = history.locator('details.sprint').filter({ hasText: 'sprint-0002' });
      await history.getByText('Logowanie i eksport danych', { exact: true }).waitFor();
      assert.equal(await sprint.locator('.sprint-name strong').textContent(), 'Poprawki · Przepływ logowania');
      assert.match(await sprint.locator('.sprint-name small').textContent(), /sprint-0002 · Naprawczy/);
      await sprint.locator(':scope > summary').click();
      await sprint.getByText('Poprawki jakości', { exact: true }).waitFor();
      await sprint.getByText('Dziennik prób i odmów zakresu', { exact: true }).click();
      await sprint.getByText('tests/browser/core.spec.ts', { exact: true }).waitFor();
      await sprint.getByText('Nieudane polecenia hosta (1)', { exact: true }).click();
      await sprint.getByText('Fixture: assertion failed', { exact: true }).waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
      await page.getByRole('navigation').getByRole('link', { name: 'Agenty' }).click();
      await page.getByRole('heading', { name: 'Agenty', exact: true, level: 1 }).waitFor();
      await page.getByRole('heading', { name: 'Design System', exact: true }).waitFor();
      const designNode = page.getByRole('button', { name: /^Design System · / });
      await designNode.click();
      await page.locator('.node-detail').getByText('Design System', { exact: true }).waitFor();
      await page.getByRole('button', { name: 'Zamknij szczegóły agenta' }).click();
      const developer = page.locator('.agent').filter({ has: page.getByRole('heading', { name: 'Developer', exact: true }) });
      await developer.getByText('Brak aktywności', { exact: true }).waitFor();
      assert.deepEqual(await developer.locator('h3, .badge, .agent-description').allTextContents(), ['Developer', 'Brak aktywności', 'Backend, integracje i zadania przekrojowe']);
      await developer.getByText('Domyślny model Pi', { exact: true }).waitFor();
      const frontend = page.locator('.agent').filter({ has: page.getByRole('heading', { name: 'Frontend Developer', exact: true }) });
      assert.deepEqual(await frontend.locator('dt').allTextContents(), ['Dostawca', 'Model', 'Reasoning']);
      assert.deepEqual(await frontend.locator('dd').allTextContents(), ['example', 'react-model', 'medium']);
      await frontend.getByText('example / previous-react-model', { exact: true }).waitFor();
      await frontend.getByText('Reasoning sesji Pi: low', { exact: true }).waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
      const [icon, name, badge, profile, description, lastRun] = await Promise.all([
        '.tile-icon', 'h3', '.badge', '.agent-profile', '.agent-description', '.agent-observed',
      ].map(selector => frontend.locator(selector).boundingBox()));
      assert(icon && name && badge && profile && description && lastRun);
      assert(icon.x + icon.width < name.x && icon.y < name.y + name.height);
      assert(badge.y >= name.y + name.height && profile.y > badge.y + badge.height);
      assert.equal(badge.x, name.x);
      assert.deepEqual([profile.x, description.x, lastRun.x], [icon.x, icon.x, icon.x]);
      assert(description.y > profile.y + profile.height && lastRun.y > description.y + description.height);
      const overviewRoute = '**/api/overview';
      await page.route(overviewRoute, async route => {
        const response = await route.fetch();
        const data = await response.json();
        data.agents.find(agent => agent.id === 'frontenddeveloper').invocations = [{ id: 'sample-invocation', project: 'sample-app',
          taskId: 'task-050', sprintId: 'sprint-0002', startedAt: null, lastAt: new Date().toISOString() }];
        await route.fulfill({ response, json: data });
      });
      await page.reload();
      await frontend.getByText('Pracuje: 1', { exact: true }).waitFor();
      await frontend.getByRole('heading', { name: 'Bieżące zadania' }).waitFor();
      assert.equal(await frontend.getByRole('link', { name: 'sample-app', exact: true }).getAttribute('href'), '#/projects/sample-app');
      await frontend.getByText('sprint-0002 · task-050', { exact: true }).waitFor();
      const [observed, work] = await Promise.all(['.agent-observed', '.agent-work'].map(selector => frontend.locator(selector).boundingBox()));
      assert(observed && work && work.x === observed.x && work.y > observed.y + observed.height);
      await page.unroute(overviewRoute);
      await page.getByRole('navigation').getByRole('link', { name: 'Projekty' }).click();
      await page.getByRole('button', { name: 'Nowy projekt' }).click();
      const dialog = page.getByRole('dialog');
      assert.equal(await dialog.getByLabel('Token operatora').count(), 0);
      await dialog.getByRole('button', { name: 'Utwórz projekt' }).waitFor();
      await dialog.getByRole('checkbox', { name: 'Uruchom fabrykę od razu po utworzeniu projektu' }).check();
      await dialog.getByRole('button', { name: 'Utwórz i uruchom' }).waitFor();
      const consent = dialog.getByRole('checkbox', { name: /Zezwalam/ });
      assert.equal(await consent.isChecked(), false);
      assert.notEqual(await consent.getAttribute('required'), null);
      await page.keyboard.press('Escape');
      await page.getByRole('dialog').waitFor({ state: 'hidden' });
      const scopeProject = `scope-ui-${viewport.width}`;
      await seedScopeProject(scopeProject);
      await page.goto(`${api}/#/projects/${scopeProject}`);
      await page.locator('.control-diagnostics > summary').click();
      await page.getByRole('button', { name: 'Sprawdź rozszerzenie zakresu' }).click();
      const scope = page.getByRole('dialog', { name: 'Rozszerzenie zakresu poprawki' });
      await scope.getByText(scopeTestPath, { exact: true }).waitFor();
      await scope.getByRole('checkbox').check();
      await scope.getByRole('button', { name: 'Zatwierdź plik' }).click();
      await page.locator('.notification-toast').filter({ hasText: 'Zapisano zgodę' }).getByText(/task-002/).waitFor();
      await page.getByText(/W zakresie po zgodzie operatora/).waitFor();
      await page.getByRole('button', { name: 'Wznów po błędzie' }).waitFor();
      assert.deepEqual(errors, []);
      await page.close();
    }
  } finally { await browser.close(); }
});

test('project needs can be submitted during a sprint and link to tasks only after analysis', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage();
    const detail = await (await fetch(api + '/api/projects/sample-app')).json();
    Object.assign(detail.project, { status: 'running', lock: 'held', activeSprintId: 'sprint-0002' });
    const description = 'Księgowa potrzebuje eksportu danych.\nPlik powinien otwierać się w arkuszu.';
    const requests = [];
    detail.needs = [];
    await page.route('**/api/projects/sample-app', route => route.fulfill({ json: detail }));
    await page.route('**/api/projects/sample-app/needs', async route => {
      requests.push(route.request().postDataJSON());
      if (requests.length === 1) return route.fulfill({ status: 409, json: { title: 'Zapisywanie chwilowo niedostępne' } });
      detail.needs.push({ id: 'one', createdAt: new Date().toISOString(), description, outcome: null, reason: null, taskIds: [] });
      await route.fulfill({ json: { id: 'one' } });
    });
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    const panel = page.getByRole('region', { name: 'Potrzeby projektu' });
    const toggle = panel.locator(':scope > details > summary');
    assert.equal(await toggle.evaluate(el => el.parentElement.open), false);
    await toggle.press('Enter');
    const field = panel.getByLabel('Opis potrzeby');
    const submit = panel.getByRole('button', { name: 'Dodaj do analizy' });
    await field.waitFor();
    assert.equal(await field.getAttribute('rows'), '8');
    assert(await panel.evaluate(el => el.previousElementSibling.textContent.includes('Stan projektu') &&
      el.nextElementSibling.textContent.includes('Cel projektu')));
    await field.fill('  ');
    assert(await submit.isDisabled());
    await field.fill(description);
    await toggle.click();
    await field.waitFor({ state: 'hidden' });
    await toggle.press('Enter');
    assert.equal(await field.inputValue(), description);
    assert.deepEqual(requests, []);
    await submit.click();
    await panel.getByText('Zapisywanie chwilowo niedostępne').waitFor();
    assert.equal(await field.inputValue(), description);
    await submit.click();
    await panel.getByText('Czeka na analizę', { exact: true }).waitFor();
    assert.equal(await field.inputValue(), '');
    assert.deepEqual(requests, [{ description }, { description }]);
    await field.fill(description);
    assert(await submit.isDisabled());
    await field.fill('Kolejna potrzeba');
    Object.assign(detail.needs[0], { outcome: 'accepted', reason: 'BA potwierdził zakres', taskIds: ['task-050'] });
    await page.getByRole('button', { name: 'Odśwież dane' }).click();
    await panel.getByText('Przyjęta', { exact: true }).click();
    assert.equal(await field.inputValue(), 'Kolejna potrzeba');
    await panel.getByText('BA potwierdził zakres').waitFor();
    await page.setViewportSize({ width: 390, height: 844 });
    assert(await panel.evaluate(el => el.scrollWidth <= el.clientWidth));
    await panel.getByRole('button', { name: 'task-050' }).click();
    await page.getByRole('dialog', { name: 'Eksport danych' }).waitFor();
  } finally { await browser.close(); }
});

test('project needs also reports owner bugs and shows the actual automatic start step', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    for (const [width, theme] of [[1440, 'light'], [390, 'dark']]) {
      const page = await browser.newPage({ viewport: { width, height: 900 } });
      await page.addInitScript(value => localStorage.setItem('softwarefactory.theme', value), theme);
      const detail = await (await fetch(api + '/api/projects/sample-app')).json();
      const data = await overview();
      Object.assign(detail.project, { status: 'completed', lock: 'free', activeSprintId: null });
      Object.assign(detail.project.runtime, { supervisorAlive: true, status: 'running' });
      const requests = [];
      await page.route('**/api/overview', route => route.fulfill({ json: data }));
      await page.route('**/api/projects/sample-app', route => route.fulfill({ json: detail }));
      await page.route('**/api/projects/sample-app/feedback', route => {
        requests.push(route.request().postDataJSON());
        if (requests.length === 1) return route.fulfill({ status: 409, json: { title: 'Spróbuj ponownie' } });
        return route.fulfill({ json: { id: 'one' } });
      });
      await gotoAsAdmin(page, api + '/#/projects/sample-app');
      const panel = page.getByRole('region', { name: 'Potrzeby projektu' });
      await panel.locator(':scope > details > summary').click();
      await panel.getByLabel('Opis potrzeby').fill('Niezapisana potrzeba');
      const bug = panel.getByRole('button', { name: 'Błąd', exact: true });
      const need = panel.getByRole('button', { name: 'Potrzeba', exact: true });
      await bug.click();
      const title = panel.getByLabel('Tytuł błędu');
      const description = panel.getByLabel('Opis błędu');
      const send = panel.getByRole('button', { name: 'Zgłoś błąd' });
      assert.equal(await description.getAttribute('rows'), '8');
      await panel.getByText(/automatycznie zatrzyma Dev/).waitFor();
      await title.fill('  ');
      await description.fill('Opis problemu');
      assert(await send.isDisabled());
      await title.fill('Problem w aplikacji');
      await need.click();
      assert.equal(await panel.getByLabel('Opis potrzeby').inputValue(), 'Niezapisana potrzeba');
      await bug.click();
      assert.equal(await title.inputValue(), 'Problem w aplikacji');
      assert.equal(await description.inputValue(), 'Opis problemu');
      assert.equal(await page.locator('html').getAttribute('data-theme'), theme);
      assert(await panel.evaluate(el => el.scrollWidth <= el.clientWidth));
      if (process.env.PANEL_TEST_SCREENSHOTS)
        await panel.screenshot({ path: join(process.env.PANEL_TEST_SCREENSHOTS, 'owner-bug-' + width + '.png') });
      await panel.getByLabel(/Zrzut ekranu/).setInputFiles({ name: 'test.png', mimeType: 'image/png', buffer: screenshot });
      assert(await send.isDisabled());
      await panel.getByRole('checkbox').check();
      await send.click();
      await panel.getByRole('alert').filter({ hasText: 'Spróbuj ponownie' }).waitFor();
      assert.equal(await title.inputValue(), 'Problem w aplikacji');
      await send.click();
      await page.locator('.notification-toast').getByText('Zapisano błąd').waitFor();
      assert.equal(await title.inputValue(), '');
      assert.equal(await description.inputValue(), '');
      assert.equal(await panel.getByRole('checkbox').count(), 0);
      const payload = { kind: 'bug', title: 'Problem w aplikacji', description: 'Opis problemu',
        screenshot: { mimeType: 'image/png', data: screenshot.toString('base64') }, confirmImageSharing: true };
      assert.deepEqual(requests, [payload, payload]);
      data.jobs = [{ id: 'repair', project: 'sample-app', action: 'owner-bug', step: 'stop', status: 'running',
        startedAt: new Date().toISOString(), finishedAt: null, exitCode: null }];
      if (width < 800) await page.setViewportSize({ width: 1440, height: 900 }); // Manual refresh is desktop-only.
      const reload = page.getByRole('button', { name: 'Odśwież dane' });
      await reload.click();
      await page.locator('.project-head-actions').getByText('Zatrzymywanie Dev').waitFor();
      data.jobs[0].step = 'start';
      await reload.click();
      await page.locator('.project-head-actions').getByText('Uruchamianie agentów').waitFor();
      Object.assign(detail.project, { status: 'running', lock: 'held', activeSprintId: 'sprint-0002' });
      await reload.click();
      await panel.getByRole('status').filter({ hasText: /najbliższym planowaniu sprintu/ }).waitFor();
      await title.fill('Inny błąd');
      await description.fill('Podczas sprintu');
      await send.click();
      await page.locator('.notification-toast').getByText(/najbliższym planowaniu sprintu/).waitFor();
      assert.deepEqual(requests[2], { kind: 'bug', title: 'Inny błąd', description: 'Podczas sprintu', confirmImageSharing: false });
      data.jobs = [];
      Object.assign(detail.project, { status: 'blocked', lock: 'free', activeSprintId: null });
      await reload.click();
      await panel.getByRole('status').filter({ hasText: /po wznowieniu projektu/ }).waitFor();
      await page.getByRole('button', { name: 'Dodaj zgłoszenie' }).click();
      const dialog = page.getByRole('dialog', { name: 'Dodaj zadanie lub błąd' });
      await dialog.getByLabel('Typ zgłoszenia').selectOption('bug');
      await dialog.getByText(/po wznowieniu projektu/).waitFor();
      await page.close();
    }
  } finally { await browser.close(); }
});

test('comments are saved on the ticket and included in feedback', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage();
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    await page.getByRole('button', { name: 'Więcej o task-050' }).click();
    const dialog = page.getByRole('dialog', { name: 'Eksport danych' });
    await dialog.getByText('Komentarze (0)', { exact: true }).click();
    await dialog.getByLabel('Dodaj komentarz lub odpowiedź').fill('Proszę sprawdzić eksport ponownie.');
    await dialog.getByRole('button', { name: 'Dodaj komentarz' }).click();
    await dialog.getByRole('status').filter({ hasText: 'Komentarz zapisany' }).waitFor();
    await until(async () => (await (await fetch(api + '/api/projects/sample-app')).json()).board.cards
      .find(card => card.id === 'task-050')?.comments, comments => comments?.some(comment => comment.body === 'Proszę sprawdzić eksport ponownie.'));
    const feedback = await readFile(join(root, 'projects/sample-app/docs/feedback.md'), 'utf8');
    const stored = feedback.split('\n').filter(line => line.startsWith('- [Panel] '))
      .map(line => JSON.parse(line.slice(10))).find(entry => entry.description === 'Proszę sprawdzić eksport ponownie.');
    assert.ok(stored, 'Expected the new comment in feedback.md');
    assert.equal(stored.replyTo, 'task-050');
    assert.equal(stored.description, 'Proszę sprawdzić eksport ponownie.');
    await page.reload();
    await page.getByRole('button', { name: 'Więcej o task-050' }).click();
    await page.getByRole('dialog', { name: 'Eksport danych' }).getByText('Komentarze (1)', { exact: true }).click();
    await page.getByRole('dialog', { name: 'Eksport danych' }).getByText('Proszę sprawdzić eksport ponownie.').waitFor();
  } finally { await browser.close(); }
});

test('clarification is shown and an answer remains linked', { skip: process.env.PANEL_TEST_BROWSER !== '1' }, async () => {
  const submitted = await post('/projects/sample-app/feedback', { kind: 'task', title: 'Wybór integracji', description: 'Potrzebna integracja' });
  assert.equal(submitted.status, 201);
  const submission = await submitted.json();
  const statePath = join(root, 'projects/sample-app/.factory/state.json');
  const state = JSON.parse(await readFile(statePath, 'utf8'));
  state.feedback = { consumedPrefix: '', receipts: [{ id: 'feedback-0001', notes: [{ id: 'note-001', text: 'Potrzebna integracja', submission }],
    decisions: [{ noteId: 'note-001', outcome: 'needsClarification', reason: 'Który wariant wybrać?', taskIds: [] }] }] };
  await writeFile(statePath, JSON.stringify(state));
  const { chromium } = await import('playwright');
  const browser = await chromium.launch({ executablePath: process.env.PANEL_TEST_CHROMIUM || undefined });
  try {
    const page = await browser.newPage();
    await gotoAsAdmin(page, api + '/#/projects/sample-app');
    const card = page.locator('.kanban-card').filter({ hasText: 'Wybór integracji' });
    await card.getByText('Wymaga odpowiedzi').waitFor();
    await card.getByRole('button', { name: /Więcej/ }).click();
    const dialog = page.getByRole('dialog', { name: 'Wybór integracji' });
    await dialog.getByText('Który wariant wybrać?').first().waitFor();
    await dialog.getByLabel('Dodaj komentarz lub odpowiedź').fill('Wybieram wariant HTTPS.');
    await dialog.getByRole('button', { name: 'Dodaj komentarz' }).click();
    await until(async () => (await (await fetch(api + '/api/projects/sample-app')).json()).submissions
      .find(item => item.id === submission.id), entry => entry && entry.awaitingReply === false);
    await page.reload();
    const updated = page.locator('.kanban-card').filter({ hasText: 'Wybór integracji' });
    await updated.getByText('Odpowiedź oczekuje na analizę').waitFor();
    assert.equal(await updated.getByText('Wymaga odpowiedzi').count(), 0);
    await updated.getByRole('button', { name: /Więcej/ }).click();
    const after = page.getByRole('dialog', { name: 'Wybór integracji' });
    await after.getByText(/Komentarze \(2\)/).click();
    await after.getByText('Wybieram wariant HTTPS.').waitFor();
  } finally { await browser.close(); }
});

test('local maintenance rotates admin credentials and invite without starting another server', async () => {
  const maintenance = flag => execFileSync('dotnet', [apiDll, flag], {
    cwd: dirname(apiDll), env: { ...process.env, FACTORY_ROOT: root }, encoding: 'utf8', timeout: 9000,
  });
  assert.match(maintenance('--initialize-accounts'), /^Panel accounts are already initialized\./);
  const previous = await (await post('/admin/invite', {})).json();
  const fresh = maintenance('--reset-invite').match(/^One-time registration code: ([a-f0-9]{48})\r?$/m)?.[1];
  assert.ok(fresh && fresh !== previous.code);
  const next = maintenance('--reset-admin-password').match(/^New admin password: ([a-f0-9]{64})\r?$/m)?.[1];
  assert.ok(next && next !== adminPassword);
  assert.equal((await fetch(api + '/api/overview')).status, 401);
  assert.equal((await post('/auth/login', { username: 'admin', password: adminPassword }, '')).status, 401);
  assert.equal((await post('/auth/login', { username: 'admin', password: next }, '')).status, 200);
  const password = randomBytes(24).toString('hex');
  assert.equal((await post('/auth/register', { username: 'maintenance-test', password, invite: previous.code }, '')).status, 409);
  assert.equal((await post('/auth/register', { username: 'maintenance-test', password, invite: fresh }, '')).status, 200);
});
