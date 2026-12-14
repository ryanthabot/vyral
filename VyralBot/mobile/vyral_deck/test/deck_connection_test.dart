import 'dart:async';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';

import 'package:vyral_deck/services/deck_connection.dart';

void main() {
  group('parseLiveState', () {
    final connection = DeckConnection('127.0.0.1', 5199);

    test('keeps platform bools', () {
      final state = connection.parseLiveState({
        'Twitch': true,
        'Kick': false,
        'YouTube': false,
      });
      expect(state['Twitch'], isTrue);
      expect(state['Kick'], isFalse);
      expect(state['YouTube'], isFalse);
    });

    test('keeps stream-context strings alongside the flags', () {
      final state = connection.parseLiveState({
        'Twitch': true,
        'Kick': false,
        'YouTube': false,
        'nowPlaying': 'Never Gonna Give You Up',
        'uptimeText': '2h 14m',
      });
      expect(state['Twitch'], isTrue);
      expect(state['Kick'], isFalse);
      expect(state['YouTube'], isFalse);
      expect(state['nowPlaying'], 'Never Gonna Give You Up');
      expect(state['uptimeText'], '2h 14m');
      expect(state.containsKey('deathCount'), isFalse);
    });

    test('tolerates absent or non-map payloads', () {
      expect(connection.parseLiveState(null), isEmpty);
      expect(connection.parseLiveState('nope'), isEmpty);
    });
  });

  // Issue #448: connect() and socket close had no timeout, so a sleepy/dead
  // PC could wedge the dial (and every reconnect behind the close await)
  // indefinitely. Short timeouts are injected here to keep the suite fast;
  // the production defaults are pinned below.
  group('connect/close timeouts (#448)', () {
    test('defaults are bounded (10s connect, 3s close)', () {
      final connection = DeckConnection('127.0.0.1', 5199);
      expect(connection.connectTimeout, DeckConnection.defaultConnectTimeout);
      expect(connection.connectTimeout, const Duration(seconds: 10));
      expect(connection.closeTimeout, DeckConnection.defaultCloseTimeout);
      expect(connection.closeTimeout, const Duration(seconds: 3));
    });

    test('connect() times out against a handshake blackhole', () async {
      // Peer accepts TCP but never completes the WebSocket handshake —
      // the sleepy-PC/wrong-subnet shape. connect() must fail fast with a
      // timeout mapping (not ok, not a token rejection), not hang.
      final server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
      final accepted = <Socket>[];
      final sub = server.listen((socket) {
        accepted.add(socket);
        socket.listen((_) {}, onError: (_) {}, onDone: () {});
      });
      addTearDown(() async {
        await sub.cancel();
        for (final s in accepted) {
          s.destroy();
        }
        await server.close();
      });

      final connection = DeckConnection(
        '127.0.0.1',
        server.port,
        connectTimeout: const Duration(seconds: 2),
      );
      addTearDown(() async => connection.dispose());

      final stopwatch = Stopwatch()..start();
      final result = await connection.connect();
      stopwatch.stop();

      expect(result.ok, isFalse);
      expect(result.rejected, isFalse,
          reason: 'a timeout is not a token rejection');
      expect(result.error, contains('timed out'));
      expect(stopwatch.elapsed, lessThan(const Duration(seconds: 5)));
    });

    test('connect() to a refused port fails without rejection', () async {
      final probe = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
      final port = probe.port;
      await probe.close();

      final connection = DeckConnection(
        '127.0.0.1',
        port,
        connectTimeout: const Duration(seconds: 2),
      );
      addTearDown(() async => connection.dispose());

      final result = await connection.connect();
      expect(result.ok, isFalse);
      expect(result.rejected, isFalse);
    });

    test('non-upgrade response still maps to token rejection', () async {
      // Server answers HTTP 401 instead of upgrading (bad token shape):
      // the timeout work must not disturb the rejected mapping.
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final sub = server.listen((req) async {
        req.response.statusCode = HttpStatus.unauthorized;
        await req.response.close();
      });
      addTearDown(() async {
        await sub.cancel();
        await server.close(force: true);
      });

      final connection = DeckConnection(
        '127.0.0.1',
        server.port,
        connectTimeout: const Duration(seconds: 5),
      );
      addTearDown(() async => connection.dispose());

      final result = await connection.connect();
      expect(result.ok, isFalse);
      expect(result.rejected, isTrue);
    });

    test('dispose is time-bounded and a later connect proceeds', () async {
      // Real WebSocket server. After dispose() (bounded close), a fresh
      // connect() must succeed — i.e. the close await cannot leave the
      // connection wedged for reconnects (#448 shape 2).
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final sockets = <WebSocket>[];
      final sub = server.listen((req) async {
        final ws = await WebSocketTransformer.upgrade(req);
        sockets.add(ws);
        ws.listen((_) {}, onError: (_) {}, onDone: () {});
      });
      addTearDown(() async {
        await sub.cancel();
        for (final s in sockets) {
          try {
            await s.close();
          } catch (_) {}
        }
        await server.close(force: true);
      });

      final connection = DeckConnection(
        '127.0.0.1',
        server.port,
        connectTimeout: const Duration(seconds: 5),
        closeTimeout: const Duration(seconds: 2),
      );
      addTearDown(() async => connection.dispose());

      final first = await connection.connect();
      expect(first.ok, isTrue, reason: first.error);

      // Outer guard: dispose must complete well within this bound.
      await connection.dispose().timeout(
        const Duration(seconds: 5),
        onTimeout: () =>
            throw TimeoutException('dispose() wedged on socket close'),
      );
      expect(connection.isConnected, isFalse);

      final second = await connection.connect();
      expect(second.ok, isTrue, reason: second.error);
      expect(connection.isConnected, isTrue);
    });
  });
}
