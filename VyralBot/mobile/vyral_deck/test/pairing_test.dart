import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';

import 'package:vyral_deck/services/pairing.dart';

// Issue #484: DeckPairing.pair set only HttpClient.connectionTimeout
// (TCP connect). A LAN host that accepts the connection then stalls or
// trickles the response left `await request.close()` /
// `await response.transform(...).join()` pending forever, wedging the
// pairing spinner (connect_screen _busy) until the app was killed, and a
// never-ending body was buffered whole by join().
//
// Short timeouts / caps are injected here to keep the suite fast; the
// production defaults are pinned below. An outer guard in the stall tests
// fails the test (instead of hanging the suite) if pair() ever wedges again.

void main() {
  group('pair() bounds (#484)', () {
    test('defaults are bounded (10s overall, 64KiB body)', () {
      expect(DeckPairing.defaultTimeout, const Duration(seconds: 10));
      expect(DeckPairing.defaultMaxBodyBytes, 64 * 1024);
    });

    test(
        'times out when the host stalls mid-body (headers sent, body never completes)',
        () async {
      // HTTP server that sends headers + a partial body, flushes, then
      // holds the response open forever (stall shape).
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final heldResponses = <HttpResponse>[];
      final sub = server.listen((req) {
        req.listen((_) {}, onError: (_) {});
        req.response.statusCode = HttpStatus.ok;
        req.response.headers.contentType = ContentType.json;
        req.response.write('{"ok":true,"token":"abc"');
        req.response.flush().catchError((_) {});
        heldResponses.add(req.response);
        // Never close: body stalls forever.
      });
      addTearDown(() async {
        await sub.cancel();
        for (final r in heldResponses) {
          try {
            await r.close();
          } catch (_) {}
        }
        await server.close(force: true);
      });

      final stopwatch = Stopwatch()..start();
      final result = await DeckPairing.pair(
        '127.0.0.1',
        server.port,
        '123456',
        'Test Phone',
        timeout: const Duration(seconds: 2),
      ).timeout(
        const Duration(seconds: 5),
        onTimeout: () => throw TimeoutException(
          'pair() wedged on a stalled mid-body response',
        ),
      );
      stopwatch.stop();

      expect(result.ok, isFalse);
      expect(result.error, contains('timed out'));
      expect(stopwatch.elapsed, lessThan(const Duration(seconds: 5)));
    });

    test('times out when the host accepts TCP but never sends response headers',
        () async {
      // Raw TCP blackhole: accepts, reads the request, never writes.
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

      final stopwatch = Stopwatch()..start();
      final result = await DeckPairing.pair(
        '127.0.0.1',
        server.port,
        '123456',
        'Test Phone',
        timeout: const Duration(seconds: 2),
      ).timeout(
        const Duration(seconds: 5),
        onTimeout: () => throw TimeoutException(
          'pair() wedged waiting for response headers from a stalled host',
        ),
      );
      stopwatch.stop();

      expect(result.ok, isFalse);
      expect(result.error, contains('timed out'));
      expect(stopwatch.elapsed, lessThan(const Duration(seconds: 5)));
    });

    test('times out when the host trickles the body indefinitely', () async {
      // Headers + a byte every 100ms, forever: never reaches the body cap,
      // so only the overall timeout can end it.
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final sub = server.listen((req) async {
        req.listen((_) {}, onError: (_) {});
        try {
          req.response.statusCode = HttpStatus.ok;
          req.response.headers.contentType = ContentType.json;
          req.response.write('{"ok":true');
          await req.response.flush();
          while (true) {
            req.response.write('x');
            await req.response.flush();
            await Future<void>.delayed(const Duration(milliseconds: 100));
          }
        } catch (_) {
          // Client timed out and force-closed; the write fails and we stop.
        }
      });
      addTearDown(() async {
        await sub.cancel();
        await server.close(force: true);
      });

      final stopwatch = Stopwatch()..start();
      final result = await DeckPairing.pair(
        '127.0.0.1',
        server.port,
        '123456',
        'Test Phone',
        timeout: const Duration(seconds: 2),
      ).timeout(
        const Duration(seconds: 5),
        onTimeout: () => throw TimeoutException(
          'pair() wedged on a trickling body',
        ),
      );
      stopwatch.stop();

      expect(result.ok, isFalse);
      expect(result.error, contains('timed out'));
      expect(stopwatch.elapsed, lessThan(const Duration(seconds: 5)));
    });

    test('oversized body is aborted by the cap, not buffered whole', () async {
      // Streams 512 bytes every 10ms forever. The injected overall timeout
      // (10s) is far beyond the 5s outer guard, so returning promptly with
      // an "unexpected reply" failure proves the body cap aborted the read.
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final sub = server.listen((req) async {
        req.listen((_) {}, onError: (_) {});
        try {
          req.response.statusCode = HttpStatus.ok;
          req.response.headers.contentType = ContentType.json;
          while (true) {
            req.response.write('x' * 512);
            await req.response.flush();
            await Future<void>.delayed(const Duration(milliseconds: 10));
          }
        } catch (_) {
          // Client aborted at the cap and force-closed; the write fails.
        }
      });
      addTearDown(() async {
        await sub.cancel();
        await server.close(force: true);
      });

      final stopwatch = Stopwatch()..start();
      final result = await DeckPairing.pair(
        '127.0.0.1',
        server.port,
        '123456',
        'Test Phone',
        timeout: const Duration(seconds: 10),
        maxBodyBytes: 1024,
      ).timeout(
        const Duration(seconds: 5),
        onTimeout: () => throw TimeoutException(
          'pair() kept reading an oversized body',
        ),
      );
      stopwatch.stop();

      expect(result.ok, isFalse);
      expect(result.error, contains('Unexpected reply'));
      expect(stopwatch.elapsed, lessThan(const Duration(seconds: 5)));
    });
  });

  group('pair() happy/error paths unchanged', () {
    test('happy path still pairs against a normal JSON reply', () async {
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final sub = server.listen((req) async {
        await req.drain<void>();
        req.response.statusCode = HttpStatus.ok;
        req.response.headers.contentType = ContentType.json;
        req.response.write(jsonEncode({
          'ok': true,
          'token': 'tok-123',
          'serverName': 'Test PC',
          'protocol': 1,
        }));
        await req.response.close();
      });
      addTearDown(() async {
        await sub.cancel();
        await server.close(force: true);
      });

      final result = await DeckPairing.pair(
        '127.0.0.1',
        server.port,
        '123456',
        'Test Phone',
      ).timeout(const Duration(seconds: 5));

      expect(result.ok, isTrue, reason: result.error);
      expect(result.token, 'tok-123');
      expect(result.serverName, 'Test PC');
      expect(result.protocol, 1);
    });

    test('wrong-PIN 403 JSON still surfaces its error string', () async {
      final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
      final sub = server.listen((req) async {
        await req.drain<void>();
        req.response.statusCode = HttpStatus.forbidden;
        req.response.headers.contentType = ContentType.json;
        req.response.write(jsonEncode({
          'ok': false,
          'error': 'Wrong PIN.',
        }));
        await req.response.close();
      });
      addTearDown(() async {
        await sub.cancel();
        await server.close(force: true);
      });

      final result = await DeckPairing.pair(
        '127.0.0.1',
        server.port,
        '000000',
        'Test Phone',
      ).timeout(const Duration(seconds: 5));

      expect(result.ok, isFalse);
      expect(result.error, 'Wrong PIN.');
    });
  });
}
