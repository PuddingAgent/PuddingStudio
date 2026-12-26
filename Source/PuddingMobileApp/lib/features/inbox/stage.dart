import 'package:material_ui/material_ui.dart';
import 'package:go_router/go_router.dart';
import '../../app/state.dart';
import '../../app/theme.dart';

Future<Json?> rollbackDialog(BuildContext c, Json stage) async {
  final keys = stages.keys.toList();
  final i = keys.indexOf(stage.str('stageKey'));
  final target = await choose(c, '打回到哪一阶段？', {
    for (final key in keys.take(i < 0 ? 4 : (i + 1).clamp(1, 4)))
      key: stages[key]!
  });
  if (target == null || !c.mounted) {
    return null;
  }
  final reason = await prompt(c, '打回原因（必填）');
  if (reason == null) {
    return null;
  }
  return {'targetStageKey': target, 'reason': reason};
}

class StageConfirmCard extends StatelessWidget {
  final Json item;
  final MobileState state;
  const StageConfirmCard(this.item, this.state, {super.key});
  Future<void> act(BuildContext c, String action) async {
    final extra = action == 'rollback'
        ? await rollbackDialog(c, item)
        : <String, dynamic>{'decision': 'passed'};
    if (extra == null || !c.mounted) {
      return;
    }
    if (action == 'cancel' &&
        !await confirm(c, '取消任务？', item.str('taskTitle'))) {
      return;
    }
    if (!c.mounted) {
      return;
    }
    await attempt(c, () async {
      final task =
          state.tasks.where((t) => t['taskId'] == item['taskId']).firstOrNull ??
              {'taskId': item['taskId'], 'version': item['taskVersion']};
      if (action == 'cancel') {
        await state.api.command(task, 'cancel');
      } else {
        await state.api.stage(task, item, action, extra);
      }
      state.resolve(itemId(item));
      await state.refresh();
    });
  }

  Future<void> respond(BuildContext c, String action) async {
    final gen = state.epoch;
    final answer =
        action == 'reply' ? await prompt(c, '补充信息', hint: '最多 2000 字') : null;
    if (!c.mounted || (action == 'reply' && answer == null)) return;
    if (action != 'reply' &&
        !await confirm(c, '${_actions[action]}？', item.str('summary'))) {
      return;
    }
    if (!c.mounted || gen != state.epoch) return;
    await attempt(c, () async {
      await state.api.stage(item, item, 'decide', {
        'action': action,
        if (answer != null) 'answer': answer,
      });
      if (gen == state.epoch) await state.refresh();
    });
  }

  static const _actions = {
    'approve': '批准',
    'reject': '拒绝',
    'reply': '回复',
    'retry': '重新尝试',
  };

  @override
  Widget build(BuildContext c) {
    if (item.str('stageId').isEmpty) {
      final actions = item.str('runId').isEmpty || item.str('nodeId').isEmpty
          ? const <String>[]
          : switch (item['kind']) {
              'start' || 'handoff' => ['reject', 'approve'],
              'reply' => ['reply'],
              'decision' when item['canRetry'] == true => ['retry'],
              _ => const <String>[],
            };
      return Panel([
        Text(item.str('taskTitle'), style: Theme.of(c).textTheme.titleMedium),
        Text(item.str('summary')),
        Wrap(
          spacing: 6,
          children: [
            TextButton(
              onPressed: () => c.go('/tasks/${esc(item.str("taskId"))}'),
              child: const Text('查看任务'),
            ),
            for (final action in actions)
              OutlinedButton(
                onPressed: () => respond(c, action),
                child: Text(_actions[action]!),
              ),
          ],
        ),
      ]);
    }
    return Panel([
      Text('${item.str("taskTitle")} · ${stages[item["stageKey"]] ?? "阶段"}待确认',
          style: Theme.of(c).textTheme.titleMedium),
      Text(
          '检查清单 ${item.number("checked")}/${item.number("total")} · ${item.str("summary")}'),
      Text('${item.str("branch")} ${item.str("headCommit")}'),
      Wrap(children: [
        TextButton(
            onPressed: () => act(c, 'cancel'), child: const Text('取消任务')),
        OutlinedButton(
            onPressed: () => act(c, 'rollback'), child: const Text('打回重做')),
        FilledButton(
            onPressed: () => act(c, 'decide'), child: const Text('批准进入下一阶段'))
      ])
    ]);
  }
}
