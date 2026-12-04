using MongoDB.Bson;

namespace LegacyMongoProxy;

public static class CommandValidator
{
    public static string Validate(string database, BsonDocument command, int backendWireVersion = 4)
    {
        Database(database);
        if (command.ElementCount == 0) throw MongoError.Invalid("Empty command.");
        string name = command.GetElement(0).Name;
        if (command.TryGetValue("$db", out BsonValue? db) && (!db.IsString || db.AsString != database))
            throw MongoError.Invalid("Command database does not match its envelope.");
        if (Wire.IsHandshake(name))
        {
            Fields(command, name, "$db", "helloOk", "client", "compression", "saslSupportedMechs",
                "speculativeAuthenticate", "backpressure");
            if (command[name] != BsonBoolean.True) Integer(command[name], name, 1, 1);
            if (command.Contains("helloOk") && !command["helloOk"].IsBoolean)
                throw MongoError.Invalid("helloOk must be boolean.");
            if (command.Contains("client") && !command["client"].IsBsonDocument)
                throw MongoError.Invalid("client must be a document.");
            if (command.Contains("saslSupportedMechs") && !command["saslSupportedMechs"].IsString)
                throw MongoError.Invalid("saslSupportedMechs must be a string.");
            if (command.Contains("compression") && !command["compression"].IsBsonArray)
                throw MongoError.Invalid("compression must be an array.");
            // This advertises client retry capabilities, not a required server feature.
            if (command.TryGetValue("backpressure", out BsonValue? backpressure) &&
                !backpressure.IsBoolean && (!backpressure.IsString || backpressure.AsString.Length == 0))
                throw MongoError.Invalid("backpressure must be a boolean or nonempty version string.");
            if (command.TryGetValue("speculativeAuthenticate", out BsonValue? speculative))
            {
                BsonDocument auth = Document(speculative, "speculativeAuthenticate");
                if (!auth.TryGetValue("db", out BsonValue? authDb) || !authDb.IsString)
                    throw MongoError.Invalid("Speculative authentication requires db.");
                BsonDocument normalized = (BsonDocument)auth.DeepClone();
                normalized.Remove("db");
                Database(authDb.AsString);
                if (normalized.ElementCount == 0 || normalized.GetElement(0).Name != "saslStart")
                    throw MongoError.Unsupported("speculative mechanism");
                if (normalized.TryGetValue("$db", out BsonValue? nestedDb) && nestedDb != authDb)
                    throw MongoError.Invalid("Speculative authentication database mismatch.");
                SaslStart(normalized, speculative: true);
            }
            return name;
        }
        switch (name)
        {
            case "buildInfo":
            case "ping":
            case "hostInfo":
                Fields(command, name, "$db");
                if (command[name] != BsonBoolean.True) Integer(command[name], name, 1, 1);
                break;
            case "saslStart":
                SaslStart(command, speculative: false);
                break;
            case "saslContinue":
                Fields(command, name, "$db", "conversationId", "payload");
                Payload(command);
                Integer(command[name], name, 1, 1);
                Integer(command.GetValue("conversationId", BsonNull.Value), "conversationId", 0);
                break;
            case "listDatabases":
                Fields(command, name, "$db", "filter", "nameOnly");
                Integer(command[name], name, 1, 1);
                if (command.TryGetValue("filter", out BsonValue? databaseFilter))
                    Filter(Document(databaseFilter, "filter"), 0, backendWireVersion);
                if (command.Contains("nameOnly") && !command["nameOnly"].IsBoolean)
                    throw MongoError.Invalid("nameOnly must be boolean.");
                break;
            case "connectionStatus":
                Fields(command, name, "$db", "showPrivileges");
                Integer(command[name], name, 1, 1);
                if (command.Contains("showPrivileges") && !command["showPrivileges"].IsBoolean)
                    throw MongoError.Invalid("showPrivileges must be boolean.");
                break;
            case "listCollections":
                Fields(command, name, "$db", "filter", "cursor", "nameOnly", "authorizedCollections");
                Integer(command[name], name, 1, 1);
                if (command.TryGetValue("filter", out BsonValue? collectionFilter))
                {
                    Filter(Document(collectionFilter, "filter"), 0, backendWireVersion);
                    BsonDocument requested = collectionFilter.AsBsonDocument;
                    if (backendWireVersion == 2 && requested.ElementCount != 0 &&
                        (requested.ElementCount != 1 || !requested.TryGetValue("name", out BsonValue? exact) || !exact.IsString))
                        throw MongoError.Unsupported("MongoDB 2.6 listCollections filters other than exact name equality");
                }
                foreach (string option in new[] { "nameOnly", "authorizedCollections" })
                {
                    if (!command.Contains(option)) continue;
                    if (!command[option].IsBoolean) throw MongoError.Invalid($"{option} must be boolean.");
                    if (command[option].AsBoolean) throw MongoError.Unsupported($"listCollections {option}:true");
                }
                if (command.TryGetValue("cursor", out BsonValue? metadataCursor))
                    CommandCursor(metadataCursor);
                break;
            case "listIndexes":
                Fields(command, name, "$db", "cursor");
                Collection(command[name]);
                if (command.TryGetValue("cursor", out BsonValue? indexCursor))
                    CommandCursor(indexCursor);
                break;
            case "collStats":
                Fields(command, name, "$db", "scale");
                Collection(command[name]);
                if (command.Contains("scale")) Integer(command["scale"], "scale", 1, int.MaxValue);
                break;
            case "count":
                Fields(command, name, "$db", "query", "skip", "limit", "maxTimeMS");
                Collection(command[name]);
                if (command.TryGetValue("query", out BsonValue? query)) Filter(Document(query, "query"), 0, backendWireVersion);
                foreach (string option in new[] { "skip", "limit", "maxTimeMS" })
                    if (command.Contains(option))
                        Integer(command[option], option, 0, option == "maxTimeMS" ? int.MaxValue : long.MaxValue);
                break;
            case "find":
                Fields(command, name, "$db", "filter", "projection", "sort", "skip", "limit", "batchSize", "singleBatch", "noCursorTimeout");
                Collection(command[name]);
                if (command.TryGetValue("filter", out BsonValue? filter)) Filter(Document(filter, "filter"), 0, backendWireVersion);
                if (command.TryGetValue("projection", out BsonValue? projection)) Projection(Document(projection, "projection"));
                if (command.TryGetValue("sort", out BsonValue? sort))
                    foreach (BsonElement item in Document(sort, "sort"))
                    {
                        FieldPath(item.Name);
                        if (!item.Value.IsNumeric || item.Value.ToDouble() is not (1 or -1))
                            throw MongoError.Unsupported("non-directional sort");
                    }
                foreach (string option in new[] { "skip", "limit", "batchSize" })
                    if (command.Contains(option)) Integer(command[option], option, 0, option == "batchSize" ? int.MaxValue : long.MaxValue);
                if (backendWireVersion < 4 && command.Contains("skip"))
                    Integer(command["skip"], "legacy skip", 0, int.MaxValue);
                if (command.Contains("singleBatch") && !command["singleBatch"].IsBoolean)
                    throw MongoError.Invalid("singleBatch must be boolean.");
                if (command.Contains("noCursorTimeout") && command["noCursorTimeout"] != BsonBoolean.False)
                    throw MongoError.Unsupported("noCursorTimeout other than false");
                break;
            case "aggregate":
                Fields(command, name, "$db", "pipeline", "cursor", "maxTimeMS");
                Collection(command[name]);
                if (command.Contains("maxTimeMS")) Integer(command["maxTimeMS"], "maxTimeMS", 0, int.MaxValue);
                BsonDocument cursor = Document(command.GetValue("cursor", BsonNull.Value), "cursor");
                Fields(cursor, "batchSize");
                if (cursor.Contains("batchSize")) Integer(cursor["batchSize"], "batchSize", 0, int.MaxValue);
                BsonArray pipeline = Array(command.GetValue("pipeline", BsonNull.Value), "pipeline");
                if (pipeline.Count > 0 && pipeline[0].IsBsonDocument && pipeline[0].AsBsonDocument.Contains("$match"))
                {
                    CountPipeline(pipeline, backendWireVersion);
                    break;
                }
                foreach (BsonValue value in pipeline)
                {
                    BsonDocument stage = Document(value, "pipeline stage");
                    if (stage.ElementCount != 1 || stage.GetElement(0).Name != "$sample")
                        throw MongoError.Unsupported("aggregation other than $sample stages or the CountDocuments pipeline");
                    if (backendWireVersion < 4)
                        throw MongoError.Unsupported("$sample before MongoDB 3.2");
                    BsonDocument sample = Document(stage["$sample"], "$sample");
                    Fields(sample, "size");
                    Integer(sample.GetValue("size", BsonNull.Value), "$sample.size", 0);
                }
                break;
            case "getMore":
                Fields(command, name, "$db", "collection", "batchSize");
                Integer(command[name], "getMore", 1);
                CursorCollection(command.GetValue("collection", BsonNull.Value));
                if (command.Contains("batchSize")) Integer(command["batchSize"], "batchSize", 1, int.MaxValue);
                break;
            case "killCursors":
                Fields(command, name, "$db", "cursors");
                CursorCollection(command[name]);
                BsonArray ids = Array(command.GetValue("cursors", BsonNull.Value), "cursors");
                if (ids.Count is < 1 or > 1000) throw MongoError.Invalid("killCursors needs 1..1000 IDs.");
                foreach (BsonValue id in ids) Integer(id, "cursor ID", 1);
                break;
            default:
                throw MongoError.Unsupported($"command '{name}'");
        }
        return name;
    }

    public static void Fields(BsonDocument document, params string[] allowed)
    {
        foreach (BsonElement element in document)
            if (!allowed.Contains(element.Name, StringComparer.Ordinal))
                throw MongoError.Unsupported($"option/operator '{element.Name}'");
    }

    private static void CountPipeline(BsonArray pipeline, int backendWireVersion)
    {
        if (pipeline.Count is < 2 or > 4)
            throw MongoError.Unsupported("aggregation other than the CountDocuments pipeline");
        Filter(Document(CountStage(pipeline[0], "$match"), "$match"), 0, backendWireVersion);
        int index = 1;
        foreach (string option in new[] { "$skip", "$limit" })
        {
            if (index < pipeline.Count - 1 && pipeline[index].IsBsonDocument &&
                pipeline[index].AsBsonDocument.Contains(option))
                Integer(CountStage(pipeline[index++], option), option, option == "$limit" ? 1 : 0);
        }
        if (index != pipeline.Count - 1)
            throw MongoError.Unsupported("CountDocuments stage order or additional stages");
        BsonDocument group = Document(CountStage(pipeline[index], "$group"), "$group");
        if (group.ElementCount != 2) throw MongoError.Unsupported("CountDocuments group fields");
        Fields(group, "_id", "n");
        Integer(group.GetValue("_id", BsonNull.Value), "$group._id", 1, 1);
        BsonDocument sum = Document(group.GetValue("n", BsonNull.Value), "$group.n");
        if (sum.ElementCount != 1) throw MongoError.Unsupported("CountDocuments accumulator fields");
        Fields(sum, "$sum");
        Integer(sum.GetValue("$sum", BsonNull.Value), "$group.n.$sum", 1, 1);
    }

    private static BsonValue CountStage(BsonValue value, string name)
    {
        BsonDocument stage = Document(value, "pipeline stage");
        if (stage.ElementCount != 1 || !stage.Contains(name))
            throw MongoError.Unsupported($"CountDocuments requires a single {name} stage here");
        return stage[name];
    }

    private static void SaslStart(BsonDocument command, bool speculative)
    {
        Fields(command, "saslStart", "$db", "mechanism", "payload", "autoAuthorize", "options");
        BsonValue mechanism = command.GetValue("mechanism", "");
        if (mechanism != "SCRAM-SHA-1" && !(speculative && mechanism == "SCRAM-SHA-256"))
            throw MongoError.Unsupported("authentication mechanisms other than SCRAM-SHA-1");
        Payload(command);
        Integer(command["saslStart"], "saslStart", 1, 1);
        if (command.Contains("autoAuthorize")) Integer(command["autoAuthorize"], "autoAuthorize", 1, 1);
        if (command.TryGetValue("options", out BsonValue? options))
        {
            BsonDocument opts = Document(options, "options");
            Fields(opts, "skipEmptyExchange");
            if (opts.Contains("skipEmptyExchange") && !opts["skipEmptyExchange"].IsBoolean)
                throw MongoError.Invalid("skipEmptyExchange must be boolean.");
        }
    }

    private static void Filter(BsonDocument filter, int depth, int backendWireVersion)
    {
        if (depth > Wire.MaxDepth) throw MongoError.Invalid("Filter nesting exceeds limit.");
        foreach (BsonElement item in filter)
        {
            if (item.Name.StartsWith('$'))
            {
                if (item.Name is not ("$and" or "$or" or "$nor")) throw MongoError.Unsupported($"query operator '{item.Name}'");
                BsonArray clauses = Array(item.Value, item.Name);
                if (clauses.Count == 0) throw MongoError.Invalid("Logical operators need at least one clause.");
                foreach (BsonValue clause in clauses) Filter(Document(clause, item.Name), depth + 1, backendWireVersion);
            }
            else
            {
                FieldPath(item.Name);
                Predicate(item.Value, depth + 1, backendWireVersion);
            }
        }
    }

    private static void Predicate(BsonValue value, int depth, int backendWireVersion)
    {
        if (depth > Wire.MaxDepth) throw MongoError.Invalid("Predicate nesting exceeds limit.");
        if (!value.IsBsonDocument) return;
        BsonDocument doc = value.AsBsonDocument;
        if (!doc.Names.Any(n => n.StartsWith('$'))) return; // Embedded document equality is literal BSON.
        foreach (BsonElement op in doc)
        {
            switch (op.Name)
            {
                case "$eq": case "$ne": case "$gt": case "$gte": case "$lt": case "$lte":
                    break; // Comparison operands, including documents with '$' keys, are literals.
                case "$in": case "$nin": case "$all":
                    BsonArray operands = Array(op.Value, op.Name);
                    // $all permits nested $elemMatch; deliberately not part of this contract.
                    if (operands.Any(v => v.IsBsonDocument && v.AsBsonDocument.Names.Any(n => n.StartsWith('$'))))
                        throw MongoError.Unsupported($"operator documents inside {op.Name}");
                    break;
                case "$exists":
                    if (!op.Value.IsBoolean) throw MongoError.Invalid("$exists must be boolean.");
                    break;
                case "$size":
                    Integer(op.Value, "$size", 0, int.MaxValue);
                    break;
                case "$type":
                    QueryType(op.Value, backendWireVersion);
                    break;
                case "$not":
                    if (!op.Value.IsBsonDocument && !op.Value.IsBsonRegularExpression)
                        throw MongoError.Invalid("$not requires operator document or regex.");
                    Predicate(op.Value, depth + 1, backendWireVersion);
                    break;
                case "$elemMatch":
                    BsonDocument nested = Document(op.Value, "$elemMatch");
                    if (nested.ElementCount > 0 && nested.GetElement(0).Name.StartsWith('$') &&
                        nested.GetElement(0).Name is not ("$and" or "$or" or "$nor"))
                        Predicate(nested, depth + 1, backendWireVersion);
                    else Filter(nested, depth + 1, backendWireVersion);
                    break;
                default:
                    throw MongoError.Unsupported($"query operator '{op.Name}'");
            }
        }
    }

    private static void QueryType(BsonValue value, int backendWireVersion)
    {
        if (value.IsBsonArray) throw MongoError.Unsupported("array-valued $type operands");
        long code;
        if (value.IsString)
        {
            if (backendWireVersion < 4)
                throw MongoError.Unsupported("string $type aliases before MongoDB 3.2; use a numeric BSON type code");
            if (value.AsString == "number") return;
            code = value.AsString switch
            {
                "double" => 1, "string" => 2, "object" => 3, "array" => 4,
                "binData" => 5, "undefined" => 6, "objectId" => 7, "bool" => 8,
                "date" => 9, "null" => 10, "regex" => 11, "dbPointer" => 12,
                "javascript" => 13, "symbol" => 14, "javascriptWithScope" => 15,
                "int" => 16, "timestamp" => 17, "long" => 18, "decimal" => 19,
                "minKey" => -1, "maxKey" => 127,
                _ => throw MongoError.Unsupported("unknown $type alias")
            };
        }
        else code = Integer(value, "$type", -1, 127);
        if (code is not (-1 or 127 or >= 1 and <= 19))
            throw MongoError.Unsupported("unknown or deprecated $type code");
        if (code == 19 && backendWireVersion < 5)
            throw MongoError.Unsupported("Decimal128 $type on MongoDB 3.2");
    }

    private static void Projection(BsonDocument projection)
    {
        foreach (BsonElement item in projection)
        {
            FieldPath(item.Name);
            if (!item.Value.IsBoolean && (!item.Value.IsNumeric || item.Value.ToDouble() is not (0 or 1)))
                throw MongoError.Unsupported("computed, positional or operator projection");
        }
    }

    public static long Integer(BsonValue value, string name, long minimum, long maximum = long.MaxValue)
    {
        if ((!value.IsInt32 && !value.IsInt64) || value.ToInt64() < minimum || value.ToInt64() > maximum)
            throw MongoError.Invalid($"{name} must be an integer in [{minimum}, {maximum}].");
        return value.ToInt64();
    }

    private static void Database(string database)
    {
        if (string.IsNullOrWhiteSpace(database) || database.Length > 63 ||
            database.IndexOfAny(['\0', '.', '/', '\\', ' ', '"', '$']) >= 0)
            throw MongoError.Invalid("Invalid database name.");
    }

    private static void Collection(BsonValue value)
    {
        if (!value.IsString || string.IsNullOrEmpty(value.AsString) ||
            value.AsString.IndexOfAny(['\0', '$']) >= 0 || value.AsString.Length > 120)
            throw MongoError.Invalid("Invalid or unsupported collection name.");
    }

    private static void CursorCollection(BsonValue value)
    {
        const string indexPrefix = "$cmd.listIndexes.";
        if (value.IsString && value.AsString.StartsWith(indexPrefix, StringComparison.Ordinal))
        {
            Collection(value.AsString[indexPrefix.Length..]);
            return;
        }
        if (value != "$cmd.listCollections") Collection(value);
    }

    private static void CommandCursor(BsonValue value)
    {
        BsonDocument cursor = Document(value, "cursor");
        Fields(cursor, "batchSize");
        if (cursor.Contains("batchSize")) Integer(cursor["batchSize"], "batchSize", 0, int.MaxValue);
    }

    private static void FieldPath(string path)
    {
        if (path.Split('.').Any(p => p.Length == 0 || p.StartsWith('$')) || path.Contains('\0'))
            throw MongoError.Unsupported("positional or invalid field paths");
    }

    private static void Payload(BsonDocument command)
    {
        if (!command.GetValue("payload", BsonNull.Value).IsBsonBinaryData)
            throw MongoError.Invalid("Authentication payload must be binary.");
    }

    private static BsonDocument Document(BsonValue value, string name) =>
        value.IsBsonDocument ? value.AsBsonDocument : throw MongoError.Invalid($"{name} must be a document.");
    private static BsonArray Array(BsonValue value, string name) =>
        value.IsBsonArray ? value.AsBsonArray : throw MongoError.Invalid($"{name} must be an array.");
}
