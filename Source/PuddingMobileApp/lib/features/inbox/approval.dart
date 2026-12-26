import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import '../../app/state.dart';
import '../../app/theme.dart';

class ApprovalDecisionCard extends ConsumerStatefulWidget {
  final Json card;
  const ApprovalDecisionCard(this.card, {super.key});
  @override
  ConsumerState<ApprovalDecisionCard> createState() => _ApprovalState();
}

class _ApprovalState extends ConsumerState<ApprovalDecisionCard> {
  Json get a => widget.card;
  bool get high => a.str('riskLevel') == 'high';
  String comment = '', choice = 'once';
  bool suggest = false, sending = false;
  double slide = 0;
  String? error;
  Map<String, String> get choices => {
        'once': '允许（本次）',
        '15': '允许 15 分钟',
        '30': '允许 30 分钟',
        '60': '允许 60 分钟',
        if (a.str('taskId').isNotEmpty) 'task': '当前任务内'
      };
  Future<void> send(String value, {bool dragged = false}) async {
    if (sending || high && value != 'reject' && !dragged) {
      return;
    }
    final s = ref.read(mobile),
        id = itemId(a),
        source = ref.read(mobile).backend!;
    if (!s.decisionsInFlight.add(id)) {
      return;
    }
    final gen = s.epoch;
    setState(() {
      sending = true;
      error = null;
      slide = 0;
    });
    try {
      if (high &&
          value != 'reject' &&
          s.settings['verifyRisk'] != false &&
          !await s.biometric.verify()) {
        throw const Problem('未通过生物识别，请重新滑动确认');
      }
      if (!mounted ||
          s.epoch != gen ||
          s.locked ||
          s.backend != source ||
          !s.pendingItems.any((m) => itemId(m) == id)) {
        return;
      }
      await source.decide(
          a,
          Decision(
              id,
              value == 'once'
                  ? 'approve'
                  : value == 'reject'
                      ? 'reject'
                      : 'approve_lease',
              comment: comment,
              suggest: !high && suggest,
              minutes: int.tryParse(value)));
      if (mounted) {
        toast(context, value == 'reject' ? '已拒绝' : '已允许');
        s.resolve(id);
      }
    } on Resolved catch (e) {
      if (mounted) {
        toast(context, e.message);
        s.resolve(id);
      }
    } catch (e) {
      if (mounted) {
        setState(() => error = explain(e));
      }
    } finally {
      if (gen == s.epoch) {
        s.decisionsInFlight.remove(id);
      }
      if (mounted) {
        setState(() => sending = false);
      }
    }
  }

  Future<void> lease() async {
    final values = choices;
    if (!high) {
      values.remove('once');
    }
    final selected = await choose(context, '允许范围', values);
    if (selected == null || !mounted) {
      return;
    }
    if (high) {
      setState(() => choice = selected);
    } else {
      await send(selected);
    }
  }

  @override
  Widget build(BuildContext c) {
    final color = high
        ? Theme.of(c).colorScheme.error
        : Theme.of(c).brightness == Brightness.dark
            ? Colors.amber
            : Colors.brown;
    return Panel([
      Align(
          alignment: Alignment.centerLeft,
          child: Tag(high ? '高危审批 · 需右滑与身份确认' : '常规审批', color: color)),
      Heading(a.str('summary', a.str('toolName'))),
      Text('${a.str("agentName")} · ${a.str("toolName")} · ${a.str("scope")}'),
      ExpansionTile(
          tilePadding: EdgeInsets.zero,
          title: const Text('展开命令与上下文'),
          children: [
            SelectableText(a.str('command', a.str('arguments'))),
            Wrap(children: [
              if (a['taskId'] != null)
                TextButton(
                    onPressed: () => c.go('/tasks/${esc(a.str("taskId"))}'),
                    child: const Text('关联任务')),
              if (a['agentId'] != null)
                TextButton(
                    onPressed: () => c.go('/chat/${esc(a.str("agentId"))}'),
                    child: const Text('查看对话'))
            ])
          ]),
      TextField(
          enabled: !sending,
          minLines: 1,
          maxLines: 4,
          decoration: const InputDecoration(hintText: '可选：给智能体的补充说明或拒绝理由'),
          onChanged: (v) => comment = v),
      if (!high)
        CheckboxListTile(
            contentPadding: EdgeInsets.zero,
            value: suggest,
            onChanged: (v) => setState(() => suggest = v!),
            title: const Text('建议加入自动审批规则')),
      if (error != null)
        Padding(
            padding: const EdgeInsets.only(top: 10),
            child: Text(error!, style: TextStyle(color: color))),
      const SizedBox(height: 8),
      Wrap(spacing: 6, alignment: WrapAlignment.end, children: [
        TextButton(
            onPressed: sending ? null : () => send('reject'),
            child: const Text('拒绝')),
        OutlinedButton.icon(
            onPressed: sending ? null : lease,
            label: Text(high ? choices[choice]! : '临时允许'),
            icon: const Icon(Icons.expand_more, size: 16)),
        if (!high)
          FilledButton(
              onPressed: sending ? null : () => send('once'),
              child: const Text('允许（本次）'))
      ]),
      if (high)
        LayoutBuilder(builder: (c, b) {
          final extent = b.maxWidth - 52;
          return GestureDetector(
              key: const ValueKey('risk-slide'),
              behavior: HitTestBehavior.opaque,
              onHorizontalDragStart: (d) {
                slide = d.localPosition.dx <= 56 ? 0 : -1;
              },
              onHorizontalDragUpdate: (d) {
                if (slide >= 0 && !sending) {
                  setState(() => slide = (slide + d.delta.dx).clamp(0, extent));
                }
              },
              onHorizontalDragCancel: () => setState(() => slide = 0),
              onHorizontalDragEnd: (_) {
                if (slide >= extent * .9) {
                  send(choice, dragged: true);
                } else {
                  setState(() => slide = 0);
                }
              },
              child: Container(
                  height: 52,
                  decoration: BoxDecoration(
                      color: color.withValues(alpha: .1),
                      borderRadius: BorderRadius.circular(28)),
                  child: Stack(alignment: Alignment.center, children: [
                    Text(sending ? '正在验证…' : '向右滑动确认允许',
                        style: TextStyle(
                            color: color, fontWeight: FontWeight.bold)),
                    Positioned(
                        left: slide.clamp(0, extent) + 3,
                        child: CircleAvatar(
                            backgroundColor: color,
                            radius: 23,
                            child: Icon(Icons.double_arrow,
                                color: Theme.of(c).colorScheme.onError)))
                  ])));
        })
    ]);
  }
}

class AutoRuleSuggestionBanner extends StatelessWidget {
  final MobileState state;
  final Json rule;
  const AutoRuleSuggestionBanner(this.state, this.rule, {super.key});
  @override
  Widget build(BuildContext c) {
    final details = '${rule.str("toolName")} · ${rule.str("scope")}';
    return Panel([
      const Row(children: [
        Icon(Icons.lightbulb_outline),
        SizedBox(width: 6),
        Text('自动审批可优化', style: TextStyle(fontWeight: FontWeight.bold))
      ]),
      Text('$details\n过去 24 小时已打扰你 ${rule["count"]} 次'),
      Wrap(alignment: WrapAlignment.end, children: [
        TextButton(
            onPressed: () => state.setting('ignored',
                [...state.settings.strings('ignored'), rule['hotspotId']]),
            child: const Text('忽略')),
        FilledButton.tonal(
            onPressed: () async {
              if (!await confirm(
                      c, '添加自动审批规则？', '仅允许以下范围的同类操作自动通过。\n$details') ||
                  !c.mounted) {
                return;
              }
              await attempt(c, () async {
                await state.api.post('/api/approval-rules/promote',
                    {'hotspotId': rule['hotspotId'], 'scope': rule['scope']},
                    sensitive: true);
                await state.refresh();
              }, success: '规则已添加');
            },
            child: const Text('查看并一键放行'))
      ])
    ], color: Theme.of(c).colorScheme.secondaryContainer);
  }
}
