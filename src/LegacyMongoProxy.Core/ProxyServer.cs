using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;

namespace LegacyMongoProxy;

public sealed class ProxyServer : IAsyncDisposable
{
    private readonly ProxyOptions _options;
    private readonly ILogger _logger;
    private readonly TcpListener _listener;
    private readonly CursorRegistry _cursors;
    private readonly ConcurrentDictionary<long, Task> _sessions = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2? _certificate;
    private long _sessionId;
    private int _responseId;
    private Task? _loop;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int ActiveCursors => _cursors.Count;

    public ProxyServer(ProxyOptions options, ILogger logger)
    {
        options.Validate();
        _options = options;
        _logger = logger;
        _listener = new(IPAddress.Parse(options.ListenAddress), options.ListenPort);
        _cursors = new(options, logger);
        if (options.FrontendCertificatePath is not null)
        {
            _certificate = X509CertificateLoader.LoadPkcs12FromFile(options.FrontendCertificatePath,
                options.FrontendCertificatePassword);
            if (!_certificate.HasPrivateKey) throw new InvalidOperationException("Frontend TLS certificate requires a private key.");
        }
    }

    public void Start(CancellationToken token = default)
    {
        if (_loop is not null) throw new InvalidOperationException("Already started.");
        _listener.Start();
        _loop = AcceptAsync(token);
        _logger.LogInformation("Read-only proxy listening on port {Port}; frontend contract wire {Wire}", Port, Capabilities.FrontendWireVersion);
    }

    private async Task AcceptAsync(CancellationToken external)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, external);
        CancellationToken token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(token);
                foreach (var pair in _sessions.Where(p => p.Value.IsCompleted)) _sessions.TryRemove(pair.Key, out _);
                if (_sessions.Count >= _options.MaxConnections)
                {
                    _logger.LogWarning("Connection limit reached; rejecting TCP connection");
                    client.Dispose();
                    continue;
                }
                long id = Interlocked.Increment(ref _sessionId);
                _sessions[id] = RunSessionAsync(client, id, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _listener.Stop(); }
    }

    private async Task RunSessionAsync(TcpClient client, long sessionId, CancellationToken token)
    {
        using (client)
        {
            client.NoDelay = true;
            await using Stream network = client.GetStream();
            Stream frontend = network;
            BackendConnection? backend = null;
            AuthenticationState authentication = new();
            using MongoCrBridge bridge = new();
            bool handshaken = false;
            try
            {
                if (_certificate is not null)
                {
                    SslStream tls = new(network, leaveInnerStreamOpen: true);
                    frontend = tls;
                    using CancellationTokenSource timeout = Timeout(token, _options.ConnectTimeoutSeconds);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, timeout.Token);
                }
                while (!token.IsCancellationRequested)
                {
                    using CancellationTokenSource idle = Timeout(token, _options.IdleTimeoutSeconds);
                    WireFrame? frame = await Wire.ReadAsync(frontend, _options.MaxFrameBytes, idle.Token);
                    if (frame is null) break;
                    using CancellationTokenSource operation = Timeout(token, _options.OperationTimeoutSeconds);
                    bool close = false;
                    BsonDocument response;
                    try
                    {
                        CommandEnvelope envelope = Wire.ParseRequest(frame);
                        string name = CommandValidator.Validate(envelope.Database, envelope.Command,
                            backend?.Capabilities.BackendWireVersion ?? 4);
                        if (!handshaken && !Wire.IsHandshake(name)) throw MongoError.Invalid("A handshake must be the first command.");
                        backend ??= await BackendConnection.ConnectAsync(_options, operation.Token);
                        response = await DispatchAsync(envelope, name, backend, authentication, bridge, operation.Token);
                        if (Wire.IsHandshake(name) && Wire.IsOk(response)) handshaken = true;
                    }
                    catch (MongoError error)
                    {
                        response = error.ToDocument();
                        // Do not reply to moreToCome, compressed, or legacy one-way writes.
                        close = frame.OpCode is not (Wire.OpMsg or Wire.OpQuery) ||
                            (frame.OpCode == Wire.OpMsg && frame.Bytes.Length >= 20 &&
                             (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(frame.Bytes.AsSpan(16)) & 2) != 0);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        response = new MongoError(50, "MaxTimeMSExpired", "Gateway operation timed out; connection will close.").ToDocument();
                        close = true;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException)
                    {
                        _logger.LogWarning("Session {SessionId} backend transport failed ({ErrorType})", sessionId, ex.GetType().Name);
                        response = new MongoError(6, "HostUnreachable", "Backend transport failed; connection will close.").ToDocument();
                        close = true;
                    }
                    if (close && (frame.OpCode is not (Wire.OpMsg or Wire.OpQuery) ||
                        (frame.OpCode == Wire.OpMsg && frame.Bytes.Length >= 20 &&
                         (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(frame.Bytes.AsSpan(16)) & 2) != 0)))
                    {
                        _logger.LogWarning("Session {SessionId} closed for unsupported one-way/compressed protocol", sessionId);
                        break;
                    }
                    byte[] reply = Wire.Reply(response, Interlocked.Increment(ref _responseId), frame.RequestId, frame.OpCode == Wire.OpQuery);
                    using CancellationTokenSource send = Timeout(token, _options.OperationTimeoutSeconds);
                    await frontend.WriteAsync(reply, send.Token);
                    if (close) break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or MongoError)
            {
                // Never log exception messages: they may contain backend query data or TLS identifiers.
                _logger.LogInformation("Session {SessionId} closed ({ErrorType})", sessionId, ex.GetType().Name);
            }
            finally
            {
                if (backend is not null)
                {
                    await _cursors.CleanupAsync(backend);
                    await backend.DisposeAsync();
                }
                if (!ReferenceEquals(frontend, network)) await frontend.DisposeAsync();
            }
        }
    }

    private async Task<BsonDocument> DispatchAsync(CommandEnvelope envelope, string name, BackendConnection backend,
        AuthenticationState authentication, MongoCrBridge bridge, CancellationToken token)
    {
        BsonDocument command = envelope.Command;
        string database = envelope.Database;
        if (_options.MongoCrCredentials.Count != 0 && backend.Capabilities.BackendWireVersion > 3)
            throw MongoError.Unsupported("configured MONGODB-CR bridging on backends newer than MongoDB 3.0");
        if (name == "buildInfo")
            return backend.Capabilities.FrontendBuildInfo(await backend.ExecuteAsync(database, command, token));
        if (name == "listDatabases" && command.Contains("filter") && backend.Capabilities.BackendWireVersion < 5)
            throw MongoError.Unsupported("listDatabases filter before MongoDB 3.4");
        if (Wire.IsHandshake(name))
        {
            BsonDocument native = await backend.ExecuteAsync("admin", new BsonDocument("isMaster", 1), token);
            if (!Wire.IsOk(native)) return native;
            Capabilities capabilities = Capabilities.Discover(native, _options.MaxFrameBytes);
            BsonDocument hello = capabilities.FrontendHello(name == "hello", command.Contains("saslSupportedMechs"));
            if (capabilities.BackendWireVersion == 2 && _options.MongoCrCredentials.Count == 0 &&
                command.Contains("saslSupportedMechs"))
                hello["saslSupportedMechs"] = new BsonArray();
            if (command.TryGetValue("speculativeAuthenticate", out BsonValue? speculative))
            {
                BsonDocument auth = (BsonDocument)speculative.AsBsonDocument.DeepClone();
                string authDb = auth["db"].AsString;
                auth.Remove("db");
                if (auth["mechanism"] == "SCRAM-SHA-1")
                {
                    BsonDocument reply = await DispatchAsync(new(authDb, auth), "saslStart", backend, authentication, bridge, token);
                    // Failed speculative authentication is omitted so the driver performs explicit authentication.
                    if (Wire.IsOk(reply)) hello["speculativeAuthenticate"] = reply;
                }
            }
            return hello;
        }
        if (name is "saslStart" or "saslContinue")
        {
            authentication.Before(database, command);
            if (backend.Capabilities.BackendWireVersion == 2 && _options.MongoCrCredentials.Count == 0)
                throw MongoError.Unsupported("SCRAM forwarding to MongoDB 2.6; configure MongoCrCredentials for authenticated access");
            BsonDocument reply = _options.MongoCrCredentials.Count != 0
                ? await bridge.ExecuteAsync(command, authentication.PendingPrincipal!, _options, backend, token)
                : await backend.ExecuteAsync(database, command, token);
            authentication.After(reply);
            return reply;
        }
        if (_options.MongoCrCredentials.Count != 0 && authentication.Principal is null && name != "ping")
            throw new MongoError(13, "Unauthorized", "Authenticate to the gateway before accessing the backend.");
        if (name == "getMore")
        {
            long id = command[name].ToInt64();
            CursorRoute route = _cursors.Resolve(id, authentication.Principal, database, command["collection"].AsString);
            return await route.Backend.ExecuteAsync(database, command, token, reply => _cursors.Track(reply, route, id));
        }
        if (name == "killCursors")
        {
            // Validate ownership of every cursor before sending any command.
            var routes = command["cursors"].AsBsonArray.Select(id => (Id: id.ToInt64(),
                Route: _cursors.Resolve(id.ToInt64(), authentication.Principal, database, command[name].AsString))).ToArray();
            BsonDocument result = new() { { "ok", 1.0 } };
            foreach (string field in new[] { "cursorsKilled", "cursorsNotFound", "cursorsAlive", "cursorsUnknown" })
                result[field] = new BsonArray();
            foreach (var group in routes.GroupBy(r => r.Route.Backend))
            {
                BsonDocument kill = new()
                {
                    { "killCursors", command[name] },
                    { "cursors", new BsonArray(group.Select(r => (BsonValue)new BsonInt64(r.Id))) }
                };
                BsonDocument reply = await group.Key.ExecuteAsync(database, kill, token, _cursors.ForgetKilled);
                if (!Wire.IsOk(reply)) return reply;
                foreach (string field in new[] { "cursorsKilled", "cursorsNotFound", "cursorsAlive", "cursorsUnknown" })
                    if (reply.Contains(field)) result[field].AsBsonArray.AddRange(reply[field].AsBsonArray);
            }
            return result;
        }
        if (name is "find" or "aggregate" or "listCollections" or "listIndexes")
        {
            string collection = name switch
            {
                "listCollections" => "$cmd.listCollections",
                "listIndexes" => "$cmd.listIndexes." + command[name].AsString,
                _ => command[name].AsString
            };
            CursorRoute route = new(backend, authentication.Principal, database, collection);
            BsonDocument translated = command;
            if (name == "listCollections")
            {
                // Validated false values request the legacy command's native behavior.
                translated = (BsonDocument)command.DeepClone();
                translated.Remove("nameOnly");
                translated.Remove("authorizedCollections");
            }
            return await backend.ExecuteAsync(database, translated, token, reply => _cursors.Track(reply, route),
                () => _cursors.EnsureCapacity(backend));
        }
        return await backend.ExecuteAsync(database, command, token);
    }

    private static CancellationTokenSource Timeout(CancellationToken token, int seconds)
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(TimeSpan.FromSeconds(seconds));
        return source;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null) await _loop;
        await Task.WhenAll(_sessions.Values);
        _certificate?.Dispose();
        _stop.Dispose();
    }
}
