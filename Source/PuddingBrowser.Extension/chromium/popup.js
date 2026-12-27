const $ = id => document.getElementById(id);
const submit = document.querySelector('button[type=submit]');
let target;

$('write').onchange = () => {
  $('warning').hidden = !$('write').checked;
  submit.textContent = $('write').checked ? '共享并允许操作' : '只读共享';
};

function showError(message) {
  $('status').textContent = message;
  $('status').className = 'error';
  $('retry').hidden = !$('pair').hidden;
}

async function refresh() {
  const state = await chrome.runtime.sendMessage({ type: 'status' });
  $('pair').hidden = $('retry').hidden = $('stop').hidden = true;
  $('help').hidden = !!state.origin;
  $('status').className = '';
  $('status').textContent = '';
  $('site').textContent = state.origin || '';
  if (state.origin) {
    $('title').textContent = !state.ready ? '正在连接…' : state.write ? '共享中 · 允许操作' : '共享中 · 仅供阅读';
    const until = new Date(state.until).toLocaleTimeString('zh-CN', { hour12: false });
    $('status').textContent = '共享将在 ' + until + ' 结束。切换标签页会暂停操作，停止后需重新连接。';
    $('stop').hidden = false;
    return;
  }
  $('title').textContent = '共享当前标签页';
  [target] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!target?.url || !/^https?:\/\//.test(target.url) || target.incognito)
    return showError('此页无法共享。请切换到普通网页，再从工具栏打开扩展。');
  $('site').textContent = new URL(target.url).origin;
  $('pair').hidden = false;
}

$('pair').onsubmit = async event => {
  event.preventDefault();
  submit.disabled = true;
  $('status').textContent = '正在连接…';
  try {
    const result = await chrome.runtime.sendMessage({ type: 'start', tabId: target.id,
      origin: new URL(target.url).origin, code: $('code').value.trim(), write: $('write').checked });
    $('code').value = '';
    if (result.error) return showError(result.error);
    await refresh();
  } catch { showError('未能连接，请重新打开扩展后重试。'); }
  finally { submit.disabled = false; }
};

$('stop').onclick = async () => {
  await chrome.runtime.sendMessage({ type: 'stop' });
  $('write').checked = false;
  $('write').onchange();
  await refresh();
};
$('retry').onclick = refresh;
refresh().catch(() => showError('未能读取标签页，请重新检查。'));
