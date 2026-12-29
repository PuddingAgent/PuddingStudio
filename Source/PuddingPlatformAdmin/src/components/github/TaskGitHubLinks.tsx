import { ExportOutlined, GithubOutlined } from '@ant-design/icons';
import React from 'react';
import { itemLink, itemName, sources } from './githubApi';
import { useGitHub, useQuery } from './GitHubNavigation';
import './github.less';

export function TaskGitHubLinks({
  workspaceId,
  taskId,
}: {
  workspaceId: string;
  taskId: string;
}) {
  const navigation = useGitHub();
  const { data, error, retry } = useQuery(
    JSON.stringify([workspaceId, taskId, navigation.revision]),
    (signal) => sources(workspaceId, taskId, signal),
  );
  if (error)
    return (
      <div className="gh-links">
        暂时无法读取 GitHub 关联。
        <button type="button" onClick={retry}>
          重试
        </button>
      </div>
    );
  if (!data?.length) return null;
  return (
    <section className="gh-links" aria-label="关联的 GitHub 记录">
      <GithubOutlined />
      {data.map((target) => {
        const label = `${itemName(target.type)} #${target.number}`;
        return (
          <span key={label}>
            {navigation.studio && (
              <button
                type="button"
                title={target.repository}
                onClick={() => navigation.open(target)}
              >
                {label}
              </button>
            )}
            <a
              target="_blank"
              rel="noreferrer"
              aria-label={`在 GitHub 打开 ${label}`}
              href={itemLink(target)}
            >
              {!navigation.studio && label} <ExportOutlined />
            </a>
          </span>
        );
      })}
    </section>
  );
}
