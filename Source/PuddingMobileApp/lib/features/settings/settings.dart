import 'dart:io';
import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import '../../app/state.dart';
import '../../app/theme.dart';
import '../../app/router.dart' show reminders;
import '../inbox/approval.dart';
import '../onboarding/connect.dart';

class SettingsPage extends ConsumerStatefulWidget {
  const SettingsPage({super.key});
  @override
  ConsumerState<SettingsPage> createState() => _SettingsState();
}

class _SettingsState extends ConsumerState<SettingsPage> {
  MobileState get s => ref.read(mobile);
  Json stats = {};
  List<Json> devices = [], rules = [];
  String? issue;
  @override
  void initState() {
    super.initState();
    sync();
  }

  Future<void> sync() async {
    final api = s.api;
    issue = null;
    Future<void> load(String path, void Function(Object?) set) async {
      try {
        final v =
            await api.get(path, path.endsWith('/stats') ? {'days': 7} : null);
        if (mounted && s.api == api) {
          set(v);
        }
      } catch (e) {
        issue = explain(e);
      }
    }

    await Future.wait([
      load('/api/tool-approval/stats', (v) => stats = obj(v)),
      load('/api/me/approval-hotspots', (v) {
        s.inbox['approvalHotspots'] = rows(v);
        s.changed();
      }),
      load('/api/tool-approval/allowlist', (v) => rules = rows(v)),
      load('/api/me/devices', (v) => devices = rows(v))
    ]);
    if (mounted) {
      setState(() {});
    }
  }

  Future<void> server() async {
    final choice = await choose(context, '切换或添加服务器',
        {for (final url in s.servers) url: url, '+': '添加服务器'});
    if (!mounted || choice == null) {
      return;
    }
    if (choice == '+') {
      await Navigator.push<void>(
          context, MaterialPageRoute(builder: (_) => const ConnectPage()));
    } else {
      await attempt(context, () => s.select(ServerProfile(choice)));
    }
  }

  Future<void> quiet() async {
    final current = s.prefs.nested('quietHours');
    final choice =
        await choose(context, '免打扰时段', {'custom': '选择开始和结束时间', 'off': '关闭免打扰'});
    if (choice == null || !mounted) {
      return;
    }
    if (choice == 'off') {
      await update('quietHours', {...current, 'enabled': false});
      return;
    }
    final hours = <String, dynamic>{'enabled': true};
    for (final key in ['start', 'end']) {
      if (!mounted) {
        return;
      }
      final parts =
          current.str(key, key == 'start' ? '22:30' : '08:00').split(':');
      final time = await showTimePicker(
          context: context,
          helpText: key == 'start' ? '开始免打扰' : '结束免打扰',
          initialTime: TimeOfDay(
              hour: int.tryParse(parts.first) ?? 0,
              minute: int.tryParse(parts.last) ?? 0));
      if (time == null) {
        return;
      }
      hours[key] =
          '${time.hour.toString().padLeft(2, "0")}:${time.minute.toString().padLeft(2, "0")}';
    }
    if (mounted) {
      await update('quietHours', hours);
    }
  }

  Future<void> update(String key, Object value) =>
      attempt(context, () => s.preferences({key: value}));
  Future<void> test() async {
    await attempt(context, () async {
      final q = s.inbox.list('questions').firstOrNull;
      final id = q == null ? 'test' : itemId(q);
      await s.push?.show(
          s.ws,
          id,
          q == null ? '/inbox' : '/inbox/question/${esc(id)}',
          '这是一条测试提醒',
          s.pendingItems.length,
          {...s.prefs, 'muteUntil': s.settings['muteUntil']},
          test: true);
    }, success: '已请求系统显示测试提醒');
  }

  Future<void> phrase() async {
    final text = await prompt(context, '添加快捷短语');
    if (text != null && mounted) {
      s.setting('phrases', {...s.phrases, text}.toList());
    }
  }

  Widget tile(String label, String detail, VoidCallback tap,
          {IconData icon = Icons.chevron_right}) =>
      ListTile(
          contentPadding: EdgeInsets.zero,
          title: Text(label),
          subtitle: detail.isEmpty ? null : Text(detail),
          trailing: Icon(icon),
          onTap: tap);
  Widget toggle(String title, bool checked, ValueChanged<bool> change,
          [String? hint]) =>
      SwitchListTile(
          contentPadding: EdgeInsets.zero,
          title: Text(title),
          subtitle: hint == null ? null : Text(hint),
          value: checked,
          onChanged: change);
  @override
  Widget build(BuildContext c) {
    final state = ref.watch(mobile), quietHours = s.prefs.nested('quietHours');
    final manual =
            stats.number('manualCount', stats.number('ticketNeedHumanCount')),
        auto = stats.number('allowlistHitCount') +
            stats.number('implicitApprovedCount');
    final rate = double.tryParse(stats.str('autoApprovalRate')) ??
        (manual + auto == 0 ? 0 : auto / (manual + auto));
    final device =
        devices.where((d) => d['deviceId'] == s.deviceId).firstOrNull;
    const waits = {'0': '立即同步', '30': '30 秒', '60': '60 秒', '180': '180 秒'};
    return RefreshIndicator(
        onRefresh: sync,
        child: ListView(
            padding: const EdgeInsets.symmetric(horizontal: 14),
            children: [
              const Heading('我的与设备'),
              Panel([
                ListTile(
                    contentPadding: EdgeInsets.zero,
                    leading:
                        const CircleAvatar(child: Icon(Icons.person_outline)),
                    title: Text(s.user),
                    subtitle: Text(s.server.url),
                    trailing: Tag(s.connection)),
                Text(
                    '最近心跳 · ${s.heartbeat?.toLocal().toString().split(".").first ?? "等待连接"}'),
                tile('切换 / 添加服务器', '已保存 ${s.servers.length} 个地址', server),
                tile(
                    '扫一扫',
                    '绑定设备或扫码登录网页',
                    () => Navigator.push<void>(
                        c,
                        MaterialPageRoute(
                            builder: (_) => const ConnectPage(scan: true))),
                    icon: Icons.qr_code_scanner)
              ]),
              Panel([
                const Heading('提醒与后台连接'),
                tile(
                    '提醒级别',
                    s.muted
                        ? '临时静音'
                        : levels[s.prefs['level']] ?? levels['muted']!,
                    () => reminders(c, state)),
                tile('桌面未响应后提醒',
                    waits[s.prefs.str('desktopEscalationSeconds')] ?? '60 秒',
                    () async {
                  final v = await choose(c, '等待时间', waits);
                  if (v != null && mounted) {
                    await update('desktopEscalationSeconds', int.parse(v));
                  }
                }),
                tile(
                    '免打扰时段',
                    quietHours['enabled'] == true
                        ? '${quietHours["start"]} – ${quietHours["end"]}'
                        : '关闭',
                    quiet),
                toggle('锁屏隐藏消息内容', s.prefs['lockScreenRedact'] != false,
                    (v) => update('lockScreenRedact', v)),
                if (Platform.isAndroid)
                  toggle(
                      '后台保持连接',
                      s.settings['alive'] == true,
                      (v) => attempt(c, () async {
                            await state.push?.keepAlive(v);
                            state.setting('alive', v);
                          }),
                      '会常驻通知栏并增加耗电。若收不到提醒，请在系统电池设置中允许后台运行。'),
                OutlinedButton.icon(
                    onPressed: test,
                    icon: const Icon(Icons.notifications_active_outlined),
                    label: const Text('发送测试提醒'))
              ]),
              Panel([
                Heading(
                    stats.containsKey('autoApprovalRate')
                        ? '自动审批 · 近 7 天'
                        : '自动审批 · 累计',
                    trailing: IconButton(
                        tooltip: '刷新统计',
                        onPressed: sync,
                        icon: const Icon(Icons.refresh))),
                if (issue != null) Retry(issue!, sync),
                if (stats.isNotEmpty)
                  Wrap(spacing: 10, runSpacing: 6, children: [
                    Tag('自动放行 ${(rate * 100).toStringAsFixed(1)}%'),
                    Tag('人工打扰 $manual 次'),
                    Tag('${rules.length} 条规则')
                  ]),
                for (final h in s.hotspots) AutoRuleSuggestionBanner(s, h),
                if (s.hotspots.isEmpty)
                  tile('暂无高频打扰建议', '点击刷新统计', sync, icon: Icons.refresh)
              ]),
              Panel([
                Heading('快捷短语',
                    trailing: IconButton(
                        tooltip: '添加短语',
                        onPressed: phrase,
                        icon: const Icon(Icons.add))),
                Wrap(spacing: 6, children: [
                  for (final value in s.phrases)
                    InputChip(
                        label: Text(value),
                        onDeleted: () =>
                            s.setting('phrases', s.phrases..remove(value)))
                ])
              ]),
              Panel([
                const Heading('安全与设备'),
                toggle('高危审批需要指纹或面容确认', s.settings['verifyRisk'] != false,
                    (v) => s.setting('verifyRisk', v), '不支持生物识别时仍需右滑确认'),
                toggle('开启应用锁', s.settings['appLock'] == true, (v) async {
                  if (await state.biometric.verify(appLock: true)) {
                    state.setting('appLock', v);
                  } else if (c.mounted) {
                    toast(c, '未通过验证，请在系统设置中录入指纹或面容后重试');
                  }
                }),
                Text(device?.str('deviceName') ??
                    s.settings.str('deviceName', '我的手机')),
                SelectableText('公钥指纹 · ${s.fingerprint}'),
                for (final d
                    in devices.where((d) => d['deviceId'] != s.deviceId))
                  tile(d.str('deviceName', '其他设备'), '解除绑定', () async {
                    if (await confirm(c, '解除设备绑定？', d.str('deviceName')) &&
                        c.mounted) {
                      await attempt(c, () async {
                        await state.backend!.call('DELETE',
                            '/api/me/devices/${esc(d.str("deviceId"))}',
                            sensitive: true);
                        await sync();
                      });
                    }
                  }, icon: Icons.link_off),
                TextButton(
                    onPressed: () async {
                      if (await confirm(
                              c, '解绑并退出当前设备？', '移除本机在此服务器上的登录信息和缓存。') &&
                          c.mounted) {
                        await attempt(c, state.unbind);
                      }
                    },
                    child: Text('解绑并退出当前设备',
                        style: TextStyle(color: Theme.of(c).colorScheme.error)))
              ]),
              Panel([
                const Heading('开发者与连接'),
                toggle(
                    '本地仿真模式（Mock）',
                    s.mock,
                    (v) => attempt(c,
                        () => v ? state.useMock() : state.select(state.server)),
                    s.mock ? '使用本地示例数据，关闭后连接真实服务器' : '使用真实服务器'),
                if (s.mock)
                  TextButton(onPressed: s.useMock, child: const Text('重置示例数据'))
              ])
            ]));
  }
}
