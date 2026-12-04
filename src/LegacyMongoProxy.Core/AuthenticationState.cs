using System.Text;
using MongoDB.Bson;

namespace LegacyMongoProxy;

public sealed record Principal(string Database, string Username);

public sealed class AuthenticationState
{
    public Principal? Principal { get; private set; }
    private Principal? _pending;
    private long? _conversation;
    internal Principal? PendingPrincipal => _pending;

    public void Before(string database, BsonDocument command)
    {
        string name = command.GetElement(0).Name;
        if (name == "saslStart")
        {
            if (Principal is not null || _pending is not null)
                throw MongoError.Unsupported("multiple credentials or overlapping authentication conversations");
            string text;
            try { text = new UTF8Encoding(false, true).GetString(command["payload"].AsBsonBinaryData.Bytes); }
            catch (DecoderFallbackException) { throw MongoError.Invalid("Invalid SCRAM UTF-8."); }
            if (!text.StartsWith("n,,n=", StringComparison.Ordinal))
                throw MongoError.Unsupported("SCRAM channel binding or authorization identities");
            int end = text.IndexOf(',', 5);
            if (end < 0) throw MongoError.Invalid("Invalid SCRAM client-first message.");
            string encoded = text[5..end];
            for (int i = 0; i < encoded.Length; i++)
                if (encoded[i] == '=')
                {
                    if (i + 2 >= encoded.Length || encoded.Substring(i, 3) is not ("=2C" or "=3D"))
                        throw MongoError.Invalid("Invalid SCRAM username escape.");
                    i += 2;
                }
            string username = encoded.Replace("=2C", ",", StringComparison.Ordinal).Replace("=3D", "=", StringComparison.Ordinal);
            _pending = new(database, username);
        }
        else if (_pending is null || _pending.Database != database ||
            _conversation != command["conversationId"].ToInt64())
            throw MongoError.Invalid("No matching SCRAM conversation on this connection.");
    }

    public void After(BsonDocument reply)
    {
        if (!Wire.IsOk(reply))
        {
            _pending = null;
            _conversation = null;
            return;
        }
        _conversation = reply["conversationId"].ToInt64();
        if (reply.GetValue("done", false).ToBoolean())
        {
            Principal = _pending;
            _pending = null;
            _conversation = null;
        }
    }
}
