import 'package:material_ui/material_ui.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import 'app/app.dart';
import 'app/state.dart';
import 'core/storage/cache.dart';
import 'core/notifications/push.dart';

import 'package:flutter_secure_storage/flutter_secure_storage.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  try {
    final notifications = LocalNotifications();
    final state = MobileState(
      await CacheStore.open(const FlutterSecureStorage()),
      push: notifications,
    );
    state.pending = await notifications.init(state.open);
    await state.boot();
    runApp(
      ProviderScope(
        overrides: [mobile.overrideWith((_) => state)],
        child: const PuddingApp(),
      ),
    );
  } catch (_) {
    runApp(
      MaterialApp(
        home: Scaffold(
          body: Center(
            child: TextButton(
              onPressed: main,
              child: const Text('无法读取设备存储，请解锁手机后重试'),
            ),
          ),
        ),
      ),
    );
  }
}
