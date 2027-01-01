import { Skeleton } from 'antd';
import React from 'react';
import type { PuddingMarkdownEditorProps } from './editorTypes';

export type {
  PuddingMarkdownEditorProps,
  MentionCandidate,
  TaskRefCandidate,
  ViewMode,
} from './editorTypes';

// Jest uses CommonJS without an ESM loader. Production only imports the core on mount.
const CodeMirrorMarkdownCore =
  process.env.NODE_ENV === 'test'
    ? (require('./CodeMirrorMarkdownCore')
        .default as typeof import('./CodeMirrorMarkdownCore').default)
    : React.lazy(() => import('./CodeMirrorMarkdownCore'));

export function PuddingMarkdownEditor(props: PuddingMarkdownEditorProps) {
  return (
    <React.Suspense
      fallback={<Skeleton active title={false} paragraph={{ rows: 3 }} />}
    >
      <CodeMirrorMarkdownCore key={props.workspaceId} {...props} />
    </React.Suspense>
  );
}

// Ant Design Form supplies value/onChange when binding the field.
export function MarkdownFormField({ value = '', onChange, ...props }: Omit<React.ComponentProps<typeof PuddingMarkdownEditor>, 'value' | 'onChange'> & {
  value?: string;
  onChange?: (text: string) => void;
}) {
  return <PuddingMarkdownEditor {...props} value={value} onChange={text => onChange?.(text)} />;
}

export default PuddingMarkdownEditor;
