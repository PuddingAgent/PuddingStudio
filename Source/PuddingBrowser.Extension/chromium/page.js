// executeScript serializes this function into the top frame's isolated world.
// Keep references here, never in page attributes or in the model's input.
export function runInTab(scope, command) {
  const fail = error => ({ error });
  if (location.origin !== scope.origin || window !== top || Date.now() >= scope.until)
    return fail('共享已失效，请重新选择标签页。');

  const { action, ref, expectedPageVersion, text, deltaY } = command;
  // A rejected precondition is an observation, not a failed program. No DOM event was sent.
  const stale = () => ({ value: { dispatched: false, reason: 'stale_snapshot', next: 'snapshot',
    message: '页面或引用已变化，本次操作未发送。请重新获取快照并核对目标。' } });
  const inside = rect => rect.width > 0 && rect.height > 0 && rect.top < innerHeight
    && rect.left < innerWidth && rect.bottom > 0 && rect.right > 0;
  const visible = el => el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })
    && !el.closest('[hidden], [inert], [aria-hidden="true"]');
  const selector = 'a[href], button, input, textarea, [role="button"], [role="link"]';
  function describe(el) {
    const rect = el.getBoundingClientRect();
    if (!inside(rect) || !(el instanceof HTMLElement) || !el.isConnected || !el.matches(selector)
        || el.matches(':disabled, [aria-disabled="true"]') || !visible(el)) return;
    const x = (Math.max(0, rect.left) + Math.min(innerWidth, rect.right)) / 2;
    const y = (Math.max(0, rect.top) + Math.min(innerHeight, rect.bottom)) / 2;
    if (!el.contains(document.elementFromPoint(x, y))) return;
    const field = el instanceof HTMLTextAreaElement || el instanceof HTMLInputElement;
    if (field && (el.readOnly || !['text', 'textarea', 'search', 'url', 'email', 'tel'].includes(el.type)
        || /password|one-time-code|cc-/i.test(el.autocomplete))) return;
    const link = el.closest('a[href]');
    if (link && (link.origin !== location.origin || link.hasAttribute('download')
        || (link.target && link.target !== '_self'))) return;
    if (el instanceof HTMLLabelElement && el.control) return;
    const label = el.getAttribute('aria-label') || (field
      ? el.labels?.[0]?.innerText || el.placeholder : el.innerText) || el.title || '';
    return { kind: field ? 'field' : link ? 'link' : 'button',
      label: label.trim().slice(0, 120), href: link?.href };
  }

  // Budget the JSON *string* passed through inspect(), including System.Text.Json escaping
  // of quotes and non-ASCII. Keep room for the surrounding array and tool result.
  function cost(value) {
    const json = JSON.stringify(value);
    return json.length + 5 * (json.match(/[^\x20-\x7e]|["\\'&+<>`]/g)?.length || 0);
  }
  const quotes = cost('');
  const textCost = str => cost(str) - quotes;

  function snapshot(scrolled = false) {
    const mode = command.mode ?? 'overview';
    const offset = scrolled ? 0 : command.offset ?? 0;
    const pageVersion = Array.from(crypto.getRandomValues(new Uint8Array(12)),
      n => n.toString(16).padStart(2, '0')).join('');
    const refs = new Map();
    const elements = [];
    const value = { pageVersion, canWrite: scope.write, origin: location.origin, title: document.title.slice(0, 160),
      text: '', elements, truncated: false };
    if (scrolled) value.dispatched = true;
    let remaining = 6144 - 184 - cost(value); // reserve array framing and both continuation offsets
    if (mode !== 'text') {
      const reserve = mode === 'controls' ? 0 : Math.floor(remaining / 3);
      let skipped = 0;
      for (const el of document.querySelectorAll(selector)) {
        const info = describe(el);
        if (!info) continue;
        if (skipped < offset) { skipped++; continue; }
        const ref = 'e' + (refs.size + 1);
        const item = { ref, kind: info.kind, label: info.label };
        const size = cost(item) + 1;
        if (remaining - size < reserve) {
          value.truncated = true;
          value.nextControlOffset = skipped + elements.length;
          break;
        }
        remaining -= size;
        refs.set(ref, { el, info });
        elements.push(item);
      }
    }
    if (mode !== 'controls') {
      // Never serialize HTML, field values or URL parameters. Test geometry first on long lists.
      const walker = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_TEXT);
      const range = document.createRange();
      let skip = offset;
      let count = 0;
      let node;
      while ((node = walker.nextNode())) {
        if (++count > 20000) { value.truncated = true; break; }
        const parent = node.parentElement;
        if (!parent) continue;
        const data = node.data.trim();
        if (!data) continue;
        range.selectNodeContents(node);
        if (!inside(range.getBoundingClientRect())
            || parent.closest('script,style,noscript,textarea,select,[contenteditable]') || !visible(parent)) continue;
        const line = data + '\n';
        if (skip >= line.length) { skip -= line.length; continue; }
        // Clip just the final line. Keep continuation offsets on Unicode character boundaries.
        const part = line.slice(skip, skip + remaining + 1);
        skip = 0;
        const size = textCost(part);
        if (size <= remaining) {
          remaining -= size;
          value.text += part;
          continue;
        }
        let lo = 0;
        let hi = part.length;
        while (hi - lo > 1) {
          const mid = (lo + hi) >>> 1;
          if (textCost(part.slice(0, mid)) <= remaining) lo = mid;
          else hi = mid;
        }
        if (lo && /[\uD800-\uDBFF]/.test(part[lo - 1])) lo--;
        value.text += part.slice(0, lo);
        value.truncated = true;
        value.nextTextOffset = offset + value.text.length;
        break;
      }
    }
    if (!globalThis.puddingTab) {
      globalThis.puddingTab = {};
      const invalidate = () => { globalThis.puddingTab.current = null; };
      addEventListener('pagehide', invalidate);
      globalThis.navigation?.addEventListener('currententrychange', invalidate);
    }
    globalThis.puddingTab.current = { pageVersion, refs, href: location.href, share: scope.share };
    return { value };
  }

  if (action === 'snapshot') return snapshot();
  if (!scope.write) return fail('仅允许阅读，请重新共享并允许操作。');
  const view = globalThis.puddingTab?.current;
  if (!view || view.share !== scope.share || view.href !== location.href || view.pageVersion !== expectedPageVersion)
    return stale();
  globalThis.puddingTab.current = null;
  if (action === 'scroll' && Number.isInteger(deltaY) && deltaY !== 0 && Math.abs(deltaY) <= 2000) {
    window.scrollBy({ top: deltaY, behavior: 'instant' });
    return snapshot(true);
  } else {
    const saved = view.refs.get(ref);
    if (!saved) return stale();
    const { el, info } = saved;
    const current = describe(el);
    if (!current || current.kind !== info.kind || current.label !== info.label || current.href !== info.href)
      return stale();
    if (action === 'click') {
      el.click();
    } else if (action === 'fill' && info.kind === 'field' && typeof text === 'string' && text.length <= 4000) {
      const proto = el instanceof HTMLInputElement ? HTMLInputElement.prototype : HTMLTextAreaElement.prototype;
      Object.getOwnPropertyDescriptor(proto, 'value').set.call(el, text);
      el.dispatchEvent(new Event('input', { bubbles: true }));
      el.dispatchEvent(new Event('change', { bubbles: true }));
    } else return fail('此元素不支持该操作，请重新获取快照。');
  }
  // Do not re-query a locator or claim the site's business operation succeeded.
  return { value: { dispatched: true, next: 'snapshot' } };
}
