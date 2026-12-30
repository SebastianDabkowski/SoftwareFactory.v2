// Protocol test double: no provider, credentials or LLM calls.
let buffer = '';
let rateMode = null, rateAttempts = 0, schemaMode = null, schemaAttempts = 0;
let outputLimitMode = null;
let usageLimitMode = null, usageAttempts = 0;
let transportMode = null, transportAttempts = 0;
process.stdin.setEncoding('utf8');
const send = value => process.stdout.write(JSON.stringify(value) + '\n');
const arg = (key, fallback) => process.argv.includes(key) ? process.argv[process.argv.indexOf(key) + 1] : fallback;
process.stdin.on('data', chunk => {
  buffer += chunk;
  for (;;) {
    const end = buffer.indexOf('\n');
    if (end < 0) break;
    const line = buffer.slice(0, end);
    buffer = buffer.slice(end + 1);
    if (!line.trim()) continue;
    const command = JSON.parse(line);
    if (command.type === 'abort') continue;
    if (command.type === 'set_auto_retry') {
      send({ type: 'response', id: command.id, success: command.enabled === false });
      continue;
    }
    if (command.type === 'get_state') {
      send({ type: 'response', id: command.id, success: true, data: {
        model: { provider: arg('--provider', 'fake-provider'), id: arg('--model', 'fake-model') },
        thinkingLevel: 'low', sessionFile: 'PRIVATE_RPC_STATE_TEST'
      } });
      continue;
    }
    if (command.type !== 'prompt') continue;
    send({ type: 'response', id: command.id, success: true, data: { disposition: 'started' } });
    if (command.message.startsWith('usage-limit-') || command.message.startsWith('The previous model response stopped at the usage limit.')) {
      const continuation = !command.message.startsWith('usage-limit-');
      if (!continuation) usageLimitMode = command.message;
      const limited = !continuation || (usageLimitMode === 'usage-limit-delayed' ? ++usageAttempts < 2 : usageLimitMode !== 'usage-limit-success');
      send({type:'message_end',message:{role:'assistant',stopReason:limited ? 'error' : 'stop',
        errorMessage:limited ? 'Codex error: The usage limit has been reached' : undefined,
        content:limited ? [] : [{type:'text',text:JSON.stringify({status:'complete',summary:'Resumed after usage limit',approved:true,messages:[]})}]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message.startsWith('transport-') || transportMode) {
      if (!transportMode) transportMode = command.message;
      else if (!command.message.startsWith('The previous model response failed due to ') ||
        !command.message.includes('Do not repeat completed actions')) throw Error('Expected same-session retry');
      transportAttempts++;
      const error = transportMode === 'transport-certificate' ? 'fetch failed: certificate has expired (CERT_HAS_EXPIRED)'
        : transportMode === 'transport-success' && transportAttempts === 3 ? null
        : transportMode === 'transport-mixed' && transportAttempts === 2 ? '429: RateLimitReached'
        : transportAttempts === 1 ? 'fetch failed: 00BDCEEAE7780000:error:0A000410:SSL routines:ssl3_read_bytes:ssl/tls alert handshake failure:../deps/openssl/openssl/ssl/record/rec_layer_s3.c:918:SSL alert number 40 (ERR_SSL_SSL/TLS_ALERT_HANDSHAKE_FAILURE)'
        : 'fetch failed: read ECONNRESET';
      send({type:'message_end',message:{role:'assistant',stopReason:transportMode === 'transport-aborted' ? 'aborted' : error ? 'error' : 'stop',
        errorMessage:error,content:error ? [] : [{type:'text',text:JSON.stringify({status:'complete',summary:'Resumed after connection failure',approved:true,messages:[]})}]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message.startsWith('overload-') || rateMode?.startsWith('overload-')) {
      if (!rateMode) rateMode = command.message;
      else if (!command.message.startsWith('The previous model response failed due to ')) throw Error('Expected same-session retry');
      rateAttempts++;
      const error = rateMode === 'overload-success' && rateAttempts > 1 ? null
        : rateAttempts === 2 ? '429: {"code":"RateLimitReached"}'
        : 'Codex error: Our servers are currently overloaded. Please try again later.';
      send({type:'message_end',message:{role:'assistant',stopReason:error ? 'error' : 'stop',
        errorMessage:error,content:error ? [] : [{type:'text',text:JSON.stringify({status:'complete',summary:'Resumed after overload',approved:true,messages:[]})}]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message === 'rate-success' || command.message === 'rate-exhausted' || command.message === 'rate-recovered' || command.message.startsWith('The previous model response failed due to rate limiting')) {
      if (command.message === 'rate-success' || command.message === 'rate-exhausted' || command.message === 'rate-recovered') rateMode = command.message;
      rateAttempts++;
      if (rateMode === 'rate-recovered' && rateAttempts > 1 && rateAttempts <= 4)
        send({type:'message_end',message:{role:'assistant',stopReason:'toolUse',content:[{type:'text',text:'Work continued'}]}});
      const limited = rateMode === 'rate-exhausted' || (rateMode === 'rate-recovered' ? rateAttempts <= 4 : rateAttempts <= 3);
      send({type:'message_end',message:{role:'assistant',stopReason:limited ? 'error' : 'stop',
        errorMessage:limited ? '429: {"code":"RateLimitReached"}' : undefined,
        content:limited ? [] : [{type:'text',text:JSON.stringify({status:'complete',summary:'Continued after rate limit',approved:true,messages:[]})}]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message === 'invalid-schema' || command.message === 'schema-exhausted' || command.message.startsWith('Your previous response did not match the required agent result schema.')) {
      if (command.message === 'invalid-schema' || command.message === 'schema-exhausted') schemaMode = command.message;
      schemaAttempts++;
      const response = schemaMode === 'invalid-schema' && schemaAttempts > 1
        ? {status:'complete', summary:'Completed the original work', approved:true, messages:[]}
        : {status:'done', messages:['All 22 browser checks pass. Let me inspect the screenshots.']};
      send({type:'message_end',message:{role:'assistant',stopReason:'stop',content:[{type:'text',text:JSON.stringify(response)}]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message.startsWith('length-') || command.message.startsWith('The previous response hit the output token limit.')) {
      const continuation = !command.message.startsWith('length-');
      if (!continuation) outputLimitMode = command.message;
      if (!outputLimitMode) {
        send({type:'message_end',message:{role:'assistant',stopReason:'error',errorMessage:'Expected the original Pi session',content:[]}});
        send({type:'agent_settled',aborted:false});
        continue;
      }
      const limited = !continuation || outputLimitMode === 'length-exhausted';
      const summary = limited ? 'Incomplete report' : 'Checks remain incomplete';
      const content = limited && outputLimitMode === 'length-empty'
        ? [] : [{type:'text',text:JSON.stringify({status:limited ? 'complete' : 'blocked',summary,approved:limited,messages:[]})}];
      send({type:'message_end',message:{role:'assistant',stopReason:limited ? 'length' : 'stop',
        rawStopReason:limited ? 'incomplete.max_output_tokens' : 'completed',content}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message === 'malformed-json' || command.message === 'malformed-again' || command.message.startsWith('JSON_REPAIR_ONLY:')) {
      const repairing = command.message.startsWith('JSON_REPAIR_ONLY:');
      const tools = process.argv[process.argv.indexOf('--tools') + 1];
      const ok = !repairing || tools === 'read,grep,find,ls';
      send({type:'message_end',message:{role:'assistant',stopReason:ok ? 'stop' : 'error',errorMessage:ok ? undefined : 'Repair must be read only',content:[{type:'text',text:repairing && !command.message.includes('REPAIR_FAIL_MARKER')
        ? JSON.stringify({status:'blocked',summary:'Needs "kartoteka" work',approved:false,messages:[]})
        : '{"status":"blocked","summary":"Needs "kartoteka" work' + (command.message === 'malformed-again' || command.message.includes('REPAIR_FAIL_MARKER') ? ' REPAIR_FAIL_MARKER' : '') + '","approved":false,"messages":[]}' }]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    if (command.message === 'assert-context7-tools') {
      const tools = process.argv[process.argv.indexOf('--tools') + 1];
      const extension = process.argv[process.argv.indexOf('--extension') + 1];
      if (tools !== 'read,grep,find,ls,context7_resolve,context7_docs' || !extension?.endsWith('context7.mjs') || !process.argv.includes('--no-mcp')) {
        send({type:'message_end',message:{role:'assistant',stopReason:'error',errorMessage:'Unexpected Context7 or native MCP tool configuration',content:[]}});
        send({type:'agent_settled',aborted:false});
        continue;
      }
    }
    if (command.message === 'assert-readonly-tools') {
      const tools = process.argv[process.argv.indexOf('--tools') + 1];
      if (tools !== 'read,grep,find,ls' || process.argv.includes('--extension')) {
        send({type:'message_end',message:{role:'assistant',stopReason:'error',errorMessage:'Log analyst received non-read-only tools',content:[]}});
        send({type:'agent_settled',aborted:false});
        continue;
      }
    }
    if (command.message === 'assert-image') {
      const [image] = command.images ?? [];
      const ok = command.images?.length === 1 && image.type === 'image' && image.mimeType === 'image/png'
        && Buffer.from(image.data, 'base64').subarray(0, 8).toString('hex') === '89504e470d0a1a0a';
      if (ok) send({ type: 'message_end', message: { role: 'user', content: command.images } });
      send({ type: 'message_end', message: { role: 'assistant', stopReason: ok ? 'stop' : 'error', errorMessage: ok ? undefined : 'Expected RPC image',
        content: [{ type: 'text', text: JSON.stringify({ status: 'complete', summary: 'Image received', approved: true, messages: [] }) }] } });
      send({ type: 'agent_settled', aborted: false });
      continue;
    }
    if (command.message === 'timeout') continue;
    if (command.message === 'exit') { process.exit(7); }
    const usage = command.message === 'usage' || command.message === 'assert-role-profile';
    if (command.message === 'assert-role-profile' && (arg('--model') !== 'frontend-model' || arg('--provider') !== 'frontend-provider' || arg('--thinking') !== 'medium')) {
      send({type:'message_end',message:{role:'assistant',stopReason:'error',errorMessage:'Wrong model/provider/level',content:[]}});
      send({type:'agent_settled',aborted:false});
      continue;
    }
    send({ type: 'message_end', message: { role: 'assistant', stopReason: command.message === 'error' ? 'error' : usage ? 'toolUse' : 'stop', errorMessage: command.message === 'error' ? 'provider failed' : undefined,
      ...(usage ? { provider: arg('--provider', 'fake-provider'), model: arg('--model', 'fake-model'), usage: { input: 80, output: 10, cacheRead: 20, cacheWrite: 0, reasoning: 4, totalTokens: 110, cost: { total: 0.00375, totalFromProvider: true } } } : {}), content: [
      { type: 'thinking', thinking: 'PRIVATE_REASONING_TEST' },
      { type: 'text', text: JSON.stringify({ status: 'complete', summary: 'Actual fake RPC response', approved: true, messages: [] }) }
    ] } });
    if (usage) {
      send({type:'message_end',message:{role:'toolResult', toolName:'nested-analysis', usage:{input:7,output:2,totalTokens:9}, content:[]}});
      send({type:'compaction_end',result:{summary:'PRIVATE_COMPACTION_TEST',usage:{input:10,output:1,cacheRead:0,cacheWrite:0,totalTokens:11,cost:{total:0,totalFromProvider:false}}}});
      send({type:'entry_appended',entry:{type:'usage',kind:'cache_warm',provider:'fake-provider',model:'fake-model',usage:{input:3,output:1,cacheRead:15,cacheWrite:0,cost:{total:0.001}}}});
    }
    // agent_end is NOT final: simulate automatic retry, then the final response.
    send({ type: 'agent_end', messages: [], willRetry: true });
    setTimeout(() => {
      if (command.message !== 'error') send({ type: 'message_end', message: { role: 'assistant', stopReason: 'stop', content: [{ type: 'text', text: JSON.stringify({ status: 'complete', summary: 'Settled after retry', approved: true, messages: [] }) }] } });
      send({ type: 'agent_settled', aborted: command.message === 'aborted' });
    }, 25);
  }
});
process.stdin.on('end', () => process.exit(0));
