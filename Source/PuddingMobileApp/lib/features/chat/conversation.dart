import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:flutter/foundation.dart';
import '../../app/state.dart';
import '../../core/mock/backend.dart';

class Conversation extends ChangeNotifier {
  final MobileState state;
  final String agent;
  Conversation(this.state, this.agent) {
    subscription = state.events.stream.listen(receive);
    id = state.read('main:$agent') as String? ?? '';
    if (id.isNotEmpty) {
      messages = rows(state.read('messages:$id'));
    }
  }
  late final StreamSubscription<MobileEvent> subscription;
  Timer? timer;
  String id = '', turnId = '', partial = '', title = '主会话';
  int cursor = 0, version = 0;
  bool loading = false,
      more = false,
      sending = false,
      closed = false,
      replaying = false;
  String? failure;
  Json page = {};
  List<Json> messages = [];
  final _waiting = <String>[];
  final _seen = <String>{};
  Json get person =>
      state.agents.where((a) => a['agentId'] == agent).firstOrNull ?? {};
  bool get busy => turnId.isNotEmpty;
  void notify() {
    if (!closed) {
      notifyListeners();
    }
  }

  void cache() {
    state.write(
        'messages:$id',
        messages
            .skip((messages.length - 50).clamp(0, messages.length))
            .toList());
  }

  Future<void> open([String? selected, String? label]) async {
    final n = ++version;
    timer?.cancel();
    loading = true;
    failure = null;
    partial = '';
    turnId = '';
    cursor = 0;
    _waiting.clear();
    _seen.clear();
    notify();
    try {
      final api = state.api;
      final snapshot = selected == null
          ? obj(await api.get(
              '${api.root}/agents/${esc(agent)}/conversation-open',
              {'messageLimit': 50}))
          : <String, dynamic>{'conversationId': selected};
      if (n != version) {
        return;
      }
      id = snapshot.str('conversationId', snapshot.str('sessionId'));
      if (id.isEmpty) {
        throw const Problem('找不到会话，请新建会话');
      }
      if (selected == null) {
        state.write('main:$agent', id);
      }
      state.focusChat(id);
      title = label ?? '主会话';
      messages = rows(state.read('messages:$id'));
      notify();
      cursor = snapshot.number('snapshotCursor');
      turnId = snapshot.nested('activeTurn').str('turnId');
      partial = snapshot.nested('activeTurn').str('activePreview');
      final history = snapshot.nested('history');
      await loadPage(history.isEmpty ? null : history, reset: true);
      if (n != version || state.mock) {
        return;
      }
      if (selected == null) {
        await replay();
      }
      if (n == version) {
        timer = Timer.periodic(const Duration(seconds: 4), (_) {
          if (state.foreground &&
              state.sessionId == id &&
              (busy || state.connection != '已连')) {
            replay();
          }
        });
      }
    } catch (e) {
      if (n == version) {
        failure = e is Problem ? e.message : '会话加载失败，请重试';
      }
    } finally {
      if (n == version) {
        loading = false;
        notify();
      }
    }
  }

  Future<void> loadPage(Json? first, {bool reset = false}) async {
    if (!reset && (loading || !more)) {
      return;
    }
    final n = version;
    loading = true;
    notify();
    try {
      final params = {
        'limit': 50,
        if (!reset) ...{
          'beforeCreatedAt': page['nextBeforeCreatedAt'],
          'beforeMessageId': page['nextBeforeMessageId']
        }
      };
      Object? result = first;
      if (result == null) {
        try {
          result = await state.api
              .get('/api/conversations/${esc(id)}/history', params);
        } on Problem {
          result =
              await state.api.get('/api/sessions/${esc(id)}/messages', params);
        }
      }
      if (n != version) {
        return;
      }
      page = obj(result);
      more = page['hasMore'] == true;
      final list = rows(result)
        ..sort(
            (a, b) => a.number('createdAt').compareTo(b.number('createdAt')));
      if (reset) {
        messages = list;
      } else {
        messages.insertAll(
            0,
            list.where(
                (a) => !messages.any((m) => m['messageId'] == a['messageId'])));
      }
      cache();
      failure = null;
    } catch (_) {
      failure = '历史消息未加载，请重试';
    } finally {
      if (n == version) {
        loading = false;
        notify();
      }
    }
  }

  Future<void> replay() async {
    if (replaying || state.mock || id.isEmpty) {
      return;
    }
    final n = version;
    replaying = true;
    try {
      while (n == version) {
        final batch = obj(await state.api.get(
            '/api/sessions/${esc(id)}/events', {'from': cursor, 'limit': 100}));
        if (n != version) {
          return;
        }
        final previous = cursor;
        for (final e in batch.list('events')) {
          final p = e.nested('payload');
          receive(MobileEvent(
              e.str('eventId'),
              e.str('eventType', e.str('type')),
              state.ws,
              DateTime.now(),
              {...e, ...p, 'sessionId': id}));
        }
        cursor = batch.number('maxSequence', cursor).clamp(cursor, 1 << 60);
        if (cursor <= previous || batch['hasMore'] != true) {
          break;
        }
      }
    } catch (_) {/* retry from the same cursor */} finally {
      replaying = false;
    }
  }

  void receive(MobileEvent e) {
    final p = e.payload;
    if (closed || p.str('sessionId', p.str('conversationId')) != id) {
      return;
    }
    if (e.id.isNotEmpty && !_seen.add(e.id)) {
      return;
    }
    if (e.type == 'answer.delivered') {
      loadPage(null, reset: true);
      return;
    }
    if (p.number('sequence') > 0 && p.number('sequence') <= cursor) {
      return;
    }
    if (_seen.length > 1000) {
      _seen.remove(_seen.first);
    }
    cursor = p.number('sequence', cursor);
    switch (e.type) {
      case 'chat.turn_delta':
      case 'message.content.appended':
      case 'message.delta':
      case 'assistant.delta':
      case 'text.delta':
        turnId = p.str('turnId', turnId);
        partial += p.str('delta', p.str('text'));
      case 'chat.turn_completed':
      case 'turn.completed':
      case 'turn.cancelled':
      case 'turn.failed':
        final text = p.str('text', p.str('reply', partial));
        if (text.isNotEmpty) {
          messages.add({
            'role': 'assistant',
            'preview': text,
            'messageId': p.str('messageId', uid())
          });
        }
        partial = '';
        turnId = '';
        cache();
      case 'tool.started':
      case 'tool.completed':
      case 'thinking.delta':
        messages.add({
          'role': 'assistant',
          e.type == 'thinking.delta' ? 'thinking' : 'tool':
              p.str('summary', p.str('toolName', p.str('delta')))
        });
    }
    notify();
  }

  Future<List<Json>> sessions() async {
    final all =
        rows(await state.api.get('/api/sessions', {'workspaceId': state.ws}));
    return all
        .where((s) => [
              agent,
              person['templateId'],
              person['sourceTemplateId'],
              person['agentTemplateId']
            ]
                .whereType<String>()
                .contains(s['agentTemplateId'] ?? s['agentId']))
        .toList();
  }

  Future<void> create(String title) async {
    final created = obj(await state.api.post('/api/sessions', {
      'workspaceId': state.ws,
      'agentTemplateId': person.str('agentTemplateId',
          person.str('sourceTemplateId', person.str('templateId', agent))),
      'title': title
    }));
    await open(created.str('sessionId'), title);
  }

  Future<Json> attachment(String path) async {
    final file = File(path), name = File(path).uri.pathSegments.last;
    if (RegExp(r'\.(jpg|jpeg|png|webp|gif)$', caseSensitive: false)
        .hasMatch(name)) {
      return {
        'type': 'image',
        'artifactId': await state.backend!.upload(state.ws, path),
        'detail': 'auto'
      };
    }
    // Canonical turns accept only text and image. Preserve the original bytes for binary files.
    if (await file.length() > 65536) {
      throw const Problem('文件超过 64 KB，请选择较小的文件或发送工作区链接');
    }
    final bytes = await file.readAsBytes();
    String content;
    try {
      content = utf8.decode(bytes);
      if (content.contains('\u0000')) {
        throw const FormatException();
      }
    } on FormatException {
      content = 'base64:\n${base64Encode(bytes)}';
    }
    return {'type': 'text', 'text': '附件：$name\n$content'};
  }

  Future<bool> send(String text, String? file) async {
    if (sending || id.isEmpty || text.isEmpty && file == null) {
      return false;
    }
    final n = version;
    sending = true;
    failure = null;
    notify();
    final key = 'out:$id';
    final prior = obj(state.read(key));
    final request = prior['text'] == text && prior['path'] == file
        ? prior
        : <String, dynamic>{
            'request': uid(),
            'message': uid(),
            'text': text,
            'path': file
          };
    state.write(key, request);
    try {
      final parts = <Json>[
        if (text.isNotEmpty) {'type': 'text', 'text': text},
        if (file != null) await attachment(file)
      ];
      if (n != version) {
        return false;
      }
      final ack = await state.api.turn(
          id, agent, parts, request.str('request'), request.str('message'));
      if (n != version) {
        return false;
      }
      final queued = busy ||
          person['status'] == 'busy' ||
          ack['deliveryState'] == 'queued';
      messages.add({
        'role': 'user',
        'preview': [
          text,
          if (file != null) '附件 · ${File(file).uri.pathSegments.last}'
        ].join('\n'),
        'messageId': ack['messageId'],
        'queued': queued
      });
      final next = ack.strings('turnIds').firstOrNull ?? ack.str('turnId');
      if (state.mock) {
        if (busy) {
          _waiting.add(next);
        } else {
          _simulate(next);
        }
      } else if (!busy) {
        turnId = next;
      }
      state.write(key, null);
      state.write('draft:$id', null);
      cache();
      return true;
    } catch (e) {
      failure = e is Problem ? e.message : '消息未发送，请检查连接后重试';
      return false;
    } finally {
      sending = false;
      notify();
    }
  }

  void _simulate(String turn) {
    turnId = turn;
    partial = '';
    const pieces = ['收到', '，正在', '核对', '任务进度。', '\n\n', '**检查完成**', '，可以继续推进。'];
    int i = 0;
    timer = Timer.periodic(const Duration(milliseconds: 240), (timer) {
      if (i < pieces.length) {
        partial += pieces[i++];
        notify();
        return;
      }
      timer.cancel();
      (state.backend! as FullMockBackendRepository)
          .addMessage(id, 'assistant', partial);
      messages
          .add({'role': 'assistant', 'preview': partial, 'messageId': uid()});
      partial = '';
      turnId = '';
      cache();
      if (_waiting.isNotEmpty) {
        _simulate(_waiting.removeAt(0));
      }
      notify();
    });
  }

  Future<void> stop() async {
    await state.api.post(
        '/api/v1/conversations/${esc(id)}/turns/${esc(turnId)}/cancel', {});
    if (state.mock) {
      timer?.cancel();
      turnId = '';
      partial = '';
      if (_waiting.isNotEmpty) {
        _simulate(_waiting.removeAt(0));
      }
      notify();
    }
  }

  @override
  void dispose() {
    closed = true;
    version++;
    timer?.cancel();
    subscription.cancel();
    super.dispose();
  }
}
