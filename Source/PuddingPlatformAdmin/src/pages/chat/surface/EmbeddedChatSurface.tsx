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
          key={file.name + i}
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

export function EmbeddedChatSurface<T extends { turnId: string }>({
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
    <section
      aria-label={label}
      className={styles.surface}
      data-variant={variant}
      data-connection={session.connectionState}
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
          {session.error}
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
    </section>
  );
}

export default EmbeddedChatSurface;
