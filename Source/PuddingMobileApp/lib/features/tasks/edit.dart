import 'package:material_ui/material_ui.dart';
import '../../app/state.dart';
import '../../app/theme.dart';
import 'tree.dart';

Future<bool> editTask(BuildContext c, MobileState state,
        {Json? task, String? parent}) async =>
    await showModalBottomSheet<bool>(
        context: c,
        useSafeArea: true,
        isScrollControlled: true,
        showDragHandle: true,
        builder: (_) => TaskEditor(state, task, parent)) ??
    false;

class TaskEditor extends StatefulWidget {
  final MobileState state;
  final Json? task;
  final String? parent;
  const TaskEditor(this.state, this.task, this.parent, {super.key});
  @override
  State<TaskEditor> createState() => _TaskEditorState();
}

class _TaskEditorState extends State<TaskEditor> {
  MobileState get s => widget.state;
  bool get edit => widget.task != null;
  String get key =>
      'task-form:${widget.task?["taskId"] ?? widget.parent ?? "new"}';
  late final Json data = {
    'priority': 'p2',
    'taskType': 'general',
    'parentTaskId': widget.parent,
    ...?widget.task,
    ...obj(s.read(key))
  };
  late final String? original = widget.task?['parentTaskId'] as String?;
  bool saving = false;
  String? error;
  void change(String k, Object? v) {
    data[k] = v;
    s.write(key, data);
    setState(() => error = null);
  }

  Future<void> save() async {
    if (saving) {
      return;
    }
    if (data.str('title').trim().isEmpty) {
      setState(() => error = '请填写任务标题');
      return;
    }
    setState(() => saving = true);
    try {
      final api = s.api;
      final fields = <String, dynamic>{
        for (final k in [
          'title',
          'description',
          'acceptanceCriteria',
          'taskType',
          'moduleId',
          'milestoneId',
          'preferredAgentId'
        ])
          if (data.containsKey(k)) k: data[k],
        'priority': data.str('priority').toLowerCase(),
        if (edit) ...{
          'expectedVersion': data['version'],
          if (data['moduleId'] == null) 'clearModule': true,
          if (data['milestoneId'] == null) 'clearMilestone': true
        },
        if (!edit) 'parentTaskId': data['parentTaskId']
      };
      final existing = data.str('taskId');
      final saved = existing.isEmpty
          ? obj(await api.post(api.tasks, fields))
          : obj(await api.backend.call('PATCH', api.task(existing),
              body: {...fields, 'expectedVersion': data['version']}));
      final id = saved.str('taskId', existing);
      if (id.isEmpty) {
        throw const Problem('任务编号未返回，请先刷新列表核对');
      }
      data['taskId'] = id;
      data['version'] = saved['version'];
      s.write(key, data);
      if (edit && original != data['parentTaskId']) {
        final moved = obj(await api.backend.call(
            'PUT', '${api.task(id)}/parent', body: {
          'expectedVersion': data['version'],
          'parentTaskId': data['parentTaskId']
        }));
        data['version'] = moved['version'];
        s.write(key, data);
      }
      if (data.containsKey('labelIds')) {
        await api.backend.call('PUT', '${api.task(id)}/labels',
            body: {'labelIds': data['labelIds']});
      }
      s.write(key, null);
      await s.refresh();
      if (mounted) {
        Navigator.pop(context, true);
      }
    } catch (e) {
      if (mounted) {
        setState(() {
          saving = false;
          error = explain(e);
        });
      }
    }
  }

  Widget field(String key, String label, [int lines = 1]) => Padding(
      padding: const EdgeInsets.only(bottom: 12),
      child: TextFormField(
          initialValue: data.str(key),
          minLines: lines,
          maxLines: lines + 2,
          onChanged: (v) => change(key, v),
          decoration: InputDecoration(labelText: label)));
  Widget select(String k, String label, Map<String, String> choices) =>
      ListTile(
          contentPadding: EdgeInsets.zero,
          title: Text(label),
          subtitle: Text(choices[data[k]] ?? data.str(k, '未设置')),
          trailing: const Icon(Icons.chevron_right),
          onTap: () async {
            final choice = await choose(context, label, choices,
                search: choices.length > 8);
            if (choice != null && mounted) {
              change(k, choice == '' ? null : choice);
            }
          });
  Widget catalog(String key, String title, String path) => ListTile(
      contentPadding: EdgeInsets.zero,
      title: Text(title),
      subtitle: Text(data.str('${key}Name', data.str(key, '未设置'))),
      trailing: const Icon(Icons.expand_more),
      onTap: () => attempt(context, () async {
            final list =
                names(rows(await s.api.get('${s.api.root}/$path')), key);
            if (!mounted) {
              return;
            }
            final choice = await choose(context, title, {'': '未设置', ...list},
                search: list.length > 8);
            if (choice != null && mounted) {
              change(key, choice.isEmpty ? null : choice);
              change('${key}Name', list[choice]);
            }
          }));
  Future<void> labels() async {
    await attempt(context, () async {
      final catalog =
          names(rows(await s.api.get('${s.api.root}/task-labels')), 'labelId');
      final selected = data.containsKey('labelIds')
          ? data.strings('labelIds')
          : edit
              ? rows(await s.api
                      .get('${s.api.task(data.str("taskId"))}/labels'))
                  .map((l) => l.str('labelId'))
                  .toList()
              : <String>[];
      if (!mounted) {
        return;
      }
      final result = await showDialog<bool>(
          context: context,
          builder: (c) => StatefulBuilder(
              builder: (c, set) => AlertDialog(
                      title: const Text('标签'),
                      content: SingleChildScrollView(
                          child:
                              Column(mainAxisSize: MainAxisSize.min, children: [
                        if (catalog.isEmpty) const Text('还没有标签，可返回后在工作区创建。'),
                        for (final e in catalog.entries)
                          CheckboxListTile(
                              value: selected.contains(e.key),
                              title: Text(e.value),
                              onChanged: (v) => set(() {
                                    if (v!) {
                                      selected.add(e.key);
                                    } else {
                                      selected.remove(e.key);
                                    }
                                  }))
                      ])),
                      actions: [
                        TextButton(
                            onPressed: () => Navigator.pop(c),
                            child: const Text('返回')),
                        FilledButton(
                            onPressed: () => Navigator.pop(c, true),
                            child: const Text('完成'))
                      ])));
      if (result == true && mounted) {
        change('labelIds', selected);
      }
    });
  }

  @override
  Widget build(BuildContext c) {
    final blocked = TaskTree(s.tasks).descendants(data.str('taskId', 'new'));
    return Padding(
        padding: EdgeInsets.only(bottom: MediaQuery.viewInsetsOf(c).bottom),
        child: SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(22, 0, 22, 24),
            child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Heading(edit
                      ? '编辑任务'
                      : widget.parent != null
                          ? '添加子任务'
                          : '新建任务'),
                  field('title', '任务标题'),
                  field('description', '任务描述（支持 Markdown）', 2),
                  Wrap(spacing: 8, children: [
                    for (final e in priorities.entries)
                      ChoiceChip(
                          label: Text(e.value),
                          selected: data.str('priority').toLowerCase() == e.key,
                          onSelected: (_) => change('priority', e.key))
                  ]),
                  ExpansionTile(
                      tilePadding: EdgeInsets.zero,
                      title: const Text('高级设置'),
                      children: [
                        field('acceptanceCriteria', '验收标准', 2),
                        field('taskType', '任务类型'),
                        catalog('moduleId', '模块', 'task-modules'),
                        catalog('milestoneId', '里程碑', 'task-milestones'),
                        ListTile(
                            title: const Text('选择标签'),
                            onTap: labels,
                            trailing:
                                Text('${data.strings("labelIds").length}')),
                        select('parentTaskId', '归属任务', {
                          '': '独立任务',
                          for (final t in s.tasks)
                            if (!blocked.contains(t['taskId']))
                              t.str('taskId'): t.str('title')
                        }),
                        select('preferredAgentId', '指派智能体',
                            {'': '自动选择', ...names(s.agents, 'agentId')})
                      ]),
                  if (error != null) Retry(error!, save),
                  FilledButton(
                      onPressed: saving ? null : save,
                      child: Text(saving ? '正在保存…' : '保存任务'))
                ])));
  }
}
