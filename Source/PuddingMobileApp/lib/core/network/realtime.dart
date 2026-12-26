import 'dart:async';
import 'dart:convert';

import 'package:dio/dio.dart';
import 'package:web_socket_channel/io.dart';

import '../config/models.dart';
import 'api.dart';

Stream<Json> parseSse(Stream<List<int>> bytes) async* {
  final data = <String>[];
  String name = '';
  await for (final line
      in bytes.transform(utf8.decoder).transform(const LineSplitter())) {
    if (line.startsWith('event:')) {
      name = line.substring(6).trim();
    }
    if (line.startsWith('data:')) {
      data.add(line.substring(5).trimLeft());
    }
    if (line.isEmpty && data.isNotEmpty) {
      try {
        yield {'eventType': name, ...obj(jsonDecode(data.join('\n')))};
      } on FormatException {
        /* heartbeat */
      }
      data.clear();
      name = '';
    }
  }
}

class ReconnectingWsClient {
  final ApiClient api;
  final String ws;
  final void Function(MobileEvent) event;
  final void Function(String) status;
  ReconnectingWsClient(this.api, this.ws, this.event, this.status);
  IOWebSocketChannel? _socket;
  CancelToken? _sse;
  bool _stopped = false;
  final _seen = <String>{};
  void accept(Json json) {
    final e = MobileEvent.fromJson(json);
    if (_stopped || e.id.isNotEmpty && !_seen.add(e.id)) {
      return;
    }
    if (_seen.length > 500) {
      _seen.remove(_seen.first);
    }
    event(e);
  }

  Future<void> start() async {
    var delay = 1;
    while (!_stopped) {
      try {
        const path = '/ws/mobile/attention';
        final headers = await api.headers('GET', path);
        if (_stopped) {
          return;
        }
        final channel = _socket = IOWebSocketChannel.connect(
          Uri.parse(api.server.url).replace(scheme: 'wss', path: path),
          headers: headers,
          pingInterval: const Duration(seconds: 15),
          connectTimeout: const Duration(seconds: 10),
        );
        final done = channel.stream.listen((Object? line) {
          try {
            if (line is String) {
              accept(obj(jsonDecode(line)));
            }
          } on FormatException {
            /* ignore malformed frames */
          }
        }).asFuture<void>();
        // Attach an error listener before awaiting the handshake.
        unawaited(done.catchError((Object _) {}));
        await channel.ready;
        if (_stopped) {
          return;
        }
        _sse?.cancel();
        status('已连');
        delay = 1;
        await done;
      } catch (_) {
        /* reconnect below */
      }
      if (_stopped) {
        return;
      }
      if (_sse == null) {
        status('重连中');
        unawaited(fallback());
      }
      await Future<void>.delayed(Duration(seconds: delay));
      delay = (delay * 2).clamp(1, 30);
    }
  }

  Future<void> fallback() async {
    final token = _sse = CancelToken();
    try {
      final response = await api.dio.get<ResponseBody>(
        '/api/workspaces/${esc(ws)}/notifications/stream',
        options: Options(
          responseType: ResponseType.stream,
          receiveTimeout: Duration.zero,
          headers: {'Accept': 'text/event-stream'},
        ),
        cancelToken: token,
      );
      if (_stopped || token.isCancelled) {
        return;
      }
      status('备用连接');
      await for (final j in parseSse(response.data!.stream)) {
        if (token.isCancelled) {
          break;
        }
        accept(j);
      }
    } catch (_) {
      /* allow the next retry */
    } finally {
      if (!_stopped && !token.isCancelled) {
        status('离线');
      }
      if (_sse == token) {
        _sse = null;
      }
    }
  }

  void close() {
    _stopped = true;
    _sse?.cancel();
    _socket?.sink.close();
  }
}
