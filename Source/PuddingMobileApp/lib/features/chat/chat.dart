import 'dart:io';
import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import 'package:file_picker/file_picker.dart';
import 'package:image_picker/image_picker.dart';
import '../../app/state.dart';
import '../../app/theme.dart';
import '../inbox/question.dart';
import '../inbox/approval.dart';
import 'conversation.dart';
import 'message.dart';

String status(Json a) => a['isBusy'] == true ||
        ['busy', 'running', 'streaming', 'working']
            .contains(a.str('status').toLowerCase())
    ? '忙碌中'
    : a['isFrozen'] == true ||
            a['isEnabled'] == false ||
            a['status'] == 'offline' ||
            a['isOnline'] == false
        ? '离线'
        : '空闲';

class AgentsPage extends ConsumerWidget {
  const AgentsPage({super.key});
  @override
  Widget build(BuildContext c, WidgetRef ref) {
    final s = ref.watch(mobile);
    return RefreshIndicator(
        onRefresh: s.refresh,
        child: ListView(
            physics: const AlwaysScrollableScrollPhysics(),
            padding: const EdgeInsets.symmetric(horizontal: 14),
            children: [
              const Heading('工作区智能体'),
              if (s.agents.isEmpty) Retry('暂时没有可用的智能体', s.refresh),
              for (final a in s.agents)
                Card(
                    child: ListTile(
                        contentPadding: const EdgeInsets.symmetric(
                            horizontal: 14, vertical: 8),
                        leading: Badge.count(
                            count: a.number('unread'),
                            isLabelVisible: a.number('unread') > 0,
                            child: CircleAvatar(
                                child: Text(
                                    a.str('name', '助').characters.firstOrNull ??
                                        '助'))),
                        title: Wrap(
                            crossAxisAlignment: WrapCrossAlignment.center,
                            spacing: 8,
                            children: [
                              Text(a.str('name'),
                                  style: const TextStyle(
                                      fontWeight: FontWeight.bold)),
                              Tag(a.str('sourceKind', 'API').toUpperCase())
                            ]),
                        subtitle: Text(
                            a.str('summary', a.str('lastMessage', '打开对话')),
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis),
                        trailing: Text(status(a),
                            style: TextStyle(
                                color: status(a) == '空闲'
                                    ? Theme.of(c).colorScheme.primary
                                    : null)),
                        onTap: () => c.go('/chat/${esc(a.str("agentId"))}')))
            ]));
  }
}

class ChatRoomPage extends ConsumerStatefulWidget {
  final String agent;
  const ChatRoomPage(this.agent, {super.key});
  @override
  ConsumerState<ChatRoomPage> createState() => _ChatState();
}

class _ChatState extends ConsumerState<ChatRoomPage> {
  late final Conversation chat;
  final input = TextEditingController();
  final scroll = ScrollController();
  String? file;
  String draftId = '';
  @override
  void initState() {
    super.initState();
    chat = Conversation(ref.read(mobile), widget.agent)..addListener(update);
    chat.open();
    scroll.addListener(() {
      if (scroll.position.extentAfter < 60 && chat.more && !chat.loading) {
        chat.loadPage(null);
      }
    });
  }

  void update() {
    if (draftId != chat.id) {
      draftId = chat.id;
      final draft = obj(chat.state.read('draft:$draftId'));
      input.text = draft.str('text');
      file = draft['path'] as String?;
    }
    if (mounted) {
      setState(() {});
    }
  }

  void draft() {
    chat.state.write('draft:${chat.id}', {'text': input.text, 'path': file});
  }

  @override
  void dispose() {
    if (chat.state.sessionId == chat.id) {
      chat.state.focusChat(null);
    }
    chat.dispose();
    scroll.dispose();
    input.dispose();
    super.dispose();
  }

  Future<void> send() async {
    if (await chat.send(input.text.trim(), file) && mounted) {
      input.clear();
      setState(() => file = null);
      if (scroll.hasClients) {
        scroll.jumpTo(0);
      }
    }
  }

  Future<void> pick() async {
    final choice = await choose(context, '发送附件',
        {'gallery': '从相册选择', 'camera': '拍照', 'file': '选择文件 · 64 KB 内，内容随消息发送'});
    if (choice == null || !mounted) {
      return;
    }
    await attempt(context, () async {
      final path = choice == 'file'
          ? (await FilePicker.platform.pickFiles())?.files.single.path
          : (await ImagePicker().pickImage(
                  source: choice == 'gallery'
                      ? ImageSource.gallery
                      : ImageSource.camera))
              ?.path;
      if (mounted && path != null) {
        setState(() => file = path);
        draft();
      }
    });
  }

  Future<void> sessions() async {
    await attempt(context, () async {
      final all = await chat.sessions();
      if (!mounted) {
        return;
      }
      final items = {
        'main': '主会话',
        'create': '新建会话',
        for (final r in all) r.str('sessionId'): r.str('title', '历史会话')
      };
      final value = await choose(context, '切换会话', items);
      if (value == null || !mounted) {
        return;
      }
      if (value == 'create') {
        final title = await prompt(context, '新会话名称');
        if (title != null && mounted) {
          await chat.create(title);
        }
      } else {
        await chat.open(value == 'main' ? null : value, items[value]);
      }
    });
  }

  @override
  Widget build(BuildContext c) {
    final s = ref.watch(mobile);
    final cards = [
      for (final m in s.pendingItems)
        if (m['sessionId'] == chat.id &&
            (m['questionId'] != null || m['approvalId'] != null))
          m
    ];
    final entries = <Widget>[
      if (chat.more)
        TextButton(
            onPressed: chat.loading ? null : () => chat.loadPage(null),
            child: const Text('加载更早消息')),
      for (final m in chat.messages) Message(m),
      if (chat.partial.isNotEmpty) Message({'preview': chat.partial}),
      for (final m in cards)
        if (m['questionId'] != null)
          AskUserQuestionCard(m, key: ValueKey(itemId(m)))
        else
          ApprovalDecisionCard(m, key: ValueKey(itemId(m)))
    ];
    return Column(children: [
      ListTile(
          contentPadding: const EdgeInsets.symmetric(horizontal: 8),
          leading: IconButton(
              onPressed: () => c.go('/chat'),
              icon: const Icon(Icons.arrow_back)),
          title: Text(chat.person.str('name', widget.agent)),
          subtitle: Text(
              '${chat.title} · ${chat.busy ? "生成中" : status(chat.person)}'),
          trailing: IconButton(
              tooltip: '切换会话',
              onPressed: sessions,
              icon: const Icon(Icons.history))),
      if (chat.loading) const LinearProgressIndicator(),
      Expanded(
          child: ListView.builder(
              reverse: true,
              controller: scroll,
              padding: const EdgeInsets.symmetric(horizontal: 12),
              itemCount: entries.length,
              itemBuilder: (_, i) => entries[entries.length - 1 - i])),
      if (chat.failure != null)
        Retry(chat.failure!,
            input.text.isNotEmpty || file != null ? send : chat.open),
      if (file != null)
        InputChip(
            label: Text(File(file!).uri.pathSegments.last),
            onDeleted: () {
              setState(() => file = null);
              draft();
            }),
      SingleChildScrollView(
          scrollDirection: Axis.horizontal,
          child: Row(children: [
            if (chat.busy)
              TextButton.icon(
                  onPressed: () => attempt(c, chat.stop, success: '已请求停止生成'),
                  icon: const Icon(Icons.stop_circle),
                  label: const Text('停止生成')),
            for (final v in s.phrases)
              Padding(
                  padding: const EdgeInsets.only(right: 6),
                  child: ActionChip(
                      label: Text(v),
                      onPressed: () {
                        input.text += v;
                        draft();
                      }))
          ])),
      Padding(
          padding: const EdgeInsets.only(bottom: 8),
          child: Row(children: [
            IconButton(
                tooltip: '添加附件',
                onPressed: chat.sending ? null : pick,
                icon: const Icon(Icons.add_circle_outline)),
            Expanded(
                child: TextField(
                    controller: input,
                    enabled: !chat.sending,
                    onChanged: (_) => draft(),
                    minLines: 1,
                    maxLines: 4,
                    decoration: InputDecoration(
                        hintText: chat.busy ? '继续发送将排队' : '输入消息…'))),
            IconButton.filled(
                tooltip: '发送',
                onPressed: chat.sending || chat.id.isEmpty ? null : send,
                icon: const Icon(Icons.arrow_upward))
          ]))
    ]);
  }
}
