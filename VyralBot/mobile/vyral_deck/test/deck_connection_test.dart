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

  // Issue #476 follow-ups from the #469 review:
  // 1. the dispose test above uses a healthy peer (passes pre-#448), so it
  //    does not pin the stalled-peer close-timeout path;
  // 2. Future.timeout does not cancel the underlying WebSocket.connect —
  //    a late-completing attempt must be closed, never adopted or leaked;
  // 3. ping() was never called, so a dead-but-open peer (PC asleep, network
  //    gone, no TCP close) was never detected.
  group('#476 follow-ups', () {
    test('dispose abandons a peer that never completes the close handshake',
        () async {
      // A healthy upstream WebSocket server behind a TCP proxy. dart:io
      // answers close frames at the protocol layer even if the app never
      // listens, and its close() future completes locally without waiting
      // for the echo — so the stall has to be at TCP level: for the first
      // proxied connection the proxy forwards the handshake, then drops
      // every client->server byte and holds its side open. The upstream
      // peer therefore never receives a close frame and never completes
      // the handshake; dispose must still return (abandoning the socket),
      // leave the connection disconnected and let a reconnect proceed.
      // Later proxied connections forward fully.
      final upstream = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final upstreamSockets = <WebSocket>[];
      final upgraded = Completer<void>();
      final upstreamDone = Completer<void>();
      final upSub = upstream.listen((req) async {
        try {
          final ws = await WebSocketTransformer.upgrade(req);
          upstreamSockets.add(ws);
          if (!upgraded.isCompleted) upgraded.complete();
          ws.listen((_) {}, onError: (_) {}, onDone: () {
            if (!upstreamDone.isCompleted) upstreamDone.complete();
          });
        } catch (_) {}
      });
      final proxy = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
      final proxySockets = <Socket>[];
      var proxied = 0;
      bool stalled(int n) => n == 1 && upgraded.isCompleted;
      final proxySub = proxy.listen((clientSide) async {
        final n = ++proxied;
        proxySockets.add(clientSide);
        final serverSide = await Socket.connect(
            InternetAddress.loopbackIPv4, upstream.port);
        proxySockets.add(serverSide);
        clientSide.listen((data) {
          if (stalled(n)) return; // drop close frame
          serverSide.add(data);
        }, onError: (_) {}, onDone: () {
          // Keep the stalled upstream side open: peer stays half-open.
          if (!stalled(n)) serverSide.destroy();
        });
        serverSide.listen((data) => clientSide.add(data),
            onError: (_) {}, onDone: () => clientSide.destroy());
      });
      addTearDown(() async {
        await proxySub.cancel();
        for (final s in proxySockets) {
          s.destroy();
        }
        await proxy.close();
        await upSub.cancel();
        for (final s in upstreamSockets) {
          try {
            await s.close();
          } catch (_) {}
        }
        await upstream.close(force: true);
      });

      final connection = DeckConnection(
        '127.0.0.1',
        proxy.port,
        connectTimeout: const Duration(seconds: 5),
        closeTimeout: const Duration(milliseconds: 300),
      );
      addTearDown(() async => connection.dispose());

      final first = await connection.connect();
      expect(first.ok, isTrue, reason: first.error);

      // Outer guard: dispose must abandon the stalled socket and return
      // within its bound instead of wedging on the close handshake...
      await connection.dispose().timeout(
        const Duration(seconds: 3),
        onTimeout: () =>
            throw TimeoutException('dispose() wedged on stalled close'),
      );
      expect(connection.isConnected, isFalse);

      // ...while the peer really never completed the handshake: the proxy
      // dropped the close frame and is still holding the upstream side
      // open, so the upstream socket cannot have seen a close. (With a
      // healthy peer this would complete — the #448 healthy-peer test
      // above cannot distinguish the two shapes; this one can.)
      await Future<void>.delayed(const Duration(milliseconds: 200));
      expect(upstreamDone.isCompleted, isFalse,
          reason: 'upstream saw a completed close — the stalled-peer path '
              'was not exercised');

      final second = await connection.connect();
      expect(second.ok, isTrue, reason: second.error);
      expect(connection.isConnected, isTrue);
    });

    test('late-completing connect after timeout is closed, not adopted',
        () async {
      final gate = Completer<void>();
      final lateDone = Completer<void>();
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final serverSockets = <WebSocket>[];
      var upgrades = 0;
      final sub = server.listen((req) async {
        final isDelayed = ++upgrades == 1;
        if (isDelayed) await gate.future;
        try {
          final ws = await WebSocketTransformer.upgrade(req);
          serverSockets.add(ws);
          ws.listen((_) {}, onError: (_) {}, onDone: () {
            if (isDelayed && !lateDone.isCompleted) lateDone.complete();
          });
        } catch (_) {}
      });
      addTearDown(() async {
        if (!gate.isCompleted) gate.complete();
        await sub.cancel();
        for (final s in serverSockets) {
          try {
            await s.close();
          } catch (_) {}
        }
        await server.close(force: true);
      });

      final connection = DeckConnection(
        '127.0.0.1',
        server.port,
        connectTimeout: const Duration(milliseconds: 300),
        closeTimeout: const Duration(milliseconds: 500),
      );
      addTearDown(() async => connection.dispose());

      // First attempt: handshake is gated past the connect timeout.
      final first = await connection.connect();
      expect(first.ok, isFalse);
      expect(first.error, contains('timed out'));
      expect(connection.isConnected, isFalse);

      // A newer attempt succeeds immediately (the _openingSession race in
      // the UI releases after the timeout failure above).
      final second = await connection.connect();
      expect(second.ok, isTrue, reason: second.error);
      expect(connection.isConnected, isTrue);

      // Now let the abandoned handshake complete. The late socket must be
      // closed (server side observes done) and must not resurrect or
      // replace the live second session.
      gate.complete();
      await lateDone.future.timeout(
        const Duration(seconds: 3),
        onTimeout: () => throw TimeoutException(
            'late-completing socket was never closed (leaked)'),
      );
      expect(connection.isConnected, isTrue,
          reason: 'the live session must survive the abandoned attempt');
    });

    test('dead-but-open peer is detected and torn down', () async {
      // Peer completes the handshake then goes silent: it swallows pings
      // and never pongs, and never closes the TCP connection.
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final serverSockets = <WebSocket>[];
      final sub = server.listen((req) async {
        try {
          final ws = await WebSocketTransformer.upgrade(req);
          serverSockets.add(ws);
          ws.listen((_) {}, onError: (_) {}, onDone: () {});
        } catch (_) {}
      });
      addTearDown(() async {
        await sub.cancel();
        for (final s in serverSockets) {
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
        closeTimeout: const Duration(milliseconds: 500),
        heartbeatInterval: const Duration(milliseconds: 100),
        maxMissedPongs: 2,
      );
      addTearDown(() async => connection.dispose());

      final connected = await connection.connect();
      expect(connected.ok, isTrue, reason: connected.error);
      expect(connection.isConnected, isTrue);

      final disconnected = await connection.events
          .firstWhere((event) => event is DisconnectedEvent)
          .timeout(
            const Duration(seconds: 3),
            onTimeout: () => throw TimeoutException(
                'dead peer was never detected (no heartbeat teardown)'),
          );
      expect((disconnected as DisconnectedEvent).reason, contains('heartbeat'));
      expect(connection.isConnected, isFalse);
    });

    test('heartbeat defaults are bounded (10s interval, 3 missed pongs)', () {
      final connection = DeckConnection('127.0.0.1', 5199);
      expect(connection.heartbeatInterval,
          DeckConnection.defaultHeartbeatInterval);
      expect(connection.heartbeatInterval, const Duration(seconds: 10));
      expect(connection.maxMissedPongs, DeckConnection.defaultMaxMissedPongs);
      expect(connection.maxMissedPongs, 3);
    });

    test('a peer that pongs stays connected across heartbeat intervals',
        () async {
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final serverSockets = <WebSocket>[];
      final sub = server.listen((req) async {
        try {
          final ws = await WebSocketTransformer.upgrade(req);
          serverSockets.add(ws);
          ws.listen((data) {
            // Mirror DeckServer: answer ping with pong.
            if (data.toString().contains('"ping"')) {
              ws.add('{"type":"pong"}');
            }
          }, onError: (_) {}, onDone: () {});
        } catch (_) {}
      });
      addTearDown(() async {
        await sub.cancel();
        for (final s in serverSockets) {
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
        closeTimeout: const Duration(milliseconds: 500),
        heartbeatInterval: const Duration(milliseconds: 100),
        maxMissedPongs: 2,
      );
      addTearDown(() async => connection.dispose());

      final disconnected = <DeckEvent>[];
      final eventSub = connection.events.listen(disconnected.add);
      addTearDown(() async => eventSub.cancel());

      final connected = await connection.connect();
      expect(connected.ok, isTrue, reason: connected.error);

      // Several heartbeat intervals with pong replies: no teardown.
      await Future<void>.delayed(const Duration(milliseconds: 600));
      expect(connection.isConnected, isTrue);
      expect(disconnected.whereType<DisconnectedEvent>(), isEmpty);
    });

    test('dispose during an in-flight connect does not resurrect the session',
        () async {
      final gate = Completer<void>();
      final requestSeen = Completer<void>();
      final serverDone = Completer<void>();
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final serverSockets = <WebSocket>[];
      final sub = server.listen((req) async {
        if (!requestSeen.isCompleted) requestSeen.complete();
        await gate.future;
        try {
          final ws = await WebSocketTransformer.upgrade(req);
          serverSockets.add(ws);
          ws.listen((_) {}, onError: (_) {}, onDone: () {
            if (!serverDone.isCompleted) serverDone.complete();
          });
        } catch (_) {}
      });
      addTearDown(() async {
        if (!gate.isCompleted) gate.complete();
        await sub.cancel();
        for (final s in serverSockets) {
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
        closeTimeout: const Duration(milliseconds: 500),
      );
      addTearDown(() async => connection.dispose());

      final pending = connection.connect();
      await requestSeen.future.timeout(const Duration(seconds: 3));
      await connection.dispose();
      gate.complete();

      final result = await pending.timeout(const Duration(seconds: 3));
      expect(result.ok, isFalse,
          reason: 'a connect disposed mid-handshake must not adopt');
      expect(connection.isConnected, isFalse);
      await serverDone.future.timeout(
        const Duration(seconds: 3),
        onTimeout: () =>
            throw TimeoutException('superseded socket was never closed'),
      );
    });
  });
}
