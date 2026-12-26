import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'package:convert/convert.dart';
import 'package:sm_crypto_flutter/sm_crypto_flutter.dart';
import 'package:dio/dio.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/core/auth/device.dart';
import 'package:pudding_mobile/core/auth/web_login.dart';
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
    signer = DeviceSigner.ephemeral();
    client = ApiClient(ServerProfile(), vault, signer, session,
        transport: Dio()..httpClientAdapter = wire);
    api = WorkspaceApi(client, 'default');
  });
  tearDown(() => client.close());
  void verify(String text, String signature) {
    final key = hex.encode(base64Decode(signer.publicKey));
    final raw = base64Decode(signature);
    expect(raw.length, 64);
    expect(
        SM2.doVerifySignature(utf8.encode(text), hex.encode(raw), key,
            userId: '1234567812345678'),
        isTrue);
    // Optional public-only export for SmCryptoService.Sm2Verify on Windows.
    final output = Platform.environment['PUDDING_SM2_VECTORS'];
    if (output != null) {
      File(output).writeAsStringSync(
          '${jsonEncode({
                'message': text,
                'signature': signature,
                'publicKey': key,
                'fingerprint': signer.fingerprint,
              })}\n',
          mode: FileMode.append);
    }
  }

  void verifyHeaders(Json h, String method, String path) {
    expect(h['X-Device-Key-Algorithm'], 'sm2');
    expect(h['X-Device-Id'], 'dev');
    expect(DateTime.parse(h.str('X-Device-Timestamp')).isUtc, isTrue);
    verify('dev:${h["X-Device-Timestamp"]}:$method:$path',
        h.str('X-Device-Signature'));
  }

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
    expect(obj(claim.data)['devicePublicKeyBase64'], signer.publicKey);
    expect(obj(claim.data)['keyAlgorithm'], 'sm2');
    verify('qr:challenge', obj(claim.data).str('signatureBase64'));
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
        client.decide({'sessionId': 's', 'riskLevel': 'high'},
            Decision('a', 'approve', comment: '确认 “中文”\n第二行'),
            authorize: () async => true),
        throwsA(isA<Problem>()));
    expect(wire.calls.where((c) => c.path.endsWith('/decide')), hasLength(1));
    final decision = obj(wire.calls.first.data);
    expect(decision['keyAlgorithm'], 'sm2');
    final signature = decision.remove('deviceSignature') as String;
    verify(jsonEncode(decision), signature);
    verifyHeaders(wire.calls.first.headers, 'POST', '/api/sessions/s/decide');
    final refresh = obj(wire.calls.last.data);
    expect(refresh['keyAlgorithm'], 'sm2');
    verify('dev:${refresh["timestampUtc"]}', refresh.str('signatureBase64'));
    expect(vault.saved!.refresh, 'rotated');
    await api.get('/api/workspaces');
    expect(wire.calls.last.headers['Authorization'], 'Bearer next');
  });
  test('mismatched enrollment fingerprint cannot reach device polling',
      () async {
    final expiry = DateTime.now().toUtc().add(const Duration(minutes: 1));
    final qr = Enrollment(ServerProfile(), 'qr', 'challenge', expiry);
    wire.answers['POST /api/mobile/enrollments/qr/claim'] = (
      200,
      {
        'pollToken': 'poll',
        'verificationCode': '123456',
        'keyFingerprint': 'mismatch',
        'expiresAtUtc': expiry.toIso8601String()
      }
    );
    await expectLater(
        client.pair(qr, 'android', 'test',
            (_) => fail('unexpected verification code'), () => false),
        throwsA(isA<Problem>()));
    expect(wire.calls, hasLength(1));
    expect(vault.saved, isNull);
  });
  test('HTTP signs the path without query and WSS signs GET handshake',
      () async {
    await client.call('get', '/api/me/devices', query: {'offset': 42});
    verifyHeaders(wire.calls.single.headers, 'GET', '/api/me/devices');
    const path = '/ws/mobile/attention';
    verifyHeaders(await client.headers('GET', path), 'GET', path);
  });
  test(
      'high risk approval and rejection need a bound device and fresh authorization',
      () async {
    final approval = {'sessionId': 's', 'riskLevel': 'high'};
    for (final action in ['approve', 'reject']) {
      await expectLater(
          client.decide(approval, Decision('a', action),
              authorize: () async => false),
          throwsA(isA<Problem>()));
    }
    await expectLater(client.decide(approval, Decision('a', 'approve')),
        throwsA(isA<Problem>()));
    client.session = const Session('', 'account', '', 'user');
    await expectLater(
        client.decide(approval, Decision('a', 'approve'),
            authorize: () async => true),
        throwsA(isA<Problem>()));
    expect(wire.calls, isEmpty);
  });
  const root = '/api/auth/qr-login/login-1';
  Json loginCode() => {
        'v': 1,
        'kind': 'pudding_web_login',
        'server': defaultServer,
        'loginId': 'login-1',
        'challenge': '挑战',
        'expiresAtUtc': DateTime.now()
            .toUtc()
            .add(const Duration(seconds: 90))
            .toIso8601String(),
        'clientIp': 'do not trust this',
        'userAgent': 'spoofed',
      };
  Future<WebLoginReview> inspect() {
    wire.answers['GET $root/status'] = (
      200,
      {
        'status': 'pending',
        'clientIp': '192.0.2.3',
        'userAgent': 'Edge / Windows'
      }
    );
    return WebLoginReview.inspect(client, loginCode());
  }

  test(
      'server-supplied QR preview, biometric confirmation, both SM2 signatures, no replay',
      () async {
    final review = await inspect();
    expect(review.server, defaultServer);
    expect(review.clientIp, '192.0.2.3');
    expect(review.browser, 'Edge / Windows');
    wire.answers['POST $root/confirm'] = (200, {'status': 'confirmed'});
    var checks = 0;
    Future<void> confirm() => review.submit(
        approve: true,
        authenticate: () async {
          expect(wire.calls.length, 1);
          checks++;
          return true;
        },
        active: () => true);
    await confirm();
    await expectLater(confirm(), throwsA(isA<Problem>()));
    expect(checks, 1);
    expect(wire.calls, hasLength(2));
    final call = wire.calls.last;
    expect(call.path, '$root/confirm');
    expect(call.method, 'POST');
    expect(call.extra['sensitive'], isTrue);
    expect(call.headers['Authorization'], 'Bearer access');
    verifyHeaders(call.headers, 'POST', '$root/confirm');
    final body = obj(call.data);
    expect(body['deviceId'], 'dev');
    expect(body['keyAlgorithm'], 'sm2');
    expect(DateTime.parse(body.str('timestampUtc')).isUtc, isTrue);
    verify('qr_login:login-1:挑战:dev:${body["timestampUtc"]}',
        body.str('signatureBase64'));
  });
  test('refusal signs the reject request without signing login authorization',
      () async {
    final review = await inspect();
    await review.submit(
        approve: false,
        authenticate: () => fail('unexpected authentication'),
        active: () => true);
    final request = wire.calls.last;
    expect(request.path, '$root/reject');
    expect(request.method, 'POST');
    verifyHeaders(request.headers, 'POST', '$root/reject');
    expect(obj(request.data), isNot(contains('signatureBase64')));
  });
  test('unbound, malformed, mismatched and expired QR never reach transport',
      () async {
    for (final delta in <Json>[
      {'server': 'https://other.example'},
      {'server': 'http://pudding.morenote.top'},
      {'loginId': '..'},
      {'loginId': 'a/b'},
      {'v': 2},
      {'challenge': ''},
      {'kind': 'pudding_device_enroll'},
      {'expiresAtUtc': '2020-01-01T00:00:00Z'},
    ]) {
      await expectLater(
          WebLoginReview.inspect(client, {...loginCode(), ...delta}),
          throwsA(isA<Problem>()));
    }
    client.session = const Session('', 'account', '', 'user');
    await expectLater(inspect(), throwsA(isA<Problem>()));
    expect(wire.calls, isEmpty);
  });
  test('expired or unverifiable login status prevents authorization', () async {
    for (final data in [
      {'status': 'consumed'},
      {'status': 'pending'},
      {
        'status': 'pending',
        'challenge': 'other',
        'clientIp': '192.0.2.4',
        'userAgent': 'Chrome'
      }
    ]) {
      wire.answers['GET $root/status'] = (200, data);
      await expectLater(
          WebLoginReview.inspect(client, loginCode()), throwsA(isA<Problem>()));
    }
    expect(wire.calls.every((r) => r.method == 'GET'), isTrue);
  });
  test(
      'failed verification and changed session never submit, 401 does not replay',
      () async {
    for (final accepted in [false, true]) {
      final review = await inspect();
      var active = true;
      await expectLater(
          review.submit(
              approve: true,
              authenticate: () async {
                active = !accepted;
                return accepted;
              },
              active: () => active),
          throwsA(isA<Problem>()));
    }
    expect(wire.calls.every((r) => r.method == 'GET'), isTrue);
    final review = await inspect();
    wire.answers['POST $root/confirm'] = (401, {});
    wire.answers['POST /api/mobile/auth/refresh'] =
        (200, {'accessToken': 'next', 'refreshToken': 'rotated'});
    await expectLater(
        review.submit(
            approve: true, authenticate: () async => true, active: () => true),
        throwsA(isA<Problem>()));
    expect(wire.calls.where((r) => r.path.endsWith('/confirm')), hasLength(1));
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
