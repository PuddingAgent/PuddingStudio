import { useEffect } from 'react';

/**
 * 全局键盘快捷键
 * - Ctrl+Enter: 只发送当前聚焦对话中的草稿
 * - Esc: 关闭当前打开的 Drawer/Modal（antd Modal 默认已处理 Esc；此处补全 Drawer 场景）
 *
 * 冲突检测：
 * - 当焦点在 input/textarea/select 等表单控件内时，Esc 不触发（允许用户正常取消输入）
 */

const INPUT_ELEMENTS = new Set(['INPUT', 'TEXTAREA', 'SELECT']);

function isEditableFocused(): boolean {
  const el = document.activeElement;
  if (!el) return false;
  if (INPUT_ELEMENTS.has(el.tagName)) return true;
  if ((el as HTMLElement).isContentEditable) return true;
  return false;
}

// Click the owning composer's button to preserve IME, attachments and busy guards.
export function sendFocusedChatDraft() {
  const surface = document.activeElement?.closest('[data-chat-surface]');
  if (
    !surface?.matches('[data-chat-surface="writable"]') ||
    surface.closest('[hidden], [inert], [aria-hidden="true"]')
  )
    return false;
  const send = Array.from(
    surface.querySelectorAll<HTMLButtonElement>('button[data-chat-send]'),
  ).find((button) => button.closest('[data-chat-surface]') === surface);
  if (!send || send.disabled) return false;
  send.click();
  return true;
}

function closeTopDrawer(): void {
  // 查找当前打开的 Drawer wrapper（antd 5.x: .ant-drawer-open）
  const openDrawers = document.querySelectorAll('.ant-drawer-open');
  if (openDrawers.length > 0) {
    // 点击最后一个（最顶层）Drawer 的关闭按钮
    const topDrawer = openDrawers[openDrawers.length - 1];
    const closeBtn = topDrawer.querySelector(
      '.ant-drawer-close',
    ) as HTMLElement | null;
    if (closeBtn) {
      closeBtn.click();
      return;
    }
    // fallback: 点击 mask
    const mask = topDrawer.querySelector(
      '.ant-drawer-mask',
    ) as HTMLElement | null;
    if (mask) mask.click();
  }
}

export function useGlobalShortcuts(): void {
  useEffect(() => {
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.ctrlKey && e.key === 'Enter') {
        if (
          !e.defaultPrevented &&
          !e.repeat &&
          !e.isComposing &&
          e.keyCode !== 229 &&
          sendFocusedChatDraft()
        )
          e.preventDefault();
        return;
      }

      // Esc: 关闭 Drawer（Modal 由 antd 内置 keyboard 处理）
      if (e.key === 'Escape') {
        // 如果焦点在输入框内，不拦截（允许用户取消输入建议等）
        if (!isEditableFocused()) {
          closeTopDrawer();
        }
        return;
      }
    };

    const send = () => {
      sendFocusedChatDraft();
    };
    window.addEventListener('keydown', handleKeyDown);
    window.addEventListener('pudding:chat:send', send);
    return () => {
      window.removeEventListener('keydown', handleKeyDown);
      window.removeEventListener('pudding:chat:send', send);
    };
  }, []);
}
