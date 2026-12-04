using System.Buffers.Binary;
using System.Text;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;

namespace LegacyMongoProxy;

public sealed record WireFrame(int RequestId, int ResponseTo, int OpCode, byte[] Bytes);
public sealed record CommandEnvelope(string Database, BsonDocument Command);
public sealed record QueryBatch(long CursorId, BsonArray Documents, BsonDocument? Error);

public static class Wire
{
    public const int OpReply = 1;
    public const int OpQuery = 2004;
    public const int OpGetMore = 2005;
    public const int OpKillCursors = 2007;
    public const int OpMsg = 2013;
    public const int MaxBsonBytes = 16 * 1024 * 1024;
    public const int MaxDepth = 64;

    public static async Task<WireFrame?> ReadAsync(Stream stream, int maximumBytes, CancellationToken token)
    {
        byte[] header = new byte[16];
        int first = await stream.ReadAsync(header.AsMemory(0, 1), token);
        if (first == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 16 || length > maximumBytes)
            throw MongoError.Invalid($"Frame length must be between 16 and {maximumBytes} bytes.");
        byte[] bytes = GC.AllocateUninitializedArray<byte>(length);
        header.CopyTo(bytes, 0);
        await stream.ReadExactlyAsync(bytes.AsMemory(16), token);
        return new(ReadInt(header, 4), ReadInt(header, 8), ReadInt(header, 12), bytes);
    }

    public static CommandEnvelope ParseRequest(WireFrame frame)
    {
        if (frame.ResponseTo != 0) throw MongoError.Invalid("Requests must have responseTo zero.");
        byte[] bytes = frame.Bytes;
        int offset;
        if (frame.OpCode == OpMsg)
        {
            Require(bytes.Length >= 26, "Truncated OP_MSG.");
            int flags = ReadInt(bytes, 16);
            if ((flags & 0x10003) != 0)
                throw MongoError.Unsupported("checksums, moreToCome or exhaust");
            if ((flags & 0xfffc) != 0) throw MongoError.Invalid("Unknown required OP_MSG flags.");
            Require(bytes[20] == 0, "Only a single kind-0 command body is supported; document sequences are not supported.");
            offset = 21;
            BsonDocument command = ReadDocument(bytes, ref offset);
            Require(offset == bytes.Length, "Additional OP_MSG sections are not supported.");
            Require(command.TryGetValue("$db", out BsonValue? database) && database.IsString, "OP_MSG requires string $db.");
            return new(database.AsString, command);
        }
        if (frame.OpCode == OpQuery)
        {
            Require(bytes.Length >= 34, "Truncated OP_QUERY.");
            Require((ReadInt(bytes, 16) & ~4) == 0, "Unsupported OP_QUERY flags.");
            offset = 20;
            int end = Array.IndexOf(bytes, (byte)0, offset);
            Require(end >= 0 && end - offset <= 255, "Invalid command namespace.");
            string ns;
            try { ns = new UTF8Encoding(false, true).GetString(bytes, offset, end - offset); }
            catch (DecoderFallbackException) { throw MongoError.Invalid("Invalid namespace UTF-8."); }
            Require(ns.EndsWith(".$cmd", StringComparison.Ordinal), "OP_QUERY is supported only for command handshakes.");
            offset = end + 1;
            Require(offset + 8 <= bytes.Length && ReadInt(bytes, offset) == 0 &&
                ReadInt(bytes, offset + 4) is 1 or -1, "Invalid OP_QUERY command envelope.");
            offset += 8;
            BsonDocument command = ReadDocument(bytes, ref offset);
            Require(offset == bytes.Length, "OP_QUERY projection is unsupported.");
            Require(command.ElementCount > 0 &&
                (IsHandshake(command.GetElement(0).Name) || command.GetElement(0).Name is "saslStart" or "saslContinue"),
                "Only handshakes and authentication may use frontend OP_QUERY.");
            return new(ns[..^5], command);
        }
        throw MongoError.Unsupported($"opcode {frame.OpCode} (including compression and legacy writes)");
    }

    public static BsonDocument ParseReply(WireFrame frame)
    {
        int offset;
        if (frame.OpCode == OpReply)
        {
            Require(frame.Bytes.Length >= 41, "Truncated OP_REPLY.");
            int flags = ReadInt(frame.Bytes, 16);
            Require((flags & ~10) == 0 && ReadInt(frame.Bytes, 28) == 0 &&
                ReadInt(frame.Bytes, 32) == 1 &&
                BinaryPrimitives.ReadInt64LittleEndian(frame.Bytes.AsSpan(20)) == 0,
                "Invalid backend command OP_REPLY.");
            offset = 36;
            BsonDocument document = ReadDocument(frame.Bytes, ref offset, frame.Bytes.Length, allowDuplicates: true);
            Require(offset == frame.Bytes.Length, "Trailing backend reply data.");
            // Legacy query failures use $err rather than a command response.
            if ((flags & 2) != 0 && !document.Contains("ok"))
            {
                document["ok"] = 0.0;
                if (document.TryGetValue("$err", out BsonValue? error)) document["errmsg"] = error;
            }
            return document;
        }
        Require(frame.OpCode == OpMsg && frame.Bytes.Length >= 26 &&
            ReadInt(frame.Bytes, 16) == 0 && frame.Bytes[20] == 0, "Unsupported backend reply envelope.");
        offset = 21;
        BsonDocument body = ReadDocument(frame.Bytes, ref offset, frame.Bytes.Length, allowDuplicates: true);
        Require(offset == frame.Bytes.Length, "Trailing backend reply sections.");
        return body;
    }

    public static byte[] Message(BsonDocument command, int requestId, int responseTo = 0)
    {
        byte[] bson = Encode(command);
        byte[] bytes = Header(21 + bson.Length, requestId, responseTo, OpMsg);
        bytes[20] = 0;
        bson.CopyTo(bytes, 21);
        return bytes;
    }

    public static byte[] Query(string database, BsonDocument command, int requestId)
    {
        byte[] ns = Encoding.UTF8.GetBytes(database + ".$cmd\0");
        byte[] bson = Encode(command);
        byte[] bytes = Header(28 + ns.Length + bson.Length, requestId, 0, OpQuery);
        ns.CopyTo(bytes, 20);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24 + ns.Length), -1);
        bson.CopyTo(bytes, 28 + ns.Length);
        return bytes;
    }

    public static byte[] CollectionQuery(string ns, BsonDocument query, BsonDocument? projection,
        int skip, int count, int requestId)
    {
        byte[] name = Encoding.UTF8.GetBytes(ns + "\0");
        byte[] bson = Encode(query);
        byte[] fields = projection is null ? [] : Encode(projection);
        byte[] bytes = Header(28 + name.Length + bson.Length + fields.Length, requestId, 0, OpQuery);
        name.CopyTo(bytes, 20);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20 + name.Length), skip);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24 + name.Length), count);
        bson.CopyTo(bytes, 28 + name.Length);
        fields.CopyTo(bytes, 28 + name.Length + bson.Length);
        return bytes;
    }

    public static byte[] GetMore(string ns, long cursor, int count, int requestId)
    {
        byte[] name = Encoding.UTF8.GetBytes(ns + "\0");
        byte[] bytes = Header(32 + name.Length, requestId, 0, OpGetMore);
        name.CopyTo(bytes, 20);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20 + name.Length), count);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24 + name.Length), cursor);
        return bytes;
    }

    public static byte[] KillCursors(long[] cursors, int requestId)
    {
        byte[] bytes = Header(24 + cursors.Length * 8, requestId, 0, OpKillCursors);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), cursors.Length);
        for (int i = 0; i < cursors.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24 + i * 8), cursors[i]);
        return bytes;
    }

    public static QueryBatch ParseQueryReply(WireFrame frame)
    {
        byte[] bytes = frame.Bytes;
        Require(frame.OpCode == OpReply && bytes.Length >= 36, "Invalid legacy query reply.");
        int flags = ReadInt(bytes, 16);
        int count = ReadInt(bytes, 32);
        Require((flags & ~11) == 0 && ReadInt(bytes, 28) >= 0 &&
            count >= 0 && count <= (bytes.Length - 36) / 5, "Invalid legacy query reply fields.");
        long cursor = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(20));
        int offset = 36;
        BsonArray documents = new();
        for (int i = 0; i < count; i++)
            documents.Add(ReadDocument(bytes, ref offset, allowDuplicates: true, allowRootDuplicates: true));
        Require(offset == bytes.Length, "Trailing legacy query reply data.");
        if ((flags & 1) != 0)
            return new(0, [], new MongoError(43, "CursorNotFound", "Backend cursor no longer exists.").ToDocument());
        if ((flags & 2) != 0)
        {
            Require(count == 1 && cursor == 0, "Invalid legacy query failure.");
            BsonDocument error = documents[0].AsBsonDocument;
            Require(error.Names.Distinct(StringComparer.Ordinal).Count() == error.ElementCount,
                "Duplicate legacy error fields.");
            error["ok"] = 0.0;
            if (error.TryGetValue("$err", out BsonValue? message)) error["errmsg"] = message;
            return new(0, [], error);
        }
        return new(cursor, documents, null);
    }

    public static byte[] Reply(BsonDocument document, int requestId, int responseTo, bool legacy)
    {
        if (!legacy) return Message(document, requestId, responseTo);
        byte[] bson = Encode(document);
        byte[] bytes = Header(36 + bson.Length, requestId, responseTo, OpReply);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), 1);
        bson.CopyTo(bytes, 36);
        return bytes;
    }

    public static bool IsHandshake(string name) => name is "hello" or "isMaster" or "ismaster";
    public static bool IsOk(BsonDocument document) =>
        document.TryGetValue("ok", out BsonValue? ok) && ok.IsNumeric && ok.ToDouble() == 1;

    private static byte[] Header(int length, int requestId, int responseTo, int opCode)
    {
        byte[] bytes = new byte[length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), requestId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), responseTo);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), opCode);
        return bytes;
    }

    public static byte[] Encode(BsonDocument document)
    {
        using MemoryStream stream = new();
        using (BsonBinaryWriter writer = new(stream, new BsonBinaryWriterSettings
        {
            FixOldBinarySubTypeOnOutput = false, MaxSerializationDepth = MaxDepth + 4,
            MaxDocumentSize = 48 * 1024 * 1024
        }))
            BsonSerializer.Serialize(writer, document);
        return stream.ToArray();
    }

    private static BsonDocument ReadDocument(byte[] bytes, ref int offset, int maximumBytes = MaxBsonBytes,
        bool allowDuplicates = false, bool allowRootDuplicates = false)
    {
        Require(offset + 5 <= bytes.Length, "Truncated BSON.");
        int length = ReadInt(bytes, offset);
        Require(length >= 5 && length <= maximumBytes && length <= bytes.Length - offset, "Invalid BSON length.");
        try
        {
            using MemoryStream stream = new(bytes, offset, length, writable: false);
            BsonBinaryReaderSettings settings = new() { MaxDocumentSize = maximumBytes, FixOldBinarySubTypeOnInput = false };
            using (BsonBinaryReader guard = new(stream, settings))
                CheckDepth(guard, 0, false);
            stream.Position = 0;
            using BsonBinaryReader reader = new(stream, settings);
            BsonDocument document = BsonSerializer.Deserialize<BsonDocument>(reader, b => b.AllowDuplicateElementNames = allowDuplicates);
            Require(allowRootDuplicates || document.Names.Distinct(StringComparer.Ordinal).Count() == document.ElementCount,
                "Duplicate command/response fields.");
            Require(stream.Position == length, "BSON length mismatch.");
            offset += length;
            return document;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or EndOfStreamException or ArgumentException or BsonSerializationException)
        {
            throw MongoError.Invalid("Invalid BSON command document.");
        }
    }

    private static void CheckDepth(BsonBinaryReader reader, int depth, bool array)
    {
        Require(depth <= MaxDepth, "BSON nesting exceeds limit.");
        if (array) reader.ReadStartArray();
        else reader.ReadStartDocument();
        while (reader.ReadBsonType() != BsonType.EndOfDocument)
        {
            BsonType type = reader.CurrentBsonType;
            if (!array) reader.ReadName();
            if (type is BsonType.Document or BsonType.Array) CheckDepth(reader, depth + 1, type == BsonType.Array);
            else if (type == BsonType.JavaScriptWithScope)
            {
                reader.ReadJavaScriptWithScope();
                CheckDepth(reader, depth + 1, false);
            }
            else reader.SkipValue();
        }
        if (array) reader.ReadEndArray();
        else reader.ReadEndDocument();
    }

    private static int ReadInt(byte[] bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
    private static void Require(bool condition, string message)
    {
        if (!condition) throw MongoError.Invalid(message);
    }
}
