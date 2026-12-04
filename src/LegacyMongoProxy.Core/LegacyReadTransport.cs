using MongoDB.Bson;

namespace LegacyMongoProxy;

internal sealed class LegacyReadTransport
{
    private sealed class Cursor(string ns, string outputNamespace, long remaining, bool collections = false)
    {
        public string Namespace { get; } = ns;
        public string OutputNamespace { get; } = outputNamespace;
        public long Remaining { get; set; } = remaining;
        public long BackendId { get; set; }
        public Queue<BsonValue> Pending { get; } = new();
        public bool Collections { get; } = collections;
    }

    private static long _cursorId = long.MaxValue;
    private readonly Dictionary<long, Cursor> _cursors = new();

    public async Task<BsonDocument> ExecuteAsync(string database, BsonDocument command, int wire,
        Func<byte[], bool, CancellationToken, Task<WireFrame?>> exchange, Func<int> nextId,
        Func<string, BsonDocument, CancellationToken, Task<BsonDocument>> executeCommand, CancellationToken token)
    {
        string name = command.GetElement(0).Name;
        if (name == "killCursors")
        {
            BsonArray unknown = new();
            List<long> backendIds = [];
            foreach (BsonValue value in command["cursors"].AsBsonArray)
            {
                if (_cursors.Remove(value.ToInt64(), out Cursor? cursor) && cursor.BackendId != 0)
                    backendIds.Add(cursor.BackendId);
                unknown.Add(value);
            }
            if (backendIds.Count > 0) await KillAsync(backendIds.ToArray());
            // OP_KILL_CURSORS is one-way: do not claim server-confirmed deletion.
            return new() { { "ok", 1.0 }, { "cursorsUnknown", unknown },
                { "cursorsKilled", new BsonArray() }, { "cursorsNotFound", new BsonArray() },
                { "cursorsAlive", new BsonArray() } };
        }

        Cursor state;
        long id = 0;
        bool first = name != "getMore";
        bool singleBatch = false;
        int size;
        if (!first)
        {
            id = command[name].ToInt64();
            if (!_cursors.TryGetValue(id, out state!) ||
                state.OutputNamespace != database + "." + command["collection"].AsString)
                throw new MongoError(43, "CursorNotFound", "Legacy cursor is unavailable for this namespace.");
            size = command.GetValue("batchSize", 101).ToInt32();
        }
        else if (name == "aggregate" || (wire == 3 && name is "listCollections" or "listIndexes"))
        {
            BsonDocument native = await executeCommand(database, command, token);
            if (!Wire.IsOk(native)) return native;
            BsonDocument cursor = native["cursor"].AsBsonDocument;
            long backendId = cursor["id"].ToInt64();
            if (backendId != 0)
            {
                id = Interlocked.Decrement(ref _cursorId);
                _cursors.Add(id, new(cursor["ns"].AsString, cursor["ns"].AsString, long.MaxValue) { BackendId = backendId });
                cursor["id"] = new BsonInt64(id);
            }
            return native;
        }
        else
        {
            string collection;
            BsonDocument filter;
            BsonDocument? projection = null;
            string output;
            bool collections = name == "listCollections";
            if (name == "find")
            {
                collection = command[name].AsString;
                filter = command.GetValue("filter", new BsonDocument()).AsBsonDocument;
                if (command.TryGetValue("projection", out BsonValue? fields)) projection = fields.AsBsonDocument;
                output = collection;
                singleBatch = command.GetValue("singleBatch", false).AsBoolean;
                size = command.GetValue("batchSize", 101).ToInt32();
            }
            else if (collections)
            {
                collection = "system.namespaces";
                filter = new("name", new BsonRegularExpression("^" + System.Text.RegularExpressions.Regex.Escape(database + ".") + "[^$]+$"));
                if (command.TryGetValue("filter", out BsonValue? value) && value.AsBsonDocument.ElementCount != 0)
                {
                    BsonDocument requested = value.AsBsonDocument;
                    if (requested.ElementCount != 1 || !requested.TryGetValue("name", out BsonValue? match) || !match.IsString)
                        throw MongoError.Unsupported("MongoDB 2.6 listCollections filters other than exact name equality");
                    filter = new("$and", new BsonArray { filter, new BsonDocument("name", database + "." + match.AsString) });
                }
                output = "$cmd.listCollections";
                size = command.GetValue("cursor", new BsonDocument()).AsBsonDocument.GetValue("batchSize", 101).ToInt32();
            }
            else
            {
                collection = "system.indexes";
                string target = command["listIndexes"].AsString;
                // Unlike a system.indexes query, listIndexes must distinguish a missing collection.
                BsonDocument stats = await executeCommand(database, new BsonDocument("collStats", target), token);
                if (!Wire.IsOk(stats)) return stats;
                filter = new("ns", database + "." + target);
                output = "$cmd.listIndexes." + target;
                size = command.GetValue("cursor", new BsonDocument()).AsBsonDocument.GetValue("batchSize", 101).ToInt32();
            }
            long limit = command.GetValue("limit", 0).ToInt64();
            state = new(database + "." + collection, database + "." + output,
                limit == 0 ? long.MaxValue : limit, collections);
            BsonDocument query = new("$query", filter);
            if (command.TryGetValue("sort", out BsonValue? sort)) query["$orderby"] = sort;
            // OP_QUERY numberToReturn=1 closes the cursor. Fetch two and buffer the spare.
            int requestSize = (int)Math.Min(Math.Max(size, 2), Math.Min(state.Remaining == 1 ? 2 : state.Remaining, int.MaxValue));
            int skip = command.GetValue("skip", 0).ToInt32();
            QueryBatch batch = Wire.ParseQueryReply((await exchange(
                Wire.CollectionQuery(state.Namespace, query, projection, skip, requestSize, nextId()), true, token))!);
            if (batch.Error is not null) return batch.Error;
            state.BackendId = batch.CursorId;
            foreach (BsonValue document in batch.Documents) state.Pending.Enqueue(document);
        }

        if (!first && state.Pending.Count == 0 && state.BackendId != 0)
        {
            QueryBatch batch = Wire.ParseQueryReply((await exchange(Wire.GetMore(state.Namespace, state.BackendId,
                (int)Math.Min(size, state.Remaining), nextId()), true, token))!);
            if (batch.Error is not null)
            {
                _cursors.Remove(id);
                return batch.Error;
            }
            state.BackendId = batch.CursorId;
            foreach (BsonValue document in batch.Documents) state.Pending.Enqueue(document);
        }
        BsonArray documents = new();
        while (documents.Count < size && state.Remaining > 0 && state.Pending.TryDequeue(out BsonValue? document))
        {
            if (state.Collections)
            {
                BsonDocument metadata = document.AsBsonDocument;
                string prefix = database + ".";
                if (!metadata["name"].AsString.StartsWith(prefix, StringComparison.Ordinal))
                    throw MongoError.Invalid("Invalid legacy collection namespace.");
                metadata["name"] = metadata["name"].AsString[prefix.Length..];
                if (!metadata.Contains("options")) metadata["options"] = new BsonDocument();
            }
            documents.Add(document);
            state.Remaining--;
        }
        bool done = singleBatch || state.Remaining == 0 || (state.BackendId == 0 && state.Pending.Count == 0);
        if (done)
        {
            if (state.BackendId != 0) await KillAsync([state.BackendId]);
            if (id != 0) _cursors.Remove(id);
            id = 0;
        }
        else if (first)
        {
            id = Interlocked.Decrement(ref _cursorId);
            _cursors.Add(id, state);
        }
        return new() { { "ok", 1.0 }, { "cursor", new BsonDocument
        {
            { "id", new BsonInt64(id) }, { "ns", state.OutputNamespace },
            { first ? "firstBatch" : "nextBatch", documents }
        } } };

        async Task KillAsync(long[] ids) =>
            await exchange(Wire.KillCursors(ids, nextId()), false, token);
    }
}
