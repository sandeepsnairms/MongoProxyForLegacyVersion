using System.Buffers.Binary;
using LegacyMongoProxy;
using MongoDB.Bson;
using Xunit;

namespace LegacyMongoProxy.Tests;

public sealed class WireTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnvelopesPreserveBsonAndCorrelation(bool legacy)
    {
        BsonDocument expected = new()
        {
            { "ok", 1.0 }, { "id", new BsonInt64(long.MaxValue) }, { "object", ObjectId.GenerateNewId() },
            { "date", new BsonDateTime(-123456789) }, { "binary", new BsonBinaryData([0, 255, 13]) },
            { "timestamp", new BsonTimestamp(123, 7) }, { "decimal", new BsonDecimal128(Decimal128.Parse("123.000000000000000001")) },
            { "regex", new BsonRegularExpression("^a", "i") }, { "null", BsonNull.Value },
            { "array", new BsonArray { new BsonInt32(2), new BsonInt64(2) } }
        };
        using MemoryStream stream = new(Wire.Reply(expected, 56, 42, legacy));
        WireFrame frame = Assert.IsType<WireFrame>(await Wire.ReadAsync(stream, 1024 * 1024, default));
        Assert.Equal(42, frame.ResponseTo);
        Assert.Equal(56, frame.RequestId);
        Assert.Equal(expected.ToBson(), Wire.ParseReply(frame).ToBson());
    }

    [Fact]
    public async Task ModernCommandTranslatesToLegacyDatabaseCommand()
    {
        BsonDocument command = BsonDocument.Parse("{find:'items',filter:{n:{$gte:2}},$db:'app'}");
        WireFrame incoming = await Frame(Wire.Message(command, 73));
        CommandEnvelope parsed = Wire.ParseRequest(incoming);
        Assert.Equal("app", parsed.Database);
        parsed.Command.Remove("$db");
        byte[] query = Wire.Query(parsed.Database, parsed.Command, incoming.RequestId);
        Assert.Equal(2004, BinaryPrimitives.ReadInt32LittleEndian(query.AsSpan(12)));
        Assert.Contains("app.$cmd\0", System.Text.Encoding.UTF8.GetString(query));
        Assert.Equal(command["filter"], parsed.Command["filter"]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(15)]
    [InlineData(1048577)]
    public async Task InvalidFrameLengthIsRejectedBeforeAllocation(int length)
    {
        byte[] header = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        using MemoryStream stream = new(header);
        await Assert.ThrowsAsync<MongoError>(() => Wire.ReadAsync(stream, 1048576, default));
    }

    [Fact]
    public async Task FragmentedReadsAndTruncationAreHandled()
    {
        byte[] bytes = Wire.Message(new BsonDocument { { "ping", 1 }, { "$db", "admin" } }, 1);
        using FragmentedStream stream = new(bytes);
        Assert.Equal("admin", Wire.ParseRequest(Assert.IsType<WireFrame>(await Wire.ReadAsync(stream, 1024, default))).Database);
        using MemoryStream truncated = new(bytes[..^1]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(truncated, 1024, default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(65536)]
    public async Task UnsupportedOrUnknownFlagsAreRejected(int flags)
    {
        byte[] bytes = Wire.Message(new BsonDocument { { "ping", 1 }, { "$db", "admin" } }, 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), flags);
        Assert.Throws<MongoError>(() => Wire.ParseRequest(new(1, 0, Wire.OpMsg, bytes)));
        await Task.CompletedTask;
    }

    [Fact]
    public void UnknownOptionalFlagsAreClearedByReencoding()
    {
        byte[] bytes = Wire.Message(new BsonDocument { { "ping", 1 }, { "$db", "admin" } }, 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1 << 20);
        CommandEnvelope parsed = Wire.ParseRequest(new(1, 0, Wire.OpMsg, bytes));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(Wire.Message(parsed.Command, 2).AsSpan(16)));
    }

    [Fact]
    public async Task ExcessiveNestingAndAdditionalSectionsAreRejected()
    {
        BsonDocument command = new() { { "ping", 1 }, { "$db", "admin" } };
        byte[] bytes = Wire.Message(command, 1);
        byte[] extra = [.. bytes, 0];
        BinaryPrimitives.WriteInt32LittleEndian(extra, extra.Length);
        Assert.Throws<MongoError>(() => Wire.ParseRequest(new(1, 0, Wire.OpMsg, extra)));
        BsonDocument nested = new("value", 1);
        for (int i = 0; i < 70; i++) nested = new("value", nested);
        command["literal"] = nested;
        byte[] deeplyNested = [.. bytes[..21], .. command.ToBson()];
        BinaryPrimitives.WriteInt32LittleEndian(deeplyNested, deeplyNested.Length);
        Assert.Throws<MongoError>(() => Wire.ParseRequest(new(1, 0, Wire.OpMsg, deeplyNested)));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task LegacyHandshakeAndNativeErrorsArePreserved()
    {
        WireFrame query = await Frame(Wire.Query("admin", new BsonDocument("isMaster", 1), 8));
        Assert.Equal("admin", Wire.ParseRequest(query).Database);
        BsonDocument error = new()
        {
            { "ok", 0.0 }, { "code", 2 }, { "errmsg", "native backend detail" },
            { "extraInfo", new BsonDocument("offset", new BsonInt64(9223372036854775806)) }
        };
        Assert.Equal(error, Wire.ParseReply(await Frame(Wire.Reply(error, 10, 8, true))));
        byte[] awaitCapable = Wire.Reply(error, 10, 8, true);
        BinaryPrimitives.WriteInt32LittleEndian(awaitCapable.AsSpan(16), 8);
        Assert.Equal(error, Wire.ParseReply(await Frame(awaitCapable)));
        BsonDocument unsupported = MongoError.Unsupported("readConcern").ToDocument();
        Assert.Equal(115, unsupported["code"]);
        Assert.Equal(0.0, unsupported["ok"]);
    }

    private static async Task<WireFrame> Frame(byte[] bytes)
    {
        using MemoryStream stream = new(bytes);
        return Assert.IsType<WireFrame>(await Wire.ReadAsync(stream, 1024 * 1024, default));
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 2)], token);
    }
}
