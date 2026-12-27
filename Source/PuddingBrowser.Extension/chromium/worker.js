import { runInTab } from './page.js';

let current;
const popup = chrome.runtime.getURL('popup.html');
const state = () => current
  ? { origin: current.scope.origin, write: current.scope.write, until: current.scope.until, ready: current.ready }
  : {};

function stop(link, error = '共享已停止。') {
  if (!link || link !== current) return;
  current = undefined;
  clearTimeout(link.timer);
  clearInterval(link.keepAlive);
  link.socket.close();
  chrome.action.setBadgeText({ text: '' });
  link.resolve({ error });
}

async function checkTab(link) {
  const tab = await chrome.tabs.get(link.tabId).catch(() => null);
  if (link !== current) return;
  if (!tab?.url || new URL(tab.url).origin !== link.scope.origin || Date.now() >= link.scope.until) {
    stop(link, '标签页已关闭、离开原网站或授权已过期，请重新共享。');
    return;
  }
  return tab;
}

async function dispatch(link, { id, command }) {
  const tab = await checkTab(link);
  if (!tab) return;
  if (!tab.active) return { error: '共享的标签页已切到后台。请用户切回该页后重新获取快照。' };
  if (typeof id !== 'string' || !['snapshot', 'click', 'fill', 'scroll'].includes(command?.action)
      || (!link.scope.write && command.action !== 'snapshot')) return { error: '此操作未获允许，请检查共享范围。' };
  try {
    const [{ result }] = await chrome.scripting.executeScript({
      target: { tabId: link.tabId }, world: 'ISOLATED', func: runInTab, args: [link.scope, command]
    });
    if (result) return result;
  } catch {
    // Navigation can destroy an execution context after a click has already taken effect.
  }
  return { error: '页面正在跳转或不允许操作。请先检查页面，切勿自动重复操作。' };
}

async function start(message) {
  const parts = /^(\d{1,5})\.([a-f0-9]{24})\.([a-f0-9]{24})$/.exec(message.code);
  if (!parts || +parts[1] < 1 || +parts[1] > 65535)
    return { error: '连接码不完整。请从刚才的对话复制整段连接码再试。' };

  // The worker has no window of its own. Recheck the exact tab shown in the popup,
  // even when the browser's last focused window changes during approval.
  const tab = await chrome.tabs.get(message.tabId);
  if (current) return { error: '已有共享，请先停止。' };
  if (!tab?.active || !tab.url || !/^https?:\/\//.test(tab.url)
      || new URL(tab.url).origin !== message.origin || tab.incognito)
    return { error: '页面已切换或不支持共享。请在普通网页中重新打开扩展。' };

  // Test the actual grant before consuming a one-time invitation (e.g. the Web Store forbids injection).
  const [frame] = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: () => location.origin });
  if (frame.result !== message.origin) return { error: '网站已变化。请重新选择要共享的标签页。' };
  if (current) return { error: '已有共享，请先停止。' };
  const [, port, ticket, proof] = parts;
  const socket = new WebSocket('ws://127.0.0.1:' + port + '/internal/browser-extension/v1');
  return new Promise(resolve => {
    const link = current = { socket, resolve, tabId: tab.id, ready: false,
      scope: { share: crypto.randomUUID(), origin: message.origin, write: message.write === true,
        until: Date.now() + 600000 } };
    const failed = () => stop(link, '连接失败。请确认桌面端已打开，并在对话中获取新连接码。');
    link.timer = setTimeout(failed, 6000);
    socket.onopen = () => socket.send(JSON.stringify({ ticket, write: link.scope.write }));
    socket.onclose = failed;
    socket.onerror = failed;
    socket.onmessage = async event => {
      if (current !== link) return;
      try {
        const payload = JSON.parse(event.data);
        if (!link.ready) {
          if (payload.proof !== proof) return failed();
          clearTimeout(link.timer);
          link.ready = true;
          link.timer = setTimeout(() => stop(link), link.scope.until - Date.now());
          link.keepAlive = setInterval(() => {
            if (socket.readyState === WebSocket.OPEN) socket.send('{"ping":true}');
          }, 20000);
          chrome.action.setBadgeBackgroundColor({ color: link.scope.write ? '#a43621' : '#006454' });
          chrome.action.setBadgeText({ text: link.scope.write ? '操作' : '只读' });
          resolve(state());
          return;
        }
        const reply = await dispatch(link, payload);
        if (reply && current === link) socket.send(JSON.stringify({ id: payload.id, ...reply }));
      } catch { failed(); }
    };
  });
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.id !== chrome.runtime.id || sender.url !== popup) return;
  if (message.type === 'start') {
    start(message).then(respond, () => respond({ error: '此页不允许共享。请切到普通网页后重新打开扩展。' }));
    return true;
  }
  if (message.type === 'stop') stop(current);
  respond(state());
});
chrome.tabs.onRemoved.addListener(id => { if (current?.tabId === id) stop(current); });
chrome.tabs.onReplaced.addListener((_, id) => { if (current?.tabId === id) stop(current); });
chrome.tabs.onUpdated.addListener((id, change) => {
  if (current?.tabId === id && (change.url || change.status === 'complete')) void checkTab(current);
});
