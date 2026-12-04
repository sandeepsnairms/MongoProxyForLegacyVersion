using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;

namespace LegacyMongoProxy;

public sealed record CursorRoute(BackendConnection Backend, Principal? Principal, string Database, string Collection);

public sealed class CursorRegistry(ProxyOptions options, ILogger logger)
{
    private readonly ConcurrentDictionary<long, CursorRoute> _routes = new();
    public int Count => _routes.Count;

    public void EnsureCapacity(BackendConnection backend)
    {
        if (_routes.Values.Count(r => ReferenceEquals(r.Backend, backend)) >= options.MaxCursorsPerConnection)
            throw new MongoError(125, "ExceededMemoryLimit", "Cursor limit exceeded; close existing cursors.");
    }

    public CursorRoute Resolve(long id, Principal? principal, string database, string collection)
    {
        if (!_routes.TryGetValue(id, out CursorRoute? route) || route.Principal != principal ||
            route.Database != database || route.Collection != collection)
            throw new MongoError(43, "CursorNotFound", "Cursor is unavailable for this authenticated identity and namespace.");
        return route;
    }

    public void Track(BsonDocument reply, CursorRoute route, long previous = 0)
    {
        if (!Wire.IsOk(reply))
        {
            if (previous != 0 && reply.GetValue("code", 0) == 43) _routes.TryRemove(previous, out _);
            return;
        }
        if (!reply.TryGetValue("cursor", out BsonValue? cursorValue) || !cursorValue.IsBsonDocument)
            throw MongoError.Invalid("Backend omitted cursor response.");
        BsonDocument cursor = cursorValue.AsBsonDocument;
        long id = cursor["id"].ToInt64();
        if (cursor["ns"] != route.Database + "." + route.Collection)
            throw MongoError.Invalid("Backend cursor namespace mismatch.");
        if (previous != 0 && previous != id) _routes.TryRemove(previous, out _);
        if (id == 0) return;
        if (!_routes.TryAdd(id, route) && _routes.TryGetValue(id, out CursorRoute? existing) && existing != route)
            throw MongoError.Invalid("Backend reused an active cursor ID.");
    }

    public void ForgetKilled(BsonDocument response)
    {
        if (!Wire.IsOk(response)) return;
        foreach (string field in new[] { "cursorsKilled", "cursorsNotFound", "cursorsUnknown" })
            if (response.TryGetValue(field, out BsonValue? values) && values.IsBsonArray)
                foreach (BsonValue value in values.AsBsonArray)
                {
                    long id = value.ToInt64();
                    if (field != "cursorsUnknown" ||
                        (_routes.TryGetValue(id, out CursorRoute? route) && route.Backend.Capabilities.BackendWireVersion < 4))
                        _routes.TryRemove(id, out _);
                }
    }

    public async Task CleanupAsync(BackendConnection backend)
    {
        await backend.BeginCloseAsync();
        var owned = _routes.Where(kv => ReferenceEquals(kv.Value.Backend, backend)).ToArray();
        foreach (var group in owned.GroupBy(kv => (kv.Value.Database, kv.Value.Collection)))
        {
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                BsonDocument response = await backend.ExecuteAsync(group.Key.Database, new BsonDocument
                {
                    { "killCursors", group.Key.Collection }, { "cursors", new BsonArray(group.Select(kv => (BsonValue)new BsonInt64(kv.Key))) }
                }, timeout.Token, cleanup: true);
                if (!Wire.IsOk(response)) logger.LogWarning("Backend rejected disconnect cursor cleanup with code {Code}", response.GetValue("code", -1).ToString());
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or MongoError or System.Net.Sockets.SocketException)
            {
                logger.LogWarning("Cursor cleanup failed ({ErrorType}); backend cursor timeout remains the safety net", ex.GetType().Name);
            }
            finally
            {
                foreach (var pair in group) _routes.TryRemove(pair.Key, out _);
            }
        }
    }
}
