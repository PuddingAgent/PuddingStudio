import 'dart:convert';
import 'dart:io';

import 'package:flutter/foundation.dart' show kDebugMode;
import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:mobile_scanner/mobile_scanner.dart';

import '../../app/state.dart';
import '../../app/theme.dart';
import '../../core/auth/web_login.dart';
import '../../core/mock/backend.dart';

class Scanner extends StatefulWidget {
  const Scanner({super.key});
  @override
  State<Scanner> createState() => _ScannerState();
}

class _ScannerState extends State<Scanner> {
  bool done = false;
  @override
  Widget build(BuildContext c) => Scaffold(
        appBar: AppBar(title: const Text('扫一扫')),
        body: MobileScanner(
          errorBuilder: (c, e) => Center(
            child: TextButton(
              onPressed: () => Navigator.pop(c),
              child: const Text('无法使用相机，返回手动配对'),
            ),
          ),
          onDetect: (capture) {
            final text = capture.barcodes.firstOrNull?.rawValue;
            if (!done && text != null) {
              done = true;
              Navigator.pop(c, text);
            }
          },
        ),
      );
}

class ConnectPage extends ConsumerStatefulWidget {
  final bool scan;
  const ConnectPage({super.key, this.scan = false});
  @override
  ConsumerState<ConnectPage> createState() => _ConnectPageState();
}

class _ConnectPageState extends ConsumerState<ConnectPage> {
  late final address = TextEditingController(text: ref.read(mobile).server.url);
  String username = '', password = '', pairCode = '', device = '我的手机';
  bool account = false, running = false;
  late bool development = ref.read(mobile).server.development;
  ServerProfile get selectedServer => development
      ? ServerProfile.development(address.text)
      : ServerProfile(address.text);
  bool retryScan = false;
  int ticket = 0;
  String? code, error, fingerprint;
  @override
  void initState() {
    super.initState();
    if (widget.scan) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) {
          scan();
        }
      });
    }
  }

  @override
  void dispose() {
    ticket++;
    address.dispose();
    super.dispose();
  }

  Future<void> scan() async {
    final source = ref.read(mobile).backend;
    if (source is FullMockBackendRepository) {
      await connect(source.demoLoginCode());
      return;
    }
    final raw = await Navigator.push<String>(
      context,
      MaterialPageRoute(builder: (_) => const Scanner()),
    );
    if (!mounted || raw == null) {
      return;
    }
    await connect(raw);
  }

  Future<void> webLogin(MobileState state, Json qr) async {
    final source = state.backend;
    final gen = state.epoch;
    bool active() =>
        mounted &&
        state.epoch == gen &&
        !state.locked &&
        state.backend == source &&
        ModalRoute.of(context)?.isCurrent == true;
    final review = await WebLoginReview.inspect(source, qr);
    if (!mounted || !active()) return;
    final demo = source is FullMockBackendRepository;
    final approve = await showDialog<bool>(
      context: context,
      builder: (c) => AlertDialog(
        title: Text(demo ? '模拟网页登录' : '确认登录网页？'),
        scrollable: true,
        content:
            Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Text(state.server.development
              ? '开发模式 · ${review.server}'
              : review.server),
          const SizedBox(height: 12),
          Text('账号 · ${state.user}'),
          Text('登录地址 · ${review.clientIp}'),
          Text('浏览器 · ${review.browser}',
              maxLines: 4, overflow: TextOverflow.ellipsis),
          const SizedBox(height: 12),
          Text(demo ? '仅在本机演示，不会登录真实网页。' : '请核对浏览器和地址。如果不是你本人发起的登录，请拒绝。'),
        ]),
        actions: [
          TextButton(
              onPressed: () => Navigator.pop(c), child: const Text('返回')),
          TextButton(
              onPressed: () => Navigator.pop(c, false),
              child: const Text('拒绝登录')),
          FilledButton(
              onPressed: () => Navigator.pop(c, true),
              child: const Text('确认登录')),
        ],
      ),
    );
    if (!mounted || approve == null || !active()) return;
    await review.submit(
        approve: approve,
        active: active,
        authenticate: () => demo
            ? confirm(context, '模拟指纹或面容验证', '演示验证通过后，手机将签名确认这次模拟登录。',
                yes: '模拟验证通过')
            : state.biometric.verify(webLogin: true));
    if (!mounted || !active()) return;
    toast(
        context,
        demo
            ? (approve ? '模拟登录成功' : '已拒绝模拟登录')
            : (approve ? '已授权，请回到网页查看登录结果' : '已拒绝网页登录'));
    if (Navigator.canPop(context)) Navigator.pop(context);
  }

  Future<void> connect([String? raw]) async {
    final n = ++ticket;
    final s = ref.read(mobile);
    setState(() {
      running = true;
      error = null;
      retryScan = raw != null;
    });
    try {
      final input = raw ?? (account ? '' : pairCode);
      if (input.trimLeft().startsWith('{')) {
        final data = obj(jsonDecode(input));
        if (data['kind'] == 'pudding_web_login') {
          await webLogin(s, data);
          return;
        }
      }
      final server = selectedServer;
      final qr = raw == null && account
          ? null
          : Enrollment.parse(raw ?? pairCode, server);
      final target = qr?.server ?? server;
      if (qr != null &&
          !await confirm(
            context,
            '绑定此服务器？',
            target.development
                ? '开发模式 · ${target.url}\n本机连接未加密，请仅配对测试账号。'
                : '${target.url}\n请仅在你信任的电脑上核对授权码。',
            yes: '继续配对',
          )) {
        return;
      }
      final api = await s.client(target);
      if (qr == null) {
        await api.password(username.trim(), password);
      } else {
        if (!mounted || n != ticket) {
          api.close();
          return;
        }
        setState(() => fingerprint = api.signer.fingerprint);
        await api.pair(qr, Platform.operatingSystem, device, (v) {
          if (mounted && n == ticket) {
            setState(() => code = v);
          }
        }, () => !mounted || n != ticket);
      }
      if (!mounted || n != ticket) {
        api.close();
        return;
      }
      if (Navigator.canPop(context)) {
        Navigator.pop(context);
      }
      await s.select(target, authenticated: api);
      if (qr != null) {
        s.setting('deviceName', device);
      }
    } on FormatException {
      if (mounted && n == ticket) {
        setState(() => error = '二维码格式无效，请重新扫码或检查输入');
      }
    } catch (e) {
      if (mounted && n == ticket) {
        setState(() => error = explain(e));
      }
    } finally {
      if (mounted && n == ticket) {
        setState(() {
          running = false;
          code = null;
        });
      }
    }
  }

  @override
  Widget build(BuildContext c) {
    final s = ref.watch(mobile);
    return Scaffold(
      appBar: AppBar(
        actions: [
          if (!s.ready)
            TextButton.icon(
              onPressed: running ? null : s.useMock,
              icon: const Icon(Icons.science_outlined),
              label: const Text('本地仿真模式（Mock）'),
            ),
        ],
      ),
      body: SafeArea(
        child: Center(
          child: ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 530),
            child: ListView(
              padding: const EdgeInsets.fromLTRB(24, 18, 24, 30),
              children: [
                Align(
                  alignment: Alignment.centerLeft,
                  child: CircleAvatar(
                    radius: 29,
                    backgroundColor: Theme.of(c).colorScheme.primary,
                    child: const Icon(
                      Icons.hub_outlined,
                      color: Colors.white,
                      size: 32,
                    ),
                  ),
                ),
                const SizedBox(height: 22),
                Text(
                  'Pudding',
                  style: Theme.of(c)
                      .textTheme
                      .displaySmall
                      ?.copyWith(fontWeight: FontWeight.w900),
                ),
                const Text('连接工作区，随时回应智能体。'),
                if (error != null) Retry(error!, retryScan ? scan : connect),
                const SizedBox(height: 28),
                if (code != null) ...[
                  Panel([
                    const Text('请在桌面端核对设备指纹与授权码后批准'),
                    SelectableText('设备指纹 · $fingerprint'),
                    Center(
                      child: Text(
                        code!,
                        style: const TextStyle(
                          fontSize: 38,
                          letterSpacing: 5,
                          fontWeight: FontWeight.bold,
                        ),
                      ),
                    ),
                    TextButton(
                      onPressed: () => setState(() {
                        ticket++;
                        code = null;
                        running = false;
                      }),
                      child: const Text('取消配对'),
                    ),
                  ]),
                ] else ...[
                  FilledButton.icon(
                    onPressed: running ? null : scan,
                    icon: const Icon(Icons.qr_code_scanner),
                    label: Text(s.mock
                        ? '演示扫码登录网页'
                        : s.ready
                            ? '扫一扫'
                            : '扫码绑定设备'),
                    style: FilledButton.styleFrom(
                      minimumSize: const Size.fromHeight(52),
                    ),
                  ),
                  const SizedBox(height: 22),
                  SegmentedButton<bool>(
                    segments: const [
                      ButtonSegment(value: false, label: Text('手动配对')),
                      ButtonSegment(value: true, label: Text('账号登录')),
                    ],
                    selected: {account},
                    onSelectionChanged: running
                        ? null
                        : (v) => setState(() => account = v.first),
                  ),
                  const SizedBox(height: 14),
                  if (kDebugMode && !s.mock)
                    SwitchListTile(
                      contentPadding: EdgeInsets.zero,
                      title: const Text('开发模式'),
                      subtitle: development
                          ? const Text('仅限本机或模拟器，连接未加密。请使用测试账号，并填写实际端口。')
                          : null,
                      value: development,
                      onChanged: running
                          ? null
                          : (enabled) => setState(() {
                                development = enabled;
                                address.text = enabled
                                    ? 'http://127.0.0.1:'
                                    : defaultServer;
                              }),
                    ),
                  TextField(
                    enabled: !running,
                    controller: address,
                    keyboardType: TextInputType.url,
                    decoration: InputDecoration(
                      labelText: '服务器地址',
                      suffixIcon: development
                          ? null
                          : IconButton(
                              icon: const Icon(Icons.expand_more),
                              onPressed: () async {
                                final choice = await choose(c, '已保存的服务器', {
                                  for (final url in s.servers) url: url,
                                });
                                if (choice != null && mounted) {
                                  address.text = choice;
                                }
                              },
                            ),
                    ),
                  ),
                  const SizedBox(height: 12),
                  if (account) ...[
                    TextField(
                      onChanged: (v) => username = v,
                      decoration: const InputDecoration(labelText: '账号'),
                    ),
                    const SizedBox(height: 12),
                    TextField(
                      obscureText: true,
                      onChanged: (v) => password = v,
                      decoration: const InputDecoration(labelText: '密码'),
                    ),
                  ] else ...[
                    TextFormField(
                      initialValue: device,
                      onChanged: (v) => device = v,
                      decoration: const InputDecoration(labelText: '设备名'),
                    ),
                    const SizedBox(height: 12),
                    TextField(
                      onChanged: (v) => pairCode = v,
                      decoration: const InputDecoration(
                        labelText: '配对码',
                        hintText: '编号:挑战码 或完整二维码内容',
                      ),
                    ),
                  ],
                  const SizedBox(height: 16),
                  OutlinedButton(
                    onPressed: running ? null : connect,
                    child: Text(
                      running
                          ? '正在连接…'
                          : account
                              ? '登录'
                              : '开始配对',
                    ),
                  ),
                  if (!s.ready && !development)
                    TextButton(
                      onPressed: running
                          ? null
                          : () async {
                              await attempt(
                                c,
                                () async =>
                                    s.select(ServerProfile(address.text)),
                                success: '已保存服务器',
                              );
                            },
                      child: const Text('保存地址并切换'),
                    ),
                ],
              ],
            ),
          ),
        ),
      ),
    );
  }
}
