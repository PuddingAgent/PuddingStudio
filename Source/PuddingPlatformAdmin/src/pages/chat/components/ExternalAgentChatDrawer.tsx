import * as React from 'react';
import { useEffect, useRef, useState } from 'react';
import { Alert, Button, Drawer, Empty, Form, Input, Select, Space, Spin, Typography } from 'antd';
import {
  externalChatContacts, externalChatHistory, sendExternalChatTurn,
  type ExternalChatContact, type ExternalChatTurn,
} from '@/services/platform/agentAdapters';

function newOperationId() {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 15) | 64;
  bytes[8] = (bytes[8] & 63) | 128;
  const hex = Array.from(bytes, byte => byte.toString(16).padStart(2, '0')).join('');
  return [hex.slice(0, 8), hex.slice(8, 12), hex.slice(12, 16), hex.slice(16, 20), hex.slice(20)].join('-');
}

function Conversation({ workspace, contact }: { workspace: string; contact: ExternalChatContact }) {
  const [items, setItems] = useState<ExternalChatTurn[]>([]);
  const [before, setBefore] = useState<number>();
  const [olderCursor, setOlderCursor] = useState<number | null>();
  const [draft, setDraft] = useState('');
  const [sending, setSending] = useState(false);
  const [loadError, setLoadError] = useState(false);
  const [sendError, setSendError] = useState(false);
  const [refresh, setRefresh] = useState(0);
  const operation = useRef<{ id: string; text: string } | undefined>(undefined);
  const inFlight = useRef(false);
  const mounted = useRef(false);
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);

  useEffect(() => {
    let active = true;
    let timer: ReturnType<typeof setTimeout>;
    async function load() {
      try {
        const page = await externalChatHistory(workspace, contact.agentId, before);
        if (!active) return;
        setLoadError(false);
        setOlderCursor(page.before);
        setItems(page.items);
      } catch { if (active) setLoadError(true); }
      finally { if (active) timer = setTimeout(load, 3000); }
    }
    void load();
    return () => { active = false; clearTimeout(timer); };
  }, [workspace, contact.agentId, before, refresh]);

  async function send() {
    const text = draft.trim();
    if (!text || inFlight.current) return;
    inFlight.current = true;
    setSending(true);
    setSendError(false);
    try {
      if (operation.current?.text !== text) operation.current = { id: newOperationId(), text };
      await sendExternalChatTurn(workspace, contact.agentId, operation.current.id, text);
      if (!mounted.current) return;
      operation.current = undefined;
      setDraft('');
      setBefore(undefined);
      setRefresh(value => value + 1);
    } catch { if (mounted.current) setSendError(true); }
    finally {
      inFlight.current = false;
      if (mounted.current) setSending(false);
    }
  }
  return <>
    {loadError && <Alert type="warning" message="读取对话失败" action={<Button onClick={() => setRefresh(i => i + 1)}>重试</Button>} />}
    {olderCursor && <Button type="link" onClick={() => setBefore(olderCursor)}>更早的消息</Button>}
    {before && <Button type="link" onClick={() => setBefore(undefined)}>最近消息</Button>}
    <div role="log" aria-label="外部智能体对话">
      {items.map(turn => <div key={turn.messageId}>
        <Typography.Text strong>你</Typography.Text>
        <Typography.Paragraph style={{ whiteSpace: 'pre-wrap' }}>{turn.text}</Typography.Paragraph>
        <Typography.Text strong>{contact.name}</Typography.Text>
        <Typography.Paragraph style={{ whiteSpace: 'pre-wrap' }}>{turn.reply ?? turn.reason ?? '等待工具回复'}</Typography.Paragraph>
      </div>)}
    </div>
    <Form layout="vertical" onFinish={send}>
      <Form.Item label="消息" htmlFor="external-chat-draft">
        <Input.TextArea id="external-chat-draft" value={draft} disabled={sending} maxLength={16000}
          onChange={e => setDraft(e.target.value)} autoSize={{ minRows: 2, maxRows: 6 }} />
      </Form.Item>
      {sendError && <Alert type="error" message="发送未确认，可重试这条消息" />}
      <Button type="primary" htmlType="submit" loading={sending} disabled={!draft.trim()}>
        {contact.online ? '发送' : '加入离线队列'}
      </Button>
    </Form>
  </>;
}

export default function ExternalAgentChatDrawer({ workspace, initialAgent, onSelect, onClose }: {
  workspace: string; initialAgent?: string; onSelect: (agentId: string) => void; onClose: () => void;
}) {
  const [contacts, setContacts] = useState<ExternalChatContact[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState(false);
  const [refresh, setRefresh] = useState(0);
  useEffect(() => {
    let active = true;
    let timer: ReturnType<typeof setTimeout>;
    async function load() {
      try {
        const result = await externalChatContacts(workspace);
        if (!active) return;
        setContacts(result); setError(false);
      } catch { if (active) setError(true); }
      finally { if (active) { setLoaded(true); timer = setTimeout(load, 10000); } }
    }
    void load();
    return () => { active = false; clearTimeout(timer); };
  }, [workspace, refresh]);
  const contact = contacts.find(item => item.agentId === initialAgent);
  return <Drawer open title="外部智能体对话" onClose={onClose} width="min(560px, 100vw)">
    <Space direction="vertical" style={{ width: '100%' }} size="middle">
      {error && <Alert type="error" message="读取工作区外部智能体失败" action={<Button onClick={() => setRefresh(i => i + 1)}>重试</Button>} />}
      {!loaded && <Spin />}
      {loaded && !error && !contacts.length && <Empty description="当前工作区尚无已注册的外部智能体" />}
      {!!contacts.length && <Select aria-label="选择外部智能体" placeholder="选择外部智能体" style={{width:'100%'}}
        value={contact?.agentId} onChange={onSelect}
        options={contacts.map(item => ({value:item.agentId, label:item.name + (item.online ? ' · 在线' : ' · 离线')}))} />}
      {contact && <Conversation key={contact.agentId} workspace={workspace} contact={contact} />}
    </Space>
  </Drawer>;
}
