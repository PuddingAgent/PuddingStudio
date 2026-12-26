import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';
import 'package:cryptography/cryptography.dart';
import 'package:dio/dio.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/core/auth/device.dart';
import 'package:pudding_mobile/core/config/models.dart';
import 'package:pudding_mobile/core/network/api.dart';
import 'package:pudding_mobile/core/network/workspace.dart';

class FakeVault extends TokenStore {
  Session? saved;
  FakeVault() : super(const FlutterSecureStorage(), ServerProfile());
  @override
  Future<void> save(Session session) async {
    saved = session;
  }
}

class Wire implements HttpClientAdapter {
  final calls = <RequestOptions>[];
  final answers = <String, (int, Object)>{};
  @override
  Future<ResponseBody> fetch(
      RequestOptions o, Stream<Uint8List>? data, Future<void>? cancel) async {
    calls.add(o);
    final result =
        answers['${o.method} ${o.path}'] ?? (200, <String, dynamic>{});
    return ResponseBody.fromString(jsonEncode(result.$2), result.$1, headers: {
      Headers.contentTypeHeader: [Headers.jsonContentType]
    });
  }

  @override
  void close({bool force = false}) {}
}

void main() {
  late Wire wire;
  late DeviceSigner signer;
  late ApiClient client;
  late WorkspaceApi api;
  late FakeVault vault;
  const session = Session('dev', 'access', 'refresh', '测试用户');
  setUp(() async {
    wire = Wire();
    vault = FakeVault();
    signer = await DeviceSigner.create();
    client = ApiClient(ServerProfile(), vault, signer, session,
        transport: Dio()..httpClientAdapter = wire);
    api = WorkspaceApi(client, 'default');
  });
  tearDown(() => client.close());
  Future<bool> verified(String text, Json body) async =>
      Ed25519().verify(utf8.encode(text),
          signature: Signature(base64Decode(body.str('signatureBase64')),
              publicKey: await signer.key.extractPublicKey()));
  test(
      '5.1 password fallback, currentUser, enroll claim, polling and revocable credentials',
      () async {
    wire.answers['POST /api/login/account'] =
        (200, {'status': 'ok', 'token': 'fallback'});
    wire.answers['GET /api/currentUser'] = (
      200,
      {
        'data': {'name': '用户'}
      }
    );
    await client.password('name', 'example');
    expect(vault.saved!.user, '用户');
    expect(wire.calls.last.headers['Authorization'], 'Bearer fallback');
    final expiry = DateTime.now()
        .toUtc()
        .add(const Duration(seconds: 120))
        .toIso8601String();
    final qr = Enrollment.parse(
        jsonEncode({
          'kind': 'pudding_device_enroll',
          'v': 1,
          'server': defaultServer,
          'enrollmentId': 'qr',
          'challenge': 'challenge',
          'expiresAtUtc': expiry
        }),
        ServerProfile());
    wire.answers['POST /api/mobile/enrollments/qr/claim'] = (
      200,
      {
        'pollToken': 'poll',
        'verificationCode': '123456',
        'expiresAtUtc': expiry
      }
    );
    wire.answers['GET /api/mobile/enrollments/qr/status'] =
        (200, {'status': 'approved', ...session.toJson()});
    await client.pair(
        qr, 'android', '测试设备', (code) => expect(code, '123456'), () => false);
    final claim = wire.calls[2];
    expect(claim.headers.containsKey('Authorization'), false);
    expect(obj(claim.data)['devicePublicKeyBase64'], await signer.publicKey);
    expect(await verified('qr:challenge', obj(claim.data)), true);
    expect(wire.calls.last.queryParameters, {'pollToken': 'poll'});
    expect(vault.saved!.deviceId, 'dev');
    await api.get('/api/me/devices');
    await client.call('DELETE', '/api/me/devices/dev');
    expect(wire.calls.last.method, 'DELETE');
    expect(wire.calls.last.headers['X-Device-Id'], 'dev');
  });
  test(
      '5.1/5.3 401 rotates signed token but never resends a decision, including high-risk',
      () async {
    wire.answers['POST /api/sessions/s/decide'] = (401, {});
    wire.answers['POST /api/mobile/auth/refresh'] =
        (200, {'accessToken': 'next', 'refreshToken': 'rotated'});
    await expectLater(
        client.decide(
            {'sessionId': 's', 'riskLevel': 'high'}, Decision('a', 'approve')),
        throwsA(isA<Problem>()));
    expect(wire.calls.where((c) => c.path.endsWith('/decide')), hasLength(1));
    expect(obj(wire.calls.first.data).str('deviceSignature'), isNotEmpty);
    final refresh = obj(wire.calls.last.data);
    expect(await verified('dev:${refresh["timestampUtc"]}', refresh), true);
    expect(vault.saved!.refresh, 'rotated');
    await api.get('/api/workspaces');
    expect(wire.calls.last.headers['Authorization'], 'Bearer next');
  });
  test(
      '5.2 pending questions, image metadata, free text, conflict maps to resolved',
      () async {
    wire.answers['GET /api/me/questions'] = (
      200,
      [
        {
          'questionId': 'q',
          'images': [
            {'url': '/api/files/1', 'caption': '图'}
          ]
        }
      ]
    );
    final inbox = await api.inbox();
    expect(
        inbox.list('questions').single.list('images').single['caption'], '图');
    expect(wire.calls[1].queryParameters,
        {'workspaceId': 'default', 'status': 'pending'});
    expect(wire.calls.last.path, '/api/workspaces/default/tasks/inbox');
    wire.answers['POST /api/me/questions/q/answer'] = (
      409,
      {
        'code': 'already_resolved',
        'resolvedByClient': 'web',
        'resolvedAtUtc': utc()
      }
    );
    await expectLater(
        api.answer('q', {
          'idempotencyKey': uid(),
          'answers': [
            {'questionId': 't', 'freeText': '内容'}
          ]
        }),
        throwsA(isA<Resolved>()));
  });
  test('5.3 all lease scopes, comment, rule opt-in and reject encoding',
      () async {
    for (final m in [15, 30, 60, null]) {
      final d = Decision('a', 'approve_lease',
          minutes: m, comment: '测试', suggest: true);
      await client.decide({'sessionId': 's'}, d);
      final j = obj(wire.calls.last.data);
      expect(
          j['leaseScope'], m == null ? 'current_task' : 'agent_workspace_tool');
      expect(j['leaseMinutes'], m);
      expect(j['comment'], '测试');
      expect(j['suggestAutoRule'], true);
    }
    expect(Decision('a', 'reject', suggest: true).toJson()['suggestAutoRule'],
        false);
    expect(() => Decision('a', 'approve_lease', minutes: 45),
        throwsA(isA<Problem>()));
  });
  test(
      '5.4 turns carry workspace, recipients, text and image artifacts, cancel and replay',
      () async {
    final parts = <Json>[
      {'type': 'text', 'text': '分析'},
      {'type': 'image', 'artifactId': 'img', 'detail': 'auto'}
    ];
    await api.turn('s', 'agent', parts, 'r', 'm');
    final turn = wire.calls.single;
    expect(turn.path, '/api/v1/conversations/s/turns');
    expect(turn.headers['X-Workspace-Id'], 'default');
    expect(obj(turn.data).nested('recipients')['agentIds'], ['agent']);
    expect(obj(turn.data)['content'], parts);
    await api.post('/api/v1/conversations/s/turns/turn/cancel', {});
    expect(wire.calls.last.headers['X-Workspace-Id'], 'default');
    await api.get('/api/sessions/s/events', {'from': 20, 'limit': 100});
    expect(wire.calls.last.queryParameters['from'], 20);
  });
  test(
      '5.5 hierarchy page IDs, dependencies DELETE, pipeline confirm and optimistic versions',
      () async {
    const root = '/api/workspaces/default';
    wire.answers['GET $root/tasks'] = (
      200,
      {
        'items': [
          {'taskId': 'a'},
          {'taskId': 'b'}
        ]
      }
    );
    await api.hierarchy();
    expect(wire.calls.last.queryParameters['ids'], 'a,b');
    await api.dependency('a', 'b');
    expect(obj(wire.calls.last.data),
        {'predecessorTaskId': 'a', 'successorTaskId': 'b'});
    await api.dependency('a', 'b', removeId: 'd');
    expect(wire.calls.last.path, '$root/task-scheduling/dependencies/d');
    expect(wire.calls.last.method, 'DELETE');
    final task = {'taskId': 't', 'version': 3};
    await api.stage(
        task,
        {
          'runId': 'r',
          'nodeId': 'n',
          'kind': 'human',
          'attempt': 1,
          'updatedAt': 101
        },
        'decide',
        {});
    expect(wire.calls.last.path, '$root/tasks/t/confirm/r/n');
    expect(obj(wire.calls.last.data)['expectedVersion'], 3);
    for (final action in [
      'dispatch',
      'checklist',
      'deliver',
      'decide',
      'rollback'
    ]) {
      await api.stage(task, {'stageId': 'stage', 'version': 4}, action, {});
      expect(wire.calls.last.path, '$root/tasks/t/stages/stage/$action');
      expect(obj(wire.calls.last.data)['expectedTaskVersion'], 3);
      expect(obj(wire.calls.last.data)['expectedVersion'], 4);
    }
    for (final action in [...commands.keys, 'assign']) {
      await api.command(task, action, {'agentId': 'a'});
      expect(wire.calls.last.path,
          action == 'delete' ? '$root/tasks/t' : '$root/tasks/t/$action');
      expect(wire.calls.last.method, action == 'delete' ? 'DELETE' : 'POST');
    }
  });
}
