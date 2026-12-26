import 'dart:async';
import 'dart:convert';

import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/legacy.dart';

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
  final vault = deviceVault;
  MobileState(this.cache, {this.push, BiometricGuard? guard})
      : biometric = guard ?? BiometricGuard();
  DataSourceMode mode = DataSourceMode.live;
  bool get mock => mode == DataSourceMode.mock;
  ServerProfile server = ServerProfile();
  List<String> get servers => {
        defaultServer,
        ...obj(cache.read('profiles')).strings('urls'),
        if (!server.development) server.url,
      }.toList();
  Backend? backend;
  late WorkspaceApi api;
  String ws = 'default',
      connection = '离线',
      fingerprint = '',
      user = '',
      deviceId = '';
  String get scope => mock ? 'mock' : server.key;
  bool wasResolved(String id) => _resolved.contains(id);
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
  int _refreshId = 0;
  int _preferenceId = 0;
  final _resolved = <String>{};
  final decisionsInFlight = <String>{};
  String? _chatFocus, _taskFocus;
  int activeTab = 0;
  void focusTab(int index) {
    activeTab = index;
    sessionId = index == 1 ? _chatFocus : null;
    taskId = index == 2 ? _taskFocus : null;
    unawaited(presence());
  }

  void focusChat(String? id) {
    _chatFocus = id;
    sessionId = id;
    taskId = null;
    unawaited(presence());
  }

  void focusTask(String? id) {
    _taskFocus = id;
    taskId = id;
    sessionId = null;
    unawaited(presence());
  }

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
    if (ready) {
      await disconnect();
    }
    mode = DataSourceMode.live;
    server = profile;
    cache.put('profiles', {'urls': servers});
    // Re-enter development mode explicitly on the next launch.
    cache.put('server', profile.development ? defaultServer : profile.url);
    cache.put('mode', 'live');
    if (!forceLogin) {
      final live = authenticated ?? await client(profile);
      if (live.session != null) {
        user = live.session!.user;
        deviceId = live.session!.deviceId;
        fingerprint = live.signer.fingerprint;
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
    if (ready) {
      await disconnect();
    }
    mode = DataSourceMode.mock;
    cache.put('mode', 'mock');
    final localSettings = cache.read('mock:settings');
    final localPrefs = cache.read('mock:prefs');
    cache.clear('mock:');
    cache.put('mock:identity', 'mock');
    cache.put('mock:settings', localSettings);
    cache.put('mock:prefs', localPrefs);
    user = '林晓 · 本地仿真';
    final simulation = FullMockBackendRepository(server: server)
      ..prefs = {...defaultPrefs, ...obj(localPrefs)};
    deviceId = simulation.boundDeviceId;
    fingerprint = simulation.signer.fingerprint;
    _activate(simulation);
  }

  void _activate(Backend b) {
    backend = b;
    final identity = mock
        ? 'mock'
        : deviceId.isEmpty
            ? user
            : deviceId;
    if (cache.read('$scope:identity') != identity) {
      cache.clear('$scope:');
      cache.put('$scope:identity', identity);
    }
    settings = obj(cache.read('$scope:settings'));
    locked = settings['appLock'] == true;
    spaces = rows(cache.read('$scope:spaces'));
    prefs = {...defaultPrefs, ...obj(cache.read('$scope:prefs'))};
    if (!mock && push is LocalNotifications) {
      unawaited((push! as LocalNotifications).permissions());
    }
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
    _chatFocus = _taskFocus = null;
    _resolved.clear();
    decisionsInFlight.clear();
    activeTab = 0;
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
          if (s == '已连' || s == '备用连接') {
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
    if (!ready || deviceId.isEmpty) {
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
    final gen = epoch,
        source = api,
        request = ++_refreshId,
        preferencesAtStart = _preferenceId;
    error = null;
    Future<void> part<T>(Future<T> load, void Function(T) update) async {
      try {
        final value = await load;
        if (gen == epoch && request == _refreshId) {
          update(value);
          changed();
        }
      } catch (e) {
        if (gen == epoch && request == _refreshId) {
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
        _hideResolved();
        write('inbox', inbox);
      }),
      part(source.hierarchy(), (v) {
        tasks = v;
        write('tasks', tasks);
      }),
      part(source.get('/api/me/attention-preferences'), (v) {
        if (_preferenceId != preferencesAtStart) {
          return;
        }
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
              'sourceKind': a.str(
                  'sourceKind', a.str('cliDriver').isEmpty ? 'api' : 'cli'),
              'unread': status.number(
                  'unreadCount', status.number('unread', a.number('unread'))),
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
    final gen = epoch;
    await backend!.call('PUT', '/api/me/attention-preferences', body: next);
    if (epoch != gen) {
      return;
    }
    _preferenceId++;
    prefs = next;
    cache.put('$scope:prefs', prefs);
    changed();
  }

  void _hideResolved() {
    for (final key in [
      'questions',
      'approvals',
      'blockedAlerts',
      'taskConfirmations',
    ]) {
      inbox[key] =
          inbox.list(key).where((m) => !_resolved.contains(itemId(m))).toList();
    }
  }

  void resolve(String id) {
    if (id.isEmpty) {
      return;
    }
    _resolved.add(id);
    _hideResolved();
    write('inbox', inbox);
    changed();
    unawaited(push?.cancel(ws, id));
  }

  Future<void> onEvent(MobileEvent e) async {
    final p = e.payload, type = e.type;
    final space = e.workspace.isEmpty ? ws : e.workspace;
    final id =
        itemId(p).isNotEmpty ? itemId(p) : p.str('attentionId', p.str('id'));
    if ([
      'attention.resolved',
      'approval.resolved',
      'question.answered',
    ].contains(type)) {
      if (space == ws) {
        // Task notices carry taskId, while inbox rows are keyed by request.
        if (p['taskId'] != null || p['hotspotId'] != null) {
          unawaited(refresh());
          await push?.cancel(space, id);
          return;
        }
        resolve(id);
        if (p['attentionId'] != null && p['attentionId'] != id) {
          await push?.cancel(space, p.str('attentionId'));
        }
      } else {
        await push?.cancel(space, id);
      }
      return;
    }
    if (space == ws) {
      events.add(e);
    }
    if (type == 'chat.turn_delta') {
      return;
    }
    if (type == 'chat.turn_completed') {
      final agent = p.str('agentId');
      if (agent.isNotEmpty &&
          sessionId != p['sessionId'] &&
          ['smart', 'verbose'].contains(prefs['level'])) {
        await push?.show(
            space,
            agent,
            '/chat/${esc(agent)}',
            '智能体已回复',
            pendingItems.length,
            {...prefs, 'muteUntil': settings['muteUntil']});
      }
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
      pending = payload;
      switchWorkspace(data.str('ws'));
      return;
    }
    navigate!(data.str('link', '/inbox'));
    pending = null;
  }

  @override
  void dispose() {
    epoch++;
    _beat?.cancel();
    _realtime?.close();
    backend?.close();
    events.close();
    super.dispose();
  }
}
