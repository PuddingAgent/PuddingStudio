import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/storage/cache.dart';
import 'package:pudding_mobile/core/mock/backend.dart';
import 'package:pudding_mobile/core/auth/device.dart';
import 'package:pudding_mobile/features/inbox/approval.dart';
import 'package:pudding_mobile/features/inbox/question.dart';

class Guard extends BiometricGuard {
  int calls = 0;
  bool accept = false;
  @override
  Future<bool> verify({bool appLock = false, bool webLogin = false}) async {
    calls++;
    return accept;
  }
}

void main() {
  late MobileState state;
  late FullMockBackendRepository mock;
  late Guard guard;
  setUp(() async {
    guard = Guard();
    state = MobileState(CacheStore(), guard: guard);
    await state.useMock();
    await state.refresh();
    mock = state.backend! as FullMockBackendRepository;
  });
  tearDown(() {
    if (!state.events.isClosed) {
      state.dispose();
    }
  });
  Future<void> render(WidgetTester t, Widget child) async {
    await t.pumpWidget(ProviderScope(
        overrides: [mobile.overrideWith((_) => state)],
        child: MaterialApp(
            home: Scaffold(body: SingleChildScrollView(child: child)))));
    await t.pumpAndSettle();
  }

  test('single, multi, free text and overall override assemble correctly', () {
    final card = state.inbox.list('questions').first;
    expect(() => composeAnswer(card, {}), throwsA(isA<Problem>()));
    final answer = composeAnswer(card, {
      'scope': {
        'ids': ['both']
      },
      'channels': {
        'ids': ['app', 'feishu'],
        'other': true,
        'otherText': '邮件'
      },
      'remarks': {'text': '今晚'}
    });
    expect(answer.list('answers')[1]['otherText'], '邮件');
    expect(answer.list('answers').last['freeText'], '今晚');
    expect(composeAnswer(card, {'overall': '重新调研'})['answers'], isEmpty);
  });
  testWidgets(
      'other answer persists and is delivered once to the original conversation',
      (t) async {
    await render(t, AskUserQuestionCard(state.inbox.list('questions').first));
    final other = find.text('其他（输入我的意见）');
    await t.ensureVisible(other);
    await t.tap(other);
    await t.pumpAndSettle();
    await t.enterText(find.byKey(const ValueKey('other-scope')), '只读审阅');
    expect(state.read('answer:q1'), isNotNull);
    final submit = find.text('提交回答');
    await t.ensureVisible(submit);
    await t.pumpAndSettle();
    await t.tap(submit);
    await t.pumpAndSettle();
    expect(state.inbox.list('questions').length, 1);
    expect(mock.history('default-atlas').where((m) => m['preview'] == '只读审阅'),
        hasLength(1));
    expect(state.read('answer:q1'), isNull);
  });
  testWidgets(
      'high risk resists taps, short swipes, failed biometrics and offline replay',
      (t) async {
    await render(t, ApprovalDecisionCard(state.inbox.list('approvals').last));
    final slider = find.byKey(const ValueKey('risk-slide'));
    Future<void> swipe(double dx) async {
      await t.dragFrom(
          t.getTopLeft(slider) + const Offset(16, 20), Offset(dx, 0));
      await t.pumpAndSettle();
    }

    await t.tap(slider);
    await swipe(80);
    expect(guard.calls, 0);
    await swipe(790);
    expect(guard.calls, 1);
    expect(mock.decisions, isEmpty);
    guard.accept = true;
    mock.offline = true;
    await swipe(790);
    expect(find.text(offlineApproval), findsOneWidget);
    mock.offline = false;
    await t.pump(const Duration(seconds: 5));
    expect(mock.decisions, isEmpty);
    await swipe(790);
    expect(mock.decisions.single['decision'], 'approve');
  });
  testWidgets('lease + comment + suggestion opt-in', (t) async {
    await render(t, ApprovalDecisionCard(state.inbox.list('approvals').first));
    await t.enterText(find.byType(TextField), '仅在本目录');
    await t.tap(find.text('建议加入自动审批规则'));
    await t.tap(find.text('临时允许'));
    await t.pumpAndSettle();
    await t.tap(find.text('允许 30 分钟'));
    await t.pumpAndSettle();
    expect(mock.decisions.single, containsPair('leaseMinutes', 30));
    expect(mock.decisions.single['suggestAutoRule'], true);
    expect(mock.decisions.single['comment'], '仅在本目录');
  });
}
