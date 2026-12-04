using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;

string Required(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Missing smoke-test setting {name}.");

try
{
    string host = Required("SMOKE_HOST");
    string? caPath = Environment.GetEnvironmentVariable("SMOKE_CA_PATH");
    using X509Certificate2? root = caPath is null ? null : X509CertificateLoader.LoadCertificateFromFile(caPath);
    MongoClientSettings settings = new()
    {
        Server = new MongoServerAddress("127.0.0.1", 27017),
        DirectConnection = true,
        RetryWrites = false,
        UseTls = true,
        Credential = new MongoCredential("SCRAM-SHA-1",
            new MongoInternalIdentity(Required("SMOKE_AUTH_DATABASE"), Required("SMOKE_USERNAME")),
            new PasswordEvidence(Required("SMOKE_PASSWORD"))),
        ServerSelectionTimeout = TimeSpan.FromSeconds(15),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        SocketTimeout = TimeSpan.FromSeconds(30),
        SslSettings = new SslSettings
        {
            ServerCertificateValidationCallback = (_, certificate, presentedChain, _) =>
            {
                if (certificate is not X509Certificate2 server || !server.MatchesHostname(host, allowCommonName: false))
                    return false;
                using X509Chain chain = new();
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                if (root is not null)
                {
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(root);
                }
                if (presentedChain is not null)
                    foreach (X509ChainElement element in presentedChain.ChainElements)
                        chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                return chain.Build(server);
            }
        }
    };
    using MongoClient client = new(settings);
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    IMongoDatabase database = client.GetDatabase(Required("SMOKE_DATABASE"));
    await database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: timeout.Token);
    BsonDocument info = await database.RunCommandAsync<BsonDocument>(
        new BsonDocument("buildInfo", 1), cancellationToken: timeout.Token);
    using var cursor = await database.GetCollection<BsonDocument>(Required("SMOKE_COLLECTION"))
        .FindAsync(new BsonDocument(), new FindOptions<BsonDocument> { Limit = 1, BatchSize = 1 }, timeout.Token);
    int count = (await cursor.ToListAsync(timeout.Token)).Count;
    Console.WriteLine(JsonSerializer.Serialize(new { sourceVersion = info["version"].AsString, documentsRead = count }));
    return 0;
}
catch (Exception error) when (error is MongoException or OperationCanceledException or TimeoutException or
    InvalidOperationException or CryptographicException or IOException)
{
    Console.Error.WriteLine($"Container smoke check failed ({error.GetType().Name}); check credentials, certificate trust/name, source permissions and connectivity.");
    return 1;
}
