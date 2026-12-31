import {
  BookOutlined,
  BulbOutlined,
  CloudDownloadOutlined,
  DownOutlined,
  FolderOpenOutlined,
  RightOutlined,
  SettingOutlined,
  SlidersOutlined,
  TranslationOutlined,
} from '@ant-design/icons';
import { getAllLocales, history, setLocale, useIntl } from '@umijs/max';
import { Button, Popover } from 'antd';
import React, { useCallback, useId, useRef, useState } from 'react';
import {
  accountItems,
  useAccountActions,
} from '@/components/RightContent/AvatarDropdown';
import {
  THEME_SCOPE_HINT,
  type ThemeMode,
  useThemeMode,
} from '@/components/ThemeMode';
import {
  buildPortalPath,
  buildWorkspacePath,
  buildWorkspaceSettingsPath,
} from '@/utils/workspaceNavigation';

const ProjectContextDrawer = React.lazy(() => import('./ProjectContextDrawer'));

function languageName(locale: string) {
  if (locale === 'zh-CN') return '简体中文';
  if (locale === 'zh-TW') return '繁體中文';
  return (
    new Intl.DisplayNames([locale], { type: 'language' }).of(
      locale.split('-')[0],
    ) || locale
  );
}

function Preferences() {
  const { themeMode, setThemeMode } = useThemeMode();
  const { locale } = useIntl();
  return (
    <section aria-label="外观与语言">
      <h3>外观与语言</h3>
      <label title={THEME_SCOPE_HINT}>
        <BulbOutlined aria-hidden />
        工作台主题
        <select
          aria-label="Web 工作台主题"
          value={themeMode}
          onChange={(event) => setThemeMode(event.target.value as ThemeMode)}
        >
          <option value="system">跟随系统</option>
          <option value="light">浅色</option>
          <option value="dark">深色</option>
        </select>
        <DownOutlined aria-hidden />
      </label>
      <label>
        <TranslationOutlined aria-hidden />
        语言
        <select
          aria-label="语言"
          value={locale}
          onChange={(event) => setLocale(event.target.value, false)}
        >
          {getAllLocales().map((lang) => (
            <option key={lang} lang={lang} value={lang}>
              {languageName(lang)}
            </option>
          ))}
        </select>
        <DownOutlined aria-hidden />
      </label>
    </section>
  );
}

export function WorkspaceSettingsPopover({
  workspaceId,
}: {
  workspaceId: string;
}) {
  const { currentUser, onAction } = useAccountActions();
  const [open, setOpen] = useState(false);
  const [contextWorkspace, showContext] = useState<string>();
  const trigger = useRef<HTMLButtonElement>(null);
  const panelId = useId();
  // 退出动画结束前重新打开时，弹层可能沿用原节点，每次打开都要重新聚焦。
  const focusFirst = useCallback(
    (button: HTMLButtonElement | null) => {
      if (open && button) {
        const panel = button.closest('.ps-settings');
        if (panel) panel.scrollTop = 0;
        button.focus({ preventScroll: true });
      }
    },
    [open],
  );

  function close() {
    setOpen(false);
    trigger.current?.focus({ preventScroll: true });
  }

  function handleKeyDown(event: React.KeyboardEvent) {
    if (event.key === 'Tab') {
      // 弹层挂在 body 下，越过首尾时回到触发按钮，避免跳到页面末尾。
      const controls = event.currentTarget.querySelectorAll('button, select');
      if (event.target !== controls[event.shiftKey ? 0 : controls.length - 1])
        return;
    } else if (event.key !== 'Escape') return;
    event.preventDefault();
    event.stopPropagation();
    close();
  }

  return (
    <>
    {contextWorkspace && contextWorkspace === workspaceId && (
      <React.Suspense fallback={null}>
        <ProjectContextDrawer key={workspaceId} workspaceId={workspaceId} onClose={() => showContext(undefined)} />
      </React.Suspense>
    )}
    <Popover
      open={open}
      trigger="click"
      placement="top"
      classNames={{ root: 'ps-settings-popover' }}
      getPopupContainer={() => document.body}
      fresh
      destroyOnHidden
      onOpenChange={(next) => (next ? setOpen(true) : close())}
      content={
        <div
          className="ps-settings"
          id={panelId}
          role="dialog"
          inert={!open}
          aria-label="工作区设置"
          onKeyDown={handleKeyDown}
        >
          <section aria-label="管理">
            <button
              type="button"
              ref={focusFirst}
              onClick={() => {
                close();
                history.push(
                  workspaceId
                    ? buildWorkspaceSettingsPath(workspaceId)
                    : buildWorkspacePath(),
                );
              }}
            >
              <FolderOpenOutlined aria-hidden />
              {workspaceId ? '当前工作区设置' : '查看工作区列表'}
              <RightOutlined aria-hidden />
            </button>
            {workspaceId && (
              <button type="button" onClick={() => {
                close();
                showContext(workspaceId);
              }}>
                <BookOutlined aria-hidden />
                项目上下文
                <RightOutlined aria-hidden />
              </button>
            )}
            {workspaceId && (
              <button type="button" onClick={() => {
                close();
                history.push(buildPortalPath(workspaceId, 'artifacts'));
              }}>
                <CloudDownloadOutlined aria-hidden />
                制成品与发布
                <RightOutlined aria-hidden />
              </button>
            )}
            {currentUser?.access === 'admin' && (
              <button
                type="button"
                onClick={() => {
                  close();
                  history.push('/');
                }}
              >
                <SettingOutlined aria-hidden />
                系统管理
                <RightOutlined aria-hidden />
              </button>
            )}
          </section>
          <Preferences />
          {currentUser?.name && (
            <section aria-label="账号">
              <h3>
                账号 <span title={currentUser.name}>{currentUser.name}</span>
              </h3>
              {accountItems.map(({ key, icon, label }) => (
                <button
                  key={key}
                  type="button"
                  onClick={() => {
                    close();
                    onAction(key);
                  }}
                >
                  <span aria-hidden>{icon}</span>
                  {label}
                  {key !== 'logout' && <RightOutlined aria-hidden />}
                </button>
              ))}
            </section>
          )}
        </div>
      }
    >
      <Button
        ref={trigger}
        type="text"
        aria-label="工作区设置"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-controls={open ? panelId : undefined}
        icon={<SlidersOutlined />}
      />
    </Popover>
    </>
  );
}
