import 'dart:convert';
import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/storage/cache.dart';
import 'package:pudding_mobile/core/network/realtime.dart';
import 'package:pudding_mobile/core/notifications/push.dart';
import 'package:pudding_mobile/core/mock/backend.dart';
import 'package:pudding_mobile/features/chat/conversation.dart';

class PushRecorder implements PushTransportAdapter {
  final shown = <String>[], cancelled = <String>[];
  @override
  Future<void> show(
      String ws, String id, String link, String title, int count, Json prefs,
      {bool test = false}) async {
    shown.add(link);
  }

  @override
  Future<void> cancel(String ws, String id) async {
    cancelled.add('$ws:$id');
  }

  @override
  Future<void> clear() async {}
  @override
  Future<void> keepAlive(bool enabled) async {}
}

void main() {
  late MobileState s;
  late PushRecorder push;
  setUp(() async {
    push = PushRecorder();
    s = MobileState(CacheStore(), push: push);
    await s.useMock();
    await s.refresh();
  });
  tearDown(() => s.dispose());
  test(
      '5.2/5.3 pending questions, busy delivery, hotspots, allowlist and stats',
      () async {
    final api = s.api;
    final q = await api.question('q2');
    expect(q['agentSourceKind'], 'api');
    expect(
        rows(await api.get(
            '/api/me/questions', {'workspaceId': s.ws, 'status': 'pending'})),
        hasLength(2));
    final result = await api.answer('q2',
        {'answers': [], 'overrideFeedback': '今晚', 'idempotencyKey': uid()});
    expect(result['deliveryState'], 'queued');
    expect(result['targetSessionId'], q['sessionId']);
    expect(result.str('deliveredMessageId'), isNotEmpty);
    final suggestion = rows(await api.get('/api/me/approval-hotspots')).single;
    expect(suggestion.number('count'), greaterThanOrEqualTo(3));
    await api.post(
        '/api/approval-rules/promote', {'hotspotId': suggestion['hotspotId']},
        sensitive: true);
    expect(rows(await api.get('/api/me/approval-hotspots')), isEmpty);
    expect(rows(await api.get('/api/tool-approval/allowlist')), isNotEmpty);
    expect(obj(await api.get('/api/tool-approval/stats'))['manualCount'], 14);
  });
  test('5.4 incremental chat events deduplicate, resume and isolate sessions',
      () async {
    expect(s.spaces, hasLength(2));
    expect(s.agents, hasLength(3));
    final chat = Conversation(s, 'atlas');
    await chat.open();
    expect(rows(await s.api.get('/api/sessions/${chat.id}/messages')),
        hasLength(20));
    final frame = MobileEvent('first', 'chat.turn_delta', s.ws, DateTime.now(),
        {'sessionId': chat.id, 'delta': '你好', 'sequence': 1});
    chat.receive(frame);
    chat.receive(frame);
    expect(chat.partial, '你好');
    chat.receive(MobileEvent('other', 'chat.turn_delta', s.ws, DateTime.now(),
        {'sessionId': 'another', 'delta': '其他'}));
    chat.receive(MobileEvent('second', 'chat.turn_completed', s.ws,
        DateTime.now(), {'sessionId': chat.id, 'sequence': 2}));
    expect(chat.messages.last['preview'], '你好');
    expect(chat.cursor, 2);
    chat.dispose();
  });
  test(
      '5.5 CRUD, parent change, room, dependencies, comments, batching and stages',
      () async {
    final a = s.api, root = s.api.root;
    final task =
        obj(await a.post(a.tasks, {'title': '新任务', 'parentTaskId': 't1'}));
    final id = task.str('taskId'), path = a.task(task.str('taskId'));
    expect((await a.hierarchy()).last['parentTaskId'], 't1');
    await a.backend
        .call('PATCH', path, body: {'expectedVersion': 1, 'title': '改名'});
    await a.backend.call('PUT', '$path/parent',
        body: {'parentTaskId': null, 'expectedVersion': 2});
    expect(obj(await a.get(path))['title'], '改名');
    expect(obj(await a.get(path))['parentTaskId'], isNull);
    await a.post('$path/comments', {'content': '留言'});
    expect(rows(await a.get('$path/comments')).last['content'], '留言');
    final template = rows(await a.get('$root/dispatch-policy-templates')).first;
    await a.post(
        '$path/stages/apply-template', {'templateId': template['templateId']});
    await a.batch([id], {'priority': 'p0'});
    await a.batch([id], {'status': 'Ready'});
    await a.batch([id], {'templateId': 'quick'});
    expect(obj(await a.get(path))['dispatchPolicyTemplateId'], 'quick');
    await a.dependency('t1', id);
    final dep = '$root/task-scheduling/tasks/$id/dependencies';
    final edge = rows(await a.get(dep)).single;
    await a.dependency('t1', id, removeId: edge.str('dependencyId'));
    expect(rows(await a.get(dep)), isEmpty);
    final stage = obj(await a.get('$path/room')).list('stages')[2];
    final pool = rows(await a.get('$root/model-pools')).first;
    await a.backend.call('PUT', '$path/stages/implement', body: {
      'allowedPoolIds': [pool['poolId']]
    });
    await a.stage(task, stage, 'dispatch', {});
    await a.stage(task, stage, 'checklist', {
      'items': [
        {'itemId': '核对目标', 'checked': true}
      ]
    });
    expect(
        obj(await a.get('$path/room'))
            .list('stages')[2]
            .list('checklist')
            .first['checked'],
        true);
    await a.stage(task, stage, 'deliver', {'summary': '完成'});
    expect((await a.inbox()).list('taskConfirmations').last['taskId'], id);
    await a.stage(
        task, stage, 'rollback', {'reason': '复核', 'targetStageKey': 'plan'});
    expect(obj(await a.get(path))['stageKey'], 'plan');
    await a.command(task, 'delete');
    expect((await a.hierarchy()).any((t) => t['taskId'] == id), false);
  });
  test(
    'Core workspace SSE notification carries session, timestamp and data',
    () async {
      final bytes = utf8.encode(
        'event: update\ndata: ${jsonEncode({
              'type': 'update',
              'workspaceId': 'default',
              'sessionId': 's',
              'agentId': 'a',
              'timestamp': '2026-12-26T10:00:00Z',
              'data': {'title': '有新消息'},
            })}\n\n',
      );
      final event = MobileEvent.fromJson(
        await parseSse(Stream.value(bytes)).single,
      );
      expect(event.type, 'update');
      expect(event.time, DateTime.utc(2026, 12, 26, 10));
      expect(event.payload, {
        'sessionId': 's',
        'agentId': 'a',
        'title': '有新消息',
      });
    },
  );

  test('5.6 all WS event envelopes round trip over split UTF-8 SSE frames',
      () async {
    for (final type in [
      'question.created',
      'question.answered',
      'approval.requested',
      'approval.resolved',
      'task.confirmation_requested',
      'task.updated',
      'attention.resolved',
      'chat.turn_delta',
      'chat.turn_completed',
      'chat.agent_status_changed',
      'approval.hotspot_detected'
    ]) {
      final raw = MobileEvent(
              uid(), type, 'default', DateTime.now().toUtc(), {'title': '中文测试'})
          .toJson();
      final bytes = utf8.encode(
          ': hello\r\nevent: $type\r\ndata: ${jsonEncode(raw)}\r\n\r\n');
      final frame =
          await parseSse(Stream.fromIterable(bytes.map((b) => [b]))).single;
      expect(MobileEvent.fromJson(frame).toJson(), raw);
    }
  });
  test(
      '5.6 default muted and redacted, 4 levels, overnight quiet hours and resolution withdraw',
      () async {
    expect(s.prefs['lockScreenRedact'], true);
    expect(s.prefs['desktopEscalationSeconds'], 60);
    expect(audible(s.prefs, '/inbox', DateTime.now()), false);
    for (final v in levels.keys) {
      await s.preferences({'level': v});
      expect(obj(await s.api.get('/api/me/attention-preferences'))['level'], v);
    }
    await s.preferences({
      'quietHours': {'enabled': true, 'start': '22:30', 'end': '08:00'}
    });
    expect(audible(s.prefs, '/inbox', DateTime(2026, 1, 1, 2)), false);
    expect(audible(s.prefs, '/inbox', DateTime(2026, 1, 1, 10)), true);
    await s.onEvent(MobileEvent(
        '1', 'approval.requested', s.ws, DateTime.now(), {'approvalId': 'a2'}));
    expect(push.shown.single, '/inbox/approval/a2');
    await s.onEvent(MobileEvent(
        '2', 'attention.resolved', s.ws, DateTime.now(), {'approvalId': 'a2'}));
    await s.refresh();
    expect(push.cancelled, contains('default:a2'));
    expect(s.inbox.list('approvals'), hasLength(1));
    expect(notificationId('default', 'a2'),
        isNot(notificationId('mobile-lab', 'a2')));
  });
  test(
      '5.6 cached drafts and pending items survive failures, isolate workspaces and clear on explicit switch',
      () async {
    s.write('draft:s', {'text': '未发送'});
    s.write('task-form:new', {'title': '保留任务'});
    s.write('answer:q1', {'overall': '保留回答'});
    final repo = s.backend! as FullMockBackendRepository;
    repo.offline = true;
    await s.refresh();
    expect(s.pendingItems, hasLength(6));
    expect(s.error, isNotNull);
    repo.offline = false;
    s.switchWorkspace('mobile-lab');
    await s.refresh();
    expect(s.read('draft:s'), isNull);
    expect(s.read('task-form:new'), isNull);
    s.switchWorkspace('default');
    await s.refresh();
    expect(obj(s.read('answer:q1'))['overall'], '保留回答');
    expect(obj(s.read('draft:s'))['text'], '未发送');
  });
}
