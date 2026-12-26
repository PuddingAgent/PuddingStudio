import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import '../../app/state.dart';
import '../../app/theme.dart';
import 'edit.dart';
import 'identity.dart';
import 'tree.dart';

class TasksPage extends ConsumerStatefulWidget {
  const TasksPage({super.key});
  @override
  ConsumerState<TasksPage> createState() => _TasksState();
}

class _TasksState extends ConsumerState<TasksPage> {
  final expanded = <String>{}, selected = <String>{};
  String query = '', group = '全部';
  final filters = <String, String>{};
  MobileState get s => ref.read(mobile);
  bool match(Json t) =>
      taskLabel(t).toLowerCase().contains(query.trim().toLowerCase()) &&
      (group == '全部' || progress(t) == group) &&
      filters.entries
          .every((e) => t.str(e.key).toLowerCase() == e.value.toLowerCase());
  void toggle(String id) => setState(() {
        if (!selected.remove(id)) {
          selected.add(id);
        }
      });
  Future<void> filter() async {
    await showModalBottomSheet<void>(
        context: context,
        useSafeArea: true,
        showDragHandle: true,
        builder: (c) => StatefulBuilder(
            builder: (c, set) => ListView(
                    shrinkWrap: true,
                    padding: const EdgeInsets.fromLTRB(20, 0, 20, 24),
                    children: [
                      Heading('筛选任务',
                          trailing: TextButton(
                              onPressed: () => set(filters.clear),
                              child: const Text('清空'))),
                      for (final k in const {
                        'priority': '优先级',
                        'moduleId': '模块',
                        'milestoneId': '里程碑',
                        'preferredAgentId': '指派人'
                      }.entries)
                        ListTile(
                            title: Text(k.value),
                            trailing: Text(k.key == 'preferredAgentId'
                                ? names(s.agents, 'agentId')[filters[k.key]] ??
                                    '全部'
                                : filters[k.key] ?? '全部'),
                            onTap: () async {
                              final choice = await choose(c, k.value, {
                                '': '全部',
                                if (k.key == 'preferredAgentId')
                                  ...names(s.agents, 'agentId')
                                else
                                  for (final t in s.tasks)
                                    if (t.str(k.key).isNotEmpty)
                                      t.str(k.key): t.str(k.key)
                              });
                              if (choice != null && c.mounted) {
                                set(() {
                                  if (choice.isEmpty) {
                                    filters.remove(k.key);
                                  } else {
                                    filters[k.key] = choice;
                                  }
                                });
                              }
                            }),
                      FilledButton(
                          onPressed: () => Navigator.pop(c),
                          child: const Text('应用筛选'))
                    ])));
    if (mounted) {
      setState(() {});
    }
  }

  Future<void> batch(String type) async {
    await attempt(context, () async {
      final items = type == 'templateId'
          ? await policies(s)
          : type == 'priority'
              ? priorities
              : taskStatuses;
      if (!mounted) {
        return;
      }
      final value = await choose(context, '更新 ${selected.length} 个任务', items);
      if (value == null || !mounted) {
        return;
      }
      try {
        await s.api.batch(selected.toList(), {type: value});
        if (mounted) {
          setState(selected.clear);
        }
      } finally {
        await s.refresh();
      }
    });
  }

  @override
  Widget build(BuildContext c) {
    final state = ref.watch(mobile), tree = TaskTree(s.tasks);
    final lines = tree.flatten(expanded,
        query.isEmpty && filters.isEmpty && group == '全部' ? null : match);
    return Column(children: [
      Padding(
          padding: const EdgeInsets.symmetric(horizontal: 14),
          child: Column(children: [
            Heading('任务管理',
                trailing: FilledButton.icon(
                    onPressed: () => editTask(c, state),
                    icon: const Icon(Icons.add),
                    label: const Text('新建任务'))),
            Row(children: [
              Expanded(
                  child: TextField(
                      decoration: const InputDecoration(
                          prefixIcon: Icon(Icons.search),
                          hintText: '搜索任务标题或编号',
                          isDense: true),
                      onChanged: (v) => setState(() => query = v))),
              IconButton(
                  tooltip: '多维筛选',
                  onPressed: filter,
                  icon: Badge.count(
                      count: filters.length,
                      isLabelVisible: filters.isNotEmpty,
                      child: const Icon(Icons.tune)))
            ]),
            SingleChildScrollView(
                scrollDirection: Axis.horizontal,
                child: Row(children: [
                  for (final value in ['全部', '待我确认', '进行中', '待开始', '受阻', '已完成'])
                    Padding(
                        padding: const EdgeInsets.only(right: 6),
                        child: ChoiceChip(
                            showCheckmark: false,
                            label: Text(value),
                            selected: group == value,
                            onSelected: (_) => setState(() => group = value)))
                ])),
            Row(children: [
              Text('${state.tasks.length} 个任务'),
              const Spacer(),
              TextButton(
                  onPressed: () =>
                      setState(() => expanded.addAll(tree.byId.keys)),
                  child: const Text('全部展开')),
              TextButton(
                  onPressed: () => setState(expanded.clear),
                  child: const Text('全部折叠'))
            ])
          ])),
      Expanded(
          child: RefreshIndicator(
              onRefresh: s.refresh,
              child: ListView.builder(
                  physics: const AlwaysScrollableScrollPhysics(),
                  padding: const EdgeInsets.symmetric(horizontal: 12),
                  itemCount: lines.isEmpty ? 1 : lines.length,
                  itemBuilder: (c, i) {
                    if (lines.isEmpty) {
                      return Retry('暂无匹配任务，请调整筛选或新建任务', s.refresh);
                    }
                    final (id, depth, footer) = lines[i];
                    final t = tree.byId[id]!, kids = tree.children[id] ?? [];
                    final done = kids
                        .where((k) => progress(tree.byId[k]!) == '已完成')
                        .length;
                    final running = progress(t) == '进行中';
                    final priority = t.str('priority').toUpperCase();
                    return Padding(
                        padding:
                            EdgeInsets.only(left: depth.clamp(0, 4) * 14.0),
                        child: footer
                            ? Align(
                                alignment: Alignment.centerLeft,
                                child: TextButton.icon(
                                    onPressed: () =>
                                        editTask(c, state, parent: id),
                                    icon: const Icon(Icons.add),
                                    label: const Text('添加子任务')))
                            : Card(
                                key: ValueKey('task-$id'),
                                color: selected.contains(id)
                                    ? Theme.of(c).colorScheme.primaryContainer
                                    : null,
                                child: InkWell(
                                    borderRadius: BorderRadius.circular(20),
                                    onLongPress: () => toggle(id),
                                    onTap: () => selected.isEmpty
                                        ? c.go('/tasks/${esc(id)}')
                                        : toggle(id),
                                    child: Padding(
                                        padding: const EdgeInsets.fromLTRB(
                                            12, 10, 10, 8),
                                        child: Column(
                                            crossAxisAlignment:
                                                CrossAxisAlignment.stretch,
                                            children: [
                                              TaskIdentity(t),
                                              Row(children: [
                                                Tag(priority,
                                                    color: priority == 'P0'
                                                        ? Theme.of(c)
                                                            .colorScheme
                                                            .error
                                                        : null),
                                                const SizedBox(width: 7),
                                                Expanded(
                                                    child: Text(t.str('title'),
                                                        style: const TextStyle(
                                                            fontWeight:
                                                                FontWeight.w700,
                                                            fontSize: 16))),
                                                if (selected.isNotEmpty)
                                                  Checkbox(
                                                      value:
                                                          selected.contains(id),
                                                      onChanged: (_) =>
                                                          toggle(id))
                                                else
                                                  IconButton(
                                                      tooltip: running
                                                          ? '停止执行'
                                                          : '立即运行',
                                                      icon: Icon(running
                                                          ? Icons
                                                              .pause_circle_outline
                                                          : Icons
                                                              .play_circle_outline),
                                                      onPressed: () => runCommand(
                                                          c,
                                                          state,
                                                          t,
                                                          running
                                                              ? 'stop-execution'
                                                              : 'run-now'))
                                              ]),
                                              Wrap(
                                                  spacing: 8,
                                                  runSpacing: 4,
                                                  children: [
                                                    Tag(progress(t)),
                                                    if (stages.containsKey(
                                                        t['stageKey']))
                                                      Tag(stages[
                                                          t['stageKey']]!),
                                                    if (t['poolName'] != null)
                                                      Tag(t.str('poolName')),
                                                    if (t['blockerReason'] !=
                                                        null)
                                                      Tag(
                                                          t.str(
                                                              'blockerReason'),
                                                          color: Theme.of(c)
                                                              .colorScheme
                                                              .error)
                                                  ]),
                                              Row(children: [
                                                const Icon(Icons.person_outline,
                                                    size: 17),
                                                Expanded(
                                                    child: Text(
                                                        agentName(state, t),
                                                        overflow: TextOverflow
                                                            .ellipsis)),
                                                TextButton.icon(
                                                    key: ValueKey('expand-$id'),
                                                    onPressed: () =>
                                                        setState(() {
                                                          if (!expanded
                                                              .remove(id)) {
                                                            expanded.add(id);
                                                          }
                                                        }),
                                                    icon: Icon(expanded
                                                            .contains(id)
                                                        ? Icons.expand_more
                                                        : Icons.chevron_right),
                                                    label: Text(
                                                        '子任务 $done/${kids.length}'))
                                              ]),
                                              if (kids.isNotEmpty)
                                                LinearProgressIndicator(
                                                    value: done / kids.length,
                                                    minHeight: 3)
                                            ])))));
                  }))),
      if (selected.isNotEmpty)
        Material(
            color: Theme.of(c).colorScheme.surface,
            child:
                Wrap(crossAxisAlignment: WrapCrossAlignment.center, children: [
              Text('已选 ${selected.length}'),
              TextButton(
                  onPressed: () => batch('priority'), child: const Text('优先级')),
              TextButton(
                  onPressed: () => batch('status'), child: const Text('状态')),
              TextButton(
                  onPressed: () => batch('templateId'),
                  child: const Text('套用模板')),
              IconButton(
                  onPressed: () => setState(selected.clear),
                  icon: const Icon(Icons.close))
            ]))
    ]);
  }
}

Future<bool> runCommand(
    BuildContext c, MobileState s, Json task, String cmd) async {
  final args = <String, dynamic>{};
  if (['delete', 'archive', 'cancel', 'stop-execution', 'close']
          .contains(cmd) &&
      !await confirm(c, '${commands[cmd]}？', taskLabel(task))) {
    return false;
  }
  if (!c.mounted) {
    return false;
  }
  if (cmd == 'run-now' || cmd == 'assign') {
    final agent = cmd == 'run-now' && task.str('preferredAgentId').isNotEmpty
        ? task.str('preferredAgentId')
        : await choose(c, '指派智能体', names(s.agents, 'agentId'));
    if (agent == null) {
      return false;
    }
    args['agentId'] = agent;
  }
  if (cmd == 'mark-failed') {
    if (!c.mounted) {
      return false;
    }
    final reason = await prompt(c, '失败原因');
    if (reason == null) {
      return false;
    }
    args['reason'] = reason;
  }
  if (!c.mounted) {
    return false;
  }
  return attempt(c, () async {
    await s.api.command(task, cmd, args);
    await s.refresh();
  }, success: '操作已提交');
}
