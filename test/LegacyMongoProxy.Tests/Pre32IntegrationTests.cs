using System.Net.Sockets;
using LegacyMongoProxy;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace LegacyMongoProxy.Tests;

public sealed class Pre32IntegrationTests
{
    private static string Password => Environment.GetEnvironmentVariable("LEGACY_MONGO_PASSWORD")
        ?? throw new InvalidOperationException("Run the isolated legacy-server harness.");
    private static bool Is26 => Environment.GetEnvironmentVariable("LEGACY_MONGO_VERSION") == "2.6";

    private static ProxyOptions Options()
    {
        ProxyOptions options = new()
        {
            ListenPort = 0,
            BackendHost = Environment.GetEnvironmentVariable("LEGACY_MONGO_HOST") ?? "127.0.0.1",
            BackendPort = int.Parse(Environment.GetEnvironmentVariable("LEGACY_MONGO_PORT")!),
            OperationTimeoutSeconds = 15
        };
        if (Is26)
            options.MongoCrCredentials = new[] { "reader", "other", "discovery" }.Select(user => new MongoCrCredential
            {
                Username = user, Database = "fixture", Password = Password
            }).ToList();
        return options;
    }

    private static MongoClient Client(int port, string user = "reader", string? password = null, bool negotiate = false)
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(
            $"mongodb://127.0.0.1:{port}/fixture?directConnection=true&retryWrites=false&serverSelectionTimeoutMS=5000");
        settings.ApplicationName = "pre32-" + Guid.NewGuid().ToString("N");
        settings.Credential = negotiate ? MongoCredential.CreateCredential("fixture", user, password ?? Password)
            : new MongoCredential("SCRAM-SHA-1", new MongoInternalIdentity("fixture", user), new PasswordEvidence(password ?? Password));
        return new(settings);
    }

    [LegacyTheory]
    [Trait("Category", "Pre32Integration")]
    [InlineData(0, 0, 12)]
    [InlineData(1, 0, 12)]
    [InlineData(2, 5, 5)]
    [InlineData(10, 1, 1)]
    public async Task ModernDriverReadsPreserveLimitsBatchesAndBson(int batchSize, int limit, int expected)
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        var collection = client.GetDatabase("fixture").GetCollection<BsonDocument>("items");
        using var cursor = await collection.FindAsync(new BsonDocument(), new FindOptions<BsonDocument>
        {
            BatchSize = batchSize, Limit = limit == 0 ? null : limit, Sort = new BsonDocument("n", -1)
        });
        List<BsonDocument> documents = await cursor.ToListAsync();
        Assert.Equal(expected, documents.Count);
        Assert.Equal(Enumerable.Range(12 - expected, expected).Reverse(), documents.Select(d => d["n"].AsInt32));
        Assert.Equal(9007199254740993, documents[0]["long"].AsInt64);
        Assert.Equal(new BsonDateTime(-123456789), documents[0]["date"]);
        Assert.Equal(new BsonTimestamp(123, 7), documents[0]["timestamp"]);
        Assert.Equal(new byte[] { 0, 255, 13 }, documents[0]["binary"].AsBsonBinaryData.Bytes);
        Assert.Equal(0, proxy.ActiveCursors);
        using var rawCursor = await client.GetDatabase("fixture").GetCollection<RawBsonDocument>("raw")
            .FindAsync(new BsonDocument(), new FindOptions<RawBsonDocument> { BatchSize = 1 });
        Assert.True(await rawCursor.MoveNextAsync());
        using RawBsonDocument raw = Assert.Single(rawCursor.Current);
        Assert.Equal(2, raw.GetElement(2).Value.AsInt64);
        Assert.Equal("duplicate", raw.GetElement(1).Name);
        Assert.Equal("duplicate", raw.GetElement(2).Name);
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task BuildInfoReportsTheNativeSourceVersion()
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        BsonDocument reply = await client.GetDatabase("fixture").RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1));
        await using BackendConnection actual = await BackendConnection.ConnectAsync(Options(), default);
        BsonDocument native = await actual.ExecuteAsync("fixture", new BsonDocument("buildInfo", 1), default);
        Assert.True(Wire.IsOk(native));
        foreach (BsonElement field in native) Assert.Equal(field.Value, reply[field.Name]);
        Assert.StartsWith(Is26 ? "2.6." : "3.0.", reply["version"].AsString);
        Assert.False(reply["proxyCompatibility"]["reportedVersionIsSynthetic"].AsBoolean);
        Assert.Equal(actual.Capabilities.BackendWireVersion, reply["proxyCompatibility"]["backendWireVersion"]);
        Assert.Equal(Capabilities.FrontendWireVersion, reply["proxyCompatibility"]["frontendWireVersion"]);
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task EmptyFirstBatchProjectionSingleBatchAndNativeErrors()
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        BsonDocument first = await db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(
            "{find:'items',filter:{n:{$gte:2}},sort:{n:-1},skip:1,limit:3,batchSize:0,projection:{_id:0,n:1}}"));
        Assert.Empty(first["cursor"]["firstBatch"].AsBsonArray);
        long id = first["cursor"]["id"].AsInt64;
        List<int> values = [];
        while (id != 0)
        {
            BsonDocument next = await db.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "getMore", id }, { "collection", "items" }, { "batchSize", 2 }
            });
            Assert.All(next["cursor"]["nextBatch"].AsBsonArray, d => Assert.False(d.AsBsonDocument.Contains("_id")));
            values.AddRange(next["cursor"]["nextBatch"].AsBsonArray.Select(d => d["n"].AsInt32));
            id = next["cursor"]["id"].AsInt64;
        }
        Assert.Equal(new[] { 10, 9, 8 }, values);
        BsonDocument single = await db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(
            "{find:'items',batchSize:1,singleBatch:true}"));
        Assert.Single(single["cursor"]["firstBatch"].AsBsonArray);
        Assert.Equal(0, single["cursor"]["id"].ToInt64());
        MongoCommandException error = await Assert.ThrowsAsync<MongoCommandException>(() =>
            db.RunCommandAsync<BsonDocument>(BsonDocument.Parse("{find:'items',projection:{n:1,text:0}}")));
        Assert.False(Wire.IsOk(error.Result));
        Assert.True(error.Result.Contains("errmsg"));
        Assert.DoesNotContain("gateway", error.Result["errmsg"].AsString);
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task CountsStatisticsAndNumericTypePredicates()
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        var collection = db.GetCollection<BsonDocument>("items");
        Assert.Equal(12, await collection.CountDocumentsAsync(new BsonDocument()));
        Assert.Equal(0, await collection.CountDocumentsAsync(new BsonDocument("n", 99)));
        Assert.Equal(3, await collection.CountDocumentsAsync(new BsonDocument("n", new BsonDocument("$gte", 5)),
            new CountOptions { Skip = 1, Limit = 3 }));
        Assert.Equal(12, await collection.CountDocumentsAsync(new BsonDocument("n", new BsonDocument("$type", 16))));
        Assert.Equal(12, await collection.EstimatedDocumentCountAsync());
        BsonDocument stats = await db.RunCommandAsync<BsonDocument>(new BsonDocument("collStats", "items"));
        Assert.Equal(12, stats["count"].ToInt64());
        Assert.Equal(3, stats["nindexes"].ToInt32());
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task MetadataUsesLegacyNamespacesAndNativePermissions()
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        using (var cursor = await db.ListCollectionsAsync(new ListCollectionsOptions
        {
            Filter = new BsonDocument("name", "items"), BatchSize = 1
        }))
        {
            BsonDocument metadata = Assert.Single(await cursor.ToListAsync());
            Assert.Equal("items", metadata["name"]);
            Assert.True(metadata["options"].IsBsonDocument);
        }
        using (var cursor = await db.GetCollection<BsonDocument>("items").Indexes.ListAsync(new ListIndexesOptions { BatchSize = 1 }))
        {
            List<BsonDocument> indexes = await cursor.ToListAsync();
            Assert.Equal(new[] { "_id_", "n_1", "text_1" }, indexes.Select(d => d["name"].AsString).Order());
        }
        using MongoClient discovery = Client(proxy.Port, user: "discovery");
        using (var cursor = await discovery.ListDatabasesAsync())
            Assert.Contains(await cursor.ToListAsync(), d => d["name"] == "fixture");
        MongoCommandException denied = await Assert.ThrowsAsync<MongoCommandException>(() =>
            client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("count", "system.users")));
        Assert.Equal(13, denied.Code);
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task CursorsCheckIdentityAndReportUnacknowledgedKillHonestly()
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient origin = Client(proxy.Port);
        using MongoClient same = Client(proxy.Port);
        using MongoClient other = Client(proxy.Port, user: "other");
        BsonDocument first = await origin.GetDatabase("fixture").RunCommandAsync<BsonDocument>(
            BsonDocument.Parse("{find:'items',batchSize:1}"));
        long id = first["cursor"]["id"].AsInt64;
        BsonDocument more = new() { { "getMore", id }, { "collection", "items" }, { "batchSize", 1 } };
        Assert.Equal(43, (await Assert.ThrowsAsync<MongoCommandException>(() =>
            other.GetDatabase("fixture").RunCommandAsync<BsonDocument>(more))).Code);
        Assert.Single((await same.GetDatabase("fixture").RunCommandAsync<BsonDocument>(more))["cursor"]["nextBatch"].AsBsonArray);
        BsonDocument kill = await same.GetDatabase("fixture").RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "killCursors", "items" }, { "cursors", new BsonArray { id } }
        });
        Assert.Empty(kill["cursorsKilled"].AsBsonArray);
        Assert.Contains((BsonValue)new BsonInt64(id), kill["cursorsUnknown"].AsBsonArray);
        Assert.Equal(0, proxy.ActiveCursors);
        Assert.Equal(43, (await Assert.ThrowsAsync<MongoCommandException>(() =>
            same.GetDatabase("fixture").RunCommandAsync<BsonDocument>(more))).Code);
        await origin.GetDatabase("fixture").RunCommandAsync<BsonDocument>(BsonDocument.Parse("{find:'items',batchSize:1}"));
        origin.Cluster.Dispose();
        for (int i = 0; i < 100 && proxy.ActiveCursors != 0; i++) await Task.Delay(50);
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyTheory]
    [InlineData("reader")]
    [InlineData("not-configured")]
    [Trait("Category", "Pre32Integration")]
    public async Task AuthenticationRejectsWrongPasswordAndSupportsMechanismNegotiation(string rejectedUser)
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient negotiated = Client(proxy.Port, negotiate: true);
        Assert.Equal(12, await negotiated.GetDatabase("fixture").GetCollection<BsonDocument>("items").CountDocumentsAsync(new BsonDocument()));
        using MongoClient wrong = Client(proxy.Port, user: rejectedUser, password: "deliberately-wrong-test-password");
        await Assert.ThrowsAsync<MongoAuthenticationException>(() =>
            wrong.GetDatabase("fixture").GetCollection<BsonDocument>("items").Find(new BsonDocument()).ToListAsync());
        using TcpClient raw = new();
        await raw.ConnectAsync("127.0.0.1", proxy.Port);
        using NetworkStream stream = raw.GetStream();
        await stream.WriteAsync(Wire.Query("admin", new BsonDocument("isMaster", 1), 1));
        Assert.True(Wire.IsOk(Wire.ParseReply((await Wire.ReadAsync(stream, 1024 * 1024, default))!)));
        await stream.WriteAsync(Wire.Message(BsonDocument.Parse("{find:'items',$db:'fixture'}"), 2));
        Assert.Equal(13, Wire.ParseReply((await Wire.ReadAsync(stream, 1024 * 1024, default))!)["code"].ToInt32());
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task BadConfiguredBackendCredentialsNeverAuthorizeAFrontend()
    {
        ProxyOptions options = Options();
        options.MongoCrCredentials =
        [
            new() { Database = "fixture", Username = "reader", Password = "test-only-stale-backend-password" }
        ];
        await using ProxyServer proxy = new(options, NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port, password: options.MongoCrCredentials[0].Password);
        await Assert.ThrowsAsync<MongoAuthenticationException>(() =>
            client.GetDatabase("fixture").GetCollection<BsonDocument>("items").Find(new BsonDocument()).ToListAsync());
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Pre32Integration")]
    public async Task UnsupportedFeaturesAreNotSilentlyForwarded()
    {
        await using ProxyServer proxy = new(Options(), NullLogger.Instance);
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        foreach (string json in new[]
        {
            "{aggregate:'items',pipeline:[{$sample:{size:2}}],cursor:{}}",
            "{find:'items',filter:{n:{$type:'int'}}}",
            "{find:'items',filter:{n:{$type:19}}}",
            "{find:'items',skip:NumberLong(2147483648)}",
            "{find:'items',readConcern:{level:'majority'}}",
            "{find:'items',lsid:{id:1}}", "{insert:'items',documents:[]}",
            "{aggregate:'items',pipeline:[{$out:'other'}],cursor:{}}",
            "{aggregate:'items',pipeline:[{$changeStream:{}}],cursor:{}}"
        })
            Assert.Contains((await Assert.ThrowsAsync<MongoCommandException>(() =>
                db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json)))).Code, new[] { 9, 115 });
        if (Is26)
            Assert.Equal(115, (await Assert.ThrowsAsync<MongoCommandException>(() =>
                db.RunCommandAsync<BsonDocument>(BsonDocument.Parse("{listCollections:1,filter:{name:{$in:['items']}}}")))).Code);
    }
}
