import 'package:material_ui/material_ui.dart';
import 'package:flutter/services.dart';
import 'package:flutter_markdown/flutter_markdown.dart';
import '../../app/state.dart';
import '../../app/theme.dart';

class Message extends StatelessWidget {
  final Json data;
  const Message(this.data, {super.key});
  @override
  Widget build(BuildContext c) {
    final mine = data['role'] == 'user';
    final text = data.str('preview', data.str('content', data.str('text')));
    final lines =
        text.replaceAll(String.fromCharCode(96) * 3, '~~~').split('~~~');
    return Align(
        alignment: mine ? Alignment.centerRight : Alignment.centerLeft,
        child: Container(
            constraints:
                BoxConstraints(maxWidth: MediaQuery.sizeOf(c).width * .87),
            margin: const EdgeInsets.symmetric(vertical: 6),
            padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
            decoration: BoxDecoration(
                color: mine
                    ? Theme.of(c).colorScheme.primaryContainer
                    : Theme.of(c).cardTheme.color,
                borderRadius: BorderRadius.circular(16)),
            child: Column(
                mainAxisSize: MainAxisSize.min,
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  for (final k in ['thinking', 'tool'])
                    if (data[k] != null)
                      ExpansionTile(
                          tilePadding: EdgeInsets.zero,
                          title: Text(k == 'tool' ? '工具调用' : '思考过程'),
                          children: [SelectableText(data.str(k))]),
                  for (final (i, block) in lines.indexed)
                    if (block.trim().isNotEmpty) ...[
                      if (i.isOdd || block.contains('|---'))
                        Row(children: [
                          Expanded(
                              child: SingleChildScrollView(
                                  scrollDirection: Axis.horizontal,
                                  child: i.isOdd
                                      ? SelectableText(block.trim(),
                                          style: const TextStyle(
                                              fontFamily: 'monospace'))
                                      : SizedBox(
                                          width: 560,
                                          child: MarkdownBody(data: block)))),
                          IconButton(
                              tooltip: '复制',
                              onPressed: () {
                                Clipboard.setData(ClipboardData(
                                    text: i.isOdd
                                        ? block.split('\n').skip(1).join('\n')
                                        : block));
                                toast(c, '已复制');
                              },
                              icon: const Icon(Icons.copy, size: 17))
                        ])
                      else
                        MarkdownBody(data: block.trim(), selectable: true),
                    ],
                  if (data['queued'] == true) const Tag('已进入智能体消息队列')
                ])));
  }
}
