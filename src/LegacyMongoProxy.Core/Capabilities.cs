using MongoDB.Bson;

namespace LegacyMongoProxy;

public sealed record Capabilities(int BackendWireVersion, int MaxBsonBytes, int MaxMessageBytes, int MaxWriteBatchSize)
{
    // This is a restricted frontend contract for Driver 3.14.1, NOT the backend's wire version.
    public const int FrontendWireVersion = 9;

    public static Capabilities Discover(BsonDocument reply, int maxFrameBytes)
    {
        if (!Wire.IsOk(reply)) throw new MongoError(6, "HostUnreachable", "Backend isMaster discovery failed.");
        int wire = reply.GetValue("maxWireVersion", -1).ToInt32();
        if (wire is not (2 or 3 or 4 or 5 or 6))
            throw MongoError.Unsupported("backends other than MongoDB 2.6, 3.0, 3.2, 3.4 and 3.6");
        if (reply.Contains("setName") || reply.GetValue("msg", "") == "isdbgrid" ||
            !reply.GetValue("ismaster", false).ToBoolean())
            throw MongoError.Unsupported("replica sets, secondary endpoints and mongos; configure one standalone backend");
        int bson = reply.GetValue("maxBsonObjectSize", Wire.MaxBsonBytes).ToInt32();
        int message = reply.GetValue("maxMessageSizeBytes", 48 * 1024 * 1024).ToInt32();
        int batch = reply.GetValue("maxWriteBatchSize", 1000).ToInt32();
        if (bson < 5 || message < bson + 1024 || batch < 1) throw MongoError.Invalid("Invalid backend capability limits.");
        return new(wire, Math.Min(bson, Wire.MaxBsonBytes), Math.Min(message, maxFrameBytes), batch);
    }

    public BsonDocument FrontendHello(bool modern, bool negotiateMechanism) => new()
    {
        { "ok", 1.0 },
        { modern ? "isWritablePrimary" : "ismaster", true },
        { "helloOk", true },
        { "minWireVersion", 0 },
        { "maxWireVersion", FrontendWireVersion },
        { "maxBsonObjectSize", MaxBsonBytes },
        { "maxMessageSizeBytes", MaxMessageBytes },
        { "maxWriteBatchSize", MaxWriteBatchSize },
        { "localTime", new BsonDateTime(DateTime.UtcNow) },
        { "readOnly", true },
        { "compression", new BsonArray() },
        { "saslSupportedMechs", new BsonArray { "SCRAM-SHA-1" }, negotiateMechanism }
    };

    public BsonDocument FrontendBuildInfo(BsonDocument native)
    {
        if (!Wire.IsOk(native)) return native;
        if (!native.TryGetValue("version", out BsonValue? version) || !version.IsString ||
            string.IsNullOrWhiteSpace(version.AsString) ||
            !native.TryGetValue("versionArray", out BsonValue? array) || !array.IsBsonArray ||
            array.AsBsonArray.Count != 4 || array.AsBsonArray.Any(v => !v.IsInt32 && !v.IsInt64))
            throw MongoError.Invalid("Backend buildInfo omitted valid version metadata.");
        BsonDocument reply = (BsonDocument)native.DeepClone();
        reply["proxyCompatibility"] = new BsonDocument
        {
            { "reportedVersionIsSynthetic", false },
            { "backendWireVersion", BackendWireVersion },
            { "frontendWireVersion", FrontendWireVersion },
            { "readOnly", true }
        };
        return reply;
    }
}
