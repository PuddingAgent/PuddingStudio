import 'package:flutter_test/flutter_test.dart';
import 'package:pudding_mobile/app/state.dart';
import 'package:pudding_mobile/core/storage/cache.dart';
import 'package:pudding_mobile/features/chat/conversation.dart';

void main() {
  test(
      'main session history, busy queue, cancel, new session and retained draft',
      () async {
    final s = MobileState(CacheStore());
    await s.useMock();
    await s.refresh();
    final chat = Conversation(s, 'atlas');
    await chat.open();
    expect(chat.messages.length, 20);
    expect(chat.more, true);
    await chat.loadPage(null);
    expect(chat.messages.length, 32);
    expect(await chat.send('继续', null), true);
    expect(chat.busy, true);
    expect(await chat.send('稍后', null), true);
    expect(chat.messages.last['queued'], true);
    await chat.stop();
    expect(chat.busy, true);
    await chat.stop();
    expect(chat.busy, false);
    await chat.create('并行讨论');
    expect((await chat.sessions()).single['title'], '并行讨论');
    chat.dispose();
    s.dispose();
  });
}
