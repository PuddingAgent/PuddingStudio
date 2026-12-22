import React, {
  type ComponentType,
  type KeyboardEvent,
  type ReactNode,
} from 'react';
import {
  type ChatRuntime,
  type ChatSession,
  type ChatSurfaceBinding,
  type ChatSurfaceVariant,
  useChatSessionRuntime,
} from './useChatSessionRuntime';
import styles from './EmbeddedChatSurface.less';

export interface SurfaceSlotProps<T> {
  session: ChatSession<T>;
  binding: ChatSurfaceBinding;
}

export interface EmbeddedChatSurfaceProps<T extends { turnId: string }> {
  binding: ChatSurfaceBinding;
  runtime: ChatRuntime<T>;
  variant: ChatSurfaceVariant;
  label: string;
  /** Owns the sole viewport and DeliverableProvider. See components/SurfaceMessageList. */
  MessageList: ComponentType<SurfaceSlotProps<T>>;
  IntentConsole?: ComponentType<SurfaceSlotProps<T>>;
  header?: ReactNode;
  banner?: ReactNode;
  empty?: ReactNode;
  composerExtra?: (props: SurfaceSlotProps<T>) => ReactNode;
  isSendShortcut?: (event: KeyboardEvent<HTMLElement>) => boolean;
}

function Composer<T>({ session }: SurfaceSlotProps<T>) {
  const { draft, actions, sending } = session;
  if (!actions) return null;
  // Removing a different attachment must preserve the focused image button.
  const occurrences = new Map<string, number>();
  function imageKey(file: File) {
    const id = JSON.stringify([file.name, file.size, file.lastModified, file.type]);
    const occurrence = occurrences.get(id) ?? 0;
    occurrences.set(id, occurrence + 1);
    return id + occurrence;
  }
  return (
    <form
      className={styles.composer}
      onSubmit={(event) => {
        event.preventDefault();
        event.stopPropagation();
        void actions.sendMessage();
      }}
    >
      <textarea
        rows={2}
        aria-label="消息"
        placeholder="输入消息"
        value={draft.text}
        onChange={(event) => actions.changeDraft({ text: event.target.value })}
      />
      {draft.skills.map((skill) => (
        <button
          key={skill}
          type="button"
          aria-label={'移除技能 ' + skill}
          onClick={() =>
            actions.changeDraft({
              skills: draft.skills.filter((value) => value !== skill),
            })
          }
        >
          {skill} ×
        </button>
      ))}
      {draft.images.map((file, i) => (
        <button
          key={imageKey(file)}
          type="button"
          aria-label={'移除图片 ' + file.name}
          onClick={() =>
            actions.changeDraft({
              images: draft.images.filter((_, index) => i !== index),
            })
          }
        >
          {file.name} ×
        </button>
      ))}
      <div className={styles.tools}>
        <label>
          添加图片
          <input
            type="file"
            accept="image/*"
            multiple
            onChange={(event) => {
              const images = Array.from(event.target.files ?? []).filter(
                (file) => file.type.startsWith('image/'),
              );
              actions.changeDraft({ images: [...draft.images, ...images] });
              event.target.value = '';
            }}
          />
        </label>
        <button
          type="submit"
          data-chat-send=""
          disabled={
            sending ||
            !(draft.text.trim() || draft.skills.length || draft.images.length)
          }
        >
          {sending ? '发送中…' : '发送'}
        </button>
      </div>
    </form>
  );
}

/** A host that already owns a cursor (including a new, as-yet unsent chat)
 * supplies controlled slots. Never bind a second session for that timeline. */
export interface ControlledChatSurfaceProps {
  variant: 'full';
  label: string;
  connectionState?: string;
  writable: boolean;
  timeline: ReactNode;
  composer: ReactNode;
  composerExtra?: ReactNode;
  readOnlyNotice?: ReactNode;
  header?: ReactNode;
}

export function EmbeddedChatSurface<T extends { turnId: string }>(
  props: EmbeddedChatSurfaceProps<T> | ControlledChatSurfaceProps,
) {
  if ('runtime' in props) return <BoundSurface {...props} />;
  return (
    <SurfaceFrame {...props}>
      {props.header}
      <div className={styles.timeline}>{props.timeline}</div>
      {props.composerExtra}
      {props.writable ? props.composer : props.readOnlyNotice}
    </SurfaceFrame>
  );
}

function SurfaceFrame({
  label,
  variant,
  connectionState,
  writable,
  onKeyDown,
  children,
}: {
  label: string;
  variant: ChatSurfaceVariant;
  connectionState?: string;
  writable: boolean;
  onKeyDown?: React.KeyboardEventHandler<HTMLElement>;
  children: ReactNode;
}) {
  return (
    <section
      aria-label={label}
      className={styles.surface}
      data-chat-surface={writable ? 'writable' : 'readonly'}
      data-variant={variant}
      data-connection={connectionState}
      onKeyDown={onKeyDown}
    >
      {children}
    </section>
  );
}

function BoundSurface<T extends { turnId: string }>({
  runtime,
  binding,
  variant,
  label,
  MessageList,
  IntentConsole = Composer,
  header,
  banner,
  empty,
  composerExtra,
  isSendShortcut,
}: EmbeddedChatSurfaceProps<T>) {
  const session = useChatSessionRuntime(runtime, binding);
  const { actions, sessionId } = session;
  const slot = { session, binding };
  return (
    <SurfaceFrame
      label={label}
      variant={variant}
      writable={!!actions}
      connectionState={session.connectionState}
      onKeyDown={(event) => {
        if (
          !actions ||
          event.defaultPrevented ||
          event.nativeEvent.isComposing ||
          event.repeat ||
          !event.currentTarget.contains(event.target as Node) ||
          !isSendShortcut?.(event)
        )
          return;
        event.preventDefault();
        event.stopPropagation();
        void actions.sendMessage();
      }}
    >
      {header}
      {banner}
      {session.status === 'opening' && <div role="status">正在打开会话…</div>}
      {session.connectionState === 'reconnecting' && (
        <div role="status">正在恢复连接…</div>
      )}
      {session.error && (
        <div role="alert">
          {/* This isolated surface only accepts the localized messages from liveSession. */}
          {/^[\u4e00-\u9fff，。]+$/.test(session.error)
            ? session.error.trim()
            : '会话未能正常更新，请重试。'}
          {session.status === 'error' && (
            <button type="button" onClick={session.retry}>
              重试
            </button>
          )}
        </div>
      )}
      {sessionId && (
        <React.Fragment key={sessionId}>
          <div className={styles.timeline}>
            {empty && !session.turns.length && !session.older ? (
              empty
            ) : (
              <MessageList {...slot} />
            )}
          </div>
          {actions ? (
            <>
              {composerExtra?.(slot)}
              <IntentConsole {...slot} />
            </>
          ) : (
            <div className={styles.readOnly}>只读会话</div>
          )}
        </React.Fragment>
      )}
    </SurfaceFrame>
  );
}

export default EmbeddedChatSurface;
