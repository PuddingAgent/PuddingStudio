import {
  GithubOutlined,
  PlusOutlined,
  SearchOutlined,
} from '@ant-design/icons';
import { message } from 'antd';
import React, { useEffect, useRef, useState } from 'react';
import {
  date,
  Notice,
  stateName,
  TaskBadge,
  useAccount,
  useGitHub,
  useQuery,
} from './GitHubNavigation';
import {
  detail,
  githubError,
  itemLink,
  itemName,
  list,
  type Account,
  type Kind,
  type Scope,
  type Target,
} from './githubApi';
import { PublishDialog } from './PublishDialog';
import './github.less';

type Props = {
  scope: Scope;
  readOnly?: boolean;
  branch?: string;
  wide?: boolean;
};
export function GitHubPanel(props: Props) {
  const { data, error, retry } = useAccount(props.scope);
  const { studio } = useGitHub();
  if (!data || typeof data === 'string')
    return (
      <div className="gh-panel">
        <Notice error={error || data} retry={retry} />
        {data && (
          <a href="https://cli.github.com/" target="_blank" rel="noreferrer">
            查看 GitHub CLI 安装与登录指南
          </a>
        )}
      </div>
    );
  return (
    <Browser
      key={JSON.stringify([data.workspaceId, data.repository, data.account])}
      {...props}
      user={{
        ...data,
        write: data.write && !props.readOnly && !studio?.readOnly,
      }}
    />
  );
}

function Browser({ user, branch, wide }: Props & { user: Account }) {
  const [type, setType] = useState<Kind>('issues');
  const [state, setState] = useState('open');
  const [input, setInput] = useState('');
  const [search, searchFor] = useState('');
  const [page, setPage] = useState(1);
  const [creating, create] = useState<Kind>();
  const navigation = useGitHub(wide);
  const { studio, revision } = navigation;
  const key = JSON.stringify([type, state, search, page, revision]);
  const { data, error, retry } = useQuery(key, (signal) =>
    list(user, type, state, search, page, signal),
  );
  const pending = useRef<AbortController | null>(null);
  const [loading, setLoading] = useState<number>();
  const [failure, fail] = useState('');
  useEffect(() => {
    fail('');
    setLoading(undefined);
    return () => pending.current?.abort();
  }, [key, studio?.referenceScope]);
  const quick = async (target: Target, action: 'quote' | 'task') => {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    fail('');
    setLoading(target.number);
    try {
      const { item } = await detail(target, controller.signal);
      if (!controller.signal.aborted)
        navigation.applyItem(target, item, user, action);
    } catch (reason) {
      if (!controller.signal.aborted) fail(githubError(reason));
    } finally {
      if (!controller.signal.aborted) setLoading(undefined);
    }
  };
  const reset = () => {
    searchFor('');
    setInput('');
    setPage(1);
    setState('all');
  };
  return (
    <div className="gh-panel">
      <header className="gh-row">
        <GithubOutlined />
        <strong className="git-ellipsis" title={user.repository}>
          {user.repository}
        </strong>
        <span className="git-ellipsis">@{user.account}</span>
      </header>
      {!user.write && (
        <small>当前为只读模式，如需发布或关联任务，请联系工作区管理员。</small>
      )}
      <div className="gh-row gh-filters">
        {(['issues', 'pulls'] as const).map((kind) => (
          <button
            key={kind}
            type="button"
            aria-pressed={type === kind}
            onClick={() => {
              if (kind === type) return;
              setType(kind);
              setPage(1);
              if (state === 'merged') setState('open');
            }}
          >
            {itemName(kind)}
          </button>
        ))}
        <select
          aria-label="筛选状态"
          value={state}
          onChange={(e) => {
            setState(e.target.value);
            setPage(1);
          }}
        >
          <option value="open">开放中</option>
          <option value="closed">已关闭</option>
          {type === 'pulls' && <option value="merged">已合并</option>}
          <option value="all">全部</option>
        </select>
        {user.write && (
          <button type="button" onClick={() => create(type)}>
            <PlusOutlined />
            {type === 'issues' ? '新建 Issue' : '新建 Draft PR'}
          </button>
        )}
      </div>
      <form
        className="gh-row"
        onSubmit={(e) => {
          e.preventDefault();
          searchFor(input.trim());
          setPage(1);
        }}
      >
        <input
          type="search"
          aria-label="搜索标题或编号"
          placeholder="搜索标题或编号"
          maxLength={256}
          value={input}
          onChange={(e) => {
            setInput(e.target.value);
            if (!e.target.value) {
              searchFor('');
              setPage(1);
            }
          }}
        />
        <button type="submit" aria-label="搜索 GitHub">
          <SearchOutlined />
        </button>
      </form>
      {failure && (
        <div role="alert">
          {failure}{' '}
          <button
            type="button"
            onClick={() => {
              fail('');
              retry();
            }}
          >
            重新加载
          </button>
        </div>
      )}
      {!data ? (
        <Notice error={error} retry={retry} />
      ) : (
        <>
          {!data.items.length && (
            <div className="gh-notice">
              当前没有匹配的 {itemName(type)}。
              <button
                type="button"
                onClick={
                  state === 'all' && !search && page === 1 ? retry : reset
                }
              >
                {state === 'all' && !search && page === 1
                  ? '重新加载'
                  : '查看全部'}
              </button>
            </div>
          )}
          {data.items.map((item) => {
            const target: Target = {
              workspaceId: user.workspaceId,
              rootId: user.rootId,
              repository: user.repository,
              type,
              number: item.number,
              title: item.title,
              preview: true,
            };
            const heading = (
              <>
                <span
                  className="gh-state"
                  data-state={item.state.toLowerCase()}
                >
                  ● {stateName(item)}
                </span>{' '}
                #{item.number} <strong>{item.title}</strong>
              </>
            );
            return (
              <article key={item.number} aria-busy={loading === item.number}>
                {studio ? (
                  <button
                    type="button"
                    className="gh-title"
                    onClick={() => navigation.open(target)}
                    onDoubleClick={() =>
                      navigation.open({ ...target, preview: false })
                    }
                  >
                    {heading}
                  </button>
                ) : (
                  <a href={itemLink(target)} target="_blank" rel="noreferrer">
                    {heading}
                  </a>
                )}
                <div className="gh-row gh-meta">
                  {item.author && <span>@{item.author}</span>}
                  <time title={item.updatedAt}>
                    {date(item.updatedAt || item.createdAt)}
                  </time>
                  {item.labels.map((label) => (
                    <span key={label.name} className="gh-label">
                      {label.name}
                    </span>
                  ))}
                </div>
                {studio && (
                  <div className="gh-row">
                    {item.linkedTaskIds?.map((id, index) => (
                      <TaskBadge
                        compact
                        ordinal={index + 1}
                        key={id}
                        id={id}
                        onOpen={() => navigation.task(id)}
                      />
                    ))}
                    {!studio.readOnly && (
                      <div className="gh-actions">
                        <button
                          type="button"
                          disabled={!!loading}
                          onClick={() => quick(target, 'quote')}
                        >
                          引用到对话
                        </button>
                        {user.write && (
                          <button
                            type="button"
                            disabled={!!loading}
                            onClick={() => quick(target, 'task')}
                          >
                            基于此创建任务
                          </button>
                        )}
                      </div>
                    )}
                  </div>
                )}
              </article>
            );
          })}
          <div className="gh-row gh-pages">
            {page > 1 && (
              <button type="button" onClick={() => setPage(page - 1)}>
                上一页
              </button>
            )}
            {(page > 1 || !!data.nextPage) && <small>第 {page} 页</small>}
            {data.nextPage && (
              <button
                type="button"
                onClick={() => setPage(data.nextPage ?? page)}
              >
                下一页
              </button>
            )}
            {data.truncated && !data.nextPage && (
              <small>已达到显示上限，请缩小搜索范围。</small>
            )}
          </div>
        </>
      )}
      {creating && user.write && (
        <PublishDialog
          user={user}
          type={creating}
          branch={branch}
          onClose={() => create(undefined)}
          onPublished={(number) => {
            create(undefined);
            message.success(
              creating === 'issues' ? 'Issue 已发布' : 'PR 草稿已创建',
            );
            if (studio) studio.refreshGitHub();
            else retry();
            if (number)
              navigation.open({
                workspaceId: user.workspaceId,
                rootId: user.rootId,
                repository: user.repository,
                type: creating,
                number,
                preview: false,
              });
          }}
        />
      )}
    </div>
  );
}
