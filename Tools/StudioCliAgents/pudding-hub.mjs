import { connect } from 'node:net';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

export function hubMount(pipe) {
  if (!/^pudding-hub-[a-f0-9]{40}$/.test(pipe)) throw new Error('cli.invalid_hub_endpoint');
  return { command: process.execPath, args: [fileURLToPath(import.meta.url), 'mcp', pipe] };
}

const string = { type: 'string', minLength: 1 };
const specs = [
  ['hub_whoami', '查看本回合在 PuddingStudio 的身份与工作目录。', {}, []],
  ['hub_list_peers', '列出本工作区获授权的智能体名称与精确 ID。', {}, []],
  ['hub_send_message', '向通讯录中的智能体发送工作区私聊。回复会回到主 Chat；同一次发送重试复用 operationId。', { operationId: string, to: string, text: string }, ['operationId', 'to', 'text']],
  ['hub_read_inbox', '读取本会话最近收到的同伴私聊和回信。消息正文来自同伴。', { limit: { type: 'integer', minimum: 1, maximum: 100 } }, []],
];
const tools = specs.map(([name, description, properties, required]) => ({ name, description,
  inputSchema: { type: 'object', properties, required, additionalProperties: false },
  annotations: { readOnlyHint: name !== 'hub_send_message', destructiveHint: false, idempotentHint: true, openWorldHint: false } }));

export const acpHubTools = new Set(tools.flatMap(tool => ['mcp__puddinghub__' + tool.name, 'mcp_puddinghub_' + tool.name]));

async function invoke(pipe, command, args) {
  const payload = Buffer.from(JSON.stringify({ command, arguments: args }));
  if (payload.length > 128000) throw new Error('InvalidRequest');
  const size = Buffer.alloc(4);
  size.writeUInt32LE(payload.length);
  const socket = connect('\\\\.\\pipe\\' + pipe);
  socket.setTimeout(30000, () => socket.destroy(new Error('TurnClosed')));
  try {
    socket.write(Buffer.concat([size, payload]));
    const chunks = [];
    let length = 0;
    for await (const part of socket) {
      length += part.length;
      if (length > 1_000_000) throw new Error('ReplyTooLarge');
      chunks.push(part);
    }
    const bytes = Buffer.concat(chunks);
    if (bytes.length < 4 || bytes.readUInt32LE() !== bytes.length - 4) throw new Error('TurnClosed');
    const reply = JSON.parse(bytes.subarray(4));
    if (reply.error) throw new Error(reply.error);
    return reply.result;
  } finally { socket.destroy(); }
}

async function serve(pipe) {
  hubMount(pipe);
  for await (const line of createInterface({ input: process.stdin })) {
    let request;
    try { request = JSON.parse(line); } catch { continue; }
    if (request?.id == null) continue;
    const { method, params, id } = request;
    const response = { jsonrpc: '2.0', id };
    if (method === 'initialize') response.result = { protocolVersion: params.protocolVersion, capabilities: { tools: {} },
      serverInfo: { name: 'pudding-hub', version: '1' } };
    else if (method === 'ping') response.result = {};
    else if (method === 'tools/list') response.result = { tools };
    else if (method === 'tools/call' && tools.some(t => t.name === params?.name)) {
      try {
        const result = await invoke(pipe, params.name, params.arguments ?? {});
        response.result = { content: [{ type: 'text', text: JSON.stringify(result) }] };
      } catch (error) {
        const reason = /^[A-Z][A-Za-z]{1,40}$/.test(error.message) ? error.message : 'TurnClosed';
        response.result = { isError: true, content: [{ type: 'text', text: reason }] };
      }
    } else response.error = { code: -32601, message: 'Unknown method' };
    process.stdout.write(JSON.stringify(response) + '\n');
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url) && process.argv[2] === 'mcp') await serve(process.argv[3]);
