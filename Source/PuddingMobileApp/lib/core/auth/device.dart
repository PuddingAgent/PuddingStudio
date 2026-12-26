import 'dart:convert';

import 'package:cryptography/cryptography.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:local_auth/local_auth.dart';

import '../config/models.dart';

class DeviceSigner {
  final SimpleKeyPair key;
  DeviceSigner(this.key);
  static Future<DeviceSigner> create() =>
      Ed25519().newKeyPair().then(DeviceSigner.new);
  Future<String> sign(String input) async => base64Encode(
        (await Ed25519().sign(utf8.encode(input), keyPair: key)).bytes,
      );
  Future<String> get publicKey async =>
      base64Encode((await key.extractPublicKey()).bytes);
  Future<String> get fingerprint async {
    final hash = await Sha256().hash((await key.extractPublicKey()).bytes);
    return hash.bytes
        .take(8)
        .map((b) => b.toRadixString(16).padLeft(2, '0'))
        .join(':')
        .toUpperCase();
  }
}

class TokenStore {
  final FlutterSecureStorage storage;
  final String scope;
  TokenStore(this.storage, ServerProfile server) : scope = server.key;
  Future<DeviceSigner> signer() async {
    final encoded = await storage.read(key: 'key_$scope');
    if (encoded != null) {
      return DeviceSigner(
        await Ed25519().newKeyPairFromSeed(base64Decode(encoded)),
      );
    }
    final signer = await DeviceSigner.create();
    await storage.write(
      key: 'key_$scope',
      value: base64Encode(await signer.key.extractPrivateKeyBytes()),
    );
    return signer;
  }

  Future<Session?> load() async {
    final text = await storage.read(key: 'token_$scope');
    return text == null ? null : Session.fromJson(obj(jsonDecode(text)));
  }

  Future<void> save(Session session) =>
      storage.write(key: 'token_$scope', value: jsonEncode(session.toJson()));
  Future<void> remove() async {
    await storage.delete(key: 'token_$scope');
    await storage.delete(key: 'key_$scope');
  }
}

class BiometricGuard {
  Future<bool> verify({bool appLock = false}) async {
    try {
      final auth = LocalAuthentication();
      if (!await auth.canCheckBiometrics ||
          (await auth.getAvailableBiometrics()).isEmpty) {
        return !appLock;
      }
      return await auth.authenticate(
        localizedReason: appLock ? '解锁 Pudding' : '确认这次高危操作',
        biometricOnly: true,
      );
    } catch (_) {
      return false;
    }
  }
}
