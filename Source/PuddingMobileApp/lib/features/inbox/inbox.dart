import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import '../../app/state.dart';
import '../../app/theme.dart';
import 'approval.dart';
import 'question.dart';
import 'stage.dart';

class InboxPage extends ConsumerStatefulWidget {
  final String? id, kind;
  const InboxPage({super.key, this.id, this.kind});
  @override
  ConsumerState<InboxPage> createState() => _InboxPageState();
}

class _InboxPageState extends ConsumerState<InboxPage> {
  String filter = '全部';
  @override
  void initState() {
    super.initState();
    if (widget.kind == 'question') {
      WidgetsBinding.instance.addPostFrameCallback((_) async {
        if (!mounted) {
          return;
        }
        final s = ref.read(mobile);
        await attempt(context, () async {
          final q = await s.api.question(widget.id!);
          if (mounted &&
              !s.wasResolved(widget.id!) &&
              q['status'] == 'pending') {
            s.inbox['questions'] = [
              q,
              ...s.inbox.list('questions').where((v) => itemId(v) != widget.id)
            ];
            s.changed();
          }
        });
      });
    }
  }

  @override
  Widget build(BuildContext c) {
    final s = ref.watch(mobile), id = widget.id;
    final approvals = s.inbox.list('approvals');
    final grouped = {
      '高危审批': approvals.where((a) => a['riskLevel'] == 'high'),
      '智能体提问': s.inbox.list('questions'),
      '常规审批': approvals.where((a) => a['riskLevel'] != 'high'),
      '阶段确认': s.inbox.list('taskConfirmations'),
      '异常受阻': s.inbox.list('blockedAlerts')
    };
    final displayed = [
      for (final e in grouped.entries)
        if (filter == '全部' || filter == e.key)
          for (final m in e.value)
            if (id == null || id == itemId(m)) (e.key, m)
    ];
    return RefreshIndicator(
        onRefresh: s.refresh,
        child: ListView(
            padding: const EdgeInsets.fromLTRB(14, 0, 14, 24),
            physics: const AlwaysScrollableScrollPhysics(),
            children: [
              if (id == null) ...[
                Heading('待我处理 · ${s.pendingItems.length}',
                    trailing: TextButton.icon(
                        icon: const Icon(Icons.tune),
                        label: Text(filter),
                        onPressed: () async {
                          final selected = await choose(c, '待办类型', {
                            '全部': '全部',
                            for (final k in grouped.keys)
                              k: '$k · ${grouped[k]!.length}'
                          });
                          if (selected != null && mounted) {
                            setState(() => filter = selected);
                          }
                        })),
                if (filter == '全部')
                  for (final h in s.hotspots) AutoRuleSuggestionBanner(s, h)
              ] else
                Align(
                    alignment: Alignment.centerLeft,
                    child: TextButton.icon(
                        icon: const Icon(Icons.arrow_back),
                        label: const Text('全部待办'),
                        onPressed: () => c.go('/inbox'))),
              if (displayed.isEmpty)
                Retry(id == null ? '当前没有待办，下拉可刷新' : '这条待办已处理或暂不可用', s.refresh),
              for (final (kind, m) in displayed)
                KeyedSubtree(
                    key: ValueKey(itemId(m)),
                    child: switch (kind) {
                      '智能体提问' => AskUserQuestionCard(m),
                      '阶段确认' => StageConfirmCard(m, s),
                      '异常受阻' => Card(
                          child: ListTile(
                              leading: const Icon(Icons.pause_circle_outline),
                              title: Text(m.str('title')),
                              trailing: const Text('查看任务'),
                              onTap: () =>
                                  c.go('/tasks/${esc(m.str("taskId"))}'))),
                      _ => ApprovalDecisionCard(m)
                    })
            ]));
  }
}
