import 'package:material_ui/material_ui.dart';
import 'package:flutter_markdown/flutter_markdown.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import '../../app/state.dart';
import '../../app/theme.dart';
import '../inbox/stage.dart';
import 'edit.dart';
import 'tasks.dart';
import 'identity.dart';
import 'tree.dart';

class TaskDetail extends ConsumerStatefulWidget {
  final String id;
  const TaskDetail(this.id, {super.key});
  @override
  ConsumerState<TaskDetail> createState() => _TaskDetailState();
}

class _TaskDetailState extends ConsumerState<TaskDetail> {
  late final MobileState s = ref.read(mobile);
  String get id => widget.id;
  String get path => s.api.task(id);
  Json task = {}, room = {};
  List<Json> edges = [], pools = [], comments = [];
  Map<String, String> templates = {};
  bool loading = true, writing = false;
  String? error;
  int rev = 0;
  @override
  void initState() {
    super.initState();
    task = s.tasks.where((m) => m['taskId'] == id).firstOrNull ?? {};
    s.focusTask(id);
    load();
  }

  @override
  void dispose() {
    rev++;
    if (s.taskId == id) {
      s.focusTask(null);
    }
    super.dispose();
  }

  Future<void> load() async {
    final n = ++rev;
    try {
      final results = await Future.wait<Object?>([
        s.api.get(path),
        s.api.get('$path/room'),
        s.api
            .get('${s.api.root}/task-scheduling/tasks/${esc(id)}/dependencies'),
        s.api.get('${s.api.root}/model-pools'),
        policies(s),
        s.api.get('$path/comments')
      ]);
      if (n != rev) {
        return;
      }
      task = obj(results[0]);
      room = obj(results[1]);
      edges = rows(results[2]);
      pools = rows(results[3]);
      templates = results[4]! as Map<String, String>;
      comments = rows(results[5]);
      error = null;
    } catch (e) {
      error = explain(e);
    } finally {
      if (n == rev && mounted) {
        setState(() => loading = false);
      }
    }
  }

  Future<void> change(Future<Object?> Function() action) async {
    if (writing) {
      return;
    }
    setState(() => writing = true);
    await attempt(context, () async {
      await action();
    }, success: '已更新');
    if (!mounted) {
      return;
    }
    await Future.wait([load(), s.refresh()]);
    if (mounted) {
      setState(() => writing = false);
    }
  }

  Future<void> patch(Json fields) async =>
      change(() => s.backend!.call('PATCH', path,
          body: {'expectedVersion': task['version'], ...fields}));
  Future<void> command(String cmd) async {
    if (await runCommand(context, s, task, cmd) && mounted) {
      if (cmd == 'delete') {
        context.go('/tasks');
      } else {
        await load();
      }
    }
  }

  Future<void> dependency() async {
    final exclude = {
      id,
      for (final e in edges) e.str('predecessorTaskId'),
      for (final e in edges) e.str('successorTaskId')
    };
    final before = await choose(
        context,
        '添加前置依赖',
        {
          for (final m in s.tasks)
            if (!exclude.contains(m['taskId'])) m.str('taskId'): taskLabel(m)
        },
        search: true);
    if (before != null && mounted) {
      await change(() => s.api.dependency(before, id));
    }
  }

  Widget edge(Json e, bool before) {
    final other = e.str(before ? 'predecessorTaskId' : 'successorTaskId');
    final related = s.tasks.where((t) => t['taskId'] == other).firstOrNull ??
        {'taskId': other};
    final blocked = before && progress(related) != '已完成';
    return ListTile(
        contentPadding: EdgeInsets.zero,
        title: Text(taskLabel(related)),
        subtitle: Text(blocked ? '前置未完成 · 阻塞' : progress(related),
            style: TextStyle(
                color: blocked ? Theme.of(context).colorScheme.error : null)),
        leading: Icon(before ? Icons.arrow_downward : Icons.arrow_forward),
        onTap: () => context.go('/tasks/${esc(other)}'),
        trailing: IconButton(
            tooltip: '移除依赖',
            onPressed: () async {
              if (await confirm(context, '移除依赖？', taskLabel(related)) &&
                  mounted) {
                await change(() =>
                    s.api.dependency('', id, removeId: e.str('dependencyId')));
              }
            },
            icon: const Icon(Icons.link_off)));
  }

  Widget get waves => Panel([
        Heading('依赖波次',
            trailing: IconButton(
                onPressed: dependency,
                tooltip: '添加前置依赖',
                icon: const Icon(Icons.add_link))),
        const Text('前置依赖'),
        for (final e in edges.where((e) => e['successorTaskId'] == id))
          edge(e, true),
        if (!edges.any((e) => e['successorTaskId'] == id))
          TextButton(onPressed: dependency, child: const Text('添加前置依赖')),
        Tag('当前 · ${taskLabel(task)}'),
        const SizedBox(height: 10),
        const Text('后续任务'),
        for (final e in edges.where((e) => e['predecessorTaskId'] == id))
          edge(e, false),
        if (!edges.any((e) => e['predecessorTaskId'] == id))
          TextButton(
              onPressed: () => context.go('/tasks'),
              child: const Text('回到列表，为其他任务添加依赖'))
      ]);
  Future<void> apply() async {
    final template = await choose(context, '调度策略模板', templates);
    if (template != null && mounted) {
      await change(() => s.api.post('$path/stages/apply-template',
          {'templateId': template, 'expectedTaskVersion': task['version']}));
    }
  }

  Future<void> pool(Json stage) async {
    final value = await choose(context, '选择模型池', {
      for (final p in pools.where((p) => p['isEnabled'] != false))
        p.str('poolId'):
            '${p["name"]} · ${p.number("memberCount", p.list("members").length)} 个成员 · ${p["allowCodeWrite"] == true ? "可写代码" : "只读"}'
    });
    if (value != null && mounted) {
      await change(() => s.backend!
              .call('PUT', '$path/stages/${esc(stage.str("stageId"))}', body: {
            'expectedVersion': stage['version'],
            'allowedPoolIds': [value]
          }));
    }
  }

  Widget get schedule => Panel([
        const Heading('调度安排'),
        ListTile(
            contentPadding: EdgeInsets.zero,
            title: const Text('调度策略模板'),
            subtitle: Text(templates[task['dispatchPolicyTemplateId']] ??
                room.nested('policyTemplate').str('name', '选择模板')),
            trailing: const Icon(Icons.expand_more),
            onTap: apply),
        ListTile(
            contentPadding: EdgeInsets.zero,
            title: const Text('指派智能体'),
            subtitle: Text(agentName(s, task)),
            trailing: const Icon(Icons.person_add_alt),
            onTap: () => command('assign')),
        SwitchListTile(
            contentPadding: EdgeInsets.zero,
            title: const Text('自动推进'),
            value: task['autoDispatchEnabled'] == true,
            onChanged: (v) => patch({'autoDispatchEnabled': v})),
        ListTile(
            contentPadding: EdgeInsets.zero,
            title: const Text('任务状态'),
            subtitle: Text(progress(task)),
            trailing: const Icon(Icons.expand_more),
            onTap: () async {
              final allowed = task.strings('allowedTransitions');
              final value = await choose(context, '调整状态', {
                for (final e in taskStatuses.entries)
                  if (allowed.isEmpty || allowed.contains(e.key)) e.key: e.value
              });
              if (value != null && mounted) {
                await patch({'status': value});
              }
            })
      ]);
  Future<void> stageAction(Json stage, String action) async {
    Json? data = {};
    if (action == 'rollback') {
      data = await rollbackDialog(context, stage);
    }
    if (action == 'decide') {
      data = {'decision': 'passed'};
    }
    if (action == 'deliver' && mounted) {
      final text = await prompt(context, '交付摘要');
      data = text == null ? null : {'summary': text};
    }
    if (data != null && mounted) {
      await change(() => s.api.stage(task, stage, action, data!));
    }
  }

  Widget stagePanel(Json stage, int index) {
    final stageId = stage.str('stageId'), key = stage.str('stageKey');
    final checks = stage['checklist'] == null
        ? room.nested('checklistsByStageId').list(stageId)
        : stage.list('checklist');
    final namesById = names(pools, 'poolId');
    final poolIds = stage.strings('allowedPoolIds');
    final poolName = poolIds.isEmpty
        ? namesById[stage['poolId']] ?? '选择模型池'
        : poolIds.map((p) => namesById[p] ?? p).join('、');
    final label = const {
          'ready': '就绪',
          'pending': '待开始',
          'passed': '已通过',
          'waiting_human': '待确认',
          'running': '执行中',
          'blocked': '受阻',
          'rejected': '已打回',
          'skipped': '已跳过'
        }[stage['status']] ??
        stage.str('status');
    return ExpansionTile(
        key: PageStorageKey('$id/$stageId'),
        initiallyExpanded:
            ['running', 'waiting_human'].contains(stage['status']),
        tilePadding: EdgeInsets.zero,
        title: Text(
            '${index + 1} · ${stages[key] ?? stage.str("title")} · $label'),
        subtitle: Text(
            '检查清单 ${checks.where((v) => v["checked"] == true).length}/${checks.length} · $poolName'),
        children: [
          if (stage.str('summary', stage.str('goal')).isNotEmpty)
            Text(stage.str('summary', stage.str('goal'))),
          for (final event in room
              .list('recentTimeline')
              .where((e) => e['stageId'] == stageId || e['stageKey'] == key))
            Text(event.str('summary', event.str('message'))),
          if (key != 'approve')
            ListTile(
                title: const Text('模型池'),
                subtitle: Text(poolName),
                onTap: () => pool(stage),
                trailing: const Icon(Icons.chevron_right)),
          for (final check in checks)
            CheckboxListTile(
                contentPadding: EdgeInsets.zero,
                value: check['checked'] == true,
                title: Text(check.str('title')),
                onChanged: (value) =>
                    change(() => s.api.stage(task, stage, 'checklist', {
                          'items': [
                            {
                              'itemId': check['itemId'],
                              'checked': value,
                              'evidence': check['evidence']
                            }
                          ]
                        }))),
          Wrap(spacing: 5, children: [
            for (final entry in const {
              'dispatch': '派发',
              'deliver': '提交交付',
              'decide': '批准',
              'rollback': '打回重做'
            }.entries)
              OutlinedButton(
                  onPressed: () => stageAction(stage, entry.key),
                  child: Text(entry.value))
          ])
        ]);
  }

  @override
  Widget build(BuildContext c) {
    ref.watch(mobile);
    return Column(children: [
      Row(children: [
        IconButton(
            onPressed: () => c.go('/tasks'),
            icon: const Icon(Icons.arrow_back)),
        const Expanded(child: Text('任务详情')),
        TextButton.icon(
            onPressed: task.isEmpty
                ? null
                : () async {
                    if (await editTask(c, s, task: task) && mounted) {
                      await load();
                    }
                  },
            label: const Text('编辑'),
            icon: const Icon(Icons.edit_outlined))
      ]),
      if (loading || writing) const LinearProgressIndicator(),
      Expanded(
          child: AbsorbPointer(
              absorbing: writing,
              child: RefreshIndicator(
                  onRefresh: load,
                  child: ListView(
                      physics: const AlwaysScrollableScrollPhysics(),
                      padding: const EdgeInsets.all(14),
                      children: [
                        if (error != null) Retry(error!, load),
                        if (task.isNotEmpty) ...[
                          Panel([
                            TaskIdentity(task),
                            Heading(task.str('title')),
                            Wrap(spacing: 8, children: [
                              Tag(task.str('priority').toUpperCase()),
                              Tag(progress(task)),
                              Tag(task.str('moduleId', '未分模块'))
                            ]),
                            const SizedBox(height: 10),
                            MarkdownBody(data: task.str('description')),
                            Text(
                                '验收标准 · ${task.str("acceptanceCriteria", "待补充")}')
                          ]),
                          schedule,
                          waves,
                          Panel([
                            const Heading('阶段时间线'),
                            if (room.list('stages').isEmpty)
                              TextButton(
                                  onPressed: apply,
                                  child: const Text('选择模板，初始化阶段')),
                            for (final (i, stage)
                                in room.list('stages').indexed)
                              stagePanel(stage, i)
                          ]),
                          Panel([
                            const Heading('执行与管理'),
                            Wrap(spacing: 5, children: [
                              for (final e in commands.entries)
                                OutlinedButton(
                                    onPressed: () => command(e.key),
                                    child: Text(e.value))
                            ])
                          ]),
                          Panel([
                            const Heading('留言与交付动态'),
                            for (final item in [
                              ...room.list('deliveries'),
                              ...room.list('recentTimeline'),
                              ...comments
                            ])
                              ListTile(
                                  contentPadding: EdgeInsets.zero,
                                  title: Text(item.str(
                                      'content',
                                      item.str('summary',
                                          item.str('message', '阶段更新')))),
                                  subtitle: Text(item.str(
                                      'authorId', item.str('createdAtUtc')))),
                            OutlinedButton(
                                onPressed: () async {
                                  final text = await prompt(c, '发表留言');
                                  if (text != null && mounted) {
                                    await change(() => s.api.post(
                                        '$path/comments', {'content': text}));
                                  }
                                },
                                child: const Text('发表留言'))
                          ])
                        ]
                      ]))))
    ]);
  }
}
