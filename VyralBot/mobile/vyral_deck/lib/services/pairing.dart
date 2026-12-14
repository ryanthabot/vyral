import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

class PairResult {
  PairResult(this.ok,
      {this.token, this.serverName, this.error, this.protocol = 0});
  final bool ok;
  final String? token;
  final String? serverName;
  final String? error;

  /// Protocol version the server reports (0 when absent/unreadable).
  final int protocol;
}

/// One-shot PIN pairing over HTTP (POST /vyraldeck/pair).
/// The returned token is stored on the phone and used for every later session.
class DeckPairing {
  /// Max wait for the whole exchange (connect + response headers + body).
  /// `HttpClient.connectionTimeout` covers only the TCP connect: a LAN host
  /// that accepts the connection then stalls or trickles the response would
  /// otherwise leave `request.close()` / the body read pending forever,
  /// wedging the pairing spinner. Mirrors `DeckConnection`'s bounded
  /// connect (#448/#469); on timeout the client is force-closed in the
  /// `finally` below so no socket is left behind.
  static const defaultTimeout = Duration(seconds: 10);

  /// Pair replies are tiny JSON ({ok, token, serverName, protocol}), so cap
  /// the buffered body: a never-ending response must not be joined whole
  /// into memory. Oversized replies fail as an unexpected reply.
  static const defaultMaxBodyBytes = 64 * 1024;

  static Future<PairResult> pair(
    String host,
    int port,
    String pin,
    String deviceName, {
    Duration timeout = defaultTimeout,
    int maxBodyBytes = defaultMaxBodyBytes,
  }) async {
    try {
      final client = HttpClient()
        ..connectionTimeout = const Duration(seconds: 6);
      try {
        final (statusCode, body) = await _exchange(
          client,
          host,
          port,
          pin,
          deviceName,
          maxBodyBytes,
        ).timeout(timeout);
        final Map<String, dynamic> json;
        try {
          json = jsonDecode(body) as Map<String, dynamic>;
        } catch (_) {
          return PairResult(false, error: 'Unexpected reply from the PC.');
        }

        if (statusCode == 200 && json['ok'] == true) {
          final protocol = json['protocol'];
          return PairResult(
            true,
            token: (json['token'] ?? '').toString(),
            serverName: (json['serverName'] ?? 'Vyral PC').toString(),
            protocol: protocol is num
                ? protocol.toInt()
                : int.tryParse('${protocol ?? ''}') ?? 0,
          );
        }
        return PairResult(false,
            error: (json['error'] ?? 'Pairing failed.').toString());
      } finally {
        client.close(force: true);
      }
    } on SocketException catch (e) {
      return PairResult(false,
          error: 'Cannot reach $host:$port — ${e.message}');
    } on TimeoutException {
      return PairResult(
        false,
        error: 'Cannot reach $host:$port — timed out after '
            '${timeout.inSeconds}s. Is VyralBot running on the PC?',
      );
    } on FormatException {
      // Oversized body or non-UTF-8 reply from _exchange.
      return PairResult(false, error: 'Unexpected reply from the PC.');
    } catch (e) {
      return PairResult(false, error: 'Pairing failed — $e');
    }
  }

  /// POSTs the PIN exchange and reads the reply, aborting as soon as the
  /// body grows past [maxBodyBytes] instead of buffering it whole.
  static Future<(int, String)> _exchange(
    HttpClient client,
    String host,
    int port,
    String pin,
    String deviceName,
    int maxBodyBytes,
  ) async {
    final request = await client.postUrl(
      Uri.parse('http://$host:$port/vyraldeck/pair'),
    );
    request.headers.contentType = ContentType.json;
    request.add(utf8.encode(jsonEncode({
      'pin': pin.trim(),
      'deviceName': deviceName,
    })));
    final response = await request.close();
    final builder = BytesBuilder(copy: false);
    await for (final chunk in response) {
      if (builder.length + chunk.length > maxBodyBytes) {
        throw FormatException(
          'pairing reply exceeds $maxBodyBytes bytes',
        );
      }
      builder.add(chunk);
    }
    return (response.statusCode, utf8.decode(builder.takeBytes()));
  }
}
