import 'dart:io';
import 'package:dio/dio.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/auth/device.dart';
import 'package:pudding_mobile/core/network/api.dart';
import 'package:pudding_mobile/core/storage/cache.dart';
import 'package:pudding_mobile/features/chat/conversation.dart';
import 'transport_test.dart' show FakeVault, Wire;

void main() {
  test(
      '5.4 multipart vision-artifacts and text/binary attachments retain the data',
      () async {
    final dir = await Directory.systemTemp.createTemp('pudding-test-');
    addTearDown(() => dir.delete(recursive: true));
    final file = File('${dir.path}/test.png');
    await file.writeAsBytes([1, 2, 3]);
    final wire = Wire();
    final client = ApiClient(
        ServerProfile(),
        FakeVault(),
        await DeviceSigner.create(),
        const Session('dev', 'access', 'refresh', 'user'),
        transport: Dio()..httpClientAdapter = wire);
    wire.answers['POST /api/workspaces/default/vision-artifacts'] =
        (200, {'artifactId': 'image1', 'mimeType': 'image/png'});
    expect(await client.upload('default', file.path), 'image1');
    expect((wire.calls.single.data as FormData).files.single.key, 'file');
    client.close();
    final state = MobileState(CacheStore());
    await state.useMock();
    await state.refresh();
    final chat = Conversation(state, 'atlas');
    final text = File('${dir.path}/doc.txt');
    await text.writeAsString('正文');
    expect((await chat.attachment(text.path)).str('text'), contains('正文'));
    await text.writeAsBytes([0, 1, 2]);
    expect((await chat.attachment(text.path)).str('text'), contains('AAEC'));
    chat.dispose();
    state.dispose();
  });
}
