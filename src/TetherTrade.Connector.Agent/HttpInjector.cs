using System.Text;

namespace TetherTrade.Connector.Agent;

/// <summary>What the agent holds for one target in the second credential mode: a header it sets on every request, optionally limited to some methods and paths.</summary>
internal sealed class InjectRule(string header, Func<string> value, IReadOnlyList<string>? methods, IReadOnlyList<string>? paths)
{
    public string Header { get; } = header;
    /// <summary>The value, read when the stream opens (a file may change, a missing one fails the stream).</summary>
    public Func<string> Value { get; } = value;

    public bool Allows(string method, string target)
    {
        if (methods is { Count: > 0 } && !methods.Any(m => m.Equals(method, StringComparison.OrdinalIgnoreCase))) return false;
        if (paths is not { Count: > 0 }) return true;
        var path = target;
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0) path = path[..cut];
        // A limit on paths means nothing if the system reads the path differently from the agent: "/api/../admin" starts with "/api/" and is "/admin" at the system.
        if (!IsPlainPath(path)) return false;
        return paths.Any(p => p.EndsWith('*') ? path.StartsWith(p[..^1], StringComparison.Ordinal) : path == p);
    }

    /// <summary>An origin-form path with no dot segments, no backslash and no encoded dot, slash, backslash or NUL: nothing a system could normalise into another path.</summary>
    internal static bool IsPlainPath(string path)
    {
        if (path.Length == 0 || path[0] != '/') return false;
        if (path.Any(c => c <= ' ' || c >= 0x7f || c == '\\')) return false;
        foreach (var bad in (ReadOnlySpan<string>)["%2e", "%2f", "%5c", "%00"])
            if (path.Contains(bad, StringComparison.OrdinalIgnoreCase)) return false;
        return !path.Split('/').Any(segment => segment is "." or "..");
    }

    /// <summary>Resolves <c>${file:/path}</c> and <c>${env:NAME}</c> in a configured value.</summary>
    public static string Resolve(string template)
    {
        var result = new StringBuilder();
        var i = 0;
        while (i < template.Length)
        {
            var start = template.IndexOf("${", i, StringComparison.Ordinal);
            if (start < 0) { result.Append(template, i, template.Length - i); break; }
            var end = template.IndexOf('}', start);
            if (end < 0) throw new FormatException("A ${...} in the value to inject is not closed.");
            result.Append(template, i, start - i);
            var token = template[(start + 2)..end];
            var colon = token.IndexOf(':');
            var kind = colon < 0 ? token : token[..colon];
            var argument = colon < 0 ? "" : token[(colon + 1)..];
            result.Append(kind switch
            {
                "file" => File.ReadAllText(argument).Trim(),
                "env" => Environment.GetEnvironmentVariable(argument) ?? throw new FormatException($"The environment variable {argument} is not set."),
                _ => throw new FormatException($"${{{kind}:...}} is not a source of values (use file or env)."),
            });
            i = end + 1;
        }
        return result.ToString();
    }
}

/// <summary>
/// The agent-held credential mode for HTTP/1.1: reads each request head from the worker (readable here, because the stream is sealed to the agent), sets the one
/// configured header and forwards the body byte for byte (by length or by chunks). An upgrade to WebSocket passes after its head is rewritten, and the agent does
/// not read the frames. A request outside the rule's methods or paths is answered 403 here and never reaches the system. The response travels back untouched.
/// </summary>
internal static class HttpInjector
{
    private const int MaxHead = 64 * 1024;

    /// <param name="client">The sealed stream (plain HTTP inside it).</param>
    /// <param name="target">The system's own stream.</param>
    public static async Task RunAsync(Stream client, Stream target, InjectRule rule, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var response = Task.Run(async () =>
        {
            try { await target.CopyToAsync(client, 16 * 1024, linked.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The system closed its side, the worker went away or the run was cancelled: the response ends there, and the request side is stopped just below.
            }
            await linked.CancelAsync().ConfigureAwait(false);
        }, CancellationToken.None);

        var reader = new HeadReader(client);
        try
        {
            while (!linked.IsCancellationRequested)
            {
                var head = await reader.ReadHeadAsync(linked.Token).ConfigureAwait(false);
                if (head is null) break;
                var parsed = ParsedHead.Parse(head);
                if (parsed is null) { await RejectAsync(client, "400 Bad Request", linked.Token).ConfigureAwait(false); break; }
                if (!rule.Allows(parsed.Method, parsed.Target)) { await RejectAsync(client, "403 Forbidden", linked.Token).ConfigureAwait(false); break; }

                var rewritten = parsed.WithHeader(rule.Header, rule.Value());
                await target.WriteAsync(rewritten, linked.Token).ConfigureAwait(false);

                if (parsed.IsUpgrade)
                {
                    await reader.CopyRestAsync(target, linked.Token).ConfigureAwait(false);
                    break;
                }
                if (parsed.IsChunked) await reader.ForwardChunkedAsync(target, linked.Token).ConfigureAwait(false);
                else if (parsed.ContentLength > 0) await reader.ForwardBytesAsync(target, parsed.ContentLength, linked.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or FormatException)
        {
            // A side closed, the run was cancelled or a chunked body was malformed: the exchange ends, and the caller closes both streams (nothing of the request is kept or logged here).
        }
        finally { await linked.CancelAsync().ConfigureAwait(false); }
        await response.ConfigureAwait(false);
    }

    private static async Task RejectAsync(Stream client, string status, CancellationToken cancellationToken)
    {
        var body = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await client.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await client.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal sealed class ParsedHead(string method, string target, string version, List<(string Name, string Value)> headers, long contentLength, bool chunked, bool upgrade)
    {
        public string Method { get; } = method;
        public string Target { get; } = target;
        public string Version { get; } = version;
        public List<(string Name, string Value)> Headers { get; } = headers;
        public bool IsChunked { get; } = chunked;
        public bool IsUpgrade { get; } = upgrade;
        public long ContentLength { get; } = contentLength;

        private const string TokenSymbols = "!#$%&'*+-.^_`|~";

        /// <summary>
        /// Reads one request head, strictly: the agent edits requests, so anything a system could read differently from the agent is refused (null, answered 400)
        /// instead of passed on. That is a bare CR or LF, a header name that is not a token (a space before the colon), obsolete line folding, both a length and
        /// a transfer encoding, a length given twice or not as digits, a transfer encoding other than <c>chunked</c>, and an upgrade to anything but WebSocket
        /// (after an upgrade the agent no longer reads the bytes, so it must know it is only a WebSocket).
        /// </summary>
        public static ParsedHead? Parse(byte[] head)
        {
            var text = Encoding.Latin1.GetString(head);
            if (!text.EndsWith("\r\n\r\n", StringComparison.Ordinal)) return null;
            var lines = text[..^4].Split("\r\n");
            if (lines.Any(line => line.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)) return null;

            var request = lines[0].Split(' ');
            if (!IsValidRequestLine(request)) return null;

            var headers = ParseHeaderLines(lines);
            if (headers is null) return null;

            if (!TryReadFraming(headers, out var length, out var chunked)) return null;

            var upgrades = headers.Where(h => h.Name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            if (upgrades.Count > 1 || (upgrades.Count == 1 && !upgrades[0].Equals("websocket", StringComparison.OrdinalIgnoreCase))) return null;

            return new ParsedHead(request[0], request[1], request[2], headers, length, chunked, upgrades.Count == 1);
        }

        private static bool IsValidRequestLine(string[] request)
        {
            if (request.Length != 3 || request[0].Length == 0 || !request[0].All(IsToken) || request[1].Length == 0 || request[1].Any(c => c < ' ' || c == 0x7f)) return false;
            return request[2] is "HTTP/1.1" or "HTTP/1.0";
        }

        private static List<(string Name, string Value)>? ParseHeaderLines(string[] lines)
        {
            var headers = new List<(string Name, string Value)>();
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0 || line[0] is ' ' or '\t') return null;   // obsolete line folding is not accepted
                var colon = line.IndexOf(':');
                if (colon <= 0) return null;
                var name = line[..colon];
                if (!name.All(IsToken)) return null;
                headers.Add((name, line[(colon + 1)..].Trim(' ', '\t')));
            }
            return headers;
        }

        private static bool TryReadFraming(List<(string Name, string Value)> headers, out long length, out bool chunked)
        {
            length = 0;
            chunked = false;
            var lengths = headers.Where(h => h.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            var encodings = headers.Where(h => h.Name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            if (lengths.Count > 1 || encodings.Count > 1 || (lengths.Count == 1 && encodings.Count == 1)) return false;
            if (lengths.Count == 1 && !long.TryParse(lengths[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out length)) return false;
            if (encodings.Count == 1)
            {
                if (!encodings[0].Equals("chunked", StringComparison.OrdinalIgnoreCase)) return false;
                chunked = true;
            }
            return true;
        }

        private static bool IsToken(char c) => char.IsAsciiLetterOrDigit(c) || TokenSymbols.Contains(c);

        /// <summary>The head with every header of that name dropped and one set to <paramref name="value"/>.</summary>
        public byte[] WithHeader(string name, string value)
        {
            var text = new StringBuilder();
            text.Append(Method).Append(' ').Append(Target).Append(' ').Append(Version).Append("\r\n");
            foreach (var (n, v) in Headers)
                if (!n.Equals(name, StringComparison.OrdinalIgnoreCase)) text.Append(n).Append(": ").Append(v).Append("\r\n");
            text.Append(name).Append(": ").Append(value).Append("\r\n\r\n");
            return Encoding.Latin1.GetBytes(text.ToString());
        }
    }

    /// <summary>Reads heads and bodies from the sealed stream through one buffer, so bytes read past a head are not lost.</summary>
    private sealed class HeadReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[MaxHead + 4096];
        private int _start;
        private int _end;

        private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
        {
            if (_start == _end) { _start = _end = 0; }
            else if (_end == _buffer.Length) { Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start); _end -= _start; _start = 0; }
            var read = await stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
            if (read == 0) return false;
            _end += read;
            return true;
        }

        public async ValueTask<byte[]?> ReadHeadAsync(CancellationToken cancellationToken)
        {
            var searched = 0;
            while (true)
            {
                var (head, pending) = TryTakeHead(searched);
                if (head is not null) return head;
                searched = pending;
                if (pending > MaxHead) throw new FormatException("A request head is larger than the agent accepts.");
                if (!await FillAsync(cancellationToken).ConfigureAwait(false)) return pending == 0 ? null : throw new IOException("The stream ended inside a request head.");
            }
        }

        // Synchronous, so the span never crosses an await.
        private (byte[]? Head, int Pending) TryTakeHead(int searched)
        {
            var span = _buffer.AsSpan(_start, _end - _start);
            var from = Math.Max(0, searched - 3);
            var at = span[from..].IndexOf("\r\n\r\n"u8);
            if (at < 0) return (null, span.Length);
            var length = from + at + 4;
            var head = span[..length].ToArray();
            _start += length;
            return (head, 0);
        }

        public async ValueTask ForwardBytesAsync(Stream target, long count, CancellationToken cancellationToken)
        {
            while (count > 0)
            {
                if (_start == _end && !await FillAsync(cancellationToken).ConfigureAwait(false)) throw new IOException("The stream ended inside a request body.");
                var n = (int)Math.Min(count, _end - _start);
                await target.WriteAsync(_buffer.AsMemory(_start, n), cancellationToken).ConfigureAwait(false);
                _start += n; count -= n;
            }
        }

        public async ValueTask CopyRestAsync(Stream target, CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_start < _end) { await target.WriteAsync(_buffer.AsMemory(_start, _end - _start), cancellationToken).ConfigureAwait(false); _start = _end; }
                if (!await FillAsync(cancellationToken).ConfigureAwait(false)) return;
            }
        }

        private async ValueTask<string> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = new List<byte>();
            while (true)
            {
                if (_start == _end && !await FillAsync(cancellationToken).ConfigureAwait(false)) throw new IOException("The stream ended inside a chunked body.");
                var b = _buffer[_start++];
                line.Add(b);
                if (b == '\n') return Encoding.Latin1.GetString([.. line]);
                if (line.Count > 4096) throw new FormatException("A chunk line is too long.");
            }
        }

        public async ValueTask ForwardChunkedAsync(Stream target, CancellationToken cancellationToken)
        {
            while (true)
            {
                var sizeLine = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                await target.WriteAsync(Encoding.Latin1.GetBytes(sizeLine), cancellationToken).ConfigureAwait(false);
                var hex = sizeLine.Split(';')[0].Trim();
                if (!long.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0) throw new FormatException("A chunk size is not hexadecimal.");
                if (size == 0)
                {
                    while (true) // trailers, up to the empty line
                    {
                        var trailer = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                        await target.WriteAsync(Encoding.Latin1.GetBytes(trailer), cancellationToken).ConfigureAwait(false);
                        if (trailer is "\r\n" or "\n") return;
                    }
                }
                await ForwardBytesAsync(target, size, cancellationToken).ConfigureAwait(false);
                var crlf = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                await target.WriteAsync(Encoding.Latin1.GetBytes(crlf), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
