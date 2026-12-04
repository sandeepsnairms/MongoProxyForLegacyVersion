namespace LegacyMongoProxy;

public sealed class ProxyOptions
{
    public string ListenAddress { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; } = 27017;
    public string BackendHost { get; set; } = "127.0.0.1";
    public int BackendPort { get; set; } = 27018;
    public int MaxFrameBytes { get; set; } = 32 * 1024 * 1024;
    public int MaxConnections { get; set; } = 64;
    public int MaxCursorsPerConnection { get; set; } = 128;
    public int ConnectTimeoutSeconds { get; set; } = 10;
    public int OperationTimeoutSeconds { get; set; } = 30;
    public int IdleTimeoutSeconds { get; set; } = 600;
    public string? FrontendCertificatePath { get; set; }
    public string? FrontendCertificatePassword { get; set; }
    public bool BackendTls { get; set; }
    public string? BackendTlsServerName { get; set; }
    public List<MongoCrCredential> MongoCrCredentials { get; set; } = [];

    public void Validate()
    {
        if (!System.Net.IPAddress.TryParse(ListenAddress, out _) ||
            ListenPort is < 0 or > 65535 || BackendPort is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(BackendHost) ||
            MaxFrameBytes is < Wire.MaxBsonBytes + 1024 or > 48 * 1024 * 1024 ||
            MaxConnections is < 1 or > 1024 || MaxCursorsPerConnection is < 1 or > 10000 ||
            ConnectTimeoutSeconds is < 1 or > 300 || OperationTimeoutSeconds is < 1 or > 3600 ||
            IdleTimeoutSeconds is < 1 or > 86400)
            throw new InvalidOperationException("Invalid Proxy configuration; check endpoints, resource limits and timeouts.");
        if (MongoCrCredentials.Count > 64 || MongoCrCredentials.Any(c =>
            string.IsNullOrEmpty(c.Username) || string.IsNullOrEmpty(c.Password) ||
            string.IsNullOrWhiteSpace(c.Database) || c.Database.Length > 63 ||
            c.Database.IndexOfAny(['\0', '.', '/', '\\', ' ', '"', '$']) >= 0) ||
            MongoCrCredentials.Select(c => (c.Database, c.Username)).Distinct().Count() != MongoCrCredentials.Count)
            throw new InvalidOperationException("MongoCrCredentials requires unique database/username entries with nonempty passwords.");
        if (MongoCrCredentials.Count != 0 &&
            !System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(ListenAddress)) &&
            FrontendCertificatePath is null)
            throw new InvalidOperationException("The MONGODB-CR bridge requires frontend TLS unless bound to loopback.");
    }
}

public sealed class MongoCrCredential
{
    public string Database { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}
