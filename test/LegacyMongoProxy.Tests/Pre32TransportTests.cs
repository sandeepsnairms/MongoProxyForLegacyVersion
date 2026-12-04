using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LegacyMongoProxy;
using MongoDB.Bson;
using Xunit;

namespace LegacyMongoProxy.Tests;

public sealed class Pre32TransportTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task BatchOfOneBuffersWithoutClosingTheBackendCursor(int wire)
    {
        await WithBackend(wire, async (stream, token) =>
        {
            WireFrame query = (await Wire.ReadAsync(stream, 1024, token))!;
            Assert.Equal(Wire.OpQuery, query.OpCode);
            Assert.Contains("fixture.items\0", System.Text.Encoding.UTF8.GetString(query.Bytes));
            int nsEnd = Array.IndexOf(query.Bytes, (byte)0, 20);
            Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(query.Bytes.AsSpan(nsEnd + 5)));
            await stream.WriteAsync(Batch(query.RequestId, 44, new BsonDocument("n", 1), new BsonDocument("n", 2)), token);
            WireFrame more = (await Wire.ReadAsync(stream, 1024, token))!;
            Assert.Equal(Wire.OpGetMore, more.OpCode);
            Assert.Equal(44, BinaryPrimitives.ReadInt64LittleEndian(more.Bytes.AsSpan(more.Bytes.Length - 8)));
            await stream.WriteAsync(Batch(more.RequestId, 0, new BsonDocument("n", 3)), token);
        }, async backend =>
        {
            BsonDocument first = await backend.ExecuteAsync("fixture", BsonDocument.Parse("{find:'items',batchSize:1}"), default);
            long id = first["cursor"]["id"].AsInt64;
            Assert.NotEqual(0, id);
            Assert.Single(first["cursor"]["firstBatch"].AsBsonArray);
            BsonDocument more = new() { { "getMore", id }, { "collection", "items" }, { "batchSize", 1 } };
            BsonDocument second = await backend.ExecuteAsync("fixture", more, default);
            Assert.Equal(2, Assert.Single(second["cursor"]["nextBatch"].AsBsonArray)["n"]);
            BsonDocument third = await backend.ExecuteAsync("fixture", more, default);
            Assert.Equal(3, Assert.Single(third["cursor"]["nextBatch"].AsBsonArray)["n"]);
            Assert.Equal(0, third["cursor"]["id"].ToInt64());
        });
    }

    [Theory]
    [InlineData("{find:'items',limit:1,batchSize:1}", 1)]
    [InlineData("{find:'items',singleBatch:true,batchSize:1}", 1)]
    [InlineData("{find:'items',singleBatch:true,batchSize:0}", 0)]
    public async Task LimitsAndSingleBatchKillWithoutWaitingForAReply(string json, int count)
    {
        await WithBackend(3, async (stream, token) =>
        {
            WireFrame find = (await Wire.ReadAsync(stream, 1024, token))!;
            await stream.WriteAsync(Batch(find.RequestId, 44, new BsonDocument("n", 1), new BsonDocument("n", 2)), token);
            WireFrame kill = (await Wire.ReadAsync(stream, 1024, token))!;
            Assert.Equal(Wire.OpKillCursors, kill.OpCode);
            Assert.Equal(44, BinaryPrimitives.ReadInt64LittleEndian(kill.Bytes.AsSpan(24)));
            WireFrame ping = (await Wire.ReadAsync(stream, 1024, token))!;
            Assert.Equal(Wire.OpQuery, ping.OpCode);
            Assert.Contains("admin.$cmd\0", System.Text.Encoding.UTF8.GetString(ping.Bytes));
            await stream.WriteAsync(Wire.Reply(new BsonDocument("ok", 1.0), 1, ping.RequestId, true), token);
        }, async backend =>
        {
            BsonDocument reply = await backend.ExecuteAsync("fixture", BsonDocument.Parse(json), default);
            Assert.Equal(count, reply["cursor"]["firstBatch"].AsBsonArray.Count);
            Assert.Equal(0, reply["cursor"]["id"].ToInt64());
            Assert.True(Wire.IsOk(await backend.ExecuteAsync("admin", new BsonDocument("ping", 1), default)));
        });
    }

    [Fact]
    public async Task BatchZeroRetainsBufferedDocumentsUntilGetMore()
    {
        await WithBackend(2, async (stream, token) =>
        {
            WireFrame query = (await Wire.ReadAsync(stream, 1024, token))!;
            await stream.WriteAsync(Batch(query.RequestId, 0, new BsonDocument("n", 1)), token);
        }, async backend =>
        {
            BsonDocument first = await backend.ExecuteAsync("fixture", BsonDocument.Parse("{find:'items',batchSize:0}"), default);
            Assert.Empty(first["cursor"]["firstBatch"].AsBsonArray);
            BsonDocument next = await backend.ExecuteAsync("fixture", new BsonDocument
            {
                { "getMore", first["cursor"]["id"] }, { "collection", "items" }
            }, default);
            Assert.Single(next["cursor"]["nextBatch"].AsBsonArray);
            Assert.Equal(0, next["cursor"]["id"].ToInt64());
        });
    }

    [Theory]
    [InlineData(1, 43)]
    [InlineData(2, 13)]
    public void QueryReplyFlagsBecomeExplicitErrors(int flags, int code)
    {
        byte[] bytes = flags == 1 ? Batch(5, 0) : Batch(5, 0, new BsonDocument { { "$err", "native denied" }, { "code", 13 } });
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), flags);
        QueryBatch batch = Wire.ParseQueryReply(new(1, 5, Wire.OpReply, bytes));
        Assert.Equal(code, batch.Error!["code"].ToInt32());
        Assert.False(Wire.IsOk(batch.Error));
        if (flags == 2) Assert.Equal("native denied", batch.Error["errmsg"]);
    }

    [Fact]
    public void MalformedMultiDocumentRepliesAreRejected()
    {
        byte[] bytes = Batch(5, 0, new BsonDocument("n", 1));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), 2);
        Assert.Throws<MongoError>(() => Wire.ParseQueryReply(new(1, 5, Wire.OpReply, bytes)));
        bytes = Batch(5, 0, new BsonDocument("n", 1));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        Assert.Throws<MongoError>(() => Wire.ParseQueryReply(new(1, 5, Wire.OpReply, bytes)));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void OldBackendsHaveExplicitFeatureGates(int wire)
    {
        foreach (string json in new[]
        {
            "{aggregate:'items',pipeline:[{$sample:{size:2}}],cursor:{}}",
            "{find:'items',filter:{n:{$type:'int'}}}",
            "{find:'items',filter:{n:{$type:19}}}",
            "{aggregate:'items',pipeline:[{$changeStream:{}}],cursor:{}}"
        })
            Assert.Equal(115, Assert.Throws<MongoError>(() =>
                CommandValidator.Validate("fixture", BsonDocument.Parse(json), wire)).Code);
        Assert.Equal(9, Assert.Throws<MongoError>(() => CommandValidator.Validate("fixture",
            BsonDocument.Parse("{find:'items',skip:NumberLong(2147483648)}"), wire)).Code);
        CommandValidator.Validate("fixture", BsonDocument.Parse("{find:'items',filter:{n:{$type:16}}}"), wire);
        var capabilities = Capabilities.Discover(new BsonDocument
        {
            { "ok", 1.0 }, { "ismaster", true }, { "maxWireVersion", wire }
        }, 32 * 1024 * 1024);
        Assert.Equal(wire, capabilities.BackendWireVersion);
        Assert.Equal(9, capabilities.FrontendHello(true, true)["maxWireVersion"]);
    }

    [Fact]
    public void CredentialBridgeRejectsAmbiguousOrUnprotectedConfiguration()
    {
        MongoCrCredential credential = new() { Database = "fixture", Username = "reader", Password = "test-only" };
        Assert.Throws<InvalidOperationException>(() => new ProxyOptions
        {
            MongoCrCredentials = [credential, credential]
        }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ProxyOptions
        {
            ListenAddress = "0.0.0.0", MongoCrCredentials = [credential]
        }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ProxyOptions
        {
            MongoCrCredentials = [new() { Database = "fixture", Username = "reader" }]
        }.Validate());
    }

    private static async Task WithBackend(int wire, Func<NetworkStream, CancellationToken, Task> serve,
        Func<BackendConnection, Task> run)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using NetworkStream stream = client.GetStream();
            WireFrame discovery = (await Wire.ReadAsync(stream, 1024, timeout.Token))!;
            await stream.WriteAsync(Wire.Reply(new BsonDocument
            {
                { "ok", 1.0 }, { "ismaster", true }, { "maxWireVersion", wire }
            }, 1, discovery.RequestId, true), timeout.Token);
            await serve(stream, timeout.Token);
        }, timeout.Token);
        await using BackendConnection backend = await BackendConnection.ConnectAsync(new ProxyOptions
        {
            BackendPort = ((IPEndPoint)listener.LocalEndpoint).Port
        }, timeout.Token);
        await run(backend);
        await server;
    }

    private static byte[] Batch(int responseTo, long cursor, params BsonDocument[] documents)
    {
        byte[][] bson = documents.Select(Wire.Encode).ToArray();
        byte[] bytes = new byte[36 + bson.Sum(d => d.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), responseTo);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), Wire.OpReply);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(20), cursor);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), documents.Length);
        int offset = 36;
        foreach (byte[] document in bson) { document.CopyTo(bytes, offset); offset += document.Length; }
        return bytes;
    }
}
