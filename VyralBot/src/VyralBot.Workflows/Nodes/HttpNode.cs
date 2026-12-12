using System.Net;
using System.Net.Sockets;
using System.Text;
using VyralBot.Workflows.Models;
using VyralBot.Workflows.Runtime;
using ExecutionContext = VyralBot.Workflows.Runtime.ExecutionContext;

namespace VyralBot.Workflows.Nodes;

/// <summary>
/// Calls an external HTTP API with a shared client (15s hard timeout covering
/// the whole request including the response body read).
/// Config: "Method" (GET/POST/PUT/DELETE, default GET), "Url" ({variable}-
/// substituted), "Headers" (one "Key: Value" per line, both halves
/// {variable}-substituted), "Body" (optional, {variable}-substituted),
/// "SaveAs" (variable name for the response body, {variable}-substituted,
/// default "http_response"; the status code is also stored as "http_status").
///
/// SSRF guardrails (issue #99) — this node can be reached with viewer-steerable
/// variables (e.g. Url "https://{args}"), so it only talks to the public
/// internet:
///   * the host is resolved and every resulting address must be a public,
///     globally routable IP — loopback, RFC1918, link-local (incl. the cloud
///     metadata address 169.254.169.254), CGNAT, documentation/benchmark/
///     multicast/reserved ranges, IPv6 ULA/link-local and v4-embedding forms
///     (NAT64/mapped/6to4) of non-public addresses are refused *before* any
///     connection is made;
///   * redirects are followed manually (max <see cref="MaxRedirects"/> hops)
///     and every hop — including each redirect target — is re-validated the
///     same way; Authorization/Cookie headers are dropped on a cross-origin
///     redirect;
///   * defence in depth: the shared transport's connect callback re-resolves
///     and re-checks at socket time (closing the DNS-rebinding race between
///     the pre-check and the connection) and proxies are disabled so no
///     connection can sidestep the check.
/// LAN devices reachable only at private addresses must use their dedicated
/// integrations (e.g. the lights webhook client), not this node.
///
/// Outcomes: a 2xx succeeds. A non-2xx status fails the node (error branch)
/// after still storing {http_status} and the (capped) body, so an error-port
/// handler can inspect them. The status code is always surfaced in the error;
/// the server-supplied reason phrase is scrubbed first (control chars
/// stripped, embedded URLs' user-info/query/fragment and bare
/// query/fragment/credential assignments removed, capped at
/// <see cref="MaxReasonPhraseLength"/> chars — issue #161). The response
/// body is read with a hard cap of <see cref="MaxResponseBytes"/> bytes — an
/// oversized response is truncated
/// at the cap, stored, and the node fails rather than proceeding on a body
/// that is known to be incomplete. Transport errors, DNS failures, timeouts
/// and blocked targets also fail the node (never throw, except run-level
/// cancellation which propagates).
/// </summary>
public class HttpRequestNode : INode
{
    /// <summary>Hard client timeout for a single request (connect + send + body read).</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Default variable name for the response body.</summary>
    public const string DefaultSaveAs = "http_response";

    /// <summary>Variable name the HTTP status code is stored under.</summary>
    public const string StatusCodeVariable = "http_status";

    /// <summary>
    /// Hard cap on response body bytes kept in memory and stored in a variable
    /// (1 MiB). Responses larger than this are truncated at the cap and fail
    /// the node (see the class remarks).
    /// </summary>
    public const int MaxResponseBytes = 1 << 20;

    /// <summary>Maximum number of redirect hops followed for one request.</summary>
    public const int MaxRedirects = 5;

    /// <summary>
    /// Hard cap on the server-supplied reason phrase echoed into a non-2xx
    /// error message (after scrubbing — see ScrubReasonPhrase). Standard
    /// reason phrases are far shorter than this.
    /// </summary>
    public const int MaxReasonPhraseLength = 128;

    private static readonly HttpClient SharedHttpClient = CreateSharedClient();

    private readonly HttpMessageHandler? _handler;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolver;

    public HttpRequestNode() : this(null, null)
    {
    }

    /// <summary>
    /// Test seam: an injected handler (no real sockets) plus a host resolver,
    /// so SSRF/redirect/cap behaviour can be exercised against fake public and
    /// private targets. Production code uses the parameterless constructor,
    /// which shares a hardened <see cref="SocketsHttpHandler"/> (see remarks).
    /// The pre-flight host validation runs for both paths.
    /// </summary>
    internal HttpRequestNode(
        HttpMessageHandler? handler,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver)
    {
        _handler = handler;
        _resolver = resolver ?? ResolveHostAsync;
    }

    private static Task<IPAddress[]> ResolveHostAsync(string host, CancellationToken ct)
        => Dns.GetHostAddressesAsync(host, ct);

    private static HttpClient CreateSharedClient()
    {
        var handler = new SocketsHttpHandler
        {
            // Redirects are followed manually in ExecuteAsync so each hop is
            // re-validated before it is sent.
            AllowAutoRedirect = false,
            // A proxy would let the connection sidestep the public-address
            // checks (the connect callback validates the *target* endpoint),
            // so this node always connects directly.
            UseProxy = false,
            Proxy = null,
            ConnectCallback = ConnectToPublicAddressAsync,
        };
        return new HttpClient(handler, disposeHandler: false) { Timeout = RequestTimeout };
    }

    /// <summary>
    /// Socket-level backstop for the shared transport: resolve the endpoint
    /// host, refuse the connection if any address is non-public, then dial a
    /// validated address. This closes the rebinding window between the
    /// pre-flight check in <see cref="ValidatePublicHostAsync"/> and the
    /// actual connect.
    /// </summary>
    private static async ValueTask<Stream> ConnectToPublicAddressAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        IPAddress[] addresses =
            await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            if (!IsPublicAddress(address))
            {
                throw new InvalidOperationException(
                    $"Blocked connection to non-public IP address '{address}' for host '{endpoint.Host}'.");
            }

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken)
                    .ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                lastError = ex;
                socket.Dispose();
                if (ex is OperationCanceledException)
                    throw;
            }
        }

        throw lastError
            ?? new SocketException((int)SocketError.HostNotFound, $"Could not resolve host '{endpoint.Host}'.");
    }

    public string Type => "http_request";
    public string Category => "Network";
    public string Title => "HTTP Request";

    public async Task<NodeResult> ExecuteAsync(WorkflowNode node, ExecutionContext ctx)
    {
        var methodRaw = NodeConfigLookup.Get(node, "Method").Trim();
        if (methodRaw.Length == 0)
            methodRaw = "GET";

        HttpMethod? method = methodRaw.ToUpperInvariant() switch
        {
            "GET" => HttpMethod.Get,
            "POST" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            "DELETE" => HttpMethod.Delete,
            _ => null
        };

        if (method is null)
            return NodeResult.Fail($"Unsupported method '{methodRaw}' (use GET, POST, PUT or DELETE)");

        var url = ctx.Substitute(NodeConfigLookup.Get(node, "Url")).Trim();
        if (url.Length == 0)
            return NodeResult.Fail("No URL configured");

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return NodeResult.Fail($"'{RedactUrlText(url)}' is not a valid absolute http(s) URL");

        // Headers: split the configured lines first, then substitute each half
        // separately (and strip CR/LF from the result) so a variable value
        // cannot inject extra header lines.
        var headers = new List<(string Name, string Value)>();
        foreach (var rawLine in NodeConfigLookup.Get(node, "Headers").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            var separator = line.IndexOf(':');
            if (separator <= 0)
                return NodeResult.Fail($"Invalid header line '{line}' (expected 'Key: Value')");

            var name = StripCrLf(ctx.Substitute(line[..separator].Trim())).Trim();
            var value = StripCrLf(ctx.Substitute(line[(separator + 1)..].Trim())).Trim();
            if (name.Length == 0)
                return NodeResult.Fail($"Invalid header line '{line}' (empty key)");

            headers.Add((name, value));
        }

        var body = ctx.Substitute(NodeConfigLookup.Get(node, "Body"));

        var saveAs = StripCrLf(ctx.Substitute(NodeConfigLookup.Get(node, "SaveAs"))).Trim();
        if (saveAs.Length == 0)
            saveAs = DefaultSaveAs;

        var client = _handler is null
            ? SharedHttpClient
            : new HttpClient(_handler, disposeHandler: false) { Timeout = RequestTimeout };

        try
        {
            // One overall deadline for connect + send + redirects + body read.
            // (HttpClient.Timeout only covers up to the headers when reading
            // the body via a stream, so the linked token enforces the cap.)
            using var deadline = new CancellationTokenSource(RequestTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken, deadline.Token);
            var ct = linked.Token;

            var currentUri = uri;
            var currentMethod = method;
            string? currentBody = body.Length > 0 ? body : null;
            Uri? previousUri = null;

            for (int hop = 0; ; hop++)
            {
                // Refuse non-public targets before any connection for this hop —
                // the initial URL and every redirect target alike.
                var blocked = await ValidatePublicHostAsync(currentUri, ct).ConfigureAwait(false);
                if (blocked is not null)
                    return NodeResult.Fail(blocked);

                using var request = BuildRequest(currentMethod, currentUri, currentBody, headers,
                    stripSensitive: previousUri is not null && IsCrossOrigin(previousUri, currentUri));

                // ResponseHeadersRead: with the default (buffered) option the
                // whole body would land in memory before the cap could apply.
                var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                int status = (int)response.StatusCode;
                var location = response.Headers.Location;
                if (IsRedirectStatus(status) && location is not null)
                {
                    if (hop >= MaxRedirects)
                    {
                        response.Dispose();
                        return NodeResult.Fail(
                            $"HTTP request to '{SafeUrl(uri)}' exceeded the maximum of {MaxRedirects} redirects.");
                    }

                    var nextUri = new Uri(currentUri, location);
                    if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                    {
                        response.Dispose();
                        return NodeResult.Fail(
                            $"Redirect to '{SafeUrl(nextUri)}' blocked: only http(s) URLs are allowed.");
                    }

                    response.Dispose();

                    // 303 always downgrades to a bodyless GET; 301/302 downgrade
                    // POST the same way browsers do. 307/308 preserve both.
                    if (status == 303 || ((status == 301 || status == 302) && currentMethod == HttpMethod.Post))
                    {
                        currentMethod = HttpMethod.Get;
                        currentBody = null;
                    }

                    previousUri = currentUri;
                    currentUri = nextUri;
                    continue;
                }

                using (response)
                {
                    var statusCode = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var (responseBody, truncated) = await ReadCappedAsync(response, ct).ConfigureAwait(false);

                    // Store body + status even when failing below, so the
                    // node's error branch can inspect what came back.
                    ctx.SetVariable(saveAs, responseBody);
                    ctx.SetVariable(StatusCodeVariable, statusCode);

                    if (truncated)
                    {
                        return NodeResult.Fail(
                            $"HTTP response from '{SafeUrl(currentUri)}' exceeded the {MaxResponseBytes}-byte limit " +
                            $"and was truncated (status {statusCode}); the stored body is incomplete.");
                    }

                    if (status < 200 || status > 299)
                    {
                        // The reason phrase is server-supplied free text: scrub it
                        // like a URL (issue #161) so a hostile/buggy server cannot
                        // smuggle ?token=.../credentials, control chars or an
                        // unbounded string into the error branch, logs or chat.
                        // The numeric status is always surfaced regardless.
                        var reason = ScrubReasonPhrase(response.ReasonPhrase);
                        return NodeResult.Fail(
                            $"HTTP request to '{SafeUrl(currentUri)}' failed with status {statusCode}" +
                            $"{(reason.Length == 0 ? string.Empty : $" {reason}")}.");
                    }

                    return NodeResult.Success(statusCode);
                }
            }
        }
        catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
        {
            throw; // run-level cancellation — let the runtime record it
        }
        catch (OperationCanceledException)
        {
            // The linked deadline fired (not the run token): the 15s client timeout.
            return NodeResult.Fail(
                $"HTTP request to '{SafeUrl(uri)}' timed out after {(int)RequestTimeout.TotalSeconds} seconds.");
        }
        catch (Exception ex)
        {
            // Transport errors (incl. a blocked connect from the backstop) land here.
            // Exception text can embed the full request URL (query included), so
            // scrub it the same way SafeUrl scrubs the echoed URL.
            return NodeResult.Fail(
                $"HTTP request to '{SafeUrl(uri)}' failed: {ScrubMessage(FlattenMessage(ex), uri)}");
        }
        finally
        {
            if (_handler is not null)
                client.Dispose();
        }
    }

    private static HttpRequestMessage BuildRequest(
        HttpMethod method, Uri uri, string? body,
        List<(string Name, string Value)> headers, bool stripSensitive)
    {
        var request = new HttpRequestMessage(method, uri);

        // Attach the body first so "Key: Value" lines may also target content headers.
        if (!string.IsNullOrEmpty(body))
        {
            // JSON-shaped bodies get the JSON content type; everything else plain text.
            var trimmed = body.TrimStart();
            var isJson = trimmed.StartsWith('{') || trimmed.StartsWith('[');
            request.Content = new StringContent(
                body,
                Encoding.UTF8,
                isJson ? "application/json" : "text/plain");
        }

        foreach (var (name, value) in headers)
        {
            if (stripSensitive &&
                (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase)))
            {
                continue; // never leak credentials to a different origin on redirect
            }

            if (!request.Headers.TryAddWithoutValidation(name, value))
                request.Content?.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    /// <summary>
    /// Returns an error message when the URI's host must not be contacted
    /// (missing host, unresolvable, or resolving to any non-public address),
    /// or null when it is safe to connect. Literal IP hosts skip DNS entirely.
    /// </summary>
    private async Task<string?> ValidatePublicHostAsync(Uri uri, CancellationToken ct)
    {
        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
            return $"Blocked URL '{SafeUrl(uri)}': the URL has no host.";

        if (TryParseLiteralAddress(host, out var literal))
        {
            return IsPublicAddress(literal!)
                ? null
                : $"Blocked URL for host '{host}': '{literal}' is a non-public IP address. " +
                  "HTTP Request only allows public (internet) addresses.";
        }

        IPAddress[] addresses;
        try
        {
            addresses = await _resolver(host, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw; // deadline/run cancellation — classified by the caller
        }
        catch (Exception ex)
        {
            return $"Could not resolve host '{host}': {ScrubMessage(ex.Message, uri)}";
        }

        if (addresses is null || addresses.Length == 0)
            return $"Could not resolve host '{host}' to any IP address.";

        foreach (var address in addresses)
        {
            if (!IsPublicAddress(address))
            {
                return $"Blocked URL for host '{host}': it resolves to '{address}', a non-public IP address. " +
                       "HTTP Request only allows public (internet) addresses.";
            }
        }

        return null;
    }

    /// <summary>
    /// True only for a globally routable unicast address. Everything else —
    /// loopback, private/link-local/CGNAT/shared, documentation, benchmarking,
    /// multicast, reserved, unspecified, IPv6 ULA/link-local/site-local, and
    /// IPv4-embedding forms (v4-mapped NAT64 6to4) wrapping a non-public
    /// address — is false.
    /// </summary>
    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address is null || IPAddress.IsLoopback(address))
            return false;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return IsPublicIpv6(address.GetAddressBytes());

        return address.AddressFamily == AddressFamily.InterNetwork &&
               IsPublicIpv4(address.GetAddressBytes());
    }

    private static bool IsPublicIpv4(ReadOnlySpan<byte> b)
    {
        if (b.Length != 4)
            return false;

        int a = b[0], c = b[1];
        if (a == 0) return false;                                    // 0.0.0.0/8 "this host on this network"
        if (a == 10) return false;                                   // RFC1918 10/8
        if (a == 127) return false;                                  // loopback 127/8
        if (a == 169 && c == 254) return false;                      // link-local incl. cloud metadata 169.254.169.254
        if (a == 172 && c is >= 16 and <= 31) return false;          // RFC1918 172.16/12
        if (a == 192 && c == 168) return false;                      // RFC1918 192.168/16
        if (a == 100 && c is >= 64 and <= 127) return false;         // CGNAT shared address space 100.64/10
        if (a == 192 && c == 0 && b[2] == 0) return false;           // 192.0.0.0/24 protocol assignments
        if (a == 192 && c == 0 && b[2] == 2) return false;           // TEST-NET-1 192.0.2/24 (documentation)
        if (a == 192 && c == 88 && b[2] == 99) return false;         // 192.88.99.0/24 deprecated 6to4 relay
        if (a == 198 && c is 18 or 19) return false;                 // benchmarking 198.18/15
        if (a == 198 && c == 51 && b[2] == 100) return false;        // TEST-NET-2 198.51.100/24 (documentation)
        if (a == 203 && c == 0 && b[2] == 113) return false;         // TEST-NET-3 203.0.113/24 (documentation)
        if (a >= 224) return false;                                  // multicast 224/4, reserved 240/4, broadcast
        return true;
    }

    private static bool IsPublicIpv6(ReadOnlySpan<byte> b)
    {
        if (b.Length != 16)
            return false;

        // ::/96 (unspecified, loopback and the deprecated v4-compatible range
        // embedding an IPv4 in the low 32 bits) — never a public target.
        bool first12Zero = true;
        for (int i = 0; i < 12; i++)
            first12Zero &= b[i] == 0;
        if (first12Zero)
            return false;

        // NAT64 well-known prefix 64:ff9b::/96 embeds its IPv4 target in the
        // low 32 bits: judge the embedded address.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b &&
            b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0 &&
            b[8] == 0 && b[9] == 0 && b[10] == 0 && b[11] == 0)
        {
            return IsPublicIpv4(b[12..]);
        }

        // Local-use NAT64 64:ff9b:1::/48 embeds its target less plainly — refuse.
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01)
            return false;

        // 6to4 2002::/16 embeds a global IPv4 in bits 16..48: judge it too.
        if (b[0] == 0x20 && b[1] == 0x02)
            return IsPublicIpv4(b[2..6]);

        // Special allocations inside 2001::/32 .. 2001:20::/28.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false; // Teredo 2001::/32
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation 2001:db8::/32
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && (b[3] == 0x02 || (b[3] & 0xf0) == 0x20)) return false; // benchmarking 2001:2::/48, ORCHID 2001:20::/28

        // Discard-only 100::/64.
        if (b[0] == 0x01 && b[1] == 0 && b[2] == 0 && b[3] == 0 && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0)
            return false;

        if ((b[0] & 0xfe) == 0xfc) return false;                     // unique-local fc00::/7
        if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) return false;     // link-local fe80::/10
        if (b[0] == 0xfe && (b[1] & 0xc0) == 0xc0) return false;     // site-local fec0::/10 (deprecated)
        if (b[0] == 0xff) return false;                              // multicast ff00::/8

        // Everything still standing must be in the global-unicast range 2000::/3.
        return (b[0] & 0xe0) == 0x20;
    }

    private static async Task<(string Body, bool Truncated)> ReadCappedAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        var truncated = false;

        while (true)
        {
            // Ask for one byte past the remaining room so an over-cap body is
            // detected even when it ends exactly at the cap.
            int toRead = (int)Math.Min(buffer.Length, (long)MaxResponseBytes - ms.Length + 1);
            if (toRead <= 0)
            {
                truncated = true;
                break;
            }

            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            if (ms.Length + read > MaxResponseBytes)
            {
                int allowed = (int)(MaxResponseBytes - ms.Length);
                ms.Write(buffer, 0, allowed);
                truncated = true;
                break;
            }

            ms.Write(buffer, 0, read);
        }

        var encoding = GetContentEncoding(response);
        var body = encoding.GetString(ms.ToArray());
        if (body.Length > 0 && body[0] == '\uFEFF')
            body = body[1..]; // match ReadAsStringAsync's BOM handling
        return (body, truncated);
    }

    private static Encoding GetContentEncoding(HttpResponseMessage response)
    {
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
        if (string.IsNullOrWhiteSpace(charset))
            return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (Exception)
        {
            return Encoding.UTF8;
        }
    }

    private static bool IsRedirectStatus(int status)
        => status is 301 or 302 or 303 or 307 or 308;

    private static bool IsCrossOrigin(Uri a, Uri b)
        => !string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
           || !string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
           || a.Port != b.Port;

    private static string StripCrLf(string value)
        => value.Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>
    /// Parses a host as a literal IP address, including exotic spellings
    /// (decimal/octal/hex/short IPv4 forms, which <see cref="Uri"/> and
    /// <see cref="IPAddress"/> already normalise) and the trailing-dot FQDN
    /// form of a literal ("127.0.0.1.", "0x7f.0.0.1."), which Uri keeps
    /// verbatim: without the trim those hosts would skip the literal check
    /// and be classified by whatever the resolver makes of them. A
    /// trailing-dot *hostname* ("example.com.") does not parse either way
    /// and still goes through normal resolution untouched.
    /// </summary>
    private static bool TryParseLiteralAddress(string host, out IPAddress? address)
    {
        if (IPAddress.TryParse(host, out var parsed))
        {
            address = parsed;
            return true;
        }

        var trimmed = host.TrimEnd('.');
        if (trimmed.Length != host.Length && IPAddress.TryParse(trimmed, out parsed))
        {
            address = parsed;
            return true;
        }

        address = null;
        return false;
    }

    /// <summary>
    /// URI for messages/logs with user-info (potential credentials), the
    /// query string and the fragment removed — a "?token=..." must never
    /// reach a node's error branch, a workflow log, or chat output.
    /// </summary>
    private static string SafeUrl(Uri uri)
    {
        var safe = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri.ToString();

        // Non-http(s) URIs (only ever echoed here, e.g. a blocked ftp redirect)
        // treat '?'/'#' as literal path characters, so Uri.Query/Fragment stay
        // empty and the delimiters survive percent-encoded. Cut there too —
        // this is a display string, so truncating a legitimately encoded '?'
        // in a path segment is harmless.
        int cut = IndexOfEncodedDelimiter(safe);
        return cut >= 0 ? safe[..cut] : safe;
    }

    private static int IndexOfEncodedDelimiter(string text)
    {
        int query = text.IndexOf("%3F", StringComparison.OrdinalIgnoreCase);
        int fragment = text.IndexOf("%23", StringComparison.OrdinalIgnoreCase);
        return query < 0 ? fragment : fragment < 0 ? query : Math.Min(query, fragment);
    }

    /// <summary>
    /// Redacted echo of a URL string that failed to parse (so no Uri is
    /// available): cut at the first '?'/'#', strip any user-info and CR/LF.
    /// </summary>
    private static string RedactUrlText(string value)
    {
        int cut = value.IndexOfAny(new[] { '?', '#' });
        int encodedCut = IndexOfEncodedDelimiter(value);
        if (encodedCut >= 0 && (cut < 0 || encodedCut < cut))
            cut = encodedCut;
        var text = cut >= 0 ? value[..cut] : value;

        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            int start = schemeEnd + 3;
            int slash = text.IndexOf('/', start);
            int authorityEnd = slash >= 0 ? slash : text.Length;
            int at = text.LastIndexOf('@', authorityEnd - 1);
            if (at >= start)
                text = text[..start] + text[(at + 1)..];
        }

        return StripCrLf(text);
    }

    /// <summary>
    /// Removes secrets from free text (typically an exception message) that
    /// may embed a URL: first the known request URI's exact forms, query and
    /// fragment, then — generically, so redirect targets are covered too —
    /// user-info/query/fragment inside any remaining "scheme://" token.
    /// Non-URL text is left untouched.
    /// </summary>
    private static string ScrubMessage(string message, Uri uri)
    {
        if (string.IsNullOrEmpty(message))
            return message;

        var scrubbed = message;
        var safe = SafeUrl(uri);
        if (scrubbed.Contains(uri.AbsoluteUri, StringComparison.Ordinal) &&
            !string.Equals(uri.AbsoluteUri, safe, StringComparison.Ordinal))
            scrubbed = scrubbed.Replace(uri.AbsoluteUri, safe, StringComparison.Ordinal);
        var display = uri.ToString();
        if (scrubbed.Contains(display, StringComparison.Ordinal) &&
            !string.Equals(display, safe, StringComparison.Ordinal))
            scrubbed = scrubbed.Replace(display, safe, StringComparison.Ordinal);
        if (uri.Query.Length > 0)
            scrubbed = scrubbed.Replace(uri.Query, string.Empty, StringComparison.Ordinal);
        if (uri.Fragment.Length > 0)
            scrubbed = scrubbed.Replace(uri.Fragment, string.Empty, StringComparison.Ordinal);

        return ScrubUrlTokens(scrubbed);
    }

    private static string ScrubUrlTokens(string text)
    {
        if (!text.Contains("://", StringComparison.Ordinal))
            return text;

        var builder = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            int scheme = text.IndexOf("://", i, StringComparison.Ordinal);
            if (scheme < 0)
            {
                builder.Append(text, i, text.Length - i);
                break;
            }

            int tokenStart = scheme;
            while (tokenStart > i && !IsTokenBoundary(text[tokenStart - 1]))
                tokenStart--;
            builder.Append(text, i, tokenStart - i);
            int authorityStart = scheme + 3;
            int tokenEnd = authorityStart;
            while (tokenEnd < text.Length && !IsTokenBoundary(text[tokenEnd]))
                tokenEnd++;

            builder.Append(RedactUrlToken(text[tokenStart..tokenEnd]));
            i = tokenEnd;
        }

        return builder.ToString();
    }

    // Note: '[' and ']' are deliberately NOT boundaries — a bracketed IPv6
    // authority ("https://[::1]/…?token=") must stay inside the token so its
    // query is scrubbed too.
    private static bool IsTokenBoundary(char c)
        => char.IsWhiteSpace(c) || c is '"' or '\'' or '(' or ')' or '<' or '>' or ',' or ';';

    /// <summary>Strips user-info, query and fragment from one "scheme://…" token.</summary>
    private static string RedactUrlToken(string token)
    {
        int cut = token.IndexOfAny(new[] { '?', '#' });
        int encodedCut = IndexOfEncodedDelimiter(token);
        if (encodedCut >= 0 && (cut < 0 || encodedCut < cut))
            cut = encodedCut;
        var text = cut >= 0 ? token[..cut] : token;

        int start = text.IndexOf("://", StringComparison.Ordinal) + 3;
        int slash = text.IndexOf('/', start);
        int authorityEnd = slash >= 0 ? slash : text.Length;
        int at = text.LastIndexOf('@', authorityEnd - 1);
        return at >= start ? text[..start] + text[(at + 1)..] : text;
    }

    /// <summary>
    /// Scrubs a server-supplied reason phrase before it is echoed into a
    /// node error (issue #161): control chars become spaces, any embedded
    /// "scheme://…" URL loses user-info/query/fragment (the same scrubbing
    /// as <see cref="ScrubUrlTokens"/>), a bare query/fragment ("?token=…",
    /// "#…") truncates the rest, bare sensitive assignments ("token=…",
    /// "Bearer …") and bare user-info ("user:pass@host") are dropped,
    /// whitespace is collapsed, and the result is trimmed and capped at
    /// <see cref="MaxReasonPhraseLength"/> chars. Benign phrases pass
    /// through untouched; empty/whitespace-only input yields empty.
    /// </summary>
    private static string ScrubReasonPhrase(string? reasonPhrase)
    {
        if (string.IsNullOrWhiteSpace(reasonPhrase))
            return string.Empty;

        var cleaned = new StringBuilder(reasonPhrase.Length);
        foreach (var c in reasonPhrase)
            cleaned.Append(char.IsControl(c) ? ' ' : c);

        var text = ScrubUrlTokens(cleaned.ToString());

        int cut = text.IndexOfAny(new[] { '?', '#' });
        int encodedCut = IndexOfEncodedDelimiter(text);
        if (encodedCut >= 0 && (cut < 0 || encodedCut < cut))
            cut = encodedCut;
        if (cut >= 0)
            text = text[..cut];

        text = ScrubBareCredentials(text).Trim();
        if (text.Length > MaxReasonPhraseLength)
            text = text[..MaxReasonPhraseLength].TrimEnd();
        return text;
    }

    private static string ScrubBareCredentials(string text)
    {
        var builder = new StringBuilder(text.Length);
        var skipNext = false;
        foreach (var rawToken in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (skipNext)
            {
                skipNext = false;
                continue;
            }

            var comparable = rawToken.Trim('"', '\'', '(', ')', '<', '>', ',', ';', ':');
            if (string.Equals(comparable, "Bearer", StringComparison.OrdinalIgnoreCase))
            {
                skipNext = true; // drop the credential value that follows
                continue;
            }

            if (IsSensitiveAssignment(rawToken))
                continue;

            if (builder.Length > 0)
                builder.Append(' ');
            builder.Append(StripBareUserInfo(rawToken));
        }
        return builder.ToString();
    }

    private static bool IsSensitiveAssignment(string token)
    {
        int eq = token.IndexOf('=');
        if (eq <= 0)
            return false;

        var key = token[..eq];
        int start = 0;
        while (start < key.Length &&
               !(char.IsLetterOrDigit(key[start]) || key[start] is '_' or '-' or '.'))
            start++;
        if (start >= key.Length)
            return false;

        var normalized = key[start..].ToLowerInvariant()
            .Replace("_", string.Empty).Replace("-", string.Empty).Replace(".", string.Empty);
        return normalized.Contains("token") ||
               normalized.Contains("password") ||
               normalized.Contains("passwd") ||
               normalized.Contains("secret") ||
               normalized.Contains("apikey") ||
               normalized is "auth" or "authorization" or "cookie" or "session"
                   or "credentials" or "credential" or "key" or "pass";
    }

    /// <summary>Strips bare "user:pass@" user-info from a token with no scheme.</summary>
    private static string StripBareUserInfo(string token)
    {
        if (token.Contains("://", StringComparison.Ordinal))
            return token; // scheme URLs are already scrubbed by ScrubUrlTokens

        int at = token.IndexOf('@');
        if (at < 0)
            return token;
        int colon = token.IndexOf(':');
        return colon >= 0 && colon < at ? token[(at + 1)..] : token;
    }

    private static string FlattenMessage(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(current.Message))
                parts.Add(current.Message.Trim());
        }
        return string.Join(" ", parts);
    }
}
