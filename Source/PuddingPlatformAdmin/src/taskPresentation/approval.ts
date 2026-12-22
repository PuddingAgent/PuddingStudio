// Summarize only supplied arguments. A tool name or a risk label is not a
// guarantee that the caller created a backup or supports undo.
const actions = new Map([
  ['shell', '执行命令'], ['shell_command', '执行命令'], ['exec_command', '执行命令'],
  ['run_command', '执行命令'], ['bash', '执行命令'], ['powershell', '执行命令'],
  ['read_file', '读取文件'], ['file_read', '读取文件'], ['list_dir', '查看目录'],
  ['write_file', '写入文件'], ['file_write', '写入文件'], ['edit_file', '修改文件'],
  ['apply_patch', '修改文件'], ['file_patch', '修改文件'], ['file_edit', '修改文件'],
  ['delete_file', '删除文件'], ['file_delete', '删除文件'], ['move_file', '移动文件'],
  ['send_message', '发送消息'], ['studio_save_note', '保存笔记'],
  ['studio_turn_context', '查看本轮对话信息'],
]);

function strings(value: unknown): string[] {
  if (Array.isArray(value)) return value.flatMap(item =>
    typeof item === 'string' ? strings(item) : []);
  return typeof value === 'string' && value.trim() ? [value] : [];
}

const clip = (text: string, limit: number) => text.length > limit
  ? text.slice(0, limit) + '…（请展开核对全文）' : text;

export function approvalSummary(tool: string, description: string, args: Record<string, unknown> = {}) {
  const name = tool.toLowerCase();
  const executable = strings(args.command ?? args.cmd ?? args.script);
  const command = executable.length ? [...executable, ...strings(args.args)].join(' ') : '';
  const paths = ['path', 'file', 'filePath', 'file_path', 'paths', 'files', 'targetPath',
    'sourcePath', 'destinationPath', 'old_path', 'new_path']
    .flatMap(key => strings(args[key]));
  const directory = strings(args.cwd ?? args.workdir ?? args.workingDirectory ?? args.working_directory);
  const patch = args.patch ?? args.input;
  if (typeof patch === 'string' && /^(apply_patch|file_patch)$/.test(name)) {
    for (const match of patch.matchAll(/^\*\*\* (?:Add File|Delete File|Update File|Move to): (.+)$/gm))
      paths.push(match[1].trim());
  }
  const unique = [...new Set(paths)];
  const scope = unique.slice(0, 3).map(path => clip(path, 96));
  if (unique.length > 3) scope.push('另有 ' + (unique.length - 3) + ' 个路径，请展开核对');
  if (directory.length) scope.push('工作目录 ' + clip(directory[0], 96));
  if (command) scope.unshift(clip(command, 180));
  const action = command ? '执行命令' : actions.get(name) ?? '调用工具';
  const note = description.trim();
  const readable = note && note !== tool && note !== action && note !== command &&
    !/[{}]|\[\s*["\[]|^[a-z\d]+_[\w]+$/i.test(note);
  const what = readable ? action + ' · ' + clip(note, 100) : action;

  let rollback = '无法确认能否撤销，请先核对原始请求。';
  if (!command) {
    if (!args.patch && ['read_file', 'file_read', 'list_dir', 'studio_turn_context'].includes(name))
      rollback = '只读操作，无需回滚。';
    else if (action === '删除文件')
      rollback = '删除后可能无法恢复，请先备份。';
    else if (['写入文件', '修改文件', '移动文件', '保存笔记'].includes(action))
      rollback = '不保证能撤销，请先备份原内容。';
    else if (name === 'send_message')
      rollback = '发送后对方可能已读，无法保证能撤回。';
  }
  return { what, scope: scope.join('\n') || '未提供文件或命令，请核对原始请求。', rollback };
}
