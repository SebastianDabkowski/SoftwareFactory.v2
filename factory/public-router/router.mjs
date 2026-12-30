import http from 'node:http';
import { access, readFile, readdir } from 'node:fs/promises';
import path from 'node:path';

const idPattern = /^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/;
const sessionPattern = /^[a-f0-9]{32}$/;
const fixturePath = /^\/app\/([A-Za-z0-9][A-Za-z0-9_-]{0,63})\/dev\/_factory-qa\/leads\.csv$/;
const hopByHop = new Set(['connection', 'keep-alive', 'proxy-authenticate', 'proxy-authorization', 'te', 'trailer', 'transfer-encoding', 'upgrade']);

// A browser can send both a legacy Path=/ cookie and a newer, mounted cookie.
// The Cookie header omits their paths. Never guess which of two values is valid.
const crmCookie = /^(crm_session|crm_csrf)=/i;
const mountedCrmCookie = /^sf_[a-z0-9_-]+_(dev|qa|stage)_(crm_session|crm_csrf)=/i;

// Prod's mount is a parent of Dev and Stage. Scope HttpOnly session cookies even when
// the app requests Path=/, and never send a release session to a preview or another project.
const releaseCookie = /^((?:__Host-|__Secure-)?)(sfr\.[a-f0-9]+\.(?:production|stage)\.)(.+)$/;
function restoreReleaseCookies(headers, scope) {
  if (!headers.cookie) return;
  const cookies = [];
  for (const pair of headers.cookie.split(';').map(value => value.trim())) {
    const match = releaseCookie.exec(pair);
    if (!match) cookies.push(pair);
    else if (match[2] === scope) cookies.push(match[1] + match[3]);
  }
  if (cookies.length) headers.cookie = cookies.join('; ');
  else delete headers.cookie;
}

function scopeCookie(value, scope, prefix) {
  if (!/;\s*httponly(?:\s*;|\s*$)/i.test(value)) return value;
  const scoped = value.replace(/^(__Host-|__Secure-)?/, (_, flag) => (flag || '') + scope);
  if (value.startsWith('__Host-')) return scoped;
  return scoped.replace(/;\s*path=[^;]*/ig, '') + '; Path=' + prefix + '/';
}

function restoreCrmCookies(headers, scope) {
  if (!scope || !headers.cookie) return;
  const cookies = [];
  for (const pair of headers.cookie.split(';').map(value => value.trim())) {
    if (crmCookie.test(pair)) continue;
    if (!mountedCrmCookie.test(pair)) cookies.push(pair);
    else if (pair.startsWith(scope) && crmCookie.test(pair.slice(scope.length))) cookies.push(pair.slice(scope.length));
  }
  if (cookies.length) headers.cookie = cookies.join('; ');
  else delete headers.cookie;
}

export function createRouter({ root, isAlive = supervisorAlive, legacyMap, fixtureOrigin, isolatedCrmProjects = [] }) {
  root = path.resolve(root);
  const isolated = new Set(isolatedCrmProjects);
  const fixtureHost = URL.canParse(fixtureOrigin) ? new URL(fixtureOrigin).host.toLowerCase() : null;
  async function route(name, environment = 'production') {
    if (!idPattern.test(name)) return null;
    let state;
    try {
      const statePath = path.join(root, 'projects', name, '.factory', 'state.json');
      if (environment === 'dev') {
        state = JSON.parse(await readFile(statePath, 'utf8'));
        if (state.name !== name) return null;
      } else await access(statePath);
    }
    catch { return null; }
    let snapshot = null;
    let targetEnvironment = environment;
    if (environment === 'dev') {
      try {
        snapshot = JSON.parse(await readFile(path.join(root, 'projects', name, '.factory', 'qa-runtime.json'), 'utf8'));
        if (snapshot?.project !== name) return null;
        targetEnvironment = 'qa';
      } catch (error) { if (error.code !== 'ENOENT') return null; }
    }
    if (environment !== 'dev') {
      try { snapshot = JSON.parse(await readFile(path.join(root, 'projects', name, '.factory', `${environment}-runtime.json`), 'utf8')); }
      catch { return null; }
      if (snapshot?.project !== name) return null;
    }
    const runtime = targetEnvironment === 'dev' ? state.runtime : snapshot?.runtime;
    if (runtime?.status !== 'running' || !await isAlive(root, name, runtime, targetEnvironment)) return null;
    const services = targetEnvironment === 'dev' ? state.deployment?.plan?.services : snapshot?.services;
    if (!Array.isArray(services)) return null;
    const allowed = new Set(runtime.urls || []);
    function upstream(address) {
      try {
        const url = new URL(address);
        if (url.protocol !== 'http:' || !['127.0.0.1', 'localhost', '[::1]'].includes(url.hostname) || url.username || url.password) return null;
        return url;
      } catch { return null; }
    }
    const active = services.flatMap(service => {
      const url = allowed.has(service.healthUrl) && upstream(service.healthUrl);
      return url ? [{ service, url }] : [];
    });
    const named = (entry, names) => names.includes(entry.service.name?.toLowerCase());
    const browser = active.find(entry => entry.service.browserEntryPoint === true)
      ?? active.find(entry => named(entry, ['frontend', 'web', 'ui', 'stage-frontend']));
    if (!browser) return null;
    const frontend = browser.url;
    const separateApi = active.find(entry => entry !== browser && named(entry, ['backend', 'api', 'stage-backend']));
    const apiProbe = browser.service.browserEntryPoint === true ? upstream(browser.service.proxyHealthUrl) : null;
    const prefix = '/app/' + name + (environment === 'production' ? '' : '/' + environment);
    const prefixedApi = apiProbe && isApiPath(apiProbe.pathname.slice(prefix.length)) && apiProbe.pathname.startsWith(prefix);
    const combinedApi = apiProbe?.origin === frontend.origin && (isApiPath(apiProbe.pathname) || prefixedApi);
    const backend = separateApi?.url ?? (combinedApi ? frontend : null);
    const releaseScope = environment !== 'dev' && sessionPattern.test(runtime.releaseId || '')
      ? 'sfr.' + Buffer.from(name).toString('hex') + '.' + environment + '.' : null;
    return { frontend, backend, releaseScope,
      preserveApiBasePath: separateApi ? separateApi.url.pathname.startsWith(prefix + '/api/') : combinedApi && prefixedApi,
      cookieScope: isolated.has(name) && environment !== 'production' ? `sf_${name}_${targetEnvironment}_` : null,
      qaSession: targetEnvironment === 'qa' ? runtime.sessionId : null,
      fixture: targetEnvironment === 'qa' ? snapshot?.fixture : null,
      fixtureAllowedOrigin: targetEnvironment === 'qa' ? snapshot?.fixtureAllowedOrigin : null,
      preserveBasePath: (targetEnvironment === 'qa' && snapshot?.preserveBasePath === true) || (targetEnvironment === environment && runtime.publicBasePath === `${prefix}/`) };
  }
  function isApiPath(pathname) { return pathname === '/api' || pathname.startsWith('/api/'); }
  const server = http.createServer(async (req, res) => {
    try {
      const requestUrl = new URL(req.url, 'http://localhost');
      const fixture = fixturePath.exec(requestUrl.pathname);
      if (fixtureHost && req.headers.host?.toLowerCase() === fixtureHost) {
        if (!fixture) { res.writeHead(404).end(); return; }
        const target = await route(fixture[1], 'dev');
        if (target?.fixture !== 'demo-csv' || !sessionPattern.test(target.qaSession || '')) { res.writeHead(404).end(); return; }
        if (!req.headers.origin || req.headers.origin !== target.fixtureAllowedOrigin) { res.writeHead(403).end(); return; }
        if (req.method !== 'GET' && req.method !== 'HEAD') { res.writeHead(405, { allow: 'GET, HEAD' }).end(); return; }
        res.writeHead(200, {
          'content-type': 'text/csv; charset=utf-8', 'cache-control': 'no-store',
          'x-content-type-options': 'nosniff', 'x-factory-qa-session': target.qaSession,
          'access-control-allow-origin': target.fixtureAllowedOrigin, vary: 'Origin',
        });
        res.end(req.method === 'HEAD' ? undefined : 'profileUrl\nhttps://www.linkedin.com/in/factory-qa-demo-001\n');
        return;
      }
      if (fixture) { res.writeHead(404).end(); return; }
      if (requestUrl.pathname === '/app/apps.json') {
        const projects = await readdir(path.join(root, 'projects')).catch(() => []);
        const entries = (await Promise.all(projects.filter(name => idPattern.test(name)).map(async name =>
          (await route(name, 'dev') || await route(name, 'stage') || await route(name, 'production')) ? [name, `/app/${name}/`] : null))).filter(Boolean);
        let legacy = {};
        if (legacyMap) {
          try { legacy = JSON.parse(await readFile(legacyMap, 'utf8')); } catch { /* No legacy routes configured. */ }
        }
        const validLegacy = Object.fromEntries(Object.entries(legacy).filter(([name, value]) => idPattern.test(name)
          && typeof value === 'string' && /^\/app\/[A-Za-z0-9_-]+\/$/.test(value)));
        res.writeHead(200, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' });
        res.end(JSON.stringify({ ...Object.fromEntries(entries), ...validLegacy })); return;
      }
      const match = /^\/app\/([A-Za-z0-9][A-Za-z0-9_-]{0,63})(\/.*)?$/.exec(requestUrl.pathname);
      if (!match) { res.writeHead(404).end('Not found'); return; }
      const [, name, rawRest] = match;
      if (!rawRest) { res.writeHead(308, { location: `/app/${name}/${requestUrl.search}` }).end(); return; }
      const segment = /^\/(dev|stage)(\/.*)?$/.exec(rawRest);
      const environment = segment?.[1] ?? 'production';
      const prefix = `/app/${name}${segment ? '/' + environment : ''}`;
      if (segment && !segment[2]) { res.writeHead(308, { location: `${prefix}/${requestUrl.search}` }).end(); return; }
      const rest = segment ? segment[2] : rawRest;
      const target = await route(name, environment);
      if (!target) { res.writeHead(503, { 'content-type': 'text/plain; charset=utf-8' }).end('Aplikacja nie jest uruchomiona.'); return; }
      const api = isApiPath(rest);
      const upstream = api ? target.backend : target.frontend;
      if (!upstream) { res.writeHead(404).end('Service unavailable'); return; }
      const headers = Object.fromEntries(Object.entries(req.headers).filter(([name]) => !hopByHop.has(name.toLowerCase())));
      restoreReleaseCookies(headers, target.releaseScope);
      restoreCrmCookies(headers, target.cookieScope);
      headers.host = upstream.host;
      headers['x-forwarded-prefix'] = prefix;
      const proxy = http.request({ hostname: upstream.hostname.replace(/^\[|\]$/g, ''), port: upstream.port || 80,
        method: req.method, path: ((api ? target.preserveApiBasePath : target.preserveBasePath) ? prefix + rest : rest) + requestUrl.search, headers }, response => {
        const out = Object.fromEntries(Object.entries(response.headers).filter(([name]) => !hopByHop.has(name.toLowerCase())));
        if (target.cookieScope && out['set-cookie']) {
          // Keep the backend's Path, expiration (including logout), and security flags intact.
          out['set-cookie'] = out['set-cookie'].map(value => crmCookie.test(value) ? target.cookieScope + value : value);
        }
        if (target.releaseScope && out['set-cookie'])
          out['set-cookie'] = out['set-cookie'].map(value => scopeCookie(value, target.releaseScope, prefix));
        delete out['x-factory-qa-session'];
        if (target.qaSession && sessionPattern.test(target.qaSession)) out['x-factory-qa-session'] = target.qaSession;
        if (typeof out.location === 'string' && out.location.startsWith('/') && !out.location.startsWith('//')) out.location = out.location === prefix || out.location.startsWith(`${prefix}/`) ? out.location : `${prefix}${out.location}`;
        res.writeHead(response.statusCode || 502, out); response.pipe(res);
      });
      proxy.on('error', () => { if (!res.headersSent) res.writeHead(502); res.end('Aplikacja jest niedostępna.'); });
      req.on('aborted', () => proxy.destroy()); req.pipe(proxy);
    } catch { if (!res.headersSent) res.writeHead(500); res.end('Błąd usługi tras.'); }
  });
  // WebSocket upgrades are only exposed on the development frontend (e.g. Vite HMR).
  server.on('upgrade', async (req, socket, head) => {
    const reject = (status, text) => { if (!socket.destroyed) socket.end(`HTTP/1.1 ${status} ${text}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n`); };
    socket.on('error', () => socket.destroy());
    try {
      if (fixtureHost && req.headers.host?.toLowerCase() === fixtureHost) { reject(404, 'Not Found'); return; }
      const url = new URL(req.url, 'http://localhost');
      const match = /^\/app\/([A-Za-z0-9][A-Za-z0-9_-]{0,63})\/dev(\/.*)$/.exec(url.pathname);
      if (!match || req.headers.upgrade?.toLowerCase() !== 'websocket') { reject(404, 'Not Found'); return; }
      const [, name, rest] = match;
      if (isApiPath(rest)) { reject(404, 'Not Found'); return; }
      const target = await route(name, 'dev');
      if (!target) { reject(503, 'Service Unavailable'); return; }
      const prefix = `/app/${name}/dev`;
      const headers = Object.fromEntries(Object.entries(req.headers).filter(([key]) => !hopByHop.has(key.toLowerCase())));
      restoreCrmCookies(headers, target.cookieScope);
      restoreReleaseCookies(headers, null);
      headers.host = target.frontend.host;
      headers.connection = 'Upgrade'; headers.upgrade = 'websocket'; headers['x-forwarded-prefix'] = prefix;
      const proxy = http.request({ hostname: target.frontend.hostname.replace(/^\[|\]$/g, ''), port: target.frontend.port || 80,
        method: 'GET', path: (target.preserveBasePath ? prefix + rest : rest) + url.search, headers });
      proxy.setTimeout(10000, () => proxy.destroy(new Error('WebSocket handshake timeout')));
      proxy.on('upgrade', (response, upstream, upstreamHead) => {
        if (socket.destroyed) { upstream.destroy(); return; }
        proxy.setTimeout(0);
        const lines = [`HTTP/1.1 ${response.statusCode} ${response.statusMessage}`];
        for (let i = 0; i < response.rawHeaders.length; i += 2) lines.push(`${response.rawHeaders[i]}: ${response.rawHeaders[i + 1]}`);
        socket.write(lines.join('\r\n') + '\r\n\r\n');
        if (head.length) upstream.write(head);
        if (upstreamHead.length) socket.write(upstreamHead);
        upstream.on('error', () => socket.destroy());
        socket.on('close', () => upstream.destroy()); upstream.on('close', () => socket.destroy());
        upstream.pipe(socket).pipe(upstream);
      });
      proxy.on('response', response => { response.resume(); reject(502, 'Bad Gateway'); });
      proxy.on('error', () => reject(502, 'Bad Gateway'));
      socket.on('close', () => proxy.destroy());
      proxy.end();
    } catch { reject(500, 'Internal Server Error'); }
  });
  return server;
}

export function isQaSupervisorCommand(root, name, args) {
  const localCache = path.join(path.dirname(root), '.artifacts', 'factory-cli');
  const repairCache = path.join(process.env.FACTORY_SELF_FIX_STATE || '/var/lib/softwarefactory-self-fix', 'releases');
  const bundle = args[1] || '';
  const knownBundle = [localCache, repairCache].some(cache => {
    const relative = path.relative(cache, bundle);
    return /^(?:[a-f0-9]{40}|[a-f0-9]{64})[\\/]SoftwareFactory\.Cli\.dll$/.test(relative)
      && path.isAbsolute(bundle);
  });
  return path.basename(args[0] || '') === 'dotnet' && knownBundle
    && args[2] === 'start' && args[3] === name && args[4] === '--root' && args[5] === root;
}

async function supervisorAlive(root, name, runtime, environment = 'dev') {
  if (!Number.isInteger(runtime.supervisorProcessId) || runtime.supervisorProcessId <= 1 || !sessionPattern.test(runtime.sessionId || '')) return false;
  try {
    const args = (await readFile(`/proc/${runtime.supervisorProcessId}/cmdline`, 'utf8')).split('\0');
    if (environment === 'qa') return isQaSupervisorCommand(root, name, args);
    return path.basename(args[0]) === 'dotnet'
      && args[1] === path.join(root, 'projects', name, '.factory', 'runtime', runtime.sessionId, 'host', 'SoftwareFactory.Cli.dll')
      && args[2] === (environment === 'stage' ? 'stage-run' : environment === 'production' ? 'production-run' : 'runtime-host') && args[3] === name && args[4] === '--root' && args[5] === root
      && args[6] === '--session' && args[7] === runtime.sessionId;
  } catch { return false; }
}

if (process.argv[1] && path.resolve(process.argv[1]) === new URL(import.meta.url).pathname) {
  const root = process.env.FACTORY_ROOT;
  const port = Number(process.env.FACTORY_PUBLIC_ROUTER_PORT || 5098);
  if (!root || !Number.isInteger(port) || port < 1024 || port > 65535) throw new Error('Invalid public router configuration');
  createRouter({ root, legacyMap: process.env.FACTORY_PUBLIC_LEGACY_MAP, fixtureOrigin: process.env.FACTORY_QA_FIXTURE_ORIGIN,
    isolatedCrmProjects: (process.env.FACTORY_ISOLATE_CRM_COOKIES || '').split(',').map(name => name.trim()) })
    .listen(port, '127.0.0.1', () => console.log(`Public router listening on 127.0.0.1:${port}`));
}
