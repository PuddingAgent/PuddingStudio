import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../features/onboarding/connect.dart';
import '../features/chat/chat.dart';
import '../features/tasks/tasks.dart';
import '../features/settings/settings.dart';
import '../features/tasks/detail.dart';
import '../features/inbox/inbox.dart';
import 'state.dart';
import 'theme.dart';

GoRouter makeRouter(MobileState state) => GoRouter(
      initialLocation: state.ready ? '/inbox' : '/connect',
      routes: [
        GoRoute(path: '/connect', builder: (_, _) => const ConnectPage()),
        StatefulShellRoute.indexedStack(
          builder: (_, _, shell) => Shell(shell),
          branches: [
            StatefulShellBranch(routes: [
              GoRoute(
                  path: '/inbox',
                  builder: (_, _) => const InboxPage(),
                  routes: [
                    GoRoute(
                        path: ':kind/:id',
                        builder: (_, r) => InboxPage(
                            kind: r.pathParameters['kind'],
                            id: r.pathParameters['id']))
                  ])
            ]),
            StatefulShellBranch(routes: [
              GoRoute(
                  path: '/chat',
                  builder: (_, _) => const AgentsPage(),
                  routes: [
                    GoRoute(
                        path: ':agentId',
                        builder: (_, r) => ChatRoomPage(
                            r.pathParameters['agentId']!,
                            key: ValueKey(r.pathParameters['agentId'])))
                  ])
            ]),
            StatefulShellBranch(routes: [
              GoRoute(
                  path: '/tasks',
                  builder: (_, _) => const TasksPage(),
                  routes: [
                    GoRoute(
                        path: ':id',
                        builder: (_, r) => TaskDetail(r.pathParameters['id']!,
                            key: ValueKey(r.pathParameters['id'])))
                  ])
            ]),
            StatefulShellBranch(routes: [
              GoRoute(path: '/me', builder: (_, _) => const SettingsPage())
            ]),
          ],
        ),
      ],
    );

class Shell extends ConsumerWidget {
  final StatefulNavigationShell shell;
  const Shell(this.shell, {super.key});
  @override
  Widget build(BuildContext c, WidgetRef ref) {
    final s = ref.watch(mobile);
    final count = s.pendingItems.length;
    return Scaffold(
      appBar: AppBar(
        toolbarHeight: 52,
        titleSpacing: 10,
        title: Row(
          children: [
            Flexible(
              child: TextButton.icon(
                icon: const Icon(Icons.layers_outlined, size: 18),
                label: Text('${s.ws} ▾', overflow: TextOverflow.ellipsis),
                onPressed: () async {
                  final value = await choose(c, '切换工作区', {
                    for (final w in s.spaces)
                      w.str('workspaceId'): w.str('name', w.str('workspaceId')),
                  });
                  if (value != null && s.ws != value) {
                    s.switchWorkspace(value);
                  }
                },
              ),
            ),
            const SizedBox(width: 6),
            Icon(
              Icons.circle,
              size: 8,
              color:
                  s.mock || s.connection == '已连' ? Colors.teal : Colors.orange,
            ),
            const SizedBox(width: 5),
            Text(
              s.connection == '已连' ? '已连 · 手机接管' : s.connection,
              style: Theme.of(c).textTheme.labelMedium,
            ),
          ],
        ),
        actions: [
          TextButton.icon(
            icon: const Icon(Icons.notifications_none, size: 21),
            label: Text(
              s.muted
                  ? '静音'
                  : const {
                        'muted': '静音',
                        'attention_only': '重要',
                        'smart': '智能',
                        'verbose': '详细',
                      }[s.prefs['level']] ??
                      '静音',
            ),
            onPressed: () => reminders(c, s),
          ),
        ],
      ),
      body: SafeArea(
        top: false,
        child: Column(
          children: [
            if (!s.mock && s.server.development)
              Text(
                '开发模式 · ${s.server.url} · 未加密',
                style: TextStyle(color: Theme.of(c).colorScheme.error),
              ),
            if (s.error != null) Retry(s.error!, s.refresh),
            Expanded(child: shell),
          ],
        ),
      ),
      bottomNavigationBar: NavigationBar(
        selectedIndex: shell.currentIndex,
        onDestinationSelected: (i) {
          shell.goBranch(i, initialLocation: i == shell.currentIndex);
          s.focusTab(i);
        },
        destinations: [
          NavigationDestination(
            icon: Badge.count(
              count: count,
              isLabelVisible: count > 0,
              child: const Icon(Icons.inbox_outlined),
            ),
            label: '待我处理',
          ),
          const NavigationDestination(
            icon: Icon(Icons.forum_outlined),
            label: '对话',
          ),
          const NavigationDestination(
            icon: Icon(Icons.account_tree_outlined),
            label: '任务管理',
          ),
          const NavigationDestination(
            icon: Icon(Icons.person_outline),
            label: '我的',
          ),
        ],
      ),
    );
  }
}

Future<void> reminders(BuildContext c, MobileState s) async {
  final choice = await choose(c, '提醒级别', {
    ...levels,
    'hour': s.muted ? '取消临时静音' : '静音 1 小时',
    'settings': '打开免打扰设置',
  });
  if (!c.mounted || choice == null) {
    return;
  }
  if (choice == 'settings') {
    c.go('/me');
    return;
  }
  if (choice == 'hour') {
    s.setting(
      'muteUntil',
      s.muted
          ? null
          : DateTime.now()
              .toUtc()
              .add(const Duration(hours: 1))
              .toIso8601String(),
    );
    return;
  }
  await attempt(c, () async {
    await s.preferences({'level': choice});
    s.setting('muteUntil', null);
  });
}
