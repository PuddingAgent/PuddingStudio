export interface TaskKeyLike {
  taskId?: string;
  displayKey?: string | null;
  taskNumber?: number | null;
  subtaskNumber?: number | null;
}

// A missing business number is never interchangeable with an internal task ID.
export function formatTaskDisplayKey(task?: TaskKeyLike, alternate?: TaskKeyLike): string {
  for (const key of [task?.displayKey?.trim(), alternate?.displayKey?.trim()]) {
    if (key && /^#?\d{1,16}(?:_\d+)?$/.test(key)) return key.startsWith('#') ? key : `#${key}`;
  }
  for (const fields of [task, alternate]) {
    const number = fields?.taskNumber;
    if (!number || !Number.isSafeInteger(number) || number <= 0) continue;
    const sub = fields.subtaskNumber;
    return sub && Number.isSafeInteger(sub) && sub > 0
      ? `#${number}_${String(sub).padStart(2, '0')}`
      : `#${number}`;
  }
  return '';
}

export function taskTitleWithNumber(task: TaskKeyLike & { title: string }, alternate?: TaskKeyLike) {
  return [formatTaskDisplayKey(task, alternate), task.title].filter(Boolean).join(' ');
}
