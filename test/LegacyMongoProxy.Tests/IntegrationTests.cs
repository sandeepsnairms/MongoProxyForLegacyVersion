using System.Net.Sockets;
using LegacyMongoProxy;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace LegacyMongoProxy.Tests;

public sealed class LegacyFactAttribute : FactAttribute
{
    public LegacyFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("LEGACY_MONGO_PORT") is null)
            Skip = "Run tools\\Test-Legacy.ps1 with Podman/Docker or configure LEGACY_MONGO_PORT.";
    }
}

public sealed class LegacyTheoryAttribute : TheoryAttribute
{
    public LegacyTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("LEGACY_MONGO_PORT") is null)
            Skip = "Run tools\\Test-Legacy.ps1 against isolated real legacy servers.";
    }
}

public sealed class IntegrationTests
{
    private static ProxyOptions Options() => new()
    {
        ListenPort = 0,
        BackendHost = Environment.GetEnvironmentVariable("LEGACY_MONGO_HOST") ?? "127.0.0.1",
        BackendPort = int.Parse(Environment.GetEnvironmentVariable("LEGACY_MONGO_PORT")!),
        OperationTimeoutSeconds = 15
    };

    private static string Password => Environment.GetEnvironmentVariable("LEGACY_MONGO_PASSWORD")
        ?? throw new InvalidOperationException("Integration tests require a generated test password.");

    private static MongoClient Client(int port, string? password = null, string user = "reader", string? mechanism = "SCRAM-SHA-1")
    {
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(
            $"mongodb://127.0.0.1:{port}/fixture?directConnection=true&retryWrites=false&serverSelectionTimeoutMS=5000");
        settings.ApplicationName = $"legacy-proxy-test-{Guid.NewGuid():N}";
        settings.Credential = mechanism is null
            ? MongoCredential.CreateCredential("fixture", user, password ?? Password)
            : new MongoCredential("SCRAM-SHA-1", new MongoInternalIdentity("fixture", user), new PasswordEvidence(password ?? Password));
        settings.MaxConnectionPoolSize = 4;
        return new(settings);
    }

    [LegacyFact]
    [Trait("Category", "Seed")]
    public async Task SeedIsolatedLegacyServer()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("LEGACY_MONGO_SEED"));
        await using BackendConnection backend = await BackendConnection.ConnectAsync(Options(), default);
        BsonArray documents = new();
        for (int i = 0; i < 12; i++)
            documents.Add(new BsonDocument
            {
                { "_id", i }, { "n", i }, { "text", $"item-{i}" },
                { "long", new BsonInt64(9007199254740993) }, { "double", new BsonDouble(1.25) },
                { "date", new BsonDateTime(-123456789) }, { "oid", ObjectId.Parse("507f1f77bcf86cd799439011") },
                { "binary", new BsonBinaryData([0, 255, 13]) }, { "timestamp", new BsonTimestamp(123, 7) },
                { "regex", new BsonRegularExpression("^abc", "i") }, { "null", BsonNull.Value },
                { "nested", new BsonDocument("literal", "not executable") },
                { "array", new BsonArray { new BsonInt32(2), new BsonInt64(2) } }
            });
        if (backend.Capabilities.BackendWireVersion >= 5)
            foreach (BsonValue document in documents) document.AsBsonDocument["decimal"] = Decimal128.Parse("123.000000000000000001");
        BsonDocument inserted = await backend.ExecuteAsync("fixture", new BsonDocument
        {
            { "insert", "items" }, { "documents", documents }
        }, default);
        Assert.True(Wire.IsOk(inserted));
        Assert.False(inserted.Contains("writeErrors"), inserted.ToString());
        Assert.Equal(12, inserted["n"].AsInt32);
        Assert.True(Wire.IsOk(await backend.ExecuteAsync("fixture", new BsonDocument
        {
            { "createIndexes", "items" },
            { "indexes", new BsonArray
                {
                    new BsonDocument { { "key", new BsonDocument("n", 1) }, { "name", "n_1" } },
                    new BsonDocument { { "key", new BsonDocument("text", 1) }, { "name", "text_1" } }
                } }
        }, default)));
        BsonDocument rawInsert = await backend.ExecuteAsync("fixture", new BsonDocument
        {
            { "insert", "raw" }, { "documents", new BsonArray { LegacyRawDocument() } }
        }, default);
        Assert.True(Wire.IsOk(rawInsert));
        Assert.False(rawInsert.Contains("writeErrors"), rawInsert.ToString());
        foreach (string username in new[] { "reader", "other" })
            Assert.True(Wire.IsOk(await backend.ExecuteAsync("fixture", new BsonDocument
            {
                { "createUser", username }, { "pwd", Password },
                { "roles", new BsonArray { new BsonDocument { { "role", "read" }, { "db", "fixture" } } } }
            }, default)));
        Assert.True(Wire.IsOk(await backend.ExecuteAsync("admin", new BsonDocument
        {
            { "createRole", "databaseDiscovery" },
            { "privileges", new BsonArray { new BsonDocument
                {
                    { "resource", new BsonDocument("cluster", true) },
                    { "actions", new BsonArray { "listDatabases", "hostInfo" } }
                } } },
            { "roles", new BsonArray() }
        }, default)));
        Assert.True(Wire.IsOk(await backend.ExecuteAsync("fixture", new BsonDocument
        {
            { "createUser", "discovery" }, { "pwd", Password },
            { "roles", new BsonArray
                {
                    new BsonDocument { { "role", "read" }, { "db", "fixture" } },
                    new BsonDocument { { "role", "databaseDiscovery" }, { "db", "admin" } }
                } }
        }, default)));
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task ExactDriverFindSampleBatchesAndBsonTypes()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        IMongoCollection<BsonDocument> collection = db.GetCollection<BsonDocument>("items");
        List<BsonDocument> found = await collection.Find(new BsonDocument("n", new BsonDocument("$gte", 2)))
            .Sort(new BsonDocument("n", -1)).Skip(1).Limit(5)
            .Project(new BsonDocument { { "_id", 0 }, { "n", 1 } })
            .ToListAsync();
        Assert.Equal(new[] { 10, 9, 8, 7, 6 }, found.Select(d => d["n"].AsInt32));
        Assert.All(found, d => Assert.False(d.Contains("_id")));
        List<BsonDocument> all = new();
        using (IAsyncCursor<BsonDocument> cursor = await collection.FindAsync(FilterDefinition<BsonDocument>.Empty,
            new FindOptions<BsonDocument> { BatchSize = 2 }))
        {
            while (await cursor.MoveNextAsync()) all.AddRange(cursor.Current);
        }
        Assert.Equal(12, all.Count);
        BsonDocument first = all.Single(d => d["_id"] == 0);
        Assert.Equal(BsonType.Int64, first["long"].BsonType);
        Assert.Equal(9007199254740993, first["long"].AsInt64);
        Assert.Equal(BsonType.Int32, first["n"].BsonType);
        Assert.Equal(new BsonDateTime(-123456789), first["date"]);
        Assert.Equal(new BsonTimestamp(123, 7), first["timestamp"]);
        Assert.Equal(new byte[] { 0, 255, 13 }, first["binary"].AsBsonBinaryData.Bytes);
        Assert.Equal(ObjectId.Parse("507f1f77bcf86cd799439011"), first["oid"].AsObjectId);
        Assert.Equal(BsonType.Int64, first["array"][1].BsonType);
        Assert.Equal(new BsonRegularExpression("^abc", "i"), first["regex"]);
        Assert.True(first["null"].IsBsonNull);
        Assert.Equal(1.25, first["double"].AsDouble);
        Assert.Equal("not executable", first["nested"]["literal"]);
        if (first.Contains("decimal")) Assert.Equal(Decimal128.Parse("123.000000000000000001"), first["decimal"].AsDecimal128);
        using IAsyncCursor<BsonDocument> sample = await collection.AggregateAsync<BsonDocument>(
            new[] { new BsonDocument("$sample", new BsonDocument("size", 5)) },
            new AggregateOptions { BatchSize = 1 });
        Assert.Equal(5, (await sample.ToListAsync()).Count);
        Assert.Equal(0, proxy.ActiveCursors);
        Assert.True(Wire.IsOk(await db.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1))));
        using IAsyncCursor<RawBsonDocument> rawCursor = await db.GetCollection<RawBsonDocument>("raw")
            .FindAsync(FilterDefinition<RawBsonDocument>.Empty);
        Assert.True(await rawCursor.MoveNextAsync());
        using RawBsonDocument raw = Assert.Single(rawCursor.Current);
        Assert.Equal(Wire.Encode(LegacyRawDocument()), raw.ToBson());
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task CursorAffinityWorksAcrossPoolsAndEnforcesIdentity()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using MongoClient origin = Client(proxy.Port);
        using MongoClient sameUser = Client(proxy.Port);
        using MongoClient otherUser = Client(proxy.Port, user: "other");
        Assert.NotSame(origin.Cluster, sameUser.Cluster);
        BsonDocument reply = await origin.GetDatabase("fixture").RunCommandAsync<BsonDocument>(
            new BsonDocument { { "find", "items" }, { "batchSize", 1 } });
        long id = reply["cursor"]["id"].AsInt64;
        Assert.NotEqual(0, id);
        BsonDocument getMore = new() { { "getMore", id }, { "collection", "items" }, { "batchSize", 1 } };
        MongoCommandException denied = await Assert.ThrowsAsync<MongoCommandException>(() =>
            otherUser.GetDatabase("fixture").RunCommandAsync<BsonDocument>(getMore));
        Assert.Equal(43, denied.Code);
        BsonDocument batch = await sameUser.GetDatabase("fixture").RunCommandAsync<BsonDocument>(getMore);
        Assert.Single(batch["cursor"]["nextBatch"].AsBsonArray);
        BsonDocument killed = await sameUser.GetDatabase("fixture").RunCommandAsync<BsonDocument>(
            new BsonDocument { { "killCursors", "items" }, { "cursors", new BsonArray { id } } });
        Assert.Contains((BsonValue)new BsonInt64(id), killed["cursorsKilled"].AsBsonArray);
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task EarlyDisposalAndDisconnectCleanUpCursors()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using (MongoClient client = Client(proxy.Port))
        {
            using (IAsyncCursor<BsonDocument> cursor = await client.GetDatabase("fixture").GetCollection<BsonDocument>("items")
                .FindAsync(FilterDefinition<BsonDocument>.Empty, new FindOptions<BsonDocument> { BatchSize = 1 }))
            {
                Assert.True(await cursor.MoveNextAsync());
                Assert.Equal(1, proxy.ActiveCursors);
            }
            await Eventually(() => proxy.ActiveCursors == 0);
            await client.GetDatabase("fixture").RunCommandAsync<BsonDocument>(
                new BsonDocument { { "find", "items" }, { "batchSize", 1 } });
            Assert.Equal(1, proxy.ActiveCursors);
            client.Cluster.Dispose(); // MongoClient.Dispose alone can retain a shared connection pool.
        }
        await Eventually(() => proxy.ActiveCursors == 0);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task WritesUnsupportedSemanticsAndNativeErrors()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        foreach (string json in new[]
        {
            "{insert:'items',documents:[{_id:99}]}",
            "{update:'items',updates:[]}", "{delete:'items',deletes:[]}", "{drop:'items'}",
            "{createIndexes:'items',indexes:[{key:{n:1},name:'forbidden'}]}",
            "{dropIndexes:'items',index:'n_1'}",
            "{findAndModify:'items',remove:true}",
            "{aggregate:'items',pipeline:[{$out:'other'}],cursor:{}}",
            "{aggregate:'items',pipeline:[{$merge:'other'}],cursor:{}}",
            "{aggregate:'items',pipeline:[{$changeStream:{}}],cursor:{}}",
            "{find:'items',filter:{$where:'return true'}}",
            "{find:'items',filter:{a:{$elemMatch:{b:{$expr:{}}}}}}",
            "{find:'items',collation:{locale:'en'}}",
            "{find:'items',readConcern:{level:'snapshot'}}",
            "{find:'items',readConcern:{level:'majority',afterClusterTime:1}}",
            "{find:'items',lsid:{id:1}}", "{find:'items',txnNumber:NumberLong(1)}"
        })
        {
            MongoCommandException error = await Assert.ThrowsAsync<MongoCommandException>(() =>
                db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json)));
            Assert.Equal(115, error.Code);
            Assert.Contains("gateway", error.Message);
        }
        MongoCommandException native = await Assert.ThrowsAsync<MongoCommandException>(() =>
            db.RunCommandAsync<BsonDocument>(BsonDocument.Parse("{find:'items',projection:{n:1,text:0}}")));
        Assert.Equal(2, native.Code);
        Assert.False(Wire.IsOk(native.Result));
        Assert.True(native.Result.Contains("errmsg"));
        Assert.DoesNotContain("gateway", native.Result["errmsg"].AsString);
        Assert.Equal(12, (await db.GetCollection<BsonDocument>("items").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync()).Count);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task InventoryHighLevelCountingPreservesFiltersLimitsAndZeroResults()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase("fixture");
        IMongoCollection<BsonDocument> collection = db.GetCollection<BsonDocument>("items");
        CountOptions options = new() { MaxTime = TimeSpan.FromSeconds(5) };
        Assert.Equal(12, collection.CountDocuments(FilterDefinition<BsonDocument>.Empty, options));
        Assert.Equal(1, await collection.CountDocumentsAsync(new BsonDocument("_id", 3), options));
        Assert.Equal(0, await collection.CountDocumentsAsync(new BsonDocument("n", 99), options));
        Assert.Equal(0, await db.GetCollection<BsonDocument>("missing")
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, options));
        Assert.Equal(3, await collection.CountDocumentsAsync(new BsonDocument("n", new BsonDocument("$gte", 5)),
            new CountOptions { Skip = 1, Limit = 3, MaxTime = TimeSpan.FromSeconds(5) }));
        Assert.Equal(10, await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty,
            new CountOptions { Skip = 2, MaxTime = TimeSpan.FromSeconds(5) }));
        Assert.Equal(2, await collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty,
            new CountOptions { Limit = 2, MaxTime = TimeSpan.FromSeconds(5) }));
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task CountSupportsNativeQueriesLimitsAndBackendErrors()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("count"));
        proxy.Start();
        using MongoClient reader = Client(proxy.Port);
        IMongoDatabase db = reader.GetDatabase("fixture");
        var collection = db.GetCollection<BsonDocument>("items");
        Assert.Equal(12, await collection.EstimatedDocumentCountAsync(
            new EstimatedDocumentCountOptions { MaxTime = TimeSpan.FromSeconds(5) }));
        foreach (var (json, expected) in new[]
        {
            ("{count:'items',query:{n:{$gte:5}},skip:1,limit:3,maxTimeMS:5000}", 3),
            ("{count:'items',query:{_id:3}}", 1),
            ("{count:'items',query:{n:{$gt:99}}}", 0),
            ("{count:'items',query:{},skip:0,limit:0,maxTimeMS:0}", 12),
            ("{count:'missing'}", 0)
        })
        {
            BsonDocument reply = await db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json));
            Assert.Equal(expected, reply["n"].ToInt64());
        }
        MongoCommandException native = await Assert.ThrowsAsync<MongoCommandException>(() =>
            reader.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                new BsonDocument("count", "system.users")));
        Assert.Equal(13, native.Code);
        Assert.DoesNotContain("gateway", native.Result["errmsg"].AsString);
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task TypePredicatesSupportApplicationProbesAndCounts()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("type-predicates"));
        proxy.Start();
        using MongoClient reader = Client(proxy.Port);
        IMongoDatabase db = reader.GetDatabase("fixture");
        IMongoCollection<BsonDocument> collection = db.GetCollection<BsonDocument>("items");
        await using BackendConnection actual = await BackendConnection.ConnectAsync(Options(), default);
        List<(string Field, int Code, string Alias)> types =
        [
            ("double", 1, "double"), ("text", 2, "string"), ("nested", 3, "object"),
            ("binary", 5, "binData"), ("oid", 7, "objectId"), ("date", 9, "date"),
            ("null", 10, "null"), ("regex", 11, "regex"), ("n", 16, "int"),
            ("timestamp", 17, "timestamp"), ("long", 18, "long")
        ];
        if (actual.Capabilities.BackendWireVersion >= 5) types.Add(("decimal", 19, "decimal"));
        else
            foreach (BsonValue type in new BsonValue[] { 19, "decimal" })
                Assert.Equal(115, (await Assert.ThrowsAsync<MongoCommandException>(() =>
                    collection.CountDocumentsAsync(new BsonDocument("decimal", new BsonDocument("$type", type))))).Code);
        CountOptions options = new() { MaxTime = TimeSpan.FromSeconds(5) };
        foreach (var type in types)
        {
            BsonDocument filter = new(type.Field, new BsonDocument("$type", type.Code));
            List<BsonDocument> probe = await collection.Find(filter).Project(new BsonDocument("_id", 1))
                .Sort(new BsonDocument("_id", 1)).Limit(1).ToListAsync();
            Assert.Equal(0, Assert.Single(probe)["_id"].AsInt32);
            Assert.Equal(12, await collection.CountDocumentsAsync(
                new BsonDocument(type.Field, new BsonDocument("$type", type.Alias)), options));
            BsonDocument count = await db.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "count", "items" }, { "query", filter }, { "maxTimeMS", 5000 }
            });
            Assert.Equal(12, count["n"].ToInt64());
        }
        foreach (var (json, expected) in new[]
        {
            ("{n:{$type:'number',$gte:2}}", 10),
            ("{long:{$not:{$type:'int'}}}", 12),
            ("{array:{$elemMatch:{$type:'long'}}}", 12),
            ("{$or:[{n:{$type:'long'}},{n:{$type:'int'}}]}", 12)
        })
            Assert.Equal(expected, await collection.CountDocumentsAsync(BsonDocument.Parse(json), options));
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task CollectionStatisticsPreserveNativeFieldsScalingAndPermissions()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("collection-statistics"));
        proxy.Start();
        using MongoClient reader = Client(proxy.Port);
        IMongoDatabase db = reader.GetDatabase("fixture");
        BsonDocument stats = await db.RunCommandAsync<BsonDocument>(new BsonDocument("collStats", "items"));
        BsonDocument scaled = await db.RunCommandAsync<BsonDocument>(
            new BsonDocument { { "collStats", "items" }, { "scale", 1024 } });
        Assert.Equal("fixture.items", stats["ns"].AsString);
        Assert.Equal(stats["ns"], scaled["ns"]);
        Assert.Equal(12, stats["count"].ToInt64());
        Assert.Equal(stats["count"], scaled["count"]);
        Assert.True(stats["size"].ToInt64() > 0);
        Assert.Equal(stats["size"].ToInt64() / 1024, scaled["size"].ToInt64());
        Assert.Equal(stats["avgObjSize"], scaled["avgObjSize"]);
        Assert.Equal(3, stats["nindexes"].ToInt32());
        Assert.True(stats["storageSize"].IsNumeric);
        Assert.True(stats["totalIndexSize"].IsNumeric);
        Assert.Contains("_id_", stats["indexSizes"].AsBsonDocument.Names);
        MongoCommandException denied = await Assert.ThrowsAsync<MongoCommandException>(() =>
            reader.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("collStats", "system.users")));
        Assert.Equal(13, denied.Code);
        Assert.DoesNotContain("gateway", denied.Result["errmsg"].AsString);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task MetadataDiscoveryPreservesPermissionsFiltersAndNativeDocuments()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("metadata"));
        proxy.Start();
        using MongoClient reader = Client(proxy.Port);
        foreach (bool showPrivileges in new[] { false, true })
        {
            BsonDocument status = await reader.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "connectionStatus", 1 }, { "showPrivileges", showPrivileges }
            });
            Assert.Equal(new BsonDocument { { "user", "reader" }, { "db", "fixture" } },
                Assert.Single(status["authInfo"]["authenticatedUsers"].AsBsonArray));
            Assert.Equal(showPrivileges, status["authInfo"].AsBsonDocument.Contains("authenticatedUserPrivileges"));
        }
        MongoCommandException denied = await Assert.ThrowsAsync<MongoCommandException>(async () =>
        {
            using var cursor = await reader.ListDatabasesAsync();
        });
        Assert.Equal(13, denied.Code);
        Assert.DoesNotContain("gateway", denied.Result["errmsg"].AsString);
        MongoCommandException hostDenied = await Assert.ThrowsAsync<MongoCommandException>(() =>
            reader.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("hostInfo", 1)));
        Assert.Equal(13, hostDenied.Code);
        Assert.DoesNotContain("gateway", hostDenied.Result["errmsg"].AsString);
        using MongoClient discovery = Client(proxy.Port, user: "discovery");
        BsonDocument host = await discovery.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("hostInfo", 1));
        Assert.True(host["system"]["hostname"].IsString);
        Assert.True(host["os"].IsBsonDocument);
        using (var databases = await discovery.ListDatabasesAsync())
        {
            BsonDocument fixture = Assert.Single(await databases.ToListAsync(), d => d["name"] == "fixture");
            Assert.True(fixture.Contains("sizeOnDisk"));
        }
        using (var names = await discovery.ListDatabaseNamesAsync())
            Assert.Contains("fixture", await names.ToListAsync());
        await using BackendConnection actual = await BackendConnection.ConnectAsync(Options(), default);
        ListDatabasesOptions filtered = new() { Filter = new BsonDocument("name", "fixture"), NameOnly = true };
        if (actual.Capabilities.BackendWireVersion < 5)
            Assert.Equal(115, (await Assert.ThrowsAsync<MongoCommandException>(async () =>
            {
                using var cursor = await discovery.ListDatabasesAsync(filtered);
            })).Code);
        else
        {
            using var databases = await discovery.ListDatabasesAsync(filtered);
            Assert.Equal(new BsonDocument("name", "fixture"), Assert.Single(await databases.ToListAsync()));
        }
        using var collections = await reader.GetDatabase("fixture").ListCollectionsAsync(new ListCollectionsOptions
        {
            Filter = new BsonDocument("name", new BsonDocument("$in", new BsonArray { "items", "raw" })),
            BatchSize = 1
        });
        Assert.True(await collections.MoveNextAsync());
        Assert.Single(collections.Current);
        Assert.Equal(1, proxy.ActiveCursors);
        List<BsonDocument> metadata = [.. collections.Current];
        while (await collections.MoveNextAsync()) metadata.AddRange(collections.Current);
        Assert.Equal(new[] { "items", "raw" }, metadata.Select(d => d["name"].AsString).Order());
        Assert.All(metadata, d => Assert.True(d["options"].IsBsonDocument));
        Assert.Equal(0, proxy.ActiveCursors);
        using (var early = await reader.GetDatabase("fixture").ListCollectionsAsync(new ListCollectionsOptions { BatchSize = 1 }))
        {
            Assert.True(await early.MoveNextAsync());
            Assert.Equal(1, proxy.ActiveCursors);
        }
        await Eventually(() => proxy.ActiveCursors == 0);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task CompassCollectionListingDefaultsReturnNativeMetadata()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("compass"));
        proxy.Start();
        using MongoClient reader = Client(proxy.Port);
        BsonDocument reply = await reader.GetDatabase("fixture").RunCommandAsync<BsonDocument>(BsonDocument.Parse(
            "{listCollections:1,filter:{},cursor:{},nameOnly:false,authorizedCollections:false}"));
        Assert.Equal("fixture.$cmd.listCollections", reply["cursor"]["ns"]);
        Assert.Equal(0, reply["cursor"]["id"].ToInt64());
        BsonArray metadata = reply["cursor"]["firstBatch"].AsBsonArray;
        foreach (string collection in new[] { "items", "raw" })
        {
            BsonValue found = Assert.Single(metadata, d => d["name"] == collection);
            Assert.True(found["options"].IsBsonDocument);
        }
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task IndexListingPreservesMetadataBatchesDisposalAndNativeErrors()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("indexes"));
        proxy.Start();
        using MongoClient reader = Client(proxy.Port);
        IMongoDatabase db = reader.GetDatabase("fixture");
        var collection = db.GetCollection<BsonDocument>("items");
        List<BsonDocument> indexes = [];
        using (var cursor = await collection.Indexes.ListAsync(new ListIndexesOptions { BatchSize = 1 }))
        {
            Assert.True(await cursor.MoveNextAsync());
            Assert.Single(cursor.Current);
            Assert.Equal(1, proxy.ActiveCursors);
            indexes.AddRange(cursor.Current);
            while (await cursor.MoveNextAsync()) indexes.AddRange(cursor.Current);
        }
        Assert.Equal(new[] { "_id_", "n_1", "text_1" }, indexes.Select(d => d["name"].AsString).Order());
        Assert.Equal(new BsonDocument("n", 1), Assert.Single(indexes, d => d["name"] == "n_1")["key"]);
        Assert.All(indexes, d => Assert.Equal("fixture.items", d["ns"]));
        Assert.Equal(0, proxy.ActiveCursors);
        using (var early = await collection.Indexes.ListAsync(new ListIndexesOptions { BatchSize = 1 }))
        {
            Assert.True(await early.MoveNextAsync());
            Assert.Equal(1, proxy.ActiveCursors);
        }
        await Eventually(() => proxy.ActiveCursors == 0);
        MongoCommandException missing = await Assert.ThrowsAsync<MongoCommandException>(() =>
            db.RunCommandAsync<BsonDocument>(new BsonDocument("listIndexes", "missing")));
        Assert.Equal(26, missing.Code);
        Assert.DoesNotContain("gateway", missing.Result["errmsg"].AsString);
    }

    [LegacyTheory]
    [InlineData("{listCollections:1,nameOnly:false,authorizedCollections:false,cursor:{batchSize:0}}", "$cmd.listCollections")]
    [InlineData("{listIndexes:'items',cursor:{batchSize:0}}", "$cmd.listIndexes.items")]
    [Trait("Category", "Integration")]
    public async Task MetadataCursorsKeepNamespaceOwnershipAndDisconnectCleanup(string json, string cursorCollection)
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("metadata"));
        proxy.Start();
        using MongoClient origin = Client(proxy.Port);
        using MongoClient sameUser = Client(proxy.Port);
        using MongoClient other = Client(proxy.Port, user: "other");
        IMongoDatabase db = origin.GetDatabase("fixture");
        BsonDocument first = await db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json));
        long id = first["cursor"]["id"].ToInt64();
        Assert.NotEqual(0, id);
        Assert.Equal("fixture." + cursorCollection, first["cursor"]["ns"]);
        Assert.Empty(first["cursor"]["firstBatch"].AsBsonArray);
        BsonDocument getMore = new()
        {
            { "getMore", id }, { "collection", cursorCollection }, { "batchSize", 1 }
        };
        Assert.Equal(43, (await Assert.ThrowsAsync<MongoCommandException>(() =>
            other.GetDatabase("fixture").RunCommandAsync<BsonDocument>(getMore))).Code);
        BsonDocument wrongNamespace = (BsonDocument)getMore.DeepClone();
        wrongNamespace["collection"] = "items";
        Assert.Equal(43, (await Assert.ThrowsAsync<MongoCommandException>(() =>
            sameUser.GetDatabase("fixture").RunCommandAsync<BsonDocument>(wrongNamespace))).Code);
        BsonDocument next = await sameUser.GetDatabase("fixture").RunCommandAsync<BsonDocument>(getMore);
        Assert.Single(next["cursor"]["nextBatch"].AsBsonArray);
        BsonDocument killed = await sameUser.GetDatabase("fixture").RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "killCursors", cursorCollection }, { "cursors", new BsonArray { id } }
        });
        Assert.Contains((BsonValue)new BsonInt64(id), killed["cursorsKilled"].AsBsonArray);
        Assert.Equal(0, proxy.ActiveCursors);
        await db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json));
        Assert.Equal(1, proxy.ActiveCursors);
        origin.Cluster.Dispose();
        await Eventually(() => proxy.ActiveCursors == 0);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task ParallelInventoryRangeReadsHaveNoGapsOverlapOrCursorMixups()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoCollection<BsonDocument> collection = client.GetDatabase("fixture").GetCollection<BsonDocument>("items");
        Task<List<BsonDocument>>[] tasks = Enumerable.Range(0, 4).Select(async partition =>
        {
            using IAsyncCursor<BsonDocument> cursor = await collection.FindAsync(new BsonDocument("n", new BsonDocument
            {
                { "$gte", partition * 3 }, { partition == 3 ? "$lte" : "$lt", partition == 3 ? 11 : (partition + 1) * 3 }
            }), new FindOptions<BsonDocument> { BatchSize = 1, Sort = new BsonDocument("n", 1) });
            return await cursor.ToListAsync();
        }).ToArray();
        List<BsonDocument>[] batches = await Task.WhenAll(tasks);
        Assert.All(batches, batch => Assert.Equal(3, batch.Count));
        Assert.Equal(Enumerable.Range(0, 12), batches.SelectMany(b => b).Select(d => d["n"].AsInt32));
        Assert.Equal(0, proxy.ActiveCursors);
    }

    [LegacyFact]
    [Trait("Category", "Integration")]
    public async Task AuthenticationNegotiationAndFailure()
    {
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("integration"));
        proxy.Start();
        using MongoClient negotiated = Client(proxy.Port, mechanism: null);
        Assert.True(Wire.IsOk(await negotiated.GetDatabase("fixture").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1))));
        using MongoClient invalid = Client(proxy.Port, password: "deliberately-wrong-test-password");
        MongoAuthenticationException rejected = await Assert.ThrowsAsync<MongoAuthenticationException>(() =>
            invalid.GetDatabase("fixture").GetCollection<BsonDocument>("items").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        Assert.Equal(18, Assert.IsType<MongoCommandException>(rejected.InnerException).Code);
        using TcpClient raw = new();
        await raw.ConnectAsync("127.0.0.1", proxy.Port);
        using NetworkStream stream = raw.GetStream();
        await stream.WriteAsync(Wire.Query("admin", new BsonDocument("isMaster", 1), 17));
        WireFrame handshake = (await Wire.ReadAsync(stream, 1024 * 1024, default))!;
        Assert.Equal(17, handshake.ResponseTo);
        BsonDocument hello = Wire.ParseReply(handshake);
        Assert.False(hello.Contains("logicalSessionTimeoutMinutes"));
        Assert.False(hello.Contains("hosts"));
    }

    [LegacyTheory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(InventoryCases.Commands), MemberType = typeof(InventoryCases))]
    public async Task CommandInventoryAcceptance(string inventoryId, string json, int expectedCode)
    {
        Assert.False(string.IsNullOrEmpty(inventoryId));
        using ILoggerFactory logs = LoggerFactory.Create(b => b.AddConsole());
        await using ProxyServer proxy = new(Options(), logs.CreateLogger("inventory"));
        proxy.Start();
        using MongoClient client = Client(proxy.Port);
        IMongoDatabase db = client.GetDatabase(inventoryId == "S04" ? "admin" : "fixture");
        if (expectedCode != 0)
        {
            MongoCommandException error = await Assert.ThrowsAsync<MongoCommandException>(() =>
                db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json)));
            Assert.Equal(expectedCode, error.Code);
            return;
        }
        BsonDocument result = await db.RunCommandAsync<BsonDocument>(BsonDocument.Parse(json));
        Assert.True(Wire.IsOk(result));
        if (inventoryId == "S01")
        {
            await using BackendConnection actual = await BackendConnection.ConnectAsync(Options(), default);
            BsonDocument native = await actual.ExecuteAsync("fixture", new BsonDocument("buildInfo", 1), default);
            Assert.True(Wire.IsOk(native));
            foreach (BsonElement field in native) Assert.Equal(field.Value, result[field.Name]);
            Assert.False(result["proxyCompatibility"]["reportedVersionIsSynthetic"].AsBoolean);
            Assert.Equal(Capabilities.FrontendWireVersion, result["proxyCompatibility"]["frontendWireVersion"]);
            Assert.Equal(actual.Capabilities.BackendWireVersion, result["proxyCompatibility"]["backendWireVersion"]);
        }
        if (result.Contains("cursor"))
        {
            BsonDocument cursor = result["cursor"].AsBsonDocument;
            Assert.StartsWith("fixture.", cursor["ns"].AsString);
            Assert.True(cursor["id"].IsInt64);
            Assert.True(cursor["firstBatch"].IsBsonArray);
        }
        if (inventoryId == "S12") Assert.Equal(11, result["cursor"]["firstBatch"][0]["_id"].AsInt32);
        if (inventoryId == "S13") Assert.Equal(4, result["cursor"]["firstBatch"][0]["_id"].AsInt32);
        if (inventoryId == "S08") Assert.Equal(12, result["count"].ToInt64());
        if (inventoryId == "S09") Assert.Equal(0, result["n"].ToInt64());
        if (inventoryId == "S11") Assert.Empty(result["cursor"]["firstBatch"].AsBsonArray);
        if (inventoryId == "S10") Assert.Equal(12, result["cursor"]["firstBatch"][0]["n"].ToInt64());
        if (inventoryId == "S22-unfiltered") Assert.Equal(2, result["cursor"]["firstBatch"].AsBsonArray.Count);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 100; i++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.True(condition(), "Cursor cleanup did not complete within 5 seconds.");
    }

#pragma warning disable CS0618 // The inventory explicitly requires legacy BSON binary subtype 2.
    private static BsonDocument LegacyRawDocument() => new BsonDocument(allowDuplicateNames: true)
        .Add("_id", new BsonDocument { { "a", 1 }, { "b", new BsonInt64(9007199254740993) } })
        .Add("duplicate", 1).Add("duplicate", new BsonInt64(2))
        .Add("oldBinary", new BsonBinaryData([0, 255, 13], BsonBinarySubType.OldBinary))
        .Add("oldUuid", new BsonBinaryData(Enumerable.Range(0, 16).Select(n => (byte)n).ToArray(), BsonBinarySubType.UuidLegacy))
        .Add("minimum", BsonMinKey.Value).Add("maximum", BsonMaxKey.Value).Add("boolean", true);
#pragma warning restore CS0618
}
