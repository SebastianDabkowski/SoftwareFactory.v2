import assert from 'node:assert/strict';
import { test } from 'node:test';
import { registerContext7 } from './context7.mjs';

function fixture(respond, key = 'test-context7-secret') {
  const tools = new Map();
  const calls = [];
  registerContext7({ registerTool: tool => tools.set(tool.name, tool) }, async (url, options) => {
    const request = JSON.parse(options.body);
    calls.push({ url, options, request });
    return respond(request, options);
  }, key);
  return { tools, calls };
}

const result = (text) => ({ jsonrpc: '2.0', id: 1, result: { content: [{ type: 'text', text }] } });

test('only two read-only Context7 calls; fixed URL, no redirects, key only in header, SSE result', async () => {
  const { tools, calls } = fixture(() => new Response(`event: message\ndata: ${JSON.stringify({ jsonrpc: '2.0', method: 'notifications/progress' })}\n\nevent: message\ndata: ${JSON.stringify(result('Official checkout docs test-context7-secret'))}\n\n`, {
    headers: { 'Content-Type': 'text/event-stream' },
  }));
  assert.deepEqual([...tools.keys()], ['context7_resolve', 'context7_docs']);
  const response = await tools.get('context7_resolve').execute('1', { libraryName: 'Stripe', query: 'Checkout test mode', url: 'https://example.invalid/' });
  const [{ url, options, request }] = calls;
  assert.equal(url, 'https://mcp.context7.com/mcp');
  assert.equal(options.redirect, 'error');
  assert.equal(options.headers.Authorization, 'Bearer test-context7-secret');
  assert.deepEqual(request.params, { name: 'resolve-library-id', arguments: { libraryName: 'Stripe', query: 'Checkout test mode' } });
  assert.match(response.content[0].text, /checkout docs \[REDACTED\]/);
  assert.doesNotMatch(JSON.stringify(response), /test-context7-secret/);
});

test('rejects invalid IDs and failure responses without exposing bodies or credentials', async () => {
  const { tools, calls } = fixture(() => new Response('private failure payload', { status: 429 }));
  const docs = tools.get('context7_docs');
  await assert.rejects(docs.execute('1', { libraryId: 'https://example.invalid/x', query: 'anything' }), /not a URL/);
  await assert.rejects(docs.execute('2', { libraryId: '/stripe/stripe-node', query: 'test-context7-secret' }), /A credential/);
  assert.equal(calls.length, 0);
  await assert.rejects(docs.execute('3', { libraryId: '/stripe/stripe-node', query: 'payment setup' }), e => /HTTP 429/.test(e.message) && !/private failure/.test(e.message));
});

test('parses JSON, bounds output, and does not send an Authorization header without a key', async () => {
  const { tools, calls } = fixture(() => Response.json(result('x'.repeat(18000))), '');
  const response = await tools.get('context7_docs').execute('1', { libraryId: '/resend/resend-node', query: 'email API test addresses' });
  assert.equal(calls[0].request.params.name, 'query-docs');
  assert.equal(calls[0].options.headers.Authorization, undefined);
  assert.ok(response.content[0].text.length < 14_200);
  assert.match(response.content[0].text, /result shortened/);
});
