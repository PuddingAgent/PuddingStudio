import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:cryptography/cryptography.dart';
import 'package:pudding_mobile/core/auth/device.dart';
import 'package:pudding_mobile/core/network/api.dart';
import 'package:pudding_mobile/core/config/models.dart';

void main() {
  test(
    'Ed25519 verifies claim and refresh using the exported public key',
    () async {
      final signer = await DeviceSigner.create();
      final key = SimplePublicKey(
        base64Decode(await signer.publicKey),
        type: KeyPairType.ed25519,
      );
      for (final data in [
        'enrollment:challenge',
        'device:2026-12-26T10:00:00Z',
      ]) {
        final signature = Signature(
          base64Decode(await signer.sign(data)),
          publicKey: key,
        );
        expect(
          await Ed25519().verify(utf8.encode(data), signature: signature),
          isTrue,
        );
        expect(await Ed25519().verify([0], signature: signature), isFalse);
      }
    },
  );
  test(
    '401 concurrent refresh is single flight and releases on completion',
    () async {
      int calls = 0;
      final gate = AuthRefreshInterceptor(() async {
        calls++;
        return const Session('id', 'a', 'b', 'u');
      });
      await Future.wait(List.generate(12, (_) => gate.refresh()));
      expect(calls, 1);
      await gate.refresh();
      expect(calls, 2);
    },
  );
  test('server namespaces and enrollment validation', () {
    expect(ServerProfile().url, defaultServer);
    expect(
      ServerProfile('https://lab.local:8443').key,
      isNot(ServerProfile().key),
    );
    expect(
      () => ServerProfile('https://user:pass@test'),
      throwsA(isA<Problem>()),
    );
    expect(
      Enrollment.parse('id:challenge', ServerProfile()).challenge,
      'challenge',
    );
    expect(
      () => Enrollment.parse('expired', ServerProfile()),
      throwsA(isA<Problem>()),
    );
  });
}
