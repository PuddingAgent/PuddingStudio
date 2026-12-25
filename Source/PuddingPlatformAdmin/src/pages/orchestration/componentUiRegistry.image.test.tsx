import { render, screen } from '@testing-library/react';
import React from 'react';
import { mockPrivateImages } from '../../../tests/mockPrivateImages';
import {
  ComponentInspectorOutput,
  ComponentNodeOutput,
  IMAGE_PREVIEW_COMPONENT,
} from './componentUiRegistry';

const fetchImage = mockPrivateImages();

it('shares an authenticated image between the canvas and the inspector', async () => {
  const run = {
    kind: 'tool',
    nodeId: 'preview',
    status: 'completed',
    attempt: 1,
    maxAttempts: 1,
    fencingToken: 1,
    updatedAtUtc: '',
    artifactReference: 'vision-output-001',
  } as const;
  const shared = {
    componentType: IMAGE_PREVIEW_COMPONENT,
    workspaceId: 'team a',
  };
  render(
    <>
      <ComponentNodeOutput
        data={{
          ...shared,
          ...run,
          label: '图片',
          title: '图片',
          inputPorts: [],
          outputPorts: [],
        }}
      />
      <ComponentInspectorOutput {...shared} run={run} />
    </>,
  );
  const images = await screen.findAllByAltText('编排结果图片');
  expect(images.map((image) => image.getAttribute('src'))).toEqual([
    'blob:test-1',
    'blob:test-1',
  ]);
  expect(fetchImage).toHaveBeenCalledTimes(1);
  expect(fetchImage).toHaveBeenCalledWith(
    '/api/workspaces/team%20a/vision-artifacts/vision-output-001',
    expect.objectContaining({
      headers: { Authorization: 'Bearer test-login' },
    }),
  );
});
