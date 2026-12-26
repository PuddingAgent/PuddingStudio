import 'dart:convert';
import 'dart:typed_data';

import 'package:convert/convert.dart';
import 'package:sm_crypto_flutter/sm_crypto_flutter.dart';

import '../auth/device.dart';
import '../config/models.dart';
import '../network/api.dart';
import 'fixtures.dart';

class _Space {
  final Json inbox;
  final tasks = sampleTasks();
  final edges = <Json>[
    {'dependencyId': 'd1', 'predecessorTaskId': 't4', 'successorTaskId': 't3'},
  ];
  final rooms = <String, List<Json>>{};
  final comments = <String, List<Json>>{};
  final rules = <Json>[
    {'toolName': 'git status'}
  ];
  _Space(String name) : inbox = sampleInbox(name);
}

class FullMockBackendRepository extends Backend {
  @override
  final ServerProfile server;
  @override
  final signer = DeviceSigner.ephemeral();
  @override
  String get boundDeviceId => 'mock';
  FullMockBackendRepository({required this.server});

  Json? _login;
  String loginStatus = '';
  String demoLoginCode() {
    loginStatus = 'pending';
    _login = {
      'v': 1,
      'kind': 'pudding_web_login',
      'server': server.url,
      'loginId': uid(),
      'challenge': uid(),
      'expiresAtUtc': DateTime.now()
          .toUtc()
          .add(const Duration(seconds: 90))
          .toIso8601String(),
    };
    return jsonEncode(_login);
  }

  Json _webLogin(String id, String action, Json body) {
    final login = _login;
    if (login == null ||
        login['loginId'] != id ||
        loginStatus != 'pending' ||
        !DateTime.parse(login.str('expiresAtUtc')).isAfter(DateTime.now())) {
      throw const Problem('请重新生成演示二维码');
    }
    if (action == 'status') {
      return {
        ...login,
        'status': loginStatus,
        'clientIp': '192.0.2.18',
        'browserSummary': 'Edge · Windows 11'
      };
    }
    if (action == 'confirm') {
      final message =
          'qr_login:$id:${login["challenge"]}:$boundDeviceId:${body["timestampUtc"]}';
      if (body['deviceId'] != boundDeviceId ||
          body['keyAlgorithm'] != 'sm2' ||
          !SM2.doVerifySignature(
              utf8.encode(message),
              hex.encode(base64Decode(body.str('signatureBase64'))),
              hex.encode(base64Decode(signer.publicKey)))) {
        throw const Problem('演示登录验证失败，请重新扫码');
      }
      loginStatus = 'confirmed';
    } else if (action == 'reject') {
      loginStatus = 'rejected';
    }
    return {'status': loginStatus};
  }

  final _spaces = <String, _Space>{};
  final _messages = <String, List<Json>>{};
  final _sessions = <Json>[];
  final decisions = <Json>[];
  Json prefs = {...defaultPrefs};
  String ws = 'default';
  _Space get _data => _spaces.putIfAbsent(ws, () => _Space(ws));
  bool offline = false;
  List<Json> history(String id) => _messages.putIfAbsent(
        id,
        () => id.startsWith('new-')
            ? []
            : [
                for (int i = 0; i < 32; i++)
                  {
                    'messageId': '$i',
                    'createdAt': i,
                    'role': i.isEven ? 'user' : 'assistant',
                    'preview': i == 31
                        ? '已完成 **接口检查**。\n\n~~~dart\nawait verify();\n~~~\n\n| 阶段 | 结果 |\n|---|---|\n| 调研 | 通过 |'
                        : i.isEven
                            ? '查看第 ${i ~/ 2 + 1} 轮进度'
                            : '已核对这轮变更。',
                    if (i == 31) 'tool': 'dotnet test · 全部通过',
                    if (i == 31) 'thinking': '先核对接口，再验证设备。',
                  },
              ],
      );
  void addMessage(String id, String role, String text) {
    history(id).add({
      'messageId': uid(),
      'createdAt': DateTime.now().millisecondsSinceEpoch,
      'role': role,
      'preview': text,
    });
  }

  @override
  Future<Object?> call(
    String method,
    String path, {
    Json? body,
    Json? query,
    bool sensitive = false,
  }) async {
    if (offline) {
      if (path.startsWith('/api/auth/qr-login/')) {
        throw const Problem('网络未连接，请检查网络后重新扫码');
      }
      throw Problem(sensitive ? offlineApproval : '网络未连接，请重试');
    }
    final result = _route(
      method,
      Uri.parse(path).pathSegments,
      body ?? {},
      query ?? {},
    );
    return jsonDecode(jsonEncode(result));
  }

  Object? _route(String method, List<String> p, Json b, Json q) {
    final get = method == 'GET', last = p.last;
    if (p.length == 5 && p[1] == 'auth' && p[2] == 'qr-login') {
      return _webLogin(p[3], last, b);
    }
    if (p[1] == 'sessions' && last == 'decide') {
      final inbox = _data.inbox;
      final list = inbox.list('approvals');
      if (!list.any((e) => itemId(e) == b['approvalId'])) {
        throw const Resolved();
      }
      decisions.add(b);
      inbox['approvals'] = list
        ..removeWhere((e) => itemId(e) == b['approvalId']);
      return {'status': 'ok'};
    }
    if (last == 'workspaces') {
      return [
        {'workspaceId': 'default', 'name': '默认工作区'},
        {'workspaceId': 'mobile-lab', 'name': '移动实验室'},
      ];
    }
    if (p[1] == 'workspaces') {
      ws = p[2];
    }
    if (q['workspaceId'] != null) {
      ws = q.str('workspaceId');
    }
    final data = _data, inbox = data.inbox;
    switch (last) {
      case 'attention-inbox':
        return inbox;
      case 'approval-hotspots':
        return inbox['approvalHotspots'];
      case 'stats':
        return {'autoApprovalRate': 0.86, 'manualCount': 14 + decisions.length};
      case 'allowlist':
        return data.rules;
      case 'promote':
        final rule = inbox
            .list('approvalHotspots')
            .where((r) => r['hotspotId'] == b['hotspotId'])
            .firstOrNull;
        if (rule != null) {
          data.rules.add(rule);
        }
        inbox['approvalHotspots'] = inbox
            .list('approvalHotspots')
            .where((h) => h['hotspotId'] != b['hotspotId'])
            .toList();
        return {};
      case 'attention-preferences':
        if (!get) {
          prefs = b;
        }
        return prefs;
      case 'agents':
      case 'status':
        return people;
      case 'task-modules':
        return [
          {'moduleId': '客户端', 'name': '客户端'},
          {'moduleId': '文档', 'name': '文档'}
        ];
      case 'task-milestones':
        return [
          {'milestoneId': '首版', 'title': '首版'},
          {'milestoneId': '迭代', 'title': '迭代'}
        ];
      case 'task-labels':
        return [
          {'labelId': 'ux', 'name': '体验'},
          {'labelId': 'feature', 'name': '功能'}
        ];
      case 'dispatch-policy-templates':
        return templates;
      case 'model-pools':
        return pools;
      case 'heartbeat':
      case 'cancel-turn':
        return {};
      case 'devices':
        return [
          {'deviceId': 'mock', 'deviceName': '本机 · 仿真设备'},
        ];
      case 'questions':
        return inbox['questions'];
      case 'answer':
        final questions = inbox.list('questions');
        final card = questions.where((m) => itemId(m) == p[3]).firstOrNull;
        if (card == null) {
          throw const Resolved();
        }
        inbox['questions'] = questions..remove(card);
        final id = card.str('sessionId');
        final reply = b.str(
          'overrideFeedback',
          b
              .list('answers')
              .map((a) {
                final prompt = card
                    .list('questions')
                    .firstWhere((x) => x['id'] == a['questionId']);
                return [
                  for (final opt in prompt.list('options'))
                    if (a.strings('selectedOptionIds').contains(opt['id']))
                      opt.str('label'),
                  a.str('otherText'),
                  a.str('freeText'),
                ].where((v) => v.isNotEmpty).join('、');
              })
              .where((v) => v.isNotEmpty)
              .join('\n'),
        );
        addMessage(id, 'user', reply);
        addMessage(id, 'assistant', '已收到你的回复，我会据此继续推进。');
        return {
          'deliveryState': card['agentId'] == 'luna' ? 'queued' : 'woken',
          'status': 'answered',
          'questionId': p[3],
          'targetSessionId': id,
          'deliveredMessageId': history(id).last['messageId'],
        };
      case 'conversation-open':
        return {'conversationId': '$ws-${p[4]}', 'snapshotCursor': 0};
      case 'sessions':
        if (get) {
          return _sessions.where((s) => s['workspaceId'] == ws).toList();
        }
        final s = {...b, 'sessionId': 'new-${uid()}'};
        _sessions.add(s);
        return s;
      case 'messages':
      case 'history':
        final msgs = history(p[2]);
        final end = q['beforeMessageId'] == null
            ? msgs.length
            : msgs.indexWhere((m) => m['messageId'] == q['beforeMessageId']);
        final start = (end - 20).clamp(0, msgs.length);
        return {
          'items': msgs.sublist(start, end),
          'hasMore': start > 0,
          'nextBeforeCreatedAt': start,
          'nextBeforeMessageId': start > 0 ? msgs[start]['messageId'] : null,
        };
      case 'turns':
        addMessage(
          p[3],
          'user',
          b.list('content').map((a) => a.str('text', '[图片]')).join('\n'),
        );
        return {
          'turnIds': [uid()],
          'messageId': b['clientMessageId'],
        };
      case 'events':
        return {'events': []};
    }
    if (p[1] == 'v1' && last == 'cancel') {
      return {};
    }
    if (p[1] == 'me' && p[2] == 'questions') {
      return inbox.list('questions').firstWhere((v) => itemId(v) == last);
    }
    if (p[3] == 'task-scheduling') {
      if (get) {
        return data.edges
            .where(
              (e) =>
                  e['successorTaskId'] == p[5] ||
                  e['predecessorTaskId'] == p[5],
            )
            .toList();
      }
      if (method == 'DELETE') {
        data.edges.removeWhere((e) => e['dependencyId'] == last);
      } else {
        data.edges.add({...b, 'dependencyId': uid()});
      }
      return {};
    }
    final tasks = data.tasks;
    if (last == 'confirm') {
      return {};
    }
    if (p.contains('confirm')) {
      inbox['taskConfirmations'] = inbox
          .list('taskConfirmations')
          .where((m) => m['runId'] != p[6] || m['nodeId'] != p[7])
          .toList();
      return {};
    }

    if (last == 'inbox') {
      return inbox['taskConfirmations'];
    }
    if (last == 'hierarchy') {
      return tasks;
    }
    if (last == 'tasks') {
      if (get) {
        return {'items': tasks};
      }
      final t = {...b, 'taskId': uid(), 'status': 'pending', 'version': 1};
      tasks.add(t);
      return t;
    }
    if (last.startsWith('batch')) {
      for (final t in tasks.where(
        (t) => b.strings('taskIds').contains(t['taskId']),
      )) {
        t.addAll({
          ...b,
          if (b['templateId'] != null)
            'dispatchPolicyTemplateId': b['templateId'],
          'version': t.number('version') + 1,
        });
      }
      return {};
    }
    final id = p[4], t = tasks.firstWhere((m) => m['taskId'] == id);
    if (last == 'labels') {
      if (!get) {
        t['labelIds'] = b['labelIds'];
      }
      return [
        for (final l in t.strings('labelIds')) {'labelId': l}
      ];
    }
    final timeline = data.rooms.putIfAbsent(id, sampleStages);
    final comments = data.comments.putIfAbsent(
      id,
      () => [
        {'content': '已上传第一版方案', 'authorKind': 'agent'},
      ],
    );
    if (get) {
      if (last == 'room') {
        return {
          'task': t,
          'stages': timeline,
          'deliveries': [
            {'summary': '首版方案 · d92aa7'},
          ],
        };
      }
      if (last == 'comments') {
        return comments;
      }
      return t;
    }
    if (method == 'DELETE') {
      tasks.remove(t);
      for (final key in ['taskConfirmations', 'blockedAlerts']) {
        inbox[key] = inbox.list(key).where((m) => m['taskId'] != id).toList();
      }
      for (final child in tasks.where((c) => c['parentTaskId'] == id)) {
        child.remove('parentTaskId');
      }
      data.edges.removeWhere((e) => e.values.contains(id));
      return {};
    }
    t['version'] = t.number('version') + 1;
    if (last == 'comments') {
      comments.add(b);
    } else if (last == 'apply-template') {
      t['dispatchPolicyTemplateId'] = b['templateId'];
      for (final stage in timeline
          .where((stage) => ['research', 'plan'].contains(stage['stageKey']))) {
        if (b['templateId'] == 'quick') {
          stage['status'] = 'skipped';
        } else if (stage['status'] == 'skipped') {
          stage['status'] = 'pending';
        }
      }
    } else if (p.contains('stages')) {
      final stage = timeline.firstWhere((v) => v['stageId'] == p[6]);
      stage['version'] = stage.number('version') + 1;
      if (method == 'PUT') {
        stage.addAll(b);
        t['poolId'] = b.strings('allowedPoolIds').first;
        t['poolName'] = pools.firstWhere(
          (e) => e['poolId'] == t['poolId'],
        )['name'];
      } else if (last == 'checklist') {
        final items = stage.list('checklist');
        for (final patch in b.list('items')) {
          items.firstWhere((i) => i['itemId'] == patch['itemId']).addAll(patch);
        }
        stage['checklist'] = items;
      } else {
        stage['status'] = {
          'dispatch': 'running',
          'decide': 'passed',
          'rollback': 'rejected',
          'deliver': 'waiting_human',
        }[last];
        stage['summary'] = b['summary'] ?? b['reason'] ?? stage['summary'];
        t['status'] = last == 'deliver' ? 'waiting_human' : 'running';
        final next = last == 'rollback'
            ? timeline.indexWhere((m) => m['stageKey'] == b['targetStageKey'])
            : timeline.indexOf(stage) + 1;
        if (['decide', 'rollback'].contains(last)) {
          if (next >= 0 && next < timeline.length) {
            timeline[next]['status'] = 'ready';
            t['stageKey'] = timeline[next]['stageKey'];
          } else {
            t['status'] = 'completed';
          }
        }
        if (last == 'deliver') {
          inbox['taskConfirmations'] = [
            ...inbox.list('taskConfirmations'),
            {
              ...stage,
              'taskId': id,
              'taskTitle': t['title'],
              'confirmationId': uid(),
            },
          ];
        }
      }
    } else if (last == 'assign') {
      t['preferredAgentId'] = b['agentId'];
    } else if (commands.containsKey(last)) {
      t['status'] = {
        'run-now': 'running',
        'stop-execution': 'paused',
        'resume': 'running',
        'requeue': 'pending',
        'cancel': 'cancelled',
        'archive': 'archived',
        'mark-failed': 'failed',
        'close': 'completed',
        'reopen': 'pending',
      }[last];
    } else {
      t.addAll(b);
    }
    if (['decide', 'rollback', 'cancel'].contains(last)) {
      inbox['taskConfirmations'] = inbox
          .list('taskConfirmations')
          .where((m) => m['taskId'] != id)
          .toList();
    }
    return t;
  }

  @override
  Future<String> upload(String ws, String file) async => uid();
  @override
  Future<Uint8List> image(String url) async => throw const Problem('请使用本地示例图');
  @override
  void close() {}
}
