import React from 'react';
import { render, screen, fireEvent } from '@testing-library/react';
import { AgentAvatarBadge } from './AgentAvatarBadge';

it('falls back from custom to illustration to icon', () => {
  const { container } = render(
    <AgentAvatarBadge
      name="助手"
      lifecycle="TaskBound"
      runtimeStatus="running"
      avatarUrl="custom"
      roleIllustration="role"
      roleIcon="图标"
      reducedMotion
    />,
  );
  expect(
    screen.getByRole('img', { name: '助手，任务临时，运行中' }).dataset.motion,
  ).toBe('off');
  expect(container.querySelector('img')?.getAttribute('src')).toBe('custom');
  fireEvent.error(container.querySelector('img')!);
  expect(container.querySelector('img')?.getAttribute('src')).toBe('role');
  fireEvent.error(container.querySelector('img')!);
  expect(screen.getByText('图标')).toBeTruthy();
});

it.each([
  'idle',
  'waiting',
  'error',
  'running',
  'reclaimed',
] as const)('labels %s', (runtimeStatus) => {
  render(
    <AgentAvatarBadge
      name="助手"
      lifecycle={runtimeStatus === 'reclaimed' ? 'TaskBound' : 'Resident'}
      runtimeStatus={runtimeStatus}
    />,
  );
  const badge = screen.getByRole('img');
  expect(badge.dataset.status).toBe(runtimeStatus);
  if (runtimeStatus === 'reclaimed')
    expect(screen.getByText('只读')).toBeTruthy();
  else expect(badge.title).toContain('常驻');
});
