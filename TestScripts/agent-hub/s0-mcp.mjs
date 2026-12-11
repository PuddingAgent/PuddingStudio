// Disposable stdio server for test-driver-capabilities.mjs. Only returns a random stamp.
import { appendFileSync, readFileSync } from 'node:fs';
import { createInterface } from 'node:readline';

const [stampFile, auditFile] = process.argv.slice(2);
for await (const line of createInterface({ input: process.stdin })) {
  const request = JSON.parse(line);
  if (request.id === undefined) continue;
  const { id, method, params } = request;
  let result;
  if (method === 'initialize') {
    result = { protocolVersion: params.protocolVersion, capabilities: { tools: {} },
      serverInfo: { name: 'studio-s0', version: '1' } };
  } else if (method === 'tools/list') {
    result = { tools: [{ name: 'probe_stamp', description: 'Return the harmless Studio test stamp.',
      inputSchema: { type: 'object', properties: {}, additionalProperties: false },
      annotations: { readOnlyHint: true, destructiveHint: false, openWorldHint: false } }] };
  } else if (method === 'tools/call' && params.name === 'probe_stamp') {
    result = { content: [{ type: 'text', text: readFileSync(stampFile, 'utf8') }] };
  } else if (method === 'ping') {
    result = {};
  } else {
    console.log(JSON.stringify({ jsonrpc: '2.0', id, error: { code: -32601, message: 'Unknown method' } }));
    continue;
  }
  appendFileSync(auditFile, method + '\n');
  console.log(JSON.stringify({ jsonrpc: '2.0', id, result }));
}
