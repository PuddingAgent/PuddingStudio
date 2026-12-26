import 'package:material_ui/material_ui.dart';

import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../features/onboarding/connect.dart';
import 'router.dart';
import 'state.dart';
import 'theme.dart';

class PuddingApp extends ConsumerStatefulWidget {
  const PuddingApp({super.key});
  @override
  ConsumerState<PuddingApp> createState() => _PuddingAppState();
}

class _PuddingAppState extends ConsumerState<PuddingApp>
    with WidgetsBindingObserver {
  late final MobileState state;
  late GoRouter router;
  String last = '';
  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    state = ref.read(mobile);
    router = makeRouter(state);
    state.navigate = (p) => router.go(p);
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    router.dispose();
    super.dispose();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState l) {
    state.foreground = l == AppLifecycleState.resumed;
    if (l == AppLifecycleState.paused && state.settings['appLock'] == true) {
      state.locked = true;
      state.changed();
    }
    state.presence();
    if (state.foreground && state.ready && !state.locked) {
      state.refresh();
    }
  }

  @override
  Widget build(BuildContext c) {
    final s = ref.watch(mobile);
    final identity = '${s.scope}/${s.ready}/${s.ws}';
    if (identity != last) {
      if (last.isNotEmpty) {
        final old = router;
        router = makeRouter(s);
        WidgetsBinding.instance.addPostFrameCallback((_) {
          old.dispose();
        });
      }
      last = identity;
    }
    if (s.ready && !s.locked && s.pending != null) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        s.open(s.pending);
      });
    }
    return MaterialApp.router(
      key: ValueKey(identity),
      title: 'Pudding',
      debugShowCheckedModeBanner: false,
      locale: const Locale('zh', 'CN'),
      supportedLocales: const [Locale('zh', 'CN')],
      localizationsDelegates: GlobalMaterialLocalizations.delegates,
      theme: puddingTheme(Brightness.light),
      darkTheme: puddingTheme(Brightness.dark),
      routerConfig: router,
      builder: (c, child) => s.locked
          ? Scaffold(
              body: Center(
                child: FilledButton.icon(
                  icon: const Icon(Icons.fingerprint),
                  label: const Text('解锁 Pudding'),
                  onPressed: () async {
                    if (await s.biometric.verify(appLock: true)) {
                      s.locked = false;
                      s.changed();
                      await s.presence();
                    }
                  },
                ),
              ),
            )
          : s.ready
              ? child!
              : child ?? const ConnectPage(),
    );
  }
}
