import 'dart:io';
import 'dart:convert';

import 'package:flutter_foreground_task/flutter_foreground_task.dart';
import 'package:flutter_local_notifications/flutter_local_notifications.dart';

import '../config/models.dart';

abstract class PushTransportAdapter {
  Future<void> show(
    String ws,
    String id,
    String link,
    String title,
    int count,
    Json prefs, {
    bool test = false,
  });
  Future<void> cancel(String ws, String id);
  Future<void> keepAlive(bool enabled);
  Future<void> clear();
}

bool audible(Json p, String route, DateTime now) {
  if ((DateTime.tryParse(p.str('muteUntil'))?.isAfter(now) ?? false) ||
      p['level'] == 'muted') {
    return false;
  }
  final quiet = p.nested('quietHours');
  if (quiet['enabled'] == true) {
    final time =
        '${now.hour.toString().padLeft(2, "0")}:${now.minute.toString().padLeft(2, "0")}';
    final a = quiet.str('start'), b = quiet.str('end');
    if (a.compareTo(b) < 0
        ? time.compareTo(a) >= 0 && time.compareTo(b) < 0
        : time.compareTo(a) >= 0 || time.compareTo(b) < 0) {
      return false;
    }
  }
  return p['level'] == 'verbose' ||
      route.startsWith('/inbox') ||
      p['level'] == 'smart' && route.startsWith('/tasks');
}

int notificationId(String ws, String id) =>
    utf8.encode('$ws:$id').fold(17, (int v, b) => (v * 31 + b) & 0x7fffffff);

class LocalNotifications implements PushTransportAdapter {
  final plugin = FlutterLocalNotificationsPlugin();
  Future<String?> init(void Function(String?) open) async {
    FlutterForegroundTask.init(
      androidNotificationOptions: AndroidNotificationOptions(
        channelId: 'pudding_link',
        channelName: '后台连接',
        onlyAlertOnce: true,
      ),
      iosNotificationOptions: const IOSNotificationOptions(),
      foregroundTaskOptions: ForegroundTaskOptions(
        eventAction: ForegroundTaskEventAction.nothing(),
      ),
    );
    await plugin.initialize(
      settings: const InitializationSettings(
        android: AndroidInitializationSettings('@mipmap/ic_launcher'),
        iOS: DarwinInitializationSettings(),
        macOS: DarwinInitializationSettings(),
      ),
      onDidReceiveNotificationResponse: (r) => open(r.payload),
    );
    final launch = await plugin.getNotificationAppLaunchDetails();
    return launch?.didNotificationLaunchApp == true
        ? launch?.notificationResponse?.payload
        : null;
  }

  Future<bool> permissions() async =>
      await plugin
          .resolvePlatformSpecificImplementation<
              AndroidFlutterLocalNotificationsPlugin>()
          ?.requestNotificationsPermission() ??
      true;
  @override
  Future<void> show(
    String ws,
    String id,
    String link,
    String title,
    int count,
    Json prefs, {
    bool test = false,
  }) async {
    if (test && !await permissions()) {
      throw const Problem('通知权限已关闭，请在系统设置中允许通知后重试');
    }
    final sound = audible(prefs, link, DateTime.now());
    final body = prefs['lockScreenRedact'] != false
        ? 'PuddingStudio · 有 $count 项待处理（工作区 $ws）'
        : title;
    final darwin = DarwinNotificationDetails(
      presentSound: sound,
      threadIdentifier: 'pudding-attn-$ws',
    );
    await plugin.show(
      id: notificationId(ws, id),
      title: 'Pudding',
      body: body,
      payload: jsonEncode({'ws': ws, 'link': link}),
      notificationDetails: NotificationDetails(
        android: AndroidNotificationDetails(
          sound ? 'attention_loud' : 'attention_silent',
          sound ? '重要提醒' : '静音提醒',
          groupKey: 'pudding-attn-$ws',
          playSound: sound,
          enableVibration: sound,
          importance: sound ? Importance.high : Importance.low,
          onlyAlertOnce: true,
        ),
        iOS: darwin,
        macOS: darwin,
      ),
    );
  }

  @override
  Future<void> cancel(String ws, String id) =>
      plugin.cancel(id: notificationId(ws, id));
  @override
  Future<void> clear() => plugin.cancelAll();
  @override
  Future<void> keepAlive(bool enabled) async {
    if (!Platform.isAndroid) {
      return;
    }
    if (enabled) {
      if (!await permissions()) {
        throw const Problem('请先在系统设置中允许通知');
      }
      if (!await FlutterForegroundTask.isRunningService) {
        final result = await FlutterForegroundTask.startService(
          serviceId: 846,
          notificationTitle: 'Pudding · 后台连接',
          notificationText: '正在接收工作区提醒，在「我的」中可关闭',
        );
        if (result is ServiceRequestFailure) {
          throw const Problem('无法启动后台连接，请检查电池与通知设置');
        }
      }
    } else if (await FlutterForegroundTask.isRunningService) {
      await FlutterForegroundTask.stopService();
    }
  }
}
