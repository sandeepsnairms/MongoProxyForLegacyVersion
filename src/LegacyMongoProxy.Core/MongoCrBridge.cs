using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;

namespace LegacyMongoProxy;

internal sealed class MongoCrBridge : IDisposable
{
    private byte[]? _storedKey;
    private byte[]? _serverKey;
    private string? _first;
    private string? _challenge;
    private string? _nonce;
    private MongoCrCredential? _credential;
    private bool _proved;
    private const int Iterations = 10000;

    public async Task<BsonDocument> ExecuteAsync(BsonDocument command, Principal principal,
        ProxyOptions options, BackendConnection backend, CancellationToken token)
    {
        byte[] payload = command["payload"].AsBsonBinaryData.Bytes;
        if (payload.Length > 8192) throw MongoError.Invalid("SCRAM payload exceeds the bridge limit.");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(payload); }
        catch (DecoderFallbackException) { throw MongoError.Invalid("Invalid SCRAM UTF-8."); }
        if (command.GetElement(0).Name == "saslStart")
        {
            Dispose();
            _proved = false;
            _credential = options.MongoCrCredentials.SingleOrDefault(c =>
                c.Database == principal.Database && c.Username == principal.Username);
            if (_credential is null) return Failure();
            int separator = text.IndexOf(',', 5);
            if (!text.StartsWith("n,,n=", StringComparison.Ordinal) || separator < 0 ||
                !text[(separator + 1)..].StartsWith("r=", StringComparison.Ordinal))
                throw MongoError.Invalid("Invalid SCRAM client-first message.");
            string clientNonce = text[(separator + 3)..];
            if (clientNonce.Length is < 1 or > 512 || clientNonce.Any(c => c < 33 || c > 126 || c == ','))
                throw MongoError.Invalid("Invalid SCRAM nonce.");
            _first = text[3..];
            _nonce = clientNonce + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            _challenge = $"r={_nonce},s={Convert.ToBase64String(salt)},i={Iterations}";
            byte[] salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(PasswordDigest(_credential)),
                salt, Iterations, HashAlgorithmName.SHA1, 20);
            byte[] clientKey = HMACSHA1.HashData(salted, "Client Key"u8);
            _storedKey = SHA1.HashData(clientKey);
            _serverKey = HMACSHA1.HashData(salted, "Server Key"u8);
            CryptographicOperations.ZeroMemory(salted);
            CryptographicOperations.ZeroMemory(clientKey);
            return Reply(_challenge, false);
        }
        if (_proved)
        {
            if (payload.Length != 0) return Failure();
            _proved = false;
            return Reply("", true);
        }
        if (_storedKey is null || _serverKey is null || _credential is null) return Failure();
        string prefix = $"c=biws,r={_nonce}";
        if (!text.StartsWith(prefix + ",p=", StringComparison.Ordinal)) return Failure();
        byte[] proof;
        try { proof = Convert.FromBase64String(text[(prefix.Length + 3)..]); }
        catch (FormatException) { return Failure(); }
        if (proof.Length != 20) return Failure();
        byte[] message = Encoding.UTF8.GetBytes($"{_first},{_challenge},{prefix}");
        byte[] signature = HMACSHA1.HashData(_storedKey, message);
        byte[] candidate = new byte[20];
        for (int i = 0; i < candidate.Length; i++) candidate[i] = (byte)(proof[i] ^ signature[i]);
        byte[] recovered = SHA1.HashData(candidate);
        bool valid = CryptographicOperations.FixedTimeEquals(_storedKey, recovered);
        CryptographicOperations.ZeroMemory(candidate);
        CryptographicOperations.ZeroMemory(proof);
        CryptographicOperations.ZeroMemory(recovered);
        if (!valid) return Failure();
        string serverSignature = Convert.ToBase64String(HMACSHA1.HashData(_serverKey, message));
        BsonDocument nonceReply = await backend.ExecuteAsync(principal.Database, new BsonDocument("getnonce", 1), token);
        if (!Wire.IsOk(nonceReply)) { Dispose(); return nonceReply; }
        if (!nonceReply.TryGetValue("nonce", out BsonValue? nonce) || !nonce.IsString)
            throw MongoError.Invalid("Backend omitted the MONGODB-CR nonce.");
        string key = Convert.ToHexStringLower(MD5.HashData(
            Encoding.UTF8.GetBytes(nonce.AsString + principal.Username + PasswordDigest(_credential))));
        BsonDocument authenticated = await backend.ExecuteAsync(principal.Database, new BsonDocument
        {
            { "authenticate", 1 }, { "user", principal.Username }, { "nonce", nonce }, { "key", key }
        }, token);
        Dispose();
        if (!Wire.IsOk(authenticated)) return authenticated;
        _proved = true;
        return Reply("v=" + serverSignature, false);
    }

    private static string PasswordDigest(MongoCrCredential credential) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(
            credential.Username + ":mongo:" + credential.Password)));

    private static BsonDocument Reply(string payload, bool done) => new()
    {
        { "ok", 1.0 }, { "conversationId", 1 }, { "done", done },
        { "payload", new BsonBinaryData(Encoding.UTF8.GetBytes(payload)) }
    };

    private BsonDocument Failure()
    {
        Dispose();
        _proved = false;
        return new MongoError(18, "AuthenticationFailed", "Authentication failed.").ToDocument();
    }

    public void Dispose()
    {
        if (_storedKey is not null) CryptographicOperations.ZeroMemory(_storedKey);
        if (_serverKey is not null) CryptographicOperations.ZeroMemory(_serverKey);
        _storedKey = _serverKey = null;
        _credential = null;
        _first = _challenge = _nonce = null;
    }
}
