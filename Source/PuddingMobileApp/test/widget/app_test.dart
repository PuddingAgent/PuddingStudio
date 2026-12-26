import 'dart:convert';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:material_ui/material_ui.dart';
import 'package:pudding_mobile/app/app.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/mock/backend.dart';
import 'package:pudding_mobile/core/storage/cache.dart';

void main() {
  testWidgets(
    'development switch is off by default and restores HTTPS when disabled',
    (t) async {
      final s = MobileState(CacheStore());
      await t.pumpWidget(
        ProviderScope(
          overrides: [mobile.overrideWith((_) => s)],
          child: const PuddingApp(),
        ),
      );
      await t.pumpAndSettle();
      expect(find.text(defaultServer), findsOneWidget);
      await t.ensureVisible(find.text('开发模式'));
      await t.tap(find.text('开发模式'));
      await t.pumpAndSettle();
      expect(find.textContaining('未加密'), findsOneWidget);
      expect(find.text('http://127.0.0.1:'), findsOneWidget);
      await t.tap(find.text('开发模式'));
      await t.pumpAndSettle();
      expect(find.text(defaultServer), findsOneWidget);
      await t.pumpWidget(const SizedBox.shrink());
    },
  );

  testWidgets('Mock scanner previews the login and confirms or rejects locally',
      (t) async {
    t.view.physicalSize = const Size(390, 844);
    t.view.devicePixelRatio = 1;
    addTearDown(t.view.reset);
    final state = MobileState(CacheStore());
    await state.useMock();
    final mock = state.backend! as FullMockBackendRepository;
    await t.pumpWidget(ProviderScope(
        overrides: [mobile.overrideWith((_) => state)],
        child: const PuddingApp()));
    await t.pumpAndSettle();
    Future<void> tap(String label) async {
      await t.tap(find.text(label));
      await t.pumpAndSettle();
    }

    await tap('我的');
    await tap('扫一扫');
    expect(find.text('模拟网页登录'), findsOneWidget);
    expect(find.text('登录地址 · 192.0.2.18'), findsOneWidget);
    expect(find.text('浏览器 · Edge · Windows 11'), findsOneWidget);
    await tap('确认登录');
    expect(mock.loginStatus, 'pending');
    await tap('模拟验证通过');
    expect(mock.loginStatus, 'confirmed');
    await tap('扫一扫');
    await tap('拒绝登录');
    expect(mock.loginStatus, 'rejected');
    expect(state.mock, isTrue);
    await t.pumpWidget(const SizedBox.shrink());
    await t.pumpAndSettle();
  });

  testWidgets(
      'phone starts on live, enters mock, opens four tabs and handles deep links',
      (t) async {
    t.view.physicalSize = const Size(390, 844);
    t.view.devicePixelRatio = 1;
    addTearDown(t.view.reset);
    final s = MobileState(CacheStore());
    await t.pumpWidget(ProviderScope(
        overrides: [mobile.overrideWith((_) => s)], child: const PuddingApp()));
    await t.pumpAndSettle();
    expect(find.text(defaultServer), findsOneWidget);
    await t.tap(find.text('本地仿真模式（Mock）'));
    await t.pumpAndSettle();
    expect(s.mode, DataSourceMode.mock);
    expect(s.prefs['level'], 'muted');
    expect(find.text('待我处理 · 6'), findsOneWidget);
    await t.tap(find.text('静音'));
    await t.pumpAndSettle();
    for (final name in levels.values) {
      expect(find.text(name), findsOneWidget);
    }
    await t.tap(find.text('智能提醒'));
    await t.pumpAndSettle();
    expect(s.prefs['level'], 'smart');
    await t.tap(find.text('对话'));
    await t.pumpAndSettle();
    await t.tap(find.text('架构助手'));
    await t.pumpAndSettle();
    expect(find.byTooltip('发送'), findsOneWidget);
    expect(find.text('提交回答'), findsWidgets);
    await t.tap(find.text('任务管理'));
    await t.pumpAndSettle();
    expect(find.text('新建任务'), findsOneWidget);
    await t.tap(find.text('我的'));
    await t.pumpAndSettle();
    expect(find.text('我的与设备'), findsOneWidget);
    s.open(jsonEncode({'link': '/inbox/question/q1', 'ws': 'default'}));
    await t.pumpAndSettle();
    expect(find.text('确认模型池写入策略'), findsOneWidget);
    s.open(jsonEncode({'link': '/inbox/approval/a2', 'ws': 'default'}));
    await t.pumpAndSettle();
    expect(find.byKey(const ValueKey('risk-slide')), findsOneWidget);
    s.resolve('a2');
    await t.pumpAndSettle();
    expect(find.byKey(const ValueKey('risk-slide')), findsNothing);
    s.switchWorkspace('mobile-lab');
    await t.pumpAndSettle();
    expect(s.pendingItems.length, 6);
    await t.pumpWidget(const SizedBox.shrink());
    await t.pumpAndSettle();
  });
}
