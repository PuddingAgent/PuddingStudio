const { TestEnvironment } = require('jest-environment-jsdom');

// Only used by ChatStreamProbe. Bridge relative browser URLs to this test's
// ephemeral Kestrel socket. Keep Node fetch and its AbortSignal in the same realm.
module.exports = class ChatLoopbackEnvironment extends TestEnvironment {
  async setup() {
    await super.setup();
    let input = '';
    for await (const chunk of process.stdin) input += chunk;
    const { origin, main, task, card, otherCard, token } = JSON.parse(input);
    const base = new URL(origin);
    if (
      !['127.0.0.1', '[::1]', 'localhost'].includes(base.hostname) ||
      !base.port
    )
      throw new Error('Expected loopback test server');
    this.global.crypto.randomUUID = () => crypto.randomUUID();
    Object.assign(this.global, {
      AbortController,
      AbortSignal,
      TextDecoder,
      chatTestIds: { main, task, card, otherCard },
      fetch(path, options = {}) {
        const url = new URL(path, base);
        if (url.origin !== base.origin) throw new Error('Unexpected origin');
        return fetch(url, {
          ...options,
          redirect: 'error',
          headers: { ...options.headers, Authorization: 'Bearer ' + token },
        });
      },
    });
  }
};
