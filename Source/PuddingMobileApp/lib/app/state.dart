import 'dart:async';
import 'dart:convert';

import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/legacy.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';

import '../core/auth/device.dart';
import '../core/config/models.dart';
import '../core/mock/backend.dart';
import '../core/network/api.dart';
import '../core/network/realtime.dart';
import '../core/network/workspace.dart';
import '../core/notifications/push.dart';
import '../core/storage/cache.dart';

export '../core/config/models.dart';

final mobile = ChangeNotifierProvider<MobileState>(
  (ref) => throw StateError('Missing app scope'),
);

class MobileState extends ChangeNotifier {
  final CacheStore cache;
  final PushTransportAdapter? push;
  final BiometricGuard biometric;
  final vault = const FlutterSecureStorage();
  MobileState(this.cache, {this.push, BiometricGuard? guard})
      : biometric = guard ?? BiometricGuard();
  DataSourceMode mode = DataSourceMode.live;
  bool get mock => mode == DataSourceMode.mock;
  ServerProfile server = ServerProfile();
  List<String> get servers => {
        defaultServer,
        ...obj(cache.read('profiles')).strings('urls'),
        server.url,
      }.toList();
  Backend? backend;
  late WorkspaceApi api;
  String ws = 'default',
      connection = '离线',
      fingerprint = '',
      user = '',
      deviceId = '';
  String get scope => mock ? 'mock' : server.key;
  String get base => '$scope:$ws:';
  Json prefs = {...defaultPrefs}, settings = {}, inbox = {};
  List<Json> tasks = [], agents = [], spaces = [];
  String? error;
  bool get ready => backend != null;
  bool locked = false, foreground = true, busy = false;
  int epoch = 0;
  String? sessionId, taskId;
  DateTime? heartbeat;
  DateTime? get mutedUntil => DateTime.tryParse(settings.str('muteUntil'));
  bool get muted => mutedUntil?.isAfter(DateTime.now()) ?? false;
  final events = StreamController<MobileEvent>.broadcast();
  Timer? _beat;
  ReconnectingWsClient? _realtime;
  void Function(String path)? navigate;
  String? pending;
  String get linkUser => scope;
  List<Json> get pendingItems => [
        for (final key in [
          'approvals',
          'questions',
          'taskConfirmations',
          'blockedAlerts',
        ])
          ...inbox.list(key),
      ];
  List<Json> get hotspots => inbox
      .list('approvalHotspots')
      .where((h) => !settings.strings('ignored').contains(h['hotspotId']))
      .toList();
  List<String> get phrases => settings.containsKey('phrases')
      ? settings.strings('phrases')
      : ['继续推进', '汇报当前卡点', '转为任务'];
  void changed() => notifyListeners();
  Object? read(String k) => cache.read('$base$k');
  void write(String k, Object? value) => cache.put('$base$k', value);
  void setting(String k, Object? value) {
    settings = {...settings, k: value};
    cache.put('$scope:settings', settings);
    changed();
  }

  Future<void> boot() async {
    server = ServerProfile(cache.read('server') as String? ?? defaultServer);
    if (cache.read('mode') == 'mock') {
      await useMock();
      return;
    }
    await select(server);
  }

  Future<ApiClient> client(ServerProfile profile) async {
    final store = TokenStore(vault, profile);
    return ApiClient(profile, store, await store.signer(), await store.load());
  }

  Future<void> select(
    ServerProfile profile, {
    ApiClient? authenticated,
    bool forceLogin = false,
  }) async {
    await disconnect();
    mode = DataSourceMode.live;
    server = profile;
    cache.put('profiles', {'urls': servers});
    cache.put('server', profile.url);
    cache.put('mode', 'live');
    if (!forceLogin) {
      final live = authenticated ?? await client(profile);
      if (live.session != null) {
        user = live.session!.user;
        deviceId = live.session!.deviceId;
        fingerprint = await live.signer.fingerprint;
        live.onExpired = () {
          if (backend == live) {
            unawaited(select(profile, forceLogin: true));
          }
        };
        _activate(live);
      } else {
        live.close();
      }
    }
    changed();
  }

  Future<void> useMock() async {
    await disconnect();
    mode = DataSourceMode.mock;
    cache.put('mode', 'mock');
    cache.clear('mock:');
    user = '林晓 · 本地仿真';
    deviceId = 'mock';
    fingerprint = 'MOCK · 2A:74:CA:31';
    _activate(FullMockBackendRepository());
  }

  void _activate(Backend b) {
    backend = b;
    settings = obj(cache.read('$scope:settings'));
    locked = settings['appLock'] == true;
    spaces = rows(cache.read('$scope:spaces'));
    prefs = {...defaultPrefs, ...obj(cache.read('$scope:prefs'))};
    if (settings['alive'] == true) {
      unawaited(
        push?.keepAlive(true).catchError((Object _) => setting('alive', false)),
      );
    }
    switchWorkspace(settings.str('ws', 'default'));
    _beat = Timer.periodic(const Duration(seconds: 15), (_) {
      if (foreground) {
        unawaited(presence());
      }
      if (!muted && settings['muteUntil'] != null) {
        setting('muteUntil', null);
      }
    });
  }

  Future<void> disconnect() async {
    epoch++;
    _beat?.cancel();
    _realtime?.close();
    backend?.close();
    backend = null;
    tasks = [];
    agents = [];
    inbox = {};
    spaces = [];
    settings = {};
    locked = false;
    connection = '离线';
    heartbeat = null;
    sessionId = taskId = null;
    busy = false;
    if (push != null) {
      await push!.keepAlive(false);
      await push!.clear();
    }
  }

  Future<void> unbind() async {
    if (mock) {
      await select(server, forceLogin: true);
      return;
    }
    if (deviceId.isNotEmpty) {
      await backend!.call(
        'DELETE',
        '/api/me/devices/${esc(deviceId)}',
        sensitive: true,
      );
    }
    final store = TokenStore(vault, server);
    await disconnect();
    await store.remove();
    cache.clear('$scope:');
    changed();
  }

  void switchWorkspace(String name) {
    final gen = ++epoch;
    _realtime?.close();
    ws = name;
    error = null;
    sessionId = taskId = null;
    api = WorkspaceApi(backend!, ws);
    tasks = rows(read('tasks'));
    agents = rows(read('agents'));
    inbox = obj(read('inbox'));
    connection = mock ? '本地仿真' : '连接中';
    setting('ws', ws);
    if (!mock) {
      (backend! as ApiClient).workspace = ws;
      _realtime = ReconnectingWsClient(backend! as ApiClient, ws, onEvent, (s) {
        if (gen == epoch) {
          connection = s;
          changed();
          if (s == '已连') {
            unawaited(refresh());
          }
        }
      });
      unawaited(_realtime!.start());
    }
    unawaited(refresh());
    unawaited(presence());
  }

  Future<void> presence() async {
    final gen = epoch;
    if (!ready) {
      return;
    }
    try {
      await api.post('/api/me/presence/heartbeat', {
        'deviceId': deviceId,
        'clientKind': 'mobile_app',
        'focusState': foreground && !locked ? 'focused' : 'background',
        'activeWorkspaceId': ws,
        'activeSessionId': sessionId,
        'activeTaskId': taskId,
      });
      if (gen == epoch) {
        heartbeat = DateTime.now();
        changed();
      }
    } catch (_) {
      /* WS independently detects connection loss */
    }
  }

  Future<void> refresh() async {
    if (!ready) {
      return;
    }
    final gen = epoch, source = api;
    error = null;
    Future<void> part<T>(Future<T> load, void Function(T) update) async {
      try {
        final value = await load;
        if (gen == epoch) {
          update(value);
          changed();
        }
      } catch (e) {
        if (gen == epoch) {
          error = e is Problem ? e.message : '部分内容未更新，请检查网络后重试';
          changed();
        }
      }
    }

    await Future.wait([
      part(source.get('/api/workspaces'), (v) {
        spaces = rows(v);
        cache.put('$scope:spaces', spaces);
      }),
      part(source.inbox(), (v) {
        inbox = v;
        write('inbox', inbox);
      }),
      part(source.hierarchy(), (v) {
        tasks = v;
        write('tasks', tasks);
      }),
      part(source.get('/api/me/attention-preferences'), (v) {
        prefs = {...defaultPrefs, ...obj(v)};
        cache.put('$scope:prefs', prefs);
      }),
      part(
        Future.wait([
          source.get('${source.root}/agents'),
          source.get('${source.root}/agents/status'),
        ]),
        (v) {
          final statuses = rows(v.last);
          agents = rows(v.first).map((a) {
            final id = a.str('agentId', a.str('id'));
            final status =
                statuses.where((s) => s['agentId'] == id).firstOrNull ??
                    obj(obj(v.last)[id]);
            return <String, dynamic>{
              ...a,
              ...status,
              'agentId': id,
              'name': a.str('name', a.str('displayName', id)),
            };
          }).toList();
          write('agents', agents);
        },
      ),
    ]);
    if (gen == epoch &&
        spaces.isNotEmpty &&
        !spaces.any((s) => s['workspaceId'] == ws) &&
        spaces.first.str('workspaceId').isNotEmpty) {
      switchWorkspace(spaces.first.str('workspaceId'));
    }
  }

  Future<void> preferences(Json patch) async {
    final next = {...prefs, ...patch};
    await backend!.call('PUT', '/api/me/attention-preferences', body: next);
    prefs = next;
    cache.put('$scope:prefs', prefs);
    changed();
  }

  void resolve(String id) {
    for (final key in [
      'questions',
      'approvals',
      'blockedAlerts',
      'taskConfirmations',
    ]) {
      inbox[key] = inbox.list(key).where((m) => itemId(m) != id).toList();
    }
    write('inbox', inbox);
    changed();
    unawaited(push?.cancel(ws, id));
  }

  Future<void> onEvent(MobileEvent e) async {
    final p = e.payload, type = e.type;
    final space = e.workspace.isEmpty ? ws : e.workspace;
    final id = p.str('attentionId', itemId(p));
    if ([
      'attention.resolved',
      'approval.resolved',
      'question.answered',
    ].contains(type)) {
      if (space == ws) {
        resolve(id);
      } else {
        await push?.cancel(space, id);
      }
      return;
    }
    if (space == ws) {
      events.add(e);
    }
    if (['chat.turn_delta', 'chat.turn_completed'].contains(type)) {
      return;
    }
    if (space == ws) {
      unawaited(refresh());
    }
    final link = switch (type) {
      'question.created' => '/inbox/question/${esc(p.str("questionId", id))}',
      'approval.requested' => '/inbox/approval/${esc(p.str("approvalId", id))}',
      'task.confirmation_requested' ||
      'task.updated' =>
        '/tasks/${esc(p.str("taskId"))}',
      'approval.hotspot_detected' => '/inbox',
      _ => '',
    };
    if (link.isNotEmpty &&
        (type != 'task.updated' || prefs['level'] == 'verbose')) {
      await push?.show(
        space,
        id,
        link,
        p.str('title', '有新的待处理事项'),
        pendingItems.length + 1,
        {...prefs, 'muteUntil': settings['muteUntil']},
      );
    }
  }

  void open(String? payload) {
    if (payload == null) {
      return;
    }
    if (!ready || locked || navigate == null) {
      pending = payload;
      return;
    }
    final data = obj(jsonDecode(payload));
    if (data.str('ws', ws) != ws) {
      switchWorkspace(data.str('ws'));
    }
    navigate!(data.str('link', '/inbox'));
    pending = null;
  }

  @override
  void dispose() {
    _beat?.cancel();
    _realtime?.close();
    backend?.close();
    events.close();
    super.dispose();
  }
}
