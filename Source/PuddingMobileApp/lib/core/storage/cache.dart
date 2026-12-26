import 'dart:convert';

import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:hive_ce_flutter/hive_flutter.dart';

class CacheStore {
  final Box<String>? _box;
  final _memory = <String, String>{};
  CacheStore([this._box]);
  static Future<CacheStore> open(FlutterSecureStorage vault) async {
    await Hive.initFlutter();
    var key = await vault.read(key: 'cacheKey');
    if (key == null) {
      key = base64Url.encode(Hive.generateSecureKey());
      await vault.write(key: 'cacheKey', value: key);
    }
    return CacheStore(
      await Hive.openBox<String>(
        'pudding',
        encryptionCipher: HiveAesCipher(base64Url.decode(key)),
      ),
    );
  }

  Object? read(String k) {
    final raw = _box?.get(k) ?? _memory[k];
    return raw == null ? null : jsonDecode(raw);
  }

  void put(String k, Object? v) {
    if (v == null) {
      _memory.remove(k);
      _box?.delete(k);
      return;
    }
    final raw = jsonEncode(v);
    if (_box == null) {
      _memory[k] = raw;
    } else {
      _box.put(k, raw);
    }
  }

  void clear(String prefix) {
    final keys = (_box?.keys ?? _memory.keys)
        .whereType<String>()
        .where((k) => k.startsWith(prefix))
        .toList();
    for (final key in keys) {
      put(key, null);
    }
  }
}
