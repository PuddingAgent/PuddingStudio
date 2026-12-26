import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

import 'package:dio/dio.dart';

import '../config/models.dart';
import '../auth/device.dart';

abstract class Backend {
  ServerProfile get server;
  DeviceSigner get signer;
  String get boundDeviceId;
  Future<Object?> call(
    String method,
    String path, {
    Json? body,
    Json? query,
    bool sensitive = false,
  });
  Future<String> upload(String ws, String file);
  Future<Uint8List> image(String url);
  Future<void> decide(Json approval, Decision decision,
      {Future<bool> Function()? authorize}) async {
    final body = decision.toJson();
    if (approval['riskLevel'] == 'high') {
      final device = boundDeviceId;
      if (device.isEmpty) {
        throw const Problem('请先在「我的」扫码绑定设备，再处理高危审批');
      }
      if (authorize == null || !await authorize()) {
        throw const Problem('未通过验证，请在系统设置中录入指纹或面容后重试');
      }
      if (boundDeviceId != device) {
        throw const Problem('登录状态已变化，请重新打开审批');
      }
      body['keyAlgorithm'] = DeviceSigner.algorithm;
      body['deviceSignature'] = await signer.sign(jsonEncode(body));
    }
    await call('POST', '/api/sessions/${esc(approval.str("sessionId"))}/decide',
        body: body, sensitive: true);
  }

  void close();
}

class AuthRefreshInterceptor extends Interceptor {
  final Future<Session> Function() rotate;
  Future<Session>? _flight;
  AuthRefreshInterceptor(this.rotate);
  Future<Session> refresh() =>
      _flight ??= rotate().whenComplete(() => _flight = null);
}

class ApiClient extends Backend {
  @override
  final ServerProfile server;
  final TokenStore tokens;
  @override
  final DeviceSigner signer;
  @override
  String get boundDeviceId => _closed ? '' : session?.deviceId ?? '';
  final Dio dio;
  String workspace = 'default';
  Session? session;
  void Function()? onExpired;
  bool _closed = false;
  int _lastStamp = 0;

  // DeviceProof rejects reuse of device, timestamp, verb and path, including
  // requests with distinct query strings. Coarse clocks may repeat a tick.
  String _nextStamp() {
    final now = DateTime.now().microsecondsSinceEpoch;
    _lastStamp = now > _lastStamp ? now : _lastStamp + 1;
    return DateTime.fromMicrosecondsSinceEpoch(
      _lastStamp,
      isUtc: true,
    ).toIso8601String();
  }

  late final refresh = AuthRefreshInterceptor(_rotate);

  ApiClient(
    this.server,
    this.tokens,
    this.signer,
    this.session, {
    Dio? transport,
  }) : dio = transport ?? Dio() {
    dio.options = BaseOptions(
      baseUrl: server.url,
      connectTimeout: const Duration(seconds: 12),
      receiveTimeout: const Duration(seconds: 20),
      sendTimeout: const Duration(seconds: 30),
      followRedirects: false,
    );
    dio.interceptors.add(
      InterceptorsWrapper(
        onRequest: (o, h) async {
          try {
            if (o.uri.origin != server.url) {
              throw const Problem('地址与当前服务器不符');
            }
            if (o.path.startsWith('/api/me/questions/')) {
              o.headers['X-Client-Type'] = 'mobile';
            }
            if (o.path.startsWith('/api/v1/conversations/')) {
              o.headers['X-Workspace-Id'] = workspace;
            }
            if (o.extra['public'] != true) {
              o.headers.addAll(await headers(o.method, o.uri.path));
            }
            h.next(o);
          } catch (e) {
            h.reject(DioException(requestOptions: o, error: e));
          }
        },
        onError: (e, h) async {
          final o = e.requestOptions;
          if (e.response?.statusCode != 401 ||
              o.extra['public'] == true ||
              o.extra['retried'] == true) {
            return h.next(e);
          }
          if (session?.refresh.isNotEmpty != true) {
            onExpired?.call();
            return h.next(e);
          }
          try {
            if (o.headers['Authorization'] == 'Bearer ${session?.access}') {
              await refresh.refresh();
            }
            // An approval always needs a new user gesture, even after a successful refresh.
            if (o.extra['sensitive'] == true || o.data is FormData) {
              return h.next(e);
            }
            o.extra['retried'] = true;
            return h.resolve(await dio.fetch<Object?>(o));
          } on DioException catch (retryError) {
            // Preserve 409/404 from the authenticated retry.
            return h.next(o.extra['retried'] == true ? retryError : e);
          } catch (_) {
            return h.next(e);
          }
        },
      ),
    );
  }
  Future<Map<String, String>> headers(String method, String path) async {
    var s = session;
    if (s == null) {
      return {};
    }
    if (s.refresh.isNotEmpty &&
        s.expires?.isBefore(DateTime.now().add(const Duration(seconds: 20))) ==
            true) {
      s = await refresh.refresh();
    }
    final ts = _nextStamp();
    return {
      'Authorization': 'Bearer ${s.access}',
      if (s.deviceId.isNotEmpty) ...{
        'X-Device-Id': s.deviceId,
        'X-Device-Key-Algorithm': DeviceSigner.algorithm,
        'X-Device-Timestamp': ts,
        'X-Device-Signature': await signer.sign(
          '${s.deviceId}:$ts:${method.toUpperCase()}:$path',
        ),
      },
    };
  }

  Future<Session> _rotate() async {
    final old = session!;
    final ts = utc();
    try {
      final j = await public('POST', '/api/mobile/auth/refresh', {
        'deviceId': old.deviceId,
        'keyAlgorithm': DeviceSigner.algorithm,
        'refreshToken': old.refresh,
        'timestampUtc': ts,
        'signatureBase64': await signer.sign('${old.deviceId}:$ts'),
      });
      final next = Session.fromJson(j, old);
      if (j['status'] != 'approved' ||
          j['deviceId'] != old.deviceId ||
          j.str('refreshToken').isEmpty ||
          next.refresh == old.refresh ||
          j['keyAlgorithm'] != DeviceSigner.algorithm) {
        throw const Problem('设备身份不一致，请重新绑定');
      }
      if (_closed || session != old) {
        throw const Problem('登录状态已变化');
      }
      await tokens.save(next);
      return session = next;
    } on DioException catch (e) {
      if ([401, 403].contains(e.response?.statusCode)) {
        onExpired?.call();
      }
      rethrow;
    }
  }

  Future<Json> public(
    String method,
    String path, [
    Json? data,
    Json? query,
  ]) async =>
      obj(
        (await dio.request<Object?>(
          path,
          data: data,
          queryParameters: query,
          options: Options(method: method, extra: {'public': true}),
        ))
            .data,
      );
  Future<void> password(String username, String password) async {
    final j = await public('POST', '/api/login/account', {
      'username': username,
      'password': password,
    });
    if (j['status'] == 'mfa_required') {
      throw const Problem('账号需要二次验证，请使用扫码配对');
    }
    session = Session.fromJson(j);
    final u = obj(await call('GET', '/api/currentUser'));
    session = Session.fromJson({...j, 'user': u['data'] ?? u});
    await tokens.save(session!);
  }

  Future<void> pair(
    Enrollment qr,
    String platform,
    String name,
    void Function(String) code,
    bool Function() cancelled,
  ) async {
    if (qr.server.url != server.url || !qr.expires.isAfter(DateTime.now())) {
      throw const Problem('配对地址不匹配或已过期，请重新扫码');
    }
    final path = '/api/mobile/enrollments/${esc(qr.id)}';
    Future<Json> enrollment(String method, String action, Json fields) async {
      try {
        return method == 'POST'
            ? await public(method, '$path/$action', fields)
            : await public(method, '$path/$action', null, fields);
      } on DioException catch (e) {
        throw switch (e.response?.statusCode) {
          401 => const Problem('设备验证未通过，请在网页上重新生成配对码'),
          403 => const Problem('服务器未开放手机配对，请联系管理员开启后再试'),
          404 || 409 => const Problem('配对码已过期或被使用，请在网页上重新生成'),
          _ => const Problem('无法完成配对，请检查网络后重新扫码'),
        };
      }
    }

    final res = await enrollment('POST', 'claim', {
      'platform': platform,
      'deviceName': name,
      'appVersion': '1.0.1',
      'keyAlgorithm': DeviceSigner.algorithm,
      'devicePublicKeyBase64': signer.publicKey,
      'signatureBase64': await signer.sign('${qr.id}:${qr.challenge}'),
    });
    final exp = DateTime.tryParse(res.str('expiresAtUtc'));
    if (exp == null || !exp.isUtc || !exp.isAfter(DateTime.now())) {
      throw const Problem('配对码已失效，请在网页上重新生成');
    }
    if (res['keyFingerprint'] != signer.fingerprint) {
      throw const Problem('设备指纹不一致，请取消本次配对后重新扫码');
    }
    if (!RegExp(r'^\d{6}$').hasMatch(res.str('verificationCode')) ||
        res.str('pollToken').isEmpty) {
      throw const Problem('核对码无效，请重新配对');
    }
    code(res.str('verificationCode'));
    while (!cancelled() &&
        DateTime.now().isBefore(exp) &&
        DateTime.now().isBefore(qr.expires)) {
      await Future<void>.delayed(const Duration(seconds: 2));
      if (cancelled()) {
        return;
      }
      final j = await enrollment('GET', 'status', {
        'pollToken': res.str('pollToken'),
      });
      if (cancelled()) {
        return;
      }
      if (j['status'] == 'approved') {
        final s = Session.fromJson(j);
        if (s.deviceId.isEmpty ||
            s.refresh.isEmpty ||
            j['keyAlgorithm'] != DeviceSigner.algorithm) {
          throw const Problem('授权信息不完整，请重新配对');
        }
        await tokens.save(s);
        session = s;
        return;
      }
      if (['rejected', 'expired', 'denied'].contains(j['status'])) {
        break;
      }
    }
    throw const Problem('配对已过期或被拒绝，请重新扫码');
  }

  @override
  Future<Object?> call(
    String method,
    String path, {
    Json? body,
    Json? query,
    bool sensitive = false,
  }) async {
    try {
      return (await dio.request<Object?>(
        path,
        data: body,
        queryParameters: query,
        options: Options(method: method, extra: {'sensitive': sensitive}),
      ))
          .data;
    } on DioException catch (e) {
      final status = e.response?.statusCode;
      if (status == 400 &&
          obj(e.response?.data)['code'] == 'task_batch_no_changes') {
        throw const BatchUnsupported();
      }
      final data = obj(e.response?.data);
      final code = data['errorCode'] ?? data['code'];
      if (status == 409) {
        if (code == 'already_resolved') throw const Resolved();
        if (code == 'approval_expired') {
          throw const Resolved('审批已过期，请重新发起操作');
        }
        if (code == 'conversation_frozen') {
          throw const Resolved('对话已结束，无法继续审批。请重新发起对话');
        }
      }
      if (path.startsWith('/api/auth/qr-login/') &&
          (status == 404 || status == 409)) {
        throw const Problem('登录请求已失效或已处理，请在网页上刷新二维码后重新扫码');
      }
      if (status == 503 && path.startsWith('/api/me/questions/')) {
        throw const Problem('智能体暂时无法接收回复，请在智能体恢复后重试');
      }
      if (status == null || status == 408 || status == 504) {
        if (path.startsWith('/api/auth/qr-login/')) {
          throw const Problem('网络连接中断，请在网页上核对登录状态后重新扫码');
        }
        if (path.startsWith('/api/me/questions/')) {
          throw const Problem('网络连接中断，请刷新待办核对回复是否送达后再试');
        }
        throw Problem(sensitive ? offlineApproval : '网络未连接，请检查网络后重试');
      }
      if (status == 401 && sensitive && session?.refresh.isNotEmpty == true) {
        throw const Problem('验证未通过，请核对设备时间和登录状态后重新操作');
      }
      if (status == 401 || status == 403) {
        throw const Problem('当前登录已过期或无权限，请重新登录或联系管理员');
      }
      if (status == 409) {
        throw const Problem('内容已更新，请刷新后再试');
      }
      throw Problem(
        status == 404 ? '服务器暂未提供此功能，请更新服务后重试' : '服务器未接受操作，请刷新后检查输入再试',
      );
    }
  }

  @override
  Future<String> upload(String ws, String file) async {
    final data = FormData.fromMap({'file': await MultipartFile.fromFile(file)});
    final result = await dio.post<Object?>(
      '/api/workspaces/${esc(ws)}/vision-artifacts',
      data: data,
    );
    final id = obj(result.data).str('artifactId');
    if (id.isEmpty) {
      throw const Problem('图片上传失败，请重新选择');
    }
    return id;
  }

  @override
  Future<Uint8List> image(String url) async => Uint8List.fromList(
        (await dio.get<List<int>>(
          url,
          options: Options(responseType: ResponseType.bytes),
        ))
            .data!,
      );
  @override
  void close() {
    _closed = true;
    dio.close(force: true);
  }
}
