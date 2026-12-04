using System.Net.Security;
using System.Net.Sockets;
using MongoDB.Bson;

namespace LegacyMongoProxy;

public sealed class BackendConnection : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly ProxyOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _requestId;
    private bool _disposed;
    private bool _broken;
    private volatile bool _closing;
    private readonly LegacyReadTransport _legacyReads = new();
    public Capabilities Capabilities { get; private set; } = null!;

    private BackendConnection(Stream stream, ProxyOptions options) => (_stream, _options) = (stream, options);

    public static async Task<BackendConnection> ConnectAsync(ProxyOptions options, CancellationToken token)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.ConnectTimeoutSeconds));
        TcpClient client = new() { NoDelay = true };
        Stream? stream = null;
        try
        {
            await client.ConnectAsync(options.BackendHost, options.BackendPort, timeout.Token);
            stream = client.GetStream();
            if (options.BackendTls)
            {
                SslStream tls = new(stream, leaveInnerStreamOpen: false);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = options.BackendTlsServerName ?? options.BackendHost
                }, timeout.Token);
            }
            BackendConnection connection = new(stream, options);
            BsonDocument discovery = await connection.ExchangeCoreAsync("admin", new BsonDocument("isMaster", 1), true, timeout.Token);
            connection.Capabilities = Capabilities.Discover(discovery, options.MaxFrameBytes);
            return connection;
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync();
            client.Dispose();
            throw;
        }
    }

    public async Task<BsonDocument> ExecuteAsync(string database, BsonDocument command, CancellationToken token,
        Action<BsonDocument>? inspect = null, Action? preflight = null, bool cleanup = false)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.OperationTimeoutSeconds));
        await _gate.WaitAsync(timeout.Token);
        try
        {
            if (_disposed || _broken) throw new MongoError(6, "HostUnreachable", "The cursor/backend connection is no longer available.");
            if (_closing && !cleanup) throw new MongoError(43, "CursorNotFound", "The cursor's originating connection has closed.");
            preflight?.Invoke();
            BsonDocument reply;
            try
            {
                string name = command.GetElement(0).Name;
                reply = Capabilities.BackendWireVersion < 4 &&
                    name is "find" or "aggregate" or "getMore" or "killCursors" or "listCollections" or "listIndexes"
                    ? await _legacyReads.ExecuteAsync(database, command, Capabilities.BackendWireVersion,
                        ExchangeFrameAsync, () => Interlocked.Increment(ref _requestId),
                        (db, cmd, ct) => ExchangeCoreAsync(db, cmd, true, ct), timeout.Token)
                    : await ExchangeCoreAsync(database, command, Capabilities.BackendWireVersion < 6, timeout.Token);
            }
            catch
            {
                // Never reuse a connection after an interrupted exchange: its next reply could belong to the old request.
                _broken = true;
                await _stream.DisposeAsync();
                throw;
            }
            inspect?.Invoke(reply);
            return reply;
        }
        finally { _gate.Release(); }
    }

    public async Task BeginCloseAsync()
    {
        _closing = true;
        await _gate.WaitAsync();
        _gate.Release();
    }

    private async Task<BsonDocument> ExchangeCoreAsync(string database, BsonDocument command, bool legacy, CancellationToken token)
    {
        int id = Interlocked.Increment(ref _requestId);
        BsonDocument translated = (BsonDocument)command.DeepClone();
        if (legacy) translated.Remove("$db");
        else translated["$db"] = database;
        byte[] request = legacy ? Wire.Query(database, translated, id) : Wire.Message(translated, id);
        WireFrame reply = (await ExchangeFrameAsync(request, true, token))!;
        if (reply.OpCode != (legacy ? Wire.OpReply : Wire.OpMsg))
            throw MongoError.Invalid("Backend response correlation/opcode mismatch.");
        return Wire.ParseReply(reply);
    }

    private async Task<WireFrame?> ExchangeFrameAsync(byte[] request, bool expectsReply, CancellationToken token)
    {
        int maxBytes = Capabilities?.MaxMessageBytes ?? _options.MaxFrameBytes;
        if (request.Length > maxBytes) throw MongoError.Invalid("Command exceeds backend message limit.");
        await _stream.WriteAsync(request, token);
        if (!expectsReply) return null;
        WireFrame reply = await Wire.ReadAsync(_stream, maxBytes, token) ?? throw new EndOfStreamException("Backend disconnected.");
        if (reply.ResponseTo != System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(4)))
            throw MongoError.Invalid("Backend response correlation/opcode mismatch.");
        return reply;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await _stream.DisposeAsync();
        }
        finally { _gate.Release(); }
    }
}
