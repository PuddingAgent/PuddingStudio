import 'dart:convert';

import 'package:convert/convert.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:local_auth/local_auth.dart';
import 'package:sm_crypto_flutter/sm_crypto_flutter.dart';

import '../config/models.dart';

const deviceVault = FlutterSecureStorage(
  iOptions: IOSOptions(
    accessibility: KeychainAccessibility.first_unlock_this_device,
  ),
  mOptions: MacOsOptions(
    accessibility: KeychainAccessibility.first_unlock_this_device,
  ),
);

class DeviceSigner {
  static const algorithm = 'sm2';
  static const _userId = '1234567812345678';
  final String _publicHex;
  final Future<String> Function() _readScalar;
  DeviceSigner._(this._publicHex, this._readScalar);

  // Only for the offline simulator and tests. Live devices use TokenStore.
  factory DeviceSigner.ephemeral() {
    final pair = SM2.generateKeyPairHex();
    return DeviceSigner._(pair.publicKey, () async => pair.privateKey);
  }

  String get publicKey => base64Encode(hex.decode(_publicHex));
  String get fingerprint =>
      SM3
          .digest(hex.decode(_publicHex))
          .take(8)
          .map((b) => b.toRadixString(16).padLeft(2, '0'))
          .join(':')
          .toUpperCase();

  Future<String> sign(String input) async {
    final scalar = await _readScalar();
    final signature = SM2.doSignature(
      utf8.encode(input),
      scalar,
      hash: true,
      der: false,
      userId: _userId,
      publicKey: _publicHex,
    );
    return base64Encode(hex.decode(signature));
  }
}

class TokenStore {
  final FlutterSecureStorage storage;
  final String scope;
  TokenStore(this.storage, ServerProfile server) : scope = server.key;
  String get _key => 'sm2_key_$scope';
  String get _token => 'sm2_token_$scope';
  static final _opening = <String, Future<DeviceSigner>>{};
  static final _order = BigInt.parse(
    'FFFFFFFEFFFFFFFFFFFFFFFFFFFFFFFF7203DF6B21C6052B53BBF40939D54123',
    radix: 16,
  );
  static const _invalid = Problem('无法读取设备密钥，请解锁设备后重试或重新绑定');

  Future<DeviceSigner> signer() =>
      _opening[scope] ??= _open().whenComplete(() {
        _opening.remove(scope);
      });

  Future<String> _readScalar() async {
    final encoded = await storage.read(key: _key);
    if (encoded == null) throw _invalid;
    try {
      final bytes = base64Decode(encoded);
      if (bytes.length != 32) throw _invalid;
      final scalar = hex.encode(bytes);
      final d = BigInt.parse(scalar, radix: 16);
      if (d < BigInt.one || d >= _order - BigInt.one) throw _invalid;
      return scalar;
    } on FormatException {
      throw _invalid;
    }
  }

  Future<DeviceSigner> _open() async {
    if (!await storage.containsKey(key: _key)) {
      // A previous algorithm's 32-byte seed is never a new device identity.
      await storage.delete(key: 'token_$scope');
      await storage.delete(key: 'key_$scope');
      await storage.delete(key: _token);
      final pair = SM2.generateKeyPairHex();
      await storage.write(
        key: _key,
        value: base64Encode(hex.decode(pair.privateKey)),
      );
    }
    // Read back from the vault before claiming a device. Keep only the public
    // point in the session, and fail closed if the key is removed or changed.
    final point = SM2.getPublicKeyFromPrivateKey(await _readScalar());
    return DeviceSigner._(point, () async {
      final scalar = await _readScalar();
      if (SM2.getPublicKeyFromPrivateKey(scalar) != point) throw _invalid;
      return scalar;
    });
  }

  Future<Session?> load() async {
    final text = await storage.read(key: _token);
    return text == null ? null : Session.fromJson(obj(jsonDecode(text)));
  }

  Future<void> save(Session session) =>
      storage.write(key: _token, value: jsonEncode(session.toJson()));
  Future<void> remove() async {
    await storage.delete(key: _token);
    await storage.delete(key: _key);
  }
}

class BiometricGuard {
  Future<bool> verify({bool appLock = false, bool webLogin = false}) async {
    try {
      final auth = LocalAuthentication();
      if (!await auth.canCheckBiometrics ||
          (await auth.getAvailableBiometrics()).isEmpty) {
        return false;
      }
      return await auth.authenticate(
        localizedReason:
            appLock
                ? '解锁 Pudding'
                : webLogin
                ? '确认登录 Pudding 网页'
                : '确认这次高危操作',
        biometricOnly: true,
      );
    } catch (_) {
      return false;
    }
  }
}
