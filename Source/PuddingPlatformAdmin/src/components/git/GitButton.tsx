import React, { lazy } from 'react';
import { GitDrawerButton, type GitButtonProps } from './GitDrawerButton';

export const GitView = lazy(() =>
  process.env.NODE_ENV === 'test'
    ? Promise.resolve(require('./GitView') as typeof import('./GitView'))
    : import('./GitView'),
);

export function GitButton(props: GitButtonProps) {
  return <GitDrawerButton {...props} View={GitView} />;
}
