import 'dart:convert';

import 'package:flutter/foundation.dart' show kDebugMode;
import 'package:uuid/uuid.dart';

const defaultServer = 'https://pudding.morenote.top';

enum DataSourceMode { live, mock }

typedef Json = Map<String, dynamic>;
Json obj(Object? value) =>
    value is Map<Object?, Object?> ? Map<String, dynamic>.from(value) : {};
List<Json> rows(Object? value, [String key = 'items']) {
  final list = value is List ? value : obj(value)[key];
  return list is List<Object?> ? list.map(obj).toList() : [];
}

extension Fields on Json {
  String str(String key, [String fallback = '']) =>
      this[key]?.toString() ?? fallback;
  int number(String key, [int fallback = 0]) =>
      int.tryParse(str(key)) ?? fallback;
  List<Json> list(String key) => rows(this, key);
  Json nested(String key) => obj(this[key]);
  List<String> strings(String key) =>
      (this[key] as List<Object?>?)?.map((e) => e.toString()).toList() ?? [];
}

String uid() => const Uuid().v4();
String esc(String s) => Uri.encodeComponent(s);
String utc() => DateTime.now().toUtc().toIso8601String();

class Problem implements Exception {
  final String message;
  const Problem(this.message);
  @override
  String toString() => message;
}

class BatchUnsupported extends Problem {
  const BatchUnsupported() : super('服务器不支持此批量操作');
}

class Resolved extends Problem {
  const Resolved([super.message = '已在其他设备处理，待办已更新']);
}

const offlineApproval = '网络未连接，审批未提交，请确认上下文后重新点击';

class ServerProfile {
  final String url;
  const ServerProfile._(this.url);
  factory ServerProfile([String address = defaultServer]) {
    final u = Uri.tryParse(address.trim());
    if (u == null ||
        !u.hasAuthority ||
        u.host.isEmpty ||
        u.userInfo.isNotEmpty ||
        u.hasQuery ||
        u.hasFragment ||
        !['', '/'].contains(u.path) ||
        u.scheme != 'https') {
      throw const Problem('请填写完整的 HTTPS 服务地址，例如 https://pudding.morenote.top');
    }
    return ServerProfile._(u.origin);
  }
  // Only the explicit switch in a debug build may opt into local cleartext.
  factory ServerProfile.development(String address) {
    final local = RegExp(
      r'^http://(127\.0\.0\.1|10\.0\.2\.2):([1-9][0-9]{0,4})/?$',
    ).firstMatch(address.trim());
    if (!kDebugMode || local == null || int.parse(local[2]!) > 65535) {
      throw const Problem('开发模式仅支持 http://127.0.0.1:端口 或 http://10.0.2.2:端口');
    }
    return ServerProfile._(Uri.parse(address.trim()).origin);
  }

  bool get development => url.startsWith('http://');
  Uri get attentionSocket => Uri.parse(url).replace(
      scheme: development ? 'ws' : 'wss', path: '/ws/mobile/attention');

  // Core advertises the HTTPS policy origin even behind adb reverse. A QR
  // must never enable HTTP or choose a different local port.
  ServerProfile qrTarget(String advertised) {
    if (!development) return ServerProfile(advertised);
    if (advertised == url || ServerProfile(advertised).url == defaultServer) {
      return this;
    }
    throw const Problem('二维码与开发服务器不匹配，请核对地址后重新扫码');
  }

  String get key => base64Url.encode(utf8.encode(url));
}

class Enrollment {
  final String id, challenge;
  final ServerProfile server;
  final DateTime expires;
  Enrollment(this.server, this.id, this.challenge, this.expires);
  factory Enrollment.parse(String text, ServerProfile fallback) {
    // Manual entry also accepts the complete QR text or id:challenge.
    final parts = text.trim().split(':');
    final m = text.trim().startsWith('{')
        ? obj(jsonDecode(text))
        : <String, dynamic>{
            'kind': 'pudding_device_enroll',
            'v': 1,
            'server': fallback.url,
            'enrollmentId': parts.first,
            'challenge': parts.skip(1).join(':'),
            'expiresAtUtc': DateTime.now()
                .toUtc()
                .add(const Duration(seconds: 120))
                .toIso8601String(),
          };
    final exp = DateTime.tryParse(m.str('expiresAtUtc'));
    if (m.containsKey('keyAlgorithm') && m['keyAlgorithm'] != 'sm2') {
      throw const Problem('该配对码不支持新版设备密钥，请在网页上更新后重新生成');
    }
    if (m['v'] != 1 ||
        m['kind'] != 'pudding_device_enroll' ||
        m['enrollmentId'] is! String ||
        !RegExp(r'^[a-zA-Z0-9_-]{1,128}$').hasMatch(m.str('enrollmentId')) ||
        m['challenge'] is! String ||
        m.str('challenge').trim().isEmpty ||
        m.str('challenge').length > 1024 ||
        exp == null ||
        !exp.isUtc ||
        !exp.isAfter(DateTime.now())) {
      throw const Problem('配对码不完整或已过期，请重新生成并输入 编号:挑战码');
    }
    return Enrollment(
      fallback.qrTarget(m.str('server')),
      m.str('enrollmentId'),
      m.str('challenge'),
      exp,
    );
  }
}

class Session {
  final String deviceId, access, refresh, user;
  final DateTime? expires;
  const Session(
    this.deviceId,
    this.access,
    this.refresh,
    this.user, [
    this.expires,
  ]);
  factory Session.fromJson(Json j, [Session? prev]) {
    final user = j.nested('user');
    final token = j.str('accessToken', j.str('token'));
    if (token.isEmpty) {
      throw const Problem('登录未完成，请检查账号密码或改用扫码配对');
    }
    return Session(
      j.str('deviceId', prev?.deviceId ?? ''),
      token,
      j.str('refreshToken', prev?.refresh ?? ''),
      user.str(
        'name',
        user.str('displayName', user.str('userId', prev?.user ?? '已登录')),
      ),
      DateTime.tryParse(j.str('accessTokenExpiresAtUtc')),
    );
  }
  Json toJson() => {
        'deviceId': deviceId,
        'accessToken': access,
        'refreshToken': refresh,
        'user': {'name': user},
        'accessTokenExpiresAtUtc': expires?.toUtc().toIso8601String(),
      };
}

class MobileEvent {
  final String id, type, workspace;
  final DateTime time;
  final Json payload;
  MobileEvent(this.id, this.type, this.workspace, this.time, this.payload);
  factory MobileEvent.fromJson(Json j) => MobileEvent(
        j.str('eventId'),
        j.str('eventType').isEmpty ? j.str('type') : j.str('eventType'),
        j.str('workspaceId'),
        DateTime.tryParse(j.str('occurredAtUtc', j.str('timestamp'))) ??
            DateTime.now(),
        j.containsKey('payload')
            ? j.nested('payload')
            : {
                ...j.nested('data'),
                if (j['sessionId'] != null) 'sessionId': j['sessionId'],
                if (j['agentId'] != null) 'agentId': j['agentId'],
              },
      );
  Json toJson() => {
        'eventId': id,
        'eventType': type,
        'workspaceId': workspace,
        'occurredAtUtc': time.toUtc().toIso8601String(),
        'payload': payload,
      };
}

const levels = {
  'muted': '禁止提示音提醒',
  'attention_only': '仅需要我的时候提醒',
  'smart': '智能提醒',
  'verbose': '详细提醒',
};
const defaultPrefs = <String, dynamic>{
  'level': 'muted',
  'desktopEscalationSeconds': 60,
  'quietHours': {'enabled': false, 'start': '22:30', 'end': '08:00'},
  'lockScreenRedact': true,
  'channels': ['mobile_app'],
};

class Decision {
  final String approvalId, decision, comment, idempotencyKey;
  final int? minutes;
  final bool suggest;
  Decision(
    this.approvalId,
    this.decision, {
    this.minutes,
    this.comment = '',
    this.suggest = false,
  }) : idempotencyKey = uid() {
    if (!['approve', 'approve_lease', 'reject'].contains(decision) ||
        minutes != null &&
            (![15, 30, 60].contains(minutes) || decision != 'approve_lease')) {
      throw const Problem('请选择有效的审批时长');
    }
  }
  Json toJson() => {
        'approvalId': approvalId,
        'decision': decision,
        'reason': comment,
        'comment': comment,
        'suggestAutoRule': suggest && decision != 'reject',
        'idempotencyKey': idempotencyKey,
        if (decision == 'approve_lease')
          'leaseScope':
              minutes == null ? 'current_task' : 'agent_workspace_tool',
        if (minutes != null) 'leaseMinutes': minutes,
      };
}

const stages = {
  'research': '调研',
  'plan': '规划',
  'implement': '实施',
  'verify': '验证',
  'approve': '验收',
};
const commands = {
  'run-now': '立即运行',
  'stop-execution': '停止执行',
  'resume': '恢复',
  'requeue': '重排',
  'close': '关闭',
  'cancel': '取消任务',
  'reopen': '重新打开',
  'archive': '归档',
  'mark-failed': '标记失败',
  'delete': '删除',
};
String itemId(Json m) => m.str(
      'questionId',
      m.str(
        'approvalId',
        m.str('confirmationId', m.str('alertId', m.str('taskId'))),
      ),
    );
