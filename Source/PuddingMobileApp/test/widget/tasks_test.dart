import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/storage/cache.dart';
import 'package:pudding_mobile/features/tasks/tasks.dart';
import 'package:pudding_mobile/features/tasks/detail.dart';
import 'package:pudding_mobile/features/tasks/tree.dart';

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
