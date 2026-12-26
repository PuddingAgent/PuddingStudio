import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/storage/cache.dart';
import 'package:pudding_mobile/features/tasks/tasks.dart';
import 'package:pudding_mobile/features/tasks/detail.dart';
import 'package:pudding_mobile/features/tasks/tree.dart';
import 'package:pudding_mobile/features/tasks/identity.dart';

void main() {
  Future<MobileState> setup(WidgetTester t, Widget page) async {
    final s = MobileState(CacheStore());
    await s.useMock();
    await s.refresh();
    await t.pumpWidget(ProviderScope(
        overrides: [mobile.overrideWith((_) => s)],
        child: MaterialApp(home: Scaffold(body: page))));
    await t.pumpAndSettle();
    return s;
  }

  test('displayKey wins, then padded task numbers, then short ID', () {
    expect(taskKey({'displayKey': ' 438_06 ', 'taskNumber': 9}), '#438_06');
    expect(taskKey({'taskNumber': 438, 'subtaskNumber': 7}), '#438_07');
    expect(taskKey({'taskNumber': 438, 'subtaskNumber': 0}), '#438');
    expect(taskKey({'taskId': 'abcdef123456789'}), '#abcdef12');
  });

  testWidgets(
    'number search retains parent and shows severity on the matching child',
    (t) async {
      await setup(t, const TasksPage());
      expect(find.text('#438'), findsOneWidget);
      await t.enterText(find.byType(TextField).first, '#438_06');
      await t.pumpAndSettle();
      expect(find.text('#438'), findsOneWidget);
      expect(
        find.descendant(
          of: find.byType(TaskIdentity),
          matching: find.text('#438_06'),
        ),
        findsOneWidget,
      );
      expect(find.text('BUG'), findsOneWidget);
      expect(find.text('严重 S1'), findsOneWidget);
      expect(find.text('#438_07'), findsNothing);
    },
  );

  testWidgets('task detail uses the same number and BUG severity', (t) async {
    await setup(t, const TaskDetail('t3'));
    expect(find.text('#438_07'), findsOneWidget);
    expect(find.text('BUG'), findsOneWidget);
    expect(find.text('一般 S2'), findsOneWidget);
  });

  testWidgets('all severity labels are restricted to defects', (t) async {
    for (final (index, level)
        in ['blocker', 'critical', 'major', 'minor'].indexed) {
      await t.pumpWidget(
        MaterialApp(
          home: TaskIdentity({
            'taskId': 'a',
            'workItemKind': 'defect',
            'defectSeverity': level,
          }),
        ),
      );
      expect(find.textContaining('S$index'), findsOneWidget);
    }
    await t.pumpWidget(
      MaterialApp(
        home: TaskIdentity({
          'taskId': 'b',
          'workItemKind': 'task',
          'defectSeverity': 'blocker',
        }),
      ),
    );
    expect(find.text('BUG'), findsNothing);
    expect(find.textContaining('S0'), findsNothing);
  });

  test('tree traverses descendants and keeps ancestors of filter matches', () {
    final tree = TaskTree([
      {'taskId': '1'},
      {'taskId': '2', 'parentTaskId': '1'},
      {'taskId': '3', 'parentTaskId': '2'}
    ]);
    expect(tree.flatten({}).length, 1);
    expect(tree.flatten({'1', '2'}).where((e) => !e.$3).last.$2, 2);
    expect(tree.flatten({}, (t) => t['taskId'] == '3').where((e) => !e.$3),
        hasLength(3));
    expect(tree.descendants('1'), {'1', '2', '3'});
  });
  testWidgets(
      'expand/collapse subtasks, select two and apply dispatch template',
      (t) async {
    final s = await setup(t, const TasksPage());
    expect(find.text('完成接口评审'), findsNothing);
    await t.tap(find.text('全部展开'));
    await t.pumpAndSettle();
    expect(find.text('完成接口评审'), findsOneWidget);
    await t.longPress(find.text('移动端首版交付'));
    await t.pumpAndSettle();
    await t.ensureVisible(find.text('完成接口评审'));
    await t.pumpAndSettle();
    await t.tap(find.text('完成接口评审'));
    await t.pumpAndSettle();
    await t.tap(find.text('套用模板'));
    await t.pumpAndSettle();
    await t.tap(find.textContaining('快速交付'));
    await t.pumpAndSettle();
    expect(s.tasks.where((a) => a['dispatchPolicyTemplateId'] == 'quick'),
        hasLength(2));
    await t.tap(find.text('全部折叠'));
    await t.pumpAndSettle();
    expect(find.text('完成接口评审'), findsNothing);
  });
  testWidgets('detail edits template and stage model pool', (t) async {
    final s = await setup(t, const TaskDetail('t1'));
    await t.ensureVisible(find.text('调度策略模板'));
    await t.tap(find.text('调度策略模板'));
    await t.pumpAndSettle();
    await t.tap(find.textContaining('快速交付'));
    await t.pumpAndSettle();
    expect(s.tasks.first['dispatchPolicyTemplateId'], 'quick');
    final pool = find.text('模型池');
    await t.scrollUntilVisible(pool, 260,
        scrollable: find.byType(Scrollable).first);
    await t.pumpAndSettle();
    await t.tap(pool);
    await t.pumpAndSettle();
    await t.tap(find.textContaining('只读审阅'));
    await t.pumpAndSettle();
    expect(s.tasks.first['poolId'], 'review');
  });
}
