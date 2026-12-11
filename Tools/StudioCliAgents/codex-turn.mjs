import { connect } from '../CodexPlugins/plugins/chat-http/app-server.mjs';

// The transport is private to this operation. Only the final public assistant item crosses it.
export async function codexTurn({ executable, cwd, tools, requestTool, signal }, text) {
  let threadId, finalText;
  const end = Promise.withResolvers();
  end.promise.catch(() => {});
  const fail = code => end.reject(new Error(code));
  const rpc = await connect({
    executable, cwd, onClose: () => fail('cli.interrupted'),
    onEvent(method, params) {
      if (!threadId || params.threadId !== threadId) return;
      if (method === 'item/completed' && params.item?.type === 'agentMessage' &&
          params.item.phase !== 'commentary') finalText = params.item.text;
      if (method === 'turn/completed') {
        if (params.turn.status === 'completed' && finalText?.trim() && finalText.length <= 16000)
          end.resolve(finalText.trim());
        else fail(/unauthorized|not.logged.in|401|authentication required/i.test(params.turn.error?.message ?? '')
          ? 'cli.auth_required' : 'cli.turn_failed');
      }
    },
    async onRequest(method, params) {
      if (method !== 'item/tool/call' || !threadId || params.threadId !== threadId ||
          !tools.includes(params.tool) || params.namespace) throw new Error('cli.tool_denied');
      const result = await requestTool(params.callId, params.tool, params.arguments);
      return { success: result.allowed, contentItems: [{ type: 'inputText', text: result.message }] };
    },
  }).catch(() => { throw new Error('cli.unavailable'); });
  const abort = () => rpc.close();
  signal.addEventListener('abort', abort, { once: true });
  try {
    signal.throwIfAborted();
    const { thread } = await rpc.call('thread/start', {
      cwd, sandbox: 'read-only', approvalPolicy: 'never', ephemeral: true,
      config: { 'features.shell_tool': false, 'features.apps': false, 'features.plugins': false, mcp_servers: {} },
      dynamicTools: tools.map(name => ({ type: 'function', name,
        description: name === 'studio_save_note' ? 'Save a note in this task worktree after user approval.' :
          'Read the current Studio turn and task identity after user approval.',
        inputSchema: { type: 'object', additionalProperties: false,
          properties: name === 'studio_save_note' ? { text: { type: 'string', maxLength: 2048 } } : {},
          required: name === 'studio_save_note' ? ['text'] : [] } })),
    });
    threadId = thread.id;
    await rpc.call('turn/start', { threadId, input: [{ type: 'text', text }] });
    return await end.promise;
  } finally { signal.removeEventListener('abort', abort); rpc.close(); }
}
