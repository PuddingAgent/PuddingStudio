import 'package:material_ui/material_ui.dart';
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

  @override
  Widget build(BuildContext c) => Panel([
        Text(
            '${item.str("taskTitle")} · ${stages[item["stageKey"]] ?? "阶段"}待确认',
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
