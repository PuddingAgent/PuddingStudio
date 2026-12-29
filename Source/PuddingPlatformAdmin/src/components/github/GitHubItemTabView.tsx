import { ExportOutlined, GithubOutlined } from '@ant-design/icons';
import { message } from 'antd';
import React, { useState } from 'react';
import ReactMarkdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import {
  detail,
  itemLink,
  itemName,
  type Detail,
  type Target,
} from './githubApi';
import {
  date,
  Notice,
  stateName,
  useAccount,
  useGitHub,
  useQuery,
} from './GitHubNavigation';
import { LinkedTasks } from './LinkedTasks';
import { PublishDialog } from './PublishDialog';
import './github.less';

function Markdown({ body }: { body: string }) {
  return (
    <div className="gh-markdown">
      <ReactMarkdown
        remarkPlugins={[remarkGfm]}
        skipHtml
        components={{
          a: ({ href, children }) =>
            href && /^https?:\/\//i.test(href) ? (
              <a href={href} target="_blank" rel="noreferrer">
                {children}
              </a>
            ) : (
              children
            ),
          img: ({ alt }) => <span>{alt || '图片请在 GitHub 查看'}</span>,
        }}
      >
        {body}
      </ReactMarkdown>
    </div>
  );
}
function Checks({ item }: { item: Detail }) {
  const summary = item.checksSummary;
  return (
    <section>
      <h3>CI 检查</h3>
      {summary?.total ? (
        <div className="gh-row">
          <span data-state="open">通过 {summary.passed}</span>
          <span data-state="closed">失败 {summary.failed}</span>
          <span>等待 {summary.pending}</span>
        </div>
      ) : (
        <p>这个 PR 暂无检查记录。</p>
      )}
      {!!item.checks?.length && (
        <details>
          <summary>查看检查明细</summary>
          {item.checks.map((check) => (
            <div key={check.name} className="gh-row">
              <strong>{check.name}</strong>
              <span>{check.conclusion || check.status}</span>
            </div>
          ))}
        </details>
      )}
    </section>
  );
}

export default function GitHubItemTabView({ target }: { target: Target }) {
  const navigation = useGitHub();
  const { studio } = navigation;
  const auth = useAccount(target);
  const [comment, setComment] = useState(false);
  const { data, error, retry } = useQuery(
    JSON.stringify([
      target.workspaceId,
      target.rootId,
      target.repository,
      target.type,
      target.number,
      navigation.revision,
    ]),
    (signal) => detail(target, signal),
  );
  const user =
    auth.data &&
    typeof auth.data !== 'string' &&
    auth.data.repository === target.repository
      ? { ...auth.data, write: auth.data.write && !studio?.readOnly }
      : undefined;
  const item = data?.item;
  const reload = () => {
    retry();
    auth.retry();
  };
  return (
    <div className="gh-detail">
      <main>
        <div className="gh-row gh-toolbar">
          <GithubOutlined />
          <span>
            {target.repository} · {itemName(target.type)} #{target.number}
          </span>
          {target.preview && (
            <button
              type="button"
              onClick={() => navigation.open({ ...target, preview: false })}
            >
              保留标签
            </button>
          )}
          <a target="_blank" rel="noreferrer" href={itemLink(target)}>
            在 GitHub 查看 <ExportOutlined />
          </a>
          <button type="button" onClick={reload}>
            刷新详情
          </button>
        </div>
        {!item || !data || !user ? (
          <Notice
            error={
              auth.error ||
              (typeof auth.data === 'string'
                ? auth.data
                : auth.data && !user
                  ? '仓库已变化，请返回仓库重新打开。'
                  : error)
            }
            retry={reload}
          />
        ) : (
          <>
            <h2>{item.title}</h2>
            <div className="gh-row gh-meta">
              <strong data-state={item.state.toLowerCase()}>
                ● {stateName(item)}
              </strong>
              {item.author && <span>@{item.author}</span>}
              {item.createdAt && (
                <time title={item.createdAt}>
                  创建于 {date(item.createdAt)}
                </time>
              )}
              {item.updatedAt && (
                <time title={item.updatedAt}>
                  更新于 {date(item.updatedAt)}
                </time>
              )}
              {item.milestone && <span>里程碑 · {item.milestone}</span>}
              {item.assignees?.length > 0 && (
                <span>负责人 · {item.assignees.join('、')}</span>
              )}
              {item.labels.map((label) => (
                <span className="gh-label" key={label.name}>
                  {label.name}
                </span>
              ))}
            </div>
            {item.headRefName && (
              <p>
                <code>
                  {item.baseRefName} ← {item.headRefName}
                </code>{' '}
                {item.headCommit?.slice(0, 8)}
              </p>
            )}
            <div className="gh-row gh-commands">
              {!studio?.readOnly && (
                <button
                  type="button"
                  onClick={() =>
                    navigation.applyItem(target, item, user, 'quote')
                  }
                >
                  引用到对话
                </button>
              )}
              {user.write ? (
                <button
                  type="button"
                  onClick={() =>
                    navigation.applyItem(target, item, user, 'task')
                  }
                >
                  基于此创建任务
                </button>
              ) : (
                <small>
                  当前为只读模式，如需发布或关联任务，请联系工作区管理员。
                </small>
              )}
            </div>
            <section>
              {item.body ? (
                <Markdown body={item.body} />
              ) : (
                <p>作者没有填写正文。</p>
              )}
              {item.bodyTruncated && (
                <a href={itemLink(target)} target="_blank" rel="noreferrer">
                  正文较长，查看完整内容
                </a>
              )}
            </section>
            {target.type === 'pulls' && <Checks item={item} />}
            <LinkedTasks target={target} user={user} ids={data.ids} />
            <section>
              <div className="gh-row">
                <h3>评论 · {item.commentsCount}</h3>
                {user.write && (
                  <button type="button" onClick={() => setComment(true)}>
                    发表评论
                  </button>
                )}
              </div>
              {item.comments.map((c) => (
                <article key={c.id || `${c.author}/${c.createdAt}`}>
                  <strong>@{c.author || '匿名'}</strong>{' '}
                  <time title={c.createdAt}>{date(c.createdAt)}</time>
                  <Markdown body={c.body} />
                </article>
              ))}
              {(item.commentsCount > item.comments.length ||
                item.comments.some((c) => c.bodyTruncated)) && (
                <a href={itemLink(target)} target="_blank" rel="noreferrer">
                  在 GitHub 查看完整讨论
                </a>
              )}
            </section>
            {comment && user.write && (
              <PublishDialog
                user={user}
                type={target.type}
                number={target.number}
                onClose={() => setComment(false)}
                onPublished={() => {
                  setComment(false);
                  message.success('评论已发布');
                  studio?.refreshGitHub();
                }}
              />
            )}
          </>
        )}
      </main>
    </div>
  );
}
