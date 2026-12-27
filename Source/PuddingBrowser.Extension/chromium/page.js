// executeScript serializes this function into the top frame's isolated world.
// Keep references here, never in page attributes or in the model's input.
export function runInTab(scope, command) {
  const fail = error => ({ error });
  if (location.origin !== scope.origin || window !== top || Date.now() >= scope.until)
    return fail('共享已失效，请重新选择标签页。');

  const { action, ref, expectedPageVersion, text, deltaY } = command;
  const stale = () => fail('页面已变化，请重新获取快照。');
  const inside = rect => rect.width > 0 && rect.height > 0 && rect.top < innerHeight
    && rect.left < innerWidth && rect.bottom > 0 && rect.right > 0;
  const visible = el => el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })
    && !el.closest('[hidden], [inert], [aria-hidden="true"]');
  const selector = 'a[href], button, input, textarea, [role="button"], [role="link"]';
  function describe(el) {
    if (!(el instanceof HTMLElement) || !el.isConnected || !el.matches(selector)
        || el.matches(':disabled, [aria-disabled="true"]') || !visible(el)) return;
    const rect = el.getBoundingClientRect();
    if (!inside(rect)) return;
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

  if (action === 'snapshot') {
    const pageVersion = Array.from(crypto.getRandomValues(new Uint8Array(12)),
      n => n.toString(16).padStart(2, '0')).join('');
    const refs = new Map();
    const elements = [];
    for (const el of document.querySelectorAll(selector)) {
      const info = describe(el);
      if (!info) continue;
      const key = 'e' + (refs.size + 1);
      refs.set(key, { el, info });
      elements.push({ ref: key, kind: info.kind, label: info.label });
      if (refs.size === 80) break;
    }
    // Read only rendered text nodes in the viewport. Never serialize HTML, form values or URL parameters.
    const walker = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_TEXT);
    const range = document.createRange();
    let content = '';
    let node;
    let count = 0;
    while ((node = walker.nextNode()) && content.length < 6000 && ++count <= 20000) {
      const parent = node.parentElement;
      if (!parent || !node.data.trim() || parent.closest('script,style,noscript,textarea,select,[contenteditable]')
          || !visible(parent)) continue;
      range.selectNodeContents(node);
      if (inside(range.getBoundingClientRect())) content += node.data.trim().slice(0, 6000) + '\n';
    }
    if (!globalThis.puddingTab) {
      globalThis.puddingTab = {};
      const invalidate = () => { globalThis.puddingTab.current = null; };
      addEventListener('pagehide', invalidate);
      globalThis.navigation?.addEventListener('currententrychange', invalidate);
    }
    globalThis.puddingTab.current = { pageVersion, refs, href: location.href, share: scope.share };
    return { value: { pageVersion, origin: location.origin, title: document.title.slice(0, 200),
      text: content.slice(0, 6000), elements, truncated: content.length > 6000 || count > 20000 || refs.size === 80 } };
  }

  if (!scope.write) return fail('仅允许阅读，请重新共享并允许操作。');
  const view = globalThis.puddingTab?.current;
  if (!view || view.share !== scope.share || view.href !== location.href || view.pageVersion !== expectedPageVersion)
    return stale();
  globalThis.puddingTab.current = null;
  if (action === 'scroll' && Number.isInteger(deltaY) && deltaY !== 0 && Math.abs(deltaY) <= 2000) {
    window.scrollBy({ top: deltaY, behavior: 'instant' });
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
