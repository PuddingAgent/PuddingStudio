// Launched by BrowserExtensionTests.ChromiumSharesOnlyTheChosenTab. No user profile or live sites.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { resolve } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';

const require = createRequire(resolve('Source/PuddingPlatformAdmin/package.json'));
const { chromium } = require('@playwright/test');
const directory = resolve('Source/PuddingBrowser.Extension/chromium');
const responses = createInterface({ input: process.stdin })[Symbol.asyncIterator]();
async function tool(action, options = {}) {
  process.stdout.write(JSON.stringify({ action, ...options }) + '\n');
  const response = await responses.next();
  assert.ok(!response.done, 'Test host disconnected');
  return JSON.parse(response.value);
}

async function until(check, label) {
  for (let n = 0; n < 80; n++) {
    const value = await check();
    if (value) return value;
    await delay(50);
  }
  throw new Error('Timed out waiting for ' + label);
}

// Chromium exposes the toolbar popup as a separate target outside Playwright's page list.
async function openPopup(context, id) {
  const browser = await context.browser().newBrowserCDPSession();
  const tabs = await browser.send('Target.getTargets', { filter: [{ type: 'tab' }] });
  assert.equal(tabs.targetInfos.length, 1);
  await browser.send('Extensions.triggerAction', { id, targetId: tabs.targetInfos[0].targetId });
  const url = 'chrome-extension://' + id + '/popup.html';
  const popup = await until(async () =>
    (await browser.send('Target.getTargets')).targetInfos.find(t => t.url === url), 'extension popup');
  const { sessionId } = await browser.send('Target.attachToTarget', { targetId: popup.targetId });
  let seq = 0;
  return expression => new Promise((resolve, reject) => {
    const id = ++seq;
    function receive(event) {
      const packet = JSON.parse(event.message);
      if (event.sessionId !== sessionId || packet.id !== id) return;
      browser.off('Target.receivedMessageFromTarget', receive);
      if (packet.error || packet.result.exceptionDetails) reject(new Error('Popup evaluation failed'));
      else resolve(packet.result.result.value);
    }
    browser.on('Target.receivedMessageFromTarget', receive);
    browser.send('Target.sendMessageToTarget', { sessionId, message: JSON.stringify({
      id, method: 'Runtime.evaluate', params: { expression, returnByValue: true }
    }) }).catch(reject);
  });
}

const ctx = await chromium.launchPersistentContext('', {
  channel: 'chromium', headless: true,
  args: ['--disable-extensions-except=' + directory, '--load-extension=' + directory,
    '--enable-unsafe-extension-debugging']
});
try {
  const page = ctx.pages()[0];
  await page.route('http://127.0.0.1:*/**', route => route.fulfill({
    contentType: 'text/html; charset=utf-8',
    body: `<title>Shared test page</title><p>Choose a color</p>
      <input aria-label="Color" value="private-value">
      <input type="password" value="password-value"><input autocomplete="one-time-code">
      <button onclick="document.querySelector('p').textContent='Saved '+document.querySelector('input').value">Save</button>
      <span hidden>hidden-value</span><textarea>private-notes</textarea>
      <div style="height:1500px"></div><p>End of page</p>`
  }));
  await page.goto('http://127.0.0.1:8871/?private-query');
  const worker = ctx.serviceWorkers()[0] || await ctx.waitForEvent('serviceworker');
  const popup = await openPopup(ctx, new URL(worker.url()).host);
  await until(() => popup('document.querySelector("#pair")?.hidden === false'), 'activeTab permission');
  async function share(write) {
    const { code } = await tool('pair');
    assert.ok(code);
    await popup('document.querySelector("#code").value=' + JSON.stringify(code) + '; void 0');
    if (write) await popup('document.querySelector("#write").click()');
    await popup('document.querySelector("#pair").requestSubmit()');
    await until(async () => {
      const error = await popup('document.querySelector("#status.error")?.textContent');
      if (error) throw new Error(error);
      return popup('!document.querySelector("#stop").hidden');
    }, 'paired popup');
    assert.deepEqual(await tool('status'), { connected: true, canWrite: write });
  }
  const disconnected = () => until(async () => !(await tool('status')).connected, 'revocation');
  function target(view, label) {
    return { expected_page_version: view.pageVersion, ref: view.elements.find(el => el.label === label).ref };
  }

  await share(false);
  const initial = await tool('snapshot');
  assert.match(initial.text, /Choose a color/);
  assert.doesNotMatch(JSON.stringify(initial), /private-|password-value|hidden-value|End of page/);
  assert.equal(initial.elements.length, 3);
  assert.ok((await tool('click', target(initial, 'Save'))).error);
  await popup('document.querySelector("#stop").click()');
  await disconnected();
  await until(() => popup('!document.querySelector("#pair").hidden'), 'share form');
  await share(true);
  assert.ok((await tool('click', target(initial, 'Save'))).error);
  const first = await tool('snapshot');
  assert.ok((await tool('fill', { ...target(first, 'Color'), text: 'green' })).dispatched);
  assert.ok((await tool('click', target(first, 'Save'))).error);
  const second = await tool('snapshot');
  await page.evaluate(() => history.pushState({}, '', '/different'));
  assert.ok((await tool('click', target(second, 'Save'))).error);
  const third = await tool('snapshot');
  assert.ok((await tool('click', target(third, 'Save'))).dispatched);
  const saved = await tool('snapshot');
  assert.match(saved.text, /Saved green/);
  assert.ok((await tool('scroll', { expected_page_version: saved.pageVersion, delta_y: 1400 })).dispatched);
  assert.match((await tool('snapshot')).text, /End of page/);
  const other = await ctx.newPage();
  await other.bringToFront();
  assert.ok((await tool('snapshot')).error);
  await other.close();
  await page.goto('http://127.0.0.1:8872/');
  await disconnected();
  assert.ok((await tool('snapshot')).error);
} finally {
  await ctx.close();
  process.stdin.destroy();
}
