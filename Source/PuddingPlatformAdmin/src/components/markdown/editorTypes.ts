export type MentionCandidate = {
  id: string;
  name: string;
  avatar?: string;
  online?: boolean;
  model?: string;
};
export type TaskRefCandidate = {
  number: string;
  title: string;
  status?: string;
};

export type ViewMode = 'edit' | 'split' | 'preview';
export interface PuddingMarkdownEditorProps {
  workspaceId: string;
  value: string;
  onChange: (next: string) => void;
  variant?: 'workbench' | 'compact';
  singlePane?: boolean;
  defaultViewMode?: ViewMode;
  label?: string;
  placeholder?: string;
  disabled?: boolean;
  maxLength?: number;
  mentions?: MentionCandidate[];
  taskRefs?: TaskRefCandidate[];
  onMention?: (candidate: MentionCandidate, start: number) => void;
  onSubmitShortcut?: () => void;
  onFileAttachment?: (file: File) => void;
  /** Includes failed placeholders until each is retried or removed. */
  onPendingUploadsChange?: (count: number) => void;
  onExpandFullscreen?: () => void;
}
