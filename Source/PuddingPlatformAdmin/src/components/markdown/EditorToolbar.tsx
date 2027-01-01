import {
  BoldOutlined,
  CheckSquareOutlined,
  CodeOutlined,
  CommentOutlined,
  FontSizeOutlined,
  FullscreenExitOutlined,
  FullscreenOutlined,
  ItalicOutlined,
  LinkOutlined,
  PartitionOutlined,
  PictureOutlined,
  StrikethroughOutlined,
  TableOutlined,
} from '@ant-design/icons';
import { Button, Dropdown, Segmented } from 'antd';
import React from 'react';
import type { EditorAction } from './editorCommands';
import type { ViewMode } from './editorTypes';

const format: [EditorAction, string, React.ReactNode][] = [
  ['heading', '段落标题', <FontSizeOutlined />],
  ['bold', '粗体 (Ctrl+B)', <BoldOutlined />],
  ['italic', '斜体 (Ctrl+I)', <ItalicOutlined />],
  ['strike', '删除线', <StrikethroughOutlined />],
  ['quote', '引用', <CommentOutlined />],
  ['code', '代码块', <CodeOutlined />],
  ['link', '链接 (Ctrl+K)', <LinkOutlined />],
];
const diagrams = [
  { key: 'flowchart', label: '流程图' },
  { key: 'sequence', label: '时序图' },
  { key: 'state', label: '状态图' },
];

export function EditorToolbar({
  mode,
  setMode,
  full,
  expand,
  disabled,
  run,
  choose,
  narrow,
}: {
  mode: ViewMode;
  setMode: (mode: ViewMode) => void;
  full: boolean;
  expand: () => void;
  disabled?: boolean;
  run: (action: EditorAction) => void;
  choose: () => void;
  narrow: boolean;
}) {
  const action = (title: string, icon: React.ReactNode, click: () => void) => (
    <Button
      key={title}
      type="text"
      size="small"
      aria-label={title}
      title={title}
      icon={icon}
      onMouseDown={(event) => event.preventDefault()}
      onClick={click}
      disabled={disabled}
    />
  );
  const focus = full ? '退出全屏' : '展开大编辑器';
  return (
    <div className="pm-bar">
      <Segmented<ViewMode>
        size="small"
        value={mode}
        onChange={setMode}
        options={[
          { label: '编辑', value: 'edit' },
          ...(!narrow ? [{ label: '分栏', value: 'split' as const }] : []),
          { label: '预览', value: 'preview' },
        ]}
      />
      {mode !== 'preview' && (
        <>
          <div className="pm-tools" role="group" aria-label="排版">
            {format.map(([key, title, icon]) =>
              action(title, icon, () => run(key)),
            )}
          </div>
          <div className="pm-tools" role="group" aria-label="插入">
            {action('插入图片', <PictureOutlined />, choose)}
            <Dropdown
              disabled={disabled}
              trigger={['click']}
              menu={{
                items: diagrams,
                onClick: ({ key }) => run(key as EditorAction),
              }}
            >
              <Button
                type="text"
                size="small"
                disabled={disabled}
                icon={<PartitionOutlined />}
                aria-label="插入图表"
                title="插入图表"
              />
            </Dropdown>
            {action('插入表格', <TableOutlined />, () => run('table'))}
            {action('任务清单', <CheckSquareOutlined />, () => run('check'))}
          </div>
        </>
      )}
      <Button
        style={{ marginInlineStart: 'auto' }}
        size="small"
        type="text"
        title={focus}
        aria-label={focus}
        icon={full ? <FullscreenExitOutlined /> : <FullscreenOutlined />}
        onClick={expand}
      />
    </div>
  );
}
