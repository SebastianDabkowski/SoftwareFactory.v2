import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { cp, mkdir, mkdtemp, readFile, rm, symlink, writeFile, appendFile } from 'node:fs/promises';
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

async function openPanel(controls = true, cliOverride = cliDll, autoRecovery = false) {
  const port = await freePort();
  const base = `http://127.0.0.1:${port}`;
  const env = { ...process.env, FACTORY_ROOT: root, FACTORY_CLI_DLL: cliOverride, FACTORY_PANEL_PORT: String(port), FACTORY_AUTO_RECOVERY: autoRecovery ? '1' : '0' };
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
      { id: 'sprint-0001', number: 1, kind: 'mvp', status: 'completed', goal: 'Pierwsza wersja', taskIds: ['task-001', 'task-050'], taskResults: { 'task-001': 'done', 'task-050': 'done' },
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
  for (const path of ['/overview', '/projects/sample-app', '/projects/sample-app/stage-admin', '/projects/sample-app/code-quality', '/projects/sample-app/tasks/task-050/code-quality', '/admin/accounts', '/settings/snyk', '/admin/agent-models', '/admin/public-origin']) {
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
  assert.equal((await readAs('/projects/sample-app/stage-admin')).status, 403);
  assert.equal((await post('/projects/sample-app/display-name', { displayName: 'Nieautoryzowana zmiana' }, cookie)).status, 403);
  assert.equal((await readAs('/admin/accounts')).status, 403);
  assert.equal((await post('/admin/invite', {}, cookie)).status, 403);
  assert.equal((await post('/settings/snyk', { token: 'not-saved' }, cookie)).status, 403);
  assert.equal((await readAs('/admin/agent-models')).status, 403);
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
  fixture.state.sprints.push({ ...fixture.state.sprints[0], id: 'sprint-0002', number: 2 });
  const later = fixture.state.plan.tasks.find(task => task.id === request.task);
  later.attempts = 7;
  later.comments = saved.comments;
  later.revisionFeedback = saved.revisionFeedback;
  await writeFile(fixture.statePath, JSON.stringify(fixture.state));
  assert.equal(await send('self-fix-feedback-later', { ...request, sprint: 'sprint-0002', attempts: 7 }), 'already-forwarded');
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

test('Self Fix history exposes intervention details and counts old and new entries', async () => {
  const directory = join(root, 'self-fix-test');
  await mkdir(directory, { recursive: true });
  const entries = Array.from({ length: 10 }, (_, index) => ({
    at: new Date(2026, 11, 5, 12, 0, 10 - index).toISOString(),
    project: 'sample-app', sprint: 'sprint-0002', task: 'task-001', attempts: index + 1,
    outcome: 'verified', summary: `Naprawa ${index + 1}`, files: ['factory/agents/deployer.md'],
  }));
  entries[0] = { ...entries[0], outcome: 'noChange', files: [], problem: 'Podgląd QA odrzucił adres testowego CSV.' };
  entries[1] = { ...entries[1], outcome: 'failed' };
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
    assert.equal(history[1].problem ?? null, null);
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
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
        await intervention.getByRole('button', { name: 'Kopiuj log' }).click();
        const copied = await page.evaluate(() => window.copiedSelfFixLog);
        assert.ok(copied.includes(entries[0].problem));
        assert.ok(copied.includes(history[0].at));
        assert.ok(copied.includes('Wymaga interwencji'));
      } finally { await browser.close(); }
    }
  } finally { await rm(file, { force: true }); }
});

test('overview, project history, and stale status without a live supervisor', async () => {
  const data = await overview();
  assert.equal(data.agents.length, 9);
  assert.ok(data.agents.some(agent => agent.id === 'codequality'));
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
    assert.ok(before.roles.some(role => role.id === 'selffix'));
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
  const refresh = await post(`/projects/${name}/actions`, { action: 'quality', confirmExecution: true });
  assert.equal(refresh.status, 202);
  job = await refresh.json();
  await until(overview, value => value.jobs.some(item => item.id === job.id && item.status === 'succeeded'));
  const record = await (await fetch(api + `/api/projects/${name}`)).json();
  assert.equal(record.project.status, 'created');
  assert.equal(record.project.runtime.status, 'stopped');
  assert.equal(record.codeQuality.cSharpStatus, 'notApplicable');
  assert.equal(record.qualityOverview.checks, 0);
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
  assert.equal((await post('/projects', {}, '')).status, 401);
  assert.equal((await post('/projects', '{')).status, 400);
  assert.equal((await post('/projects', { name: '../outside', goal: 'no' })).status, 400);
  assert.equal((await post('/projects', { name: 'no-consent', goal: 'Nie uruchamiaj', startAfterCreate: true })).status, 400);
  assert.equal((await fetch(api + '/api/projects/no-consent')).status, 404);
  assert.equal((await post('/projects/sample-app/actions', { action: 'arbitrary', confirmExecution: true })).status, 400);
  assert.equal((await post('/projects/sample-app/actions', { action: 'start', confirmExecution: false })).status, 400);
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
  assert.equal((await post(cleanup, { previewId: '0'.repeat(64), confirmDelete: true }, adminCookies.get(secondPanel), secondPanel)).status, 409);
  assert.equal((await post(`/projects/${name}/actions`, { action: 'start', confirmExecution: true })).status, 409);
  const finished = await until(overview, d => d.jobs.some(j => j.id === job.id && j.status === 'failed'));
  assert.equal(finished.agents.flatMap(a => a.invocations).length, 0);
  assert.equal(finished.projects.find(p => p.name === name).lock, 'free');
  await appendFile(join(root, 'projects', name, '.factory', 'history', 'events.jsonl'), '{"partial":');
  assert.equal((await overview()).agents.flatMap(a => a.invocations).length, 0);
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

test('launch and session-scoped stop use the actual factory supervisor', async () => {
  const name = 'runnable';
  const dir = join(root, 'projects', name);
  const url = `http://127.0.0.1:${await freePort()}`;
  await mkdir(join(dir, '.factory'), { recursive: true });
  await mkdir(join(dir, 'docs'));
  await mkdir(join(dir, 'scripts'));
  for (const file of ['scripts/start.ps1', 'scripts/test.ps1', 'scripts/start.sh', 'scripts/test.sh', 'docs/run.md'])
    await writeFile(join(dir, file), '# Fixture (not executed)\n');
  await writeFile(join(dir, 'service.mjs'), `import {createServer} from 'node:http'; createServer((_, res) => res.end('ready')).listen(${new URL(url).port}, '127.0.0.1');\n`);
  const verification = process.platform === 'win32'
    ? { fileName: 'powershell', arguments: ['-File', 'scripts/test.ps1'] }
    : { fileName: 'bash', arguments: ['scripts/test.sh'] };
  await writeFile(join(dir, '.factory', 'state.json'), JSON.stringify({
    name, status: 'completed', deployment: { status: 'done', plan: { verification: [verification], services: [
      { name: 'service', command: { fileName: process.execPath, arguments: ['service.mjs'] }, healthUrl: url, startupTimeoutSeconds: 8 },
    ] } },
  }));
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
    'src/app.js': 'export const accepted = true;',
    'src/app.db': 'runtime data',
    'src/node_modules/lib/index.js': 'installed library',
    'tests/app.test.js': 'console.log("test");',
  })) await writeFixture(`${prefix}/${file}`, text);
  await writeFixture(`workspaces/${name}/task-001/attempt-01/src/unfinished.js`, 'work in progress');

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
  assert.deepEqual(paths.sort(), ['.env.example', '.github/workflows/build.yml', 'src/app.js', 'tests/app.test.js']);
  await writeFixture(`${prefix}/.factory/integration.json`, '{}');
  assert.equal((await rawFetch(url, options)).status, 409);
  await rm(join(root, prefix, '.factory/integration.json'));
  assert.equal((await rawFetch(`${api}/api/projects/missing-test-project/source.zip`, options)).status, 404);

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
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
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
      await page.getByRole('searchbox').fill('sample');
      const projectTable = page.getByRole('region', { name: 'Tabela projektów' });
      await projectTable.getByRole('columnheader', { name: 'Zadania / błędy / sprinty' }).waitFor();
      await projectTable.getByRole('columnheader', { name: 'Tokeny / koszt wg Pi' }).waitFor();
      const projectRow = projectTable.getByRole('row').filter({ has: page.getByRole('link', { name: 'sample-app', exact: true }) });
      await projectRow.getByText('2 / 1 / 2', { exact: true }).waitFor();
      await projectRow.getByText('Ostatni: #2 Naprawczy', { exact: true }).waitFor();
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
      assert.deepEqual(await page.locator('main h2').allTextContents(), ['Sterowanie', 'Stan projektu', 'Aplikacja', 'Zadania i błędy', 'Jakość kodu projektu', 'Raport z testów aplikacji', 'Zużycie tokenów i koszt projektu', 'Historia sprintów 2']);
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
      assert.equal(await sprintState.locator('dt').textContent(), 'Ostatni sprint');
      assert.equal(await sprintState.locator('.badge').textContent(), 'Zablokowany');
      const marker = toggle => toggle.evaluate(el => {
        const style = getComputedStyle(el, '::before');
        return [style.clipPath, style.transform];
      });
      const goal = page.locator('.goal');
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
      const uiLink = page.getByRole('link', { name: 'http://127.0.0.1:5173/', exact: true });
      assert.equal(await uiLink.getAttribute('href'), 'http://127.0.0.1:5173/');
      assert.equal(await page.getByRole('link', { name: 'http://127.0.0.1:5080/api/health', exact: true }).getAttribute('target'), '_blank');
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
      await sprint.locator(':scope > summary').click();
      await sprint.getByText('Poprawki jakości', { exact: true }).waitFor();
      await sprint.getByText('Dziennik prób i odmów zakresu', { exact: true }).click();
      await sprint.getByText('tests/browser/core.spec.ts', { exact: true }).waitFor();
      await sprint.getByText('Nieudane polecenia hosta (1)', { exact: true }).click();
      await sprint.getByText('Fixture: assertion failed', { exact: true }).waitFor();
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
      await page.getByRole('navigation').getByRole('link', { name: 'Agenty' }).click();
      await page.getByRole('heading', { name: 'Agenty', exact: true, level: 1 }).waitFor();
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
      await page.getByText(/Zapisano zgodę dla task-002/).waitFor();
      await page.getByText(/W zakresie po zgodzie operatora/).waitFor();
      await page.getByRole('button', { name: 'Wznów po błędzie' }).waitFor();
      assert.deepEqual(errors, []);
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
    const stored = JSON.parse(feedback.split('\n').find(line => line.startsWith('- [Panel] ')).slice(10));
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
