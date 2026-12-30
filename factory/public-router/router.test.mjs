import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import http from 'node:http';
import { createHash } from 'node:crypto';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { createRouter, isQaSupervisorCommand } from './router.mjs';

const listen = server => new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve(server.address().port)));
const close = server => new Promise(resolve => server.close(resolve));
const requestAs = (url, headers, method = 'GET') => new Promise((resolve, reject) => {
  const request = http.request(url, { headers, method }, response => {
    response.setEncoding('utf8');
    let body = '';
    response.on('data', chunk => { body += chunk; });
    response.on('end', () => resolve(new Response(body, { status: response.statusCode, headers: response.headers })));
    response.on('error', reject);
  });
  request.on('error', reject);
  request.end();
});

test('isolates mounted CRM cookies from legacy root, other instances and QA, preserving expiry and flags', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'public-router-'));
  const flags = '; Path=/app/Test/dev; Secure; HttpOnly; SameSite=Lax';
  const app = http.createServer((req, res) => {
    res.setHeader('Set-Cookie', ['crm_csrf=new==' + flags, 'crm_session=; Max-Age=0' + flags, 'theme=dark; Path=/']);
    res.end(req.headers.cookie || 'empty');
  });
  const url = 'http://127.0.0.1:' + await listen(app);
  const router = createRouter({ root, isAlive: async () => true, isolatedCrmProjects: ['Test'] });
  const base = 'http://127.0.0.1:' + await listen(router);
  const services = [{ name: 'crm', browserEntryPoint: true, healthUrl: url + '/', proxyHealthUrl: url + '/api/session' }];
  const runtime = { status: 'running', urls: [url + '/'], sessionId: 'b'.repeat(32) };
  const dir = path.join(root, 'projects', 'Test', '.factory');
  try {
    await mkdir(dir, { recursive: true });
    await writeFile(path.join(dir, 'state.json'), JSON.stringify({ name: 'Test', runtime, deployment: { plan: { services } } }));
    const snapshot = JSON.stringify({ project: 'Test', runtime, services });
    for (const env of ['stage', 'production']) await writeFile(path.join(dir, env + '-runtime.json'), snapshot);
    const call = (path, cookie) => fetch(base + '/app/Test/' + path, { headers: { cookie } });
    const legacy = 'crm_csrf=old; crm_session=old';
    const cookies = legacy + '; sf_Test_dev_crm_csrf=abc==; sf_Test_stage_crm_session=stage; sf_Test_qa_crm_csrf=preview; theme=dark';
    const dev = await call('dev/api/session', cookies);
    assert.equal(await dev.text(), 'crm_csrf=abc==; theme=dark');
    assert.deepEqual(dev.headers.getSetCookie(), ['sf_Test_dev_crm_csrf=new==' + flags, 'sf_Test_dev_crm_session=; Max-Age=0' + flags, 'theme=dark; Path=/']);
    assert.equal(await (await call('dev/api/session', legacy)).text(), 'empty');
    assert.equal(await (await call('stage/api/session', cookies)).text(), 'crm_session=stage; theme=dark');
    assert.equal(await (await call('api/session', legacy)).text(), legacy);
    await writeFile(path.join(dir, 'qa-runtime.json'), snapshot);
    assert.equal(await (await call('dev/api/session', cookies)).text(), 'crm_csrf=preview; theme=dark');
  } finally { await close(router); await close(app); await rm(root, { recursive: true, force: true }); }
});

test('routes active project frontend and API; rejects stopped and untrusted targets', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'public-router-'));
  const front = http.createServer((req, res) => res.end('frontend:' + req.url));
  const api = http.createServer((req, res) => res.end('backend:' + req.url));
  const frontPort = await listen(front), apiPort = await listen(api);
  const server = createRouter({ root, isAlive: async () => true, fixtureOrigin: 'https://fixtures.example.test' });
  const port = await listen(server);
  const base = `http://127.0.0.1:${port}`;
  const dir = path.join(root, 'projects', 'CRM-v1', '.factory');
  await mkdir(dir, { recursive: true });
  const state = { name: 'CRM-v1', runtime: { status: 'running', urls: [`http://127.0.0.1:${frontPort}/`, `http://127.0.0.1:${apiPort}/api/health`] },
    deployment: { plan: { services: [{ name: 'frontend', healthUrl: `http://127.0.0.1:${frontPort}/` },
      { name: 'backend', healthUrl: `http://127.0.0.1:${apiPort}/api/health` }] } } };
  const save = () => writeFile(path.join(dir, 'state.json'), JSON.stringify(state));
  try {
    await save();
    assert.equal((await fetch(base + '/app/CRM-v1/foo?q=1')).status, 503);
    assert.equal((await fetch(base + '/app/CRM-v1/api/tasks')).status, 503);
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/foo?q=1')).text(), 'frontend:/foo?q=1');
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/api/tasks')).text(), 'backend:/api/tasks');
    state.runtime.publicBasePath = '/app/CRM-v1/dev/'; await save();
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/foo')).text(), 'frontend:/app/CRM-v1/dev/foo');
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/api/tasks')).text(), 'backend:/api/tasks');
    delete state.runtime.publicBasePath; await save();
    const split = { project: state.name, runtime: { ...state.runtime, sessionId: 'b'.repeat(32) },
      services: state.deployment.plan.services, preserveBasePath: true };
    await writeFile(path.join(dir, 'qa-runtime.json'), JSON.stringify(split));
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/invoices')).text(), 'frontend:/app/CRM-v1/dev/invoices');
    const apiCheck = await fetch(base + '/app/CRM-v1/dev/api/health?qa=1');
    assert.equal(await apiCheck.text(), 'backend:/api/health?qa=1');
    assert.equal(apiCheck.headers.get('x-factory-qa-session'), split.runtime.sessionId);
    const preview = { project: 'CRM-v1', runtime: { status: 'running', sessionId: 'a'.repeat(32), urls: [`http://127.0.0.1:${apiPort}/`] },
      services: [{ name: 'frontend', healthUrl: `http://127.0.0.1:${apiPort}/` }], preserveBasePath: true };
    await writeFile(path.join(dir, 'qa-runtime.json'), JSON.stringify(preview));
    const previewResponse = await fetch(base + '/app/CRM-v1/dev/test');
    assert.equal(await previewResponse.text(), 'backend:/app/CRM-v1/dev/test');
    assert.equal(previewResponse.headers.get('x-factory-qa-session'), 'a'.repeat(32));
    const csvPath = '/app/CRM-v1/dev/_factory-qa/leads.csv';
    assert.equal((await fetch(base + csvPath)).status, 404);
    preview.fixture = 'demo-csv';
    preview.fixtureAllowedOrigin = 'https://factory.example.test';
    await writeFile(path.join(dir, 'qa-runtime.json'), JSON.stringify(preview));
    const headers = { host: 'fixtures.example.test', origin: preview.fixtureAllowedOrigin };
    assert.equal((await fetch(base + csvPath)).status, 404);
    assert.equal((await requestAs(base + '/app/apps.json', headers)).status, 404);
    assert.equal((await requestAs(base + csvPath, { ...headers, origin: 'https://other.example.test' })).status, 403);
    const csv = await requestAs(base + csvPath, headers);
    assert.equal(csv.status, 200);
    assert.match(csv.headers.get('content-type'), /^text\/csv/);
    assert.equal(csv.headers.get('x-factory-qa-session'), 'a'.repeat(32));
    assert.equal(csv.headers.get('access-control-allow-origin'), preview.fixtureAllowedOrigin);
    assert.equal(csv.headers.get('vary'), 'Origin');
    assert.match(await csv.text(), /^profileUrl\nhttps:\/\/www\.linkedin\.com\/in\/factory-qa-demo-001\n$/);
    assert.equal((await requestAs(base + csvPath, headers, 'POST')).status, 405);
    assert.equal((await fetch(base + '/app/CRM-v1/')).status, 503);
    await rm(path.join(dir, 'qa-runtime.json'));
    assert.equal((await requestAs(base + csvPath, headers)).status, 404);

    assert.equal((await fetch(base + '/app/CRM-v1/stage/')).status, 503);
    const stage = { project: 'CRM-v1', runtime: { status: 'running', urls: [`http://127.0.0.1:${apiPort}/`] },
      services: [{ name: 'frontend', healthUrl: `http://127.0.0.1:${apiPort}/` }] };
    const saveStage = () => writeFile(path.join(dir, 'stage-runtime.json'), JSON.stringify(stage));
    await saveStage();
    assert.equal(await (await fetch(base + '/app/CRM-v1/stage/')).text(), 'backend:/');
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/')).text(), 'frontend:/');
    stage.runtime.status = 'stopped'; await saveStage();
    assert.equal((await fetch(base + '/app/CRM-v1/stage/')).status, 503);
    assert.equal(await (await fetch(base + '/app/CRM-v1/dev/')).text(), 'frontend:/');
    assert.deepEqual(await (await fetch(base + '/app/apps.json')).json(), { 'CRM-v1': '/app/CRM-v1/' });
    const production = { project: 'CRM-v1', runtime: { status: 'running', urls: [`http://127.0.0.1:${frontPort}/`] }, services: [{ name: 'frontend', healthUrl: `http://127.0.0.1:${frontPort}/` }] };
    await writeFile(path.join(dir, 'production-runtime.json'), JSON.stringify(production));
    assert.equal(await (await fetch(base + '/app/CRM-v1/')).text(), 'frontend:/');
    assert.deepEqual(await (await fetch(base + '/app/apps.json')).json(), { 'CRM-v1': '/app/CRM-v1/' });
    assert.equal((await fetch(base + '/app/CRM-v1', { redirect: 'manual' })).headers.get('location'), '/app/CRM-v1/');
    state.runtime.status = 'stopped'; await save();
    assert.equal(await (await fetch(base + '/app/CRM-v1/')).text(), 'frontend:/');
    state.runtime.status = 'running'; state.deployment.plan.services[0].healthUrl = 'http://example.com/';
    state.runtime.urls = ['http://example.com/']; await save();
    assert.equal((await fetch(base + '/app/CRM-v1/dev/')).status, 503);
  } finally { await Promise.all([close(server), close(front), close(api)]); await rm(root, { recursive: true, force: true }); }
});


test('routes dev and stage HTML and API through a declared browser service with a custom name', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'public-router-combined-'));
  const app = http.createServer((req, res) => res.end(req.url));
  const appOrigin = `http://127.0.0.1:${await listen(app)}`;
  const router = createRouter({ root, isAlive: async () => true });
  const base = `http://127.0.0.1:${await listen(router)}/app/ToDo-v2`;
  const dir = path.join(root, 'projects', 'ToDo-v2', '.factory');
  const runtime = { status: 'running', urls: [`${appOrigin}/`] };
  const dev = { name: 'todo-dev', browserEntryPoint: true, healthUrl: `${appOrigin}/`, proxyHealthUrl: `${appOrigin}/api/tasks` };
  const save = () => writeFile(path.join(dir, 'state.json'), JSON.stringify({ name: 'ToDo-v2', runtime, deployment: { plan: { services: [dev] } } }));
  try {
    await mkdir(dir, { recursive: true });
    await save();
    const stage = { ...dev, name: 'todo-stage', proxyHealthUrl: `${appOrigin}/app/ToDo-v2/stage/api/tasks` };
    await writeFile(path.join(dir, 'stage-runtime.json'), JSON.stringify({ project: 'ToDo-v2',
      runtime: { ...runtime, publicBasePath: '/app/ToDo-v2/stage/' }, services: [stage] }));
    assert.equal(await (await fetch(`${base}/dev/`)).text(), '/');
    assert.equal(await (await fetch(`${base}/dev/api/tasks?q=1`)).text(), '/api/tasks?q=1');
    assert.equal(await (await fetch(`${base}/stage/`)).text(), '/app/ToDo-v2/stage/');
    assert.equal(await (await fetch(`${base}/stage/api/tasks`)).text(), '/app/ToDo-v2/stage/api/tasks');
    dev.proxyHealthUrl = 'http://example.test/api/tasks';
    await save();
    assert.equal((await fetch(`${base}/dev/`)).status, 200);
    assert.equal((await fetch(`${base}/dev/api/tasks`)).status, 404);
  } finally { await Promise.all([close(router), close(app)]); await rm(root, { recursive: true, force: true }); }
});

test('pinned Stage and Prod keep their mounts and separate sessions while Dev is being rebuilt', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'public-router-releases-'));
  const app = http.createServer((req, res) => {
    res.setHeader('Set-Cookie', 'session=new; Path=/; HttpOnly; Secure; SameSite=Lax');
    res.end(req.url + '|' + (req.headers.cookie ?? ''));
  });
  const origin = 'http://127.0.0.1:' + await listen(app);
  const router = createRouter({ root, isAlive: async () => true });
  const base = 'http://127.0.0.1:' + await listen(router) + '/app/Test/';
  const dir = path.join(root, 'projects', 'Test', '.factory');
  try {
    await mkdir(dir, { recursive: true });
    await writeFile(path.join(dir, 'state.json'), '{');
    for (const target of ['stage', 'production']) {
      const mount = target === 'stage' ? '/app/Test/stage/' : '/app/Test/';
      const service = { name: 'web', browserEntryPoint: true, healthUrl: origin + mount, proxyHealthUrl: origin + mount + 'api/health' };
      await writeFile(path.join(dir, target + '-runtime.json'), JSON.stringify({ project: 'Test',
        runtime: { releaseId: 'a'.repeat(32), status: 'running', urls: [service.healthUrl], publicBasePath: mount }, services: [service] }));
    }
    const prod = await fetch(base + 'assets/app.js');
    assert.equal(await prod.text(), '/app/Test/assets/app.js|');
    const cookie = prod.headers.getSetCookie()[0].split(';')[0];
    assert.match(cookie, /^sfr\.[a-f0-9]+\.production\.session=new$/);
    const headers = { cookie };
    assert.equal(await (await fetch(base + 'api/health', { headers })).text(), '/app/Test/api/health|session=new');
    assert.equal(await (await fetch(base + 'stage/api/health', { headers })).text(), '/app/Test/stage/api/health|');
    assert.equal((await fetch(base + 'dev/')).status, 503);
  } finally { await Promise.all([close(router), close(app)]); await rm(root, { recursive: true, force: true }); }
});

test('proxies the Vite WebSocket only to the active dev frontend', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'public-router-ws-'));
  const front = http.createServer((req, res) => res.writeHead(200).end('http'));
  let receivedPath;
  front.on('upgrade', (req, socket) => {
    receivedPath = req.url;
    const accept = createHash('sha1').update(req.headers['sec-websocket-key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
    socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\nSec-WebSocket-Protocol: vite-hmr\r\n\r\n`);
    socket.write(Buffer.from([0x81, 0x02, 0x6f, 0x6b]));
    setTimeout(() => socket.destroy(), 100);
    socket.on('error', () => {});
  });
  const frontPort = await listen(front);
  const server = createRouter({ root, isAlive: async () => true });
  const port = await listen(server);
  const dir = path.join(root, 'projects', 'CRM-v1', '.factory');
  await mkdir(dir, { recursive: true });
  await writeFile(path.join(dir, 'state.json'), JSON.stringify({ name: 'CRM-v1', runtime: { status: 'running', urls: [] }, deployment: { plan: { services: [] } } }));
  const preview = { project: 'CRM-v1', runtime: { status: 'running', urls: [`http://127.0.0.1:${frontPort}/`] },
    services: [{ name: 'frontend', healthUrl: `http://127.0.0.1:${frontPort}/` }], preserveBasePath: true };
  await writeFile(path.join(dir, 'qa-runtime.json'), JSON.stringify(preview));
  try {
    const ws = new WebSocket(`ws://127.0.0.1:${port}/app/CRM-v1/dev/?token=abc`, 'vite-hmr');
    const message = await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('WebSocket timed out')), 5000);
      ws.onmessage = event => { clearTimeout(timer); resolve(event.data); };
      ws.onerror = () => { clearTimeout(timer); reject(new Error('WebSocket handshake failed')); };
    });
    assert.equal(message, 'ok');
    assert.equal(receivedPath, '/app/CRM-v1/dev/?token=abc');
    if (ws.readyState !== WebSocket.CLOSED) await new Promise(resolve => ws.addEventListener('close', resolve, { once: true }));
    const blocked = new WebSocket(`ws://127.0.0.1:${port}/app/CRM-v1/stage/`);
    await new Promise(resolve => { blocked.onerror = resolve; });
  } finally { await Promise.all([close(server), close(front)]); await rm(root, { recursive: true, force: true }); }
});

test('QA router accepts immutable Self Fix releases and rejects unrelated commands', () => {
  const root = path.resolve('example', 'factory');
  const standard = path.join(path.dirname(root), '.artifacts', 'factory-cli', 'a'.repeat(64), 'SoftwareFactory.Cli.dll');
  const repairs = path.join(process.env.FACTORY_SELF_FIX_STATE || '/var/lib/softwarefactory-self-fix', 'releases');
  const repaired = path.resolve(repairs, 'b'.repeat(40), 'SoftwareFactory.Cli.dll');
  const command = bundle => ['dotnet', bundle, 'start', 'ToDo', '--root', root, '--retry-failed'];
  assert.equal(isQaSupervisorCommand(root, 'ToDo', command(standard)), true);
  assert.equal(isQaSupervisorCommand(root, 'ToDo', command(repaired)), true);
  assert.equal(isQaSupervisorCommand(root, 'Heyreach', command(repaired)), false);
  assert.equal(isQaSupervisorCommand(root, 'ToDo', command(path.join(root, 'SoftwareFactory.Cli.dll'))), false);
});
