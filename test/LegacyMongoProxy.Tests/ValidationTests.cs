using LegacyMongoProxy;
using MongoDB.Bson;
using Xunit;

namespace LegacyMongoProxy.Tests;

public sealed class ValidationTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void ChangeStreamsAndTheirProtocolOptionsAreRejectedOnEveryBackend(int wire)
    {
        foreach (string json in new[]
        {
            "{aggregate:'items',pipeline:[{$changeStream:{}}],cursor:{}}",
            "{aggregate:'items',pipeline:[{$changeStream:{fullDocument:'updateLookup',resumeAfter:{_data:'opaque'}}}],cursor:{}}",
            "{getMore:NumberLong(1),collection:'items',maxTimeMS:100}",
            "{ping:1,$clusterTime:{clusterTime:Timestamp(1,2),signature:{hash:BinData(0,'AQID'),keyId:NumberLong(0)}}}"
        })
            Assert.Equal(115, Assert.Throws<MongoError>(() =>
                CommandValidator.Validate("fixture", BsonDocument.Parse(json), wire)).Code);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void ReplicaSetBackendsAreRejectedOnEveryVersion(int wire)
    {
        BsonDocument native = new()
        {
            { "ok", 1.0 }, { "ismaster", true }, { "maxWireVersion", wire }, { "setName", "private-set" }
        };
        Assert.Equal(115, Assert.Throws<MongoError>(() => Capabilities.Discover(native, 32 * 1024 * 1024)).Code);
    }

    [Theory]
    [MemberData(nameof(InventoryCases.Commands), MemberType = typeof(InventoryCases))]
    public void InventoryShapesAreAllowedOrExplicitlyRejected(string inventoryId, string json, int expectedCode)
    {
        Assert.False(string.IsNullOrEmpty(inventoryId));
        if (expectedCode is 0 or 43 or 13) CommandValidator.Validate("fixture", BsonDocument.Parse(json));
        else Assert.Equal(expectedCode, Assert.Throws<MongoError>(() =>
            CommandValidator.Validate("fixture", BsonDocument.Parse(json))).Code);
    }

    [Theory]
    [InlineData("{find:'items',filter:{$and:[{n:{$gt:1}},{a:{$elemMatch:{x:{$ne:2}}}}]},projection:{_id:0,n:1},sort:{n:-1},skip:1,limit:10,batchSize:2}")]
    [InlineData("{find:'items',filter:{value:{$eq:{$where:'literal, not code'}}}}")]
    [InlineData("{find:'items',filter:{value:{nested:{$function:'literal, not code'}}}}")]
    [InlineData("{aggregate:'items',pipeline:[{$sample:{size:2}}],cursor:{batchSize:1}}")]
    [InlineData("{aggregate:'items',pipeline:[{$sample:{size:2}}],cursor:{},maxTimeMS:5000}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{n:{$gte:5}}},{$skip:NumberLong(1)},{$limit:NumberLong(3)},{$group:{_id:1,n:{$sum:1}}}],cursor:{},maxTimeMS:5000}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{x:{$eq:{$where:'literal'}}}},{$limit:2},{$group:{n:{$sum:1},_id:1}}],cursor:{},maxTimeMS:0}")]
    [InlineData("{listDatabases:1,nameOnly:true,filter:{name:{$in:['fixture']}}}")]
    [InlineData("{connectionStatus:1}")]
    [InlineData("{hostInfo:1}")]
    [InlineData("{connectionStatus:1,showPrivileges:true}")]
    [InlineData("{connectionStatus:1,showPrivileges:false}")]
    [InlineData("{listCollections:1,nameOnly:false,filter:{$and:[{name:'items'},{'options.capped':false}]},cursor:{batchSize:0}}")]
    [InlineData("{listCollections:1,filter:{},cursor:{},nameOnly:false,authorizedCollections:false}")]
    [InlineData("{listIndexes:'items'}")]
    [InlineData("{collStats:'items'}")]
    [InlineData("{collStats:'items',scale:1024}")]
    [InlineData("{count:'items'}")]
    [InlineData("{count:'items',query:{n:{$gte:5}},skip:1,limit:3,maxTimeMS:5000}")]
    [InlineData("{count:'items',query:{data:{$eq:{$where:'literal'}}},skip:0,limit:0,maxTimeMS:0}")]
    [InlineData("{listCollections:1,filter:{name:{$type:2}}}")]
    [InlineData("{count:'items',query:{n:{$type:16}}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{n:{$type:16}}},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{find:'items',filter:{$and:[{n:{$type:'number'}},{array:{$elemMatch:{$type:NumberLong(18)}}},{long:{$not:{$type:'int'}}}]}}")]
    [InlineData("{find:'items',filter:{data:{$eq:{$type:'literal, not a type alias'}}}}")]
    [InlineData("{listIndexes:'items',cursor:{batchSize:0}}")]
    [InlineData("{getMore:NumberLong(123),collection:'$cmd.listIndexes.items',batchSize:1}")]
    [InlineData("{killCursors:'$cmd.listIndexes.items',cursors:[NumberLong(123)]}")]
    [InlineData("{getMore:NumberLong(123),collection:'$cmd.listCollections',batchSize:1}")]
    [InlineData("{killCursors:'$cmd.listCollections',cursors:[NumberLong(123)]}")]
    public void AllowedSyntaxAndLiteralDocumentsAreAccepted(string json) =>
        CommandValidator.Validate("app", BsonDocument.Parse(json));

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("'1'")]
    [InlineData("'2'")]
    [InlineData("'future-version'")]
    public void HandshakeAcceptsClientBackpressureCapabilities(string value) =>
        CommandValidator.Validate("admin", BsonDocument.Parse($"{{hello:1,backpressure:{value}}}"));

    [Theory]
    [InlineData("{insert:'items',documents:[]}")]
    [InlineData("{findAndModify:'items',remove:true}")]
    [InlineData("{drop:'items'}")]
    [InlineData("{find:'items',allowDiskUse:true}")]
    [InlineData("{find:'items',readConcern:{level:'local'}}")]
    [InlineData("{find:'items',lsid:{id:1}}")]
    [InlineData("{find:'items',backpressure:true}")]
    [InlineData("{listDatabases:1,authorizedDatabases:true}")]
    [InlineData("{listDatabases:1,filter:{$where:'return true'}}")]
    [InlineData("{listDatabases:1,readConcern:{level:'local'}}")]
    [InlineData("{connectionStatus:1,usersInfo:1}")]
    [InlineData("{hostInfo:1,extra:true}")]
    [InlineData("{listCollections:1,nameOnly:true}")]
    [InlineData("{listCollections:1,authorizedCollections:true}")]
    [InlineData("{listCollections:1,cursor:{batchSize:1,extra:true}}")]
    [InlineData("{listCollections:1,lsid:{id:1}}")]
    [InlineData("{listIndexes:'items',includeBuildUUIDs:true}")]
    [InlineData("{collStats:'items',verbose:true}")]
    [InlineData("{collStats:'items',indexDetails:true}")]
    [InlineData("{collStats:'items',maxTimeMS:5000}")]
    [InlineData("{collStats:'items',readConcern:{level:'local'}}")]
    [InlineData("{listIndexes:'items',maxTimeMS:100}")]
    [InlineData("{listIndexes:'items',cursor:{extra:1}}")]
    [InlineData("{createIndexes:'items',indexes:[]}")]
    [InlineData("{dropIndexes:'items',index:'n_1'}")]
    [InlineData("{count:'items',query:{$where:'return true'}}")]
    [InlineData("{find:'items',filter:{n:{$type:[16,18]}}}")]
    [InlineData("{find:'items',filter:{n:{$type:'INT'}}}")]
    [InlineData("{find:'items',filter:{n:{$type:0}}}")]
    [InlineData("{find:'items',filter:{n:{$type:20}}}")]
    [InlineData("{count:'items',hint:'n_1'}")]
    [InlineData("{count:'items',collation:{locale:'en'}}")]
    [InlineData("{count:'items',readConcern:{level:'local'}}")]
    [InlineData("{count:'items',lsid:{id:1}}")]
    [InlineData("{find:'items',filter:{$expr:{$eq:[1,1]}}}")]
    [InlineData("{find:'items',filter:{a:{$elemMatch:{$or:[{b:{$where:'x'}}]}}}}")]
    [InlineData("{find:'items',filter:{a:{$not:{$where:'unsafe'}}}}")]
    [InlineData("{find:'items',filter:{a:{$all:[{$elemMatch:{b:1}}]}}}")]
    [InlineData("{find:'items',projection:{a:{$slice:2}}}")]
    [InlineData("{find:'items',sort:{score:{$meta:'textScore'}}}")]
    [InlineData("{aggregate:'items',pipeline:[{$out:'other'}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$merge:'other'}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$facet:{x:[{$out:'other'}]}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$sample:{size:1,extra:1}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$changeStream:{}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{$where:'return true'}},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}},{$out:'other'}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$merge:'other'}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$max:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1},extra:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$limit:2},{$skip:1},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$skip:1},{$skip:2},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$sample:{size:2}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}}],cursor:{},hint:'n_1'}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}}],cursor:{},readConcern:{level:'local'}}")]
    [InlineData("{hello:1,apiVersion:'1'}")]
    [InlineData("{hello:1,topologyVersion:{},maxAwaitTimeMS:10}")]
    [InlineData("{buildInfo:1,apiVersion:'1'}")]
    [InlineData("{saslStart:1,mechanism:'SCRAM-SHA-256',payload:1}")]
    public void UnsupportedSemanticsAreExplicitErrors(string json)
    {
        MongoError error = Assert.Throws<MongoError>(() => CommandValidator.Validate("app", BsonDocument.Parse(json)));
        Assert.Equal(115, error.Code);
    }

    [Theory]
    [InlineData("{find:'items',limit:1.5}")]
    [InlineData("{find:'items',filter:{n:{$type:1.5}}}")]
    [InlineData("{find:'items',filter:{n:{$type:true}}}")]
    [InlineData("{find:'items',filter:{n:{$type:{$where:'unsafe'}}}}")]
    [InlineData("{find:'items',batchSize:-1}")]
    [InlineData("{find:'items',filter:{$or:[]}}")]
    [InlineData("{aggregate:'items',pipeline:[{$sample:{size:-1}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$sample:{size:1}}],cursor:{},maxTimeMS:-1}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}}],cursor:{},maxTimeMS:1.5}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}}],cursor:{},maxTimeMS:NumberLong(2147483648)}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:[]},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$skip:-1},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$limit:0},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}")]
    [InlineData("{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:'$n'}}}],cursor:{}}")]
    [InlineData("{hello:1,helloOk:{}}")]
    [InlineData("{hello:1,saslSupportedMechs:42}")]
    [InlineData("{hello:1,client:'bad'}")]
    [InlineData("{hello:1,backpressure:2}")]
    [InlineData("{hello:1,backpressure:''}")]
    [InlineData("{hello:1,backpressure:{}}")]
    [InlineData("{hello:1,backpressure:null}")]
    [InlineData("{listDatabases:2}")]
    [InlineData("{listDatabases:1,nameOnly:1}")]
    [InlineData("{connectionStatus:1,showPrivileges:1}")]
    [InlineData("{hostInfo:2}")]
    [InlineData("{listCollections:1,filter:[]}")]
    [InlineData("{listCollections:1,nameOnly:'false'}")]
    [InlineData("{listCollections:1,authorizedCollections:'false'}")]
    [InlineData("{listCollections:1,authorizedCollections:0}")]
    [InlineData("{listCollections:1,cursor:{batchSize:-1}}")]
    [InlineData("{find:'$cmd.listCollections'}")]
    [InlineData("{getMore:123,collection:'$cmd.other'}")]
    [InlineData("{listIndexes:1}")]
    [InlineData("{collStats:1}")]
    [InlineData("{collStats:'items',scale:0}")]
    [InlineData("{collStats:'items',scale:1.5}")]
    [InlineData("{collStats:'items',scale:NumberLong(2147483648)}")]
    [InlineData("{listIndexes:'items',cursor:[]}")]
    [InlineData("{listIndexes:'items',cursor:{batchSize:-1}}")]
    [InlineData("{getMore:123,collection:'$cmd.listIndexes.'}")]
    [InlineData("{find:'$cmd.listIndexes.items'}")]
    [InlineData("{count:1}")]
    [InlineData("{count:'items',query:[]}")]
    [InlineData("{count:'items',skip:-1}")]
    [InlineData("{count:'items',limit:1.5}")]
    [InlineData("{count:'items',limit:-1}")]
    [InlineData("{count:'items',maxTimeMS:-1}")]
    [InlineData("{count:'items',maxTimeMS:NumberLong(2147483648)}")]
    public void InvalidShapesAreParseErrors(string json) =>
        Assert.Equal(9, Assert.Throws<MongoError>(() => CommandValidator.Validate("app", BsonDocument.Parse(json))).Code);

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void DecimalTypePredicatesUseActualBackendCapabilities(int wire)
    {
        foreach (string value in new[] { "19", "'decimal'" })
        foreach (string template in new[]
        {
            "{find:'items',filter:{x:{$type:TYPE}}}",
            "{count:'items',query:{$or:[{x:{$type:TYPE}}]}}",
            "{aggregate:'items',pipeline:[{$match:{x:{$not:{$type:TYPE}}}},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}"
        })
        {
            BsonDocument command = BsonDocument.Parse(template.Replace("TYPE", value, StringComparison.Ordinal));
            if (wire < 5)
                Assert.Equal(115, Assert.Throws<MongoError>(() => CommandValidator.Validate("app", command, wire)).Code);
            else CommandValidator.Validate("app", command, wire);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CountPipelineRejectsDuplicateAccumulatorSyntax(bool duplicateGroupField)
    {
        BsonDocument command = BsonDocument.Parse(
            "{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}}],cursor:{}}");
        BsonDocument group = command["pipeline"][1]["$group"].AsBsonDocument;
        if (duplicateGroupField)
        {
            group.AllowDuplicateNames = true;
            group.Add("n", new BsonDocument("$push", "$n"));
        }
        else
        {
            BsonDocument sum = group["n"].AsBsonDocument;
            sum.AllowDuplicateNames = true;
            sum.Add("$sum", "$n");
        }
        Assert.Equal(115, Assert.Throws<MongoError>(() => CommandValidator.Validate("app", command)).Code);
    }

    [Fact]
    public void EmptySpeculativeAuthenticationIsAnExplicitError() =>
        Assert.Equal(115, Assert.Throws<MongoError>(() => CommandValidator.Validate("app",
            BsonDocument.Parse("{hello:1,speculativeAuthenticate:{db:'admin'}}"))).Code);

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void FrontendContractDoesNotLeakBackendTopologyOrSessions(int wire)
    {
        BsonDocument native = new()
        {
            { "ok", 1.0 }, { "ismaster", true }, { "maxWireVersion", wire },
            { "hosts", new BsonArray { "secret-backend:27017" } },
            { "logicalSessionTimeoutMinutes", 30 }, { "compression", new BsonArray { "snappy" } }
        };
        Capabilities capabilities = Capabilities.Discover(native, 32 * 1024 * 1024);
        BsonDocument hello = capabilities.FrontendHello(true, true);
        Assert.Equal(wire, capabilities.BackendWireVersion);
        Assert.Equal(9, hello["maxWireVersion"]);
        Assert.False(hello.Contains("hosts"));
        Assert.False(hello.Contains("logicalSessionTimeoutMinutes"));
        Assert.False(hello.Contains("topologyVersion"));
        Assert.Empty(hello["compression"].AsBsonArray);
        Assert.Equal(new BsonArray { "SCRAM-SHA-1" }, hello["saslSupportedMechs"]);
    }

    [Theory]
    [InlineData(2, "2.6.12", 2, 6, 12)]
    [InlineData(3, "3.0.15", 3, 0, 15)]
    [InlineData(4, "3.2.21", 3, 2, 21)]
    [InlineData(5, "3.4.24", 3, 4, 24)]
    [InlineData(6, "3.6.23", 3, 6, 23)]
    public void BuildInfoPreservesNativeVersionAndBuildMetadata(int wire, string version, int major, int minor, int patch)
    {
        Capabilities capabilities = new(wire, Wire.MaxBsonBytes, 32 * 1024 * 1024, 1000);
        BsonDocument native = new()
        {
            { "ok", 1.0 }, { "version", version }, { "versionArray", new BsonArray { major, minor, patch, 0 } },
            { "gitVersion", "native-build-identifier" }, { "bits", 64 },
            { "buildEnvironment", new BsonDocument("target_arch", "x86_64") }
        };
        BsonDocument reply = capabilities.FrontendBuildInfo(native);
        foreach (BsonElement field in native) Assert.Equal(field.Value, reply[field.Name]);
        Assert.False(native.Contains("proxyCompatibility"));
        Assert.False(reply["proxyCompatibility"]["reportedVersionIsSynthetic"].AsBoolean);
        Assert.Equal(wire, reply["proxyCompatibility"]["backendWireVersion"]);
        Assert.Equal(Capabilities.FrontendWireVersion, reply["proxyCompatibility"]["frontendWireVersion"]);
    }

    [Fact]
    public void BuildInfoPreservesNativeErrors()
    {
        Capabilities capabilities = new(2, Wire.MaxBsonBytes, 32 * 1024 * 1024, 1000);
        BsonDocument error = new() { { "ok", 0.0 }, { "code", 13 }, { "errmsg", "native authorization failure" } };
        Assert.Same(error, capabilities.FrontendBuildInfo(error));
    }

    [Theory]
    [InlineData("{ok:1}")]
    [InlineData("{ok:1,version:'2.6.12',versionArray:[2,6,'12',0]}")]
    public void BuildInfoRejectsMissingOrMalformedNativeVersions(string json)
    {
        Capabilities capabilities = new(2, Wire.MaxBsonBytes, 32 * 1024 * 1024, 1000);
        Assert.Equal(9, Assert.Throws<MongoError>(() => capabilities.FrontendBuildInfo(BsonDocument.Parse(json))).Code);
    }
}
