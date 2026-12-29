import { Modal } from 'antd';
import React, { useRef, useState } from 'react';
import {
  githubError,
  publish,
  type Account,
  type Kind,
  type Publication,
} from './githubApi';

export function PublishDialog({
  user,
  type,
  number,
  branch,
  onClose,
  onPublished,
}: {
  user: Account;
  type: Kind;
  number?: number;
  branch?: string;
  onClose: () => void;
  onPublished: (number?: number) => void;
}) {
  const [title, setTitle] = useState('');
  const [head, setHead] = useState(branch ?? '');
  const [base, setBase] = useState('');
  const [labels, setLabels] = useState('');
  const [body, setBody] = useState('');
  const [hint, setError] = useState('');
  const [saving, setSaving] = useState(false);
  const last = useRef<{ payload: string; key: string } | null>(null);
  const pull = !number && type === 'pulls';
  const action = number ? '发表评论' : pull ? '新建 Draft PR' : '新建 Issue';
  const submit = async () => {
    if (saving) return;
    const data: Publication = { body };
    if (number) {
      if (!body.trim()) return setError('请填写评论内容。');
    } else {
      if (!title.trim()) return setError('请填写标题。');
      data.title = title.trim();
      if (labels.trim())
        data.labels = labels
          .split(/[,，]/)
          .map((s) => s.trim())
          .filter(Boolean);
      if (pull) {
        if (!head.trim() || !base.trim() || head.trim() === base.trim())
          return setError('请填写不同的来源分支和目标分支。');
        Object.assign(data, {
          headBranch: head.trim(),
          baseBranch: base.trim(),
          draft: true,
        });
      }
    }
    setSaving(true);
    setError('');
    try {
      // The same payload may be retried after a lost response. Edited content is a new publication.
      const payload = JSON.stringify(data);
      if (last.current?.payload !== payload)
        last.current = { payload, key: crypto.randomUUID() };
      const created = await publish(user, type, number, data, last.current.key);
      onPublished(created);
    } catch (reason) {
      setSaving(false);
      setError(githubError(reason));
    }
  };
  return (
    <Modal
      open
      title={action}
      onCancel={onClose}
      onOk={submit}
      confirmLoading={saving}
      okText={
        number ? '确认发布评论' : pull ? '确认创建草稿' : '确认发布 Issue'
      }
      cancelText="取消"
      closable={!saving}
      keyboard={!saving}
      maskClosable={false}
      cancelButtonProps={{ disabled: saving }}
    >
      <div className="gh-form">
        <strong>
          将使用本机 gh 账号 @{user.account} 发布到 {user.repository}
          {number ? ` #${number}` : ''}
        </strong>
        {!number && (
          <>
            <label>
              标题
              <input
                maxLength={256}
                disabled={saving}
                value={title}
                onChange={(e) => setTitle(e.target.value)}
              />
            </label>
            {pull && (
              <>
                <label>
                  来源分支
                  <input
                    maxLength={128}
                    disabled={saving}
                    value={head}
                    onChange={(e) => setHead(e.target.value)}
                  />
                </label>
                <label>
                  目标分支
                  <input
                    maxLength={128}
                    placeholder="例如 main"
                    disabled={saving}
                    value={base}
                    onChange={(e) => setBase(e.target.value)}
                  />
                </label>
                <small>
                  请使用已推送到 GitHub 的分支。创建草稿不会推送或合并代码。
                </small>
              </>
            )}
            <label>
              标签（可选）
              <input
                placeholder="多个标签用逗号隔开"
                value={labels}
                disabled={saving}
                onChange={(e) => setLabels(e.target.value)}
              />
            </label>
          </>
        )}
        <label>
          {number ? '评论内容' : '正文（可选）'}
          <textarea
            rows={6}
            maxLength={number ? 8000 : 65536}
            disabled={saving}
            value={body}
            onChange={(e) => setBody(e.target.value)}
          />
        </label>
        {hint && <div role="alert">{hint}</div>}
      </div>
    </Modal>
  );
}
