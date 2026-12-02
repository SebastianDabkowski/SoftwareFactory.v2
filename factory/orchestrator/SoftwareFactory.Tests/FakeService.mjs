// Real local HTTP service for process-supervision tests. No AI/model/network egress.
import http from 'node:http';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
const port = Number(process.argv[2]);
const mode = process.argv[3] ?? 'normal';
if (mode === 'exit') process.exit(7);
let launches;
if (mode === 'file-storage') {
  const file = join(process.env.FACTORY_DATA_DIR, 'launches');
  launches = existsSync(file) ? Number(readFileSync(file, 'utf8')) + 1 : 1;
  writeFileSync(file, String(launches));
}
const server = http.createServer((req, res) => {
  res.writeHead(mode === 'unhealthy' ? 503 : 200, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify({ ok: true, launches }));
});
server.listen(port, '127.0.0.1', () => {
  console.log(`Listening on ${port}`);
  if (mode === 'logged-error') setTimeout(() => console.error('fail: System.InvalidOperationException: fixture request failed'), 250);
});
