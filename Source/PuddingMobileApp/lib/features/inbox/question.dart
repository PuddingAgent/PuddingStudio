import 'package:material_ui/material_ui.dart';
import 'package:flutter_markdown/flutter_markdown.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:photo_view/photo_view.dart';
import '../../app/state.dart';
import '../../app/theme.dart';

Json composeAnswer(Json card, Json draft) {
  final override = draft.str('overall').trim();
  final answers = <Json>[];
  if (override.isEmpty) {
    for (final q in card.list('questions')) {
      final id = q.str('id'), v = draft.nested(q.str('id'));
      final ids = v.strings('ids');
      final text = v.str('text').trim(),
          other = v['other'] == true ? v.str('otherText').trim() : '';
      final free = q['kind'] == 'free_text';
      if (v['other'] == true && other.isEmpty) {
        throw Problem('请填写「${q["prompt"]}」的其他意见');
      }
      if (q['required'] == true &&
          (free ? text.isEmpty : ids.isEmpty && other.isEmpty)) {
        throw Problem('请回答「${q["prompt"]}」或输入总体意见');
      }
      answers.add({
        'questionId': id,
        if (free) 'freeText': text,
        if (!free) ...{
          'selectedOptionIds': ids,
          'otherText': other.isEmpty ? null : other
        }
      });
    }
  }
  return {
    'answers': answers,
    'overrideFeedback': override.isEmpty ? null : override,
    'idempotencyKey': draft['key'] ?? uid()
  };
}

class AskUserQuestionCard extends ConsumerStatefulWidget {
  final Json card;
  const AskUserQuestionCard(this.card, {super.key});
  @override
  ConsumerState<AskUserQuestionCard> createState() => _QuestionState();
}

class _QuestionState extends ConsumerState<AskUserQuestionCard> {
  Json get card => widget.card;
  String get key => 'answer:${itemId(card)}';
  late final Json draft = obj(ref.read(mobile).read(key));
  bool sending = false;
  String? error;
  void save(String k, Object v) {
    draft[k] = v;
    draft['key'] = uid();
    ref.read(mobile).write(key, draft);
    setState(() => error = null);
  }

  Future<void> submit() async {
    if (sending) {
      return;
    }
    final s = ref.read(mobile), gen = ref.read(mobile).epoch;
    final id = itemId(card), name = card.str('agentName');
    try {
      final body = composeAnswer(card, draft);
      draft['key'] = body['idempotencyKey'];
      s.write(key, draft);
      setState(() => sending = true);
      final result = await s.api.answer(id, body);
      if (gen != s.epoch) {
        return;
      }
      s.write(key, null);
      s.events.add(
          MobileEvent(uid(), 'answer.delivered', s.ws, DateTime.now(), card));
      if (mounted) {
        toast(
            context,
            result['deliveryState'] == 'queued'
                ? '$name 正在忙碌，回复已按序排队，当前轮结束后自动处理'
                : '已回复并唤醒 $name 开启新回合',
            label: '去对话查看',
            action: () =>
                s.navigate?.call('/chat/${esc(card.str("agentId"))}'));
      }
      s.resolve(id);
    } on Resolved catch (e) {
      if (mounted) {
        toast(context, e.message);
        s.resolve(id);
        s.write(key, null);
      }
    } catch (e) {
      if (mounted) {
        setState(() => error = explain(e));
      }
    } finally {
      if (mounted) {
        setState(() => sending = false);
      }
    }
  }

  Widget question(Json q) {
    final id = q.str('id'),
        free = q['kind'] == 'free_text',
        multi = q['kind'] == 'multi_select';
    final v = draft.nested(id), ids = draft.nested(id).strings('ids');
    final options = q.list('options')
      ..sort((a, b) =>
          (b['recommended'] == true ? 1 : 0) -
          (a['recommended'] == true ? 1 : 0));
    void toggle(String? option) {
      if (option == null) {
        v['other'] = v['other'] != true;
        if (!multi) {
          ids.clear();
        }
      } else if (multi) {
        if (!ids.remove(option)) {
          ids.add(option);
        }
      } else {
        v['other'] = false;
        ids
          ..clear()
          ..add(option);
      }
      v['ids'] = ids;
      save(id, v);
    }

    Widget row(String? option, String label, bool recommended) {
      final checked =
          option == null ? v['other'] == true : ids.contains(option);
      return ListTile(
          key: ValueKey('$id-$option'),
          onTap: () => toggle(option),
          dense: true,
          contentPadding: EdgeInsets.zero,
          minLeadingWidth: 22,
          leading: Icon(
              multi
                  ? (checked ? Icons.check_box : Icons.check_box_outline_blank)
                  : (checked
                      ? Icons.radio_button_checked
                      : Icons.radio_button_off),
              color: checked ? Theme.of(context).colorScheme.primary : null),
          title: Text(label),
          trailing: recommended ? const Tag('推荐') : null);
    }

    return Column(crossAxisAlignment: CrossAxisAlignment.stretch, children: [
      const SizedBox(height: 18),
      Text('${q["prompt"]} · ${q["required"] == true ? "必填" : "选填"}',
          style: const TextStyle(fontWeight: FontWeight.w700)),
      if (free)
        TextFormField(
            initialValue: v.str('text'),
            minLines: 2,
            maxLines: 5,
            decoration: InputDecoration(hintText: q.str('placeholder')),
            onChanged: (t) => save(id, v..['text'] = t))
      else ...[
        for (final o in options)
          row(o.str('id'), o.str('label'), o['recommended'] == true),
        row(null, multi ? '其他（补充我的意见）' : '其他（输入我的意见）', false),
        if (v['other'] == true)
          TextFormField(
              key: ValueKey('other-$id'),
              initialValue: v.str('otherText'),
              minLines: 2,
              maxLines: 5,
              decoration: const InputDecoration(hintText: '请输入你的意见'),
              onChanged: (t) => save(id, v..['otherText'] = t))
      ]
    ]);
  }

  @override
  Widget build(BuildContext c) {
    final created =
        DateTime.tryParse(card.str('createdAtUtc')) ?? DateTime.now();
    return Panel([
      Wrap(
          spacing: 8,
          runSpacing: 6,
          crossAxisAlignment: WrapCrossAlignment.center,
          children: [
            const CircleAvatar(
                radius: 14, child: Icon(Icons.auto_awesome, size: 16)),
            Text(card.str('agentName')),
            Tag(card.str('agentSourceKind', 'api').toUpperCase()),
            Text(
                '${card.str("workspaceId")} · ${DateTime.now().difference(created).inMinutes} 分钟前',
                style: Theme.of(c).textTheme.labelSmall)
          ]),
      Heading(card.str('title')),
      MarkdownBody(data: card.str('description')),
      if (card.list('images').isNotEmpty)
        SingleChildScrollView(
            scrollDirection: Axis.horizontal,
            child: Row(children: [
              for (final i in card.list('images')) _Preview(i, ref.read(mobile))
            ])),
      for (final q in card.list('questions')) question(q),
      ExpansionTile(
          tilePadding: EdgeInsets.zero,
          initiallyExpanded: draft.str('overall').isNotEmpty,
          title: const Text('对以上选项均不满意？直接输入我的总体意见',
              style: TextStyle(fontSize: 14)),
          children: [
            TextFormField(
                key: const ValueKey('overall'),
                initialValue: draft.str('overall'),
                minLines: 2,
                maxLines: 6,
                decoration: const InputDecoration(hintText: '填写后将替代以上所有答案'),
                onChanged: (v) => save('overall', v))
          ]),
      if (error != null) Retry(error!, submit),
      const SizedBox(height: 12),
      FilledButton(
          onPressed: sending ? null : submit,
          child: Text(sending ? '正在回投并唤醒 ${card["agentName"]}…' : '提交回答'))
    ]);
  }
}

class _Preview extends StatefulWidget {
  final Json image;
  final MobileState state;
  const _Preview(this.image, this.state);
  @override
  State<_Preview> createState() => _PreviewState();
}

class _PreviewState extends State<_Preview> {
  Future<MemoryImage>? load;
  @override
  void initState() {
    super.initState();
    if (!widget.state.mock) {
      load = widget.state.backend!
          .image(widget.image.str('url'))
          .then(MemoryImage.new);
    }
  }

  @override
  Widget build(BuildContext c) {
    final mock = widget.state.mock;
    return FutureBuilder(
        future: load,
        builder: (c, snap) {
          final image = snap.data;
          if (snap.hasError) {
            return TextButton(
                onPressed: () => setState(() => load = widget.state.backend!
                    .image(widget.image.str('url'))
                    .then(MemoryImage.new)),
                child: const Text('附图加载失败，重试'));
          }
          if (!mock && image == null) {
            return const Text('加载附图…');
          }
          const sample = ColoredBox(
              color: Color(0xff123b34),
              child: SizedBox(
                  width: 310,
                  height: 170,
                  child: Center(
                      child: Text(
                          '工作区  /  模型池\n\n调研   →   只读审阅   2 个模型\n编码   →   编码优先   3 个模型',
                          style:
                              TextStyle(color: Colors.white, fontSize: 16)))));
          return InkWell(
              onTap: () => Navigator.push<void>(
                  c,
                  MaterialPageRoute(
                      builder: (c) => Scaffold(
                          backgroundColor: Colors.black,
                          appBar:
                              AppBar(title: Text(widget.image.str('caption'))),
                          body: mock
                              ? PhotoView.customChild(child: sample)
                              : PhotoView(imageProvider: image)))),
              child: Padding(
                  padding: const EdgeInsets.only(top: 10, right: 8),
                  child: Column(children: [
                    SizedBox(
                        width: 188,
                        height: 104,
                        child: mock
                            ? const FittedBox(child: sample)
                            : Image(image: image!, fit: BoxFit.cover)),
                    Text(widget.image.str('caption'))
                  ])));
        });
  }
}
