import '../config/models.dart';
import 'api.dart';

class WorkspaceApi {
  final Backend backend;
  final String ws;
  WorkspaceApi(this.backend, this.ws);
  String get root => '/api/workspaces/${esc(ws)}';
  String get tasks => '$root/tasks';
  String task(String id) => '$tasks/${esc(id)}';
  Future<Object?> get(String path, [Json? query]) =>
      backend.call('GET', path, query: query);
  Future<Object?> post(String path, Json body, {bool sensitive = false}) =>
      backend.call('POST', path, body: body, sensitive: sensitive);
  Future<List<Json>> hierarchy() async {
    final byId = <String, Json>{};
    String cursor = '';
    final seen = <String>{};
    do {
      final page = await get(tasks, {
        'limit': 100,
        if (cursor.isNotEmpty) 'cursor': cursor,
      });
      final list = rows(page);
      for (final t in list) {
        byId[t.str('taskId')] = t;
      }
      for (int i = 0; i < list.length; i += 100) {
        final ids =
            list.skip(i).take(100).map((t) => t.str('taskId')).join(',');
        final family = await get('$tasks/hierarchy', {'ids': ids});
        for (final t in rows(family)) {
          byId[t.str('taskId')] = t;
        }
      }
      cursor = obj(page).str('nextCursor');
    } while (cursor.isNotEmpty && seen.add(cursor));
    return byId.values.toList();
  }

  Future<Json> inbox() async {
    final query = {'workspaceId': ws};
    final j = obj(await get('/api/me/attention-inbox', query));
    if (!j.containsKey('questions')) {
      j['questions'] = rows(
        await get('/api/me/questions', {...query, 'status': 'pending'}),
      );
    }
    if (!j.containsKey('taskConfirmations')) {
      j['taskConfirmations'] = rows(await get('$tasks/inbox'));
    }
    return j;
  }

  Future<Json> question(String id) async =>
      obj(await get('/api/me/questions/${esc(id)}'));
  Future<Json> answer(String id, Json data) async => obj(
      await post('/api/me/questions/${esc(id)}/answer', data, sensitive: true));
  Future<void> stage(Json t, Json s, String action, Json data) async {
    final path = task(t.str('taskId'));
    final taskVersion = t.number('version', s.number('taskVersion'));
    if (s.str('runId').isNotEmpty &&
        s.str('nodeId').isNotEmpty &&
        action == 'decide') {
      final since = DateTime.tryParse(s.str('sinceUtc'));
      if (since == null || s['attempt'] == null) {
        throw const Problem('确认信息不完整，请刷新待办后重新操作');
      }
      final choice = data.str('action', 'approve');
      final answer = data.str('answer').trim();
      final valid = switch (s['kind']) {
        'start' || 'handoff' => choice == 'approve' || choice == 'reject',
        'reply' =>
          choice == 'reply' && answer.isNotEmpty && answer.length <= 2000,
        'decision' => choice == 'retry' && s['canRetry'] == true,
        _ => false,
      };
      if (!valid) throw const Problem('操作不适用于当前请求，请检查回复或刷新待办');
      await post(
        '$path/confirm/${esc(s.str("runId"))}/${esc(s.str("nodeId"))}',
        {
          'taskId': t['taskId'],
          'expectedVersion': s.number('taskVersion', taskVersion),
          'kind': s['kind'],
          'expectedAttempt': s['attempt'],
          'expectedUpdatedAt': since.millisecondsSinceEpoch,
          'action': choice,
          if (choice == 'reply') 'answer': answer,
        },
        sensitive: true,
      );
    } else {
      if (s.str('stageId').isEmpty) {
        throw const Problem('阶段信息不完整，请刷新待办后查看任务');
      }
      await post(
          '$path/stages/${esc(s.str("stageId"))}/$action',
          {
            'expectedVersion': s['version'],
            'expectedTaskVersion': taskVersion,
            ...data,
          },
          sensitive: ['decide', 'rollback'].contains(action));
    }
  }

  Future<void> command(Json t, String cmd, [Json args = const {}]) async {
    final path = task(t.str('taskId'));
    if (cmd == 'delete') {
      await backend.call('DELETE', path);
      return;
    }
    await post('$path/$cmd', {'expectedVersion': t['version'], ...args});
  }

  Future<void> batch(List<String> ids, Json fields) async {
    Json result;
    try {
      result = obj(
        await post(
          '$tasks/${fields.containsKey("templateId") ? "batch-dispatch-policy" : "batch"}',
          {'taskIds': ids, ...fields},
        ),
      );
    } on BatchUnsupported {
      if (!fields.containsKey('status')) {
        rethrow;
      }
      var failed = 0;
      for (final id in ids) {
        try {
          final t = obj(await get(task(id)));
          await backend.call('PATCH', task(id),
              body: {...fields, 'expectedVersion': t['version']});
        } on Problem {
          failed++;
        }
      }
      if (failed > 0) {
        throw Problem('$failed 个任务状态未更改，请刷新后核对');
      }
      return;
    }
    if (result.number('skippedCount') > 0 || result.number('failedCount') > 0) {
      throw const Problem('部分任务未能更新，请刷新后核对');
    }
  }

  Future<void> dependency(
    String before,
    String after, {
    String? removeId,
  }) async {
    final path = '$root/task-scheduling/dependencies';
    if (removeId == null) {
      await post(path, {'predecessorTaskId': before, 'successorTaskId': after});
    } else {
      await backend.call('DELETE', '$path/${esc(removeId)}');
    }
  }

  Future<Json> turn(
    String session,
    String agent,
    List<Json> parts,
    String request,
    String msg,
  ) async =>
      obj(
        await post('/api/v1/conversations/${esc(session)}/turns', {
          'clientRequestId': request,
          'clientMessageId': msg,
          'recipients': {
            'type': 'agent',
            'agentIds': [agent],
          },
          'content': parts,
        }),
      );
}
