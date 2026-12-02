using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LegacyMongoProxy;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using Xunit;

namespace LegacyMongoProxy.Tests;

public sealed class TransportTests
{
    [Theory]
    [InlineData("true", true)]
    [InlineData("'1'", true)]
    [InlineData("'2'", true)]
    [InlineData("true", false)]
    [InlineData("'1'", false)]
    [InlineData("'2'", false)]
    public async Task BackpressureAdvertisementDoesNotBlockOrReachLegacyBackend(string value, bool legacy)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(async () =>
        {
            using TcpClient peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using NetworkStream stream = peer.GetStream();
            for (int i = 0; i < 2; i++)
            {
                WireFrame request = (await Wire.ReadAsync(stream, 1024, timeout.Token))!;
                Assert.Equal(Wire.OpQuery, request.OpCode);
                Assert.Equal(new BsonDocument("isMaster", 1), Wire.ParseRequest(request).Command);
                await stream.WriteAsync(Wire.Reply(new BsonDocument
                {
                    { "ok", 1.0 }, { "ismaster", true }, { "maxWireVersion", 5 }
                }, i + 1, request.RequestId, true), timeout.Token);
            }
        });
        await using ProxyServer proxy = new(new ProxyOptions
        {
            ListenPort = 0, BackendPort = ((IPEndPoint)listener.LocalEndpoint).Port
        }, NullLogger.Instance);
        proxy.Start();
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port, timeout.Token);
        await using NetworkStream frontend = client.GetStream();
        BsonDocument handshake = BsonDocument.Parse($"{{isMaster:1,helloOk:true,backpressure:{value}}}");
        byte[] bytes;
        if (legacy) bytes = Wire.Query("admin", handshake, 42);
        else
        {
            handshake["$db"] = "admin";
            bytes = Wire.Message(handshake, 42);
        }
        await frontend.WriteAsync(bytes, timeout.Token);
        WireFrame reply = (await Wire.ReadAsync(frontend, 1024, timeout.Token))!;
        Assert.Equal(42, reply.ResponseTo);
        BsonDocument hello = Wire.ParseReply(reply);
        Assert.True(Wire.IsOk(hello));
        Assert.False(hello.Contains("backpressure"));
        Assert.False(hello.Contains("errorLabels"));
        await server;
    }

    [Fact]
    public async Task CorrelationFailurePoisonsBackendConnection()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(async () =>
        {
            using TcpClient peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using NetworkStream stream = peer.GetStream();
            WireFrame discovery = (await Wire.ReadAsync(stream, 1024, timeout.Token))!;
            Assert.Equal(Wire.OpQuery, discovery.OpCode);
            await stream.WriteAsync(Wire.Reply(new BsonDocument
            {
                { "ok", 1.0 }, { "ismaster", true }, { "maxWireVersion", 4 }
            }, 1, discovery.RequestId, true), timeout.Token);
            WireFrame request = (await Wire.ReadAsync(stream, 1024, timeout.Token))!;
            await stream.WriteAsync(Wire.Reply(new BsonDocument("ok", 1), 2, request.RequestId + 1, true), timeout.Token);
        });
        await using BackendConnection backend = await BackendConnection.ConnectAsync(new ProxyOptions
        {
            BackendPort = ((IPEndPoint)listener.LocalEndpoint).Port
        }, timeout.Token);
        MongoError correlation = await Assert.ThrowsAsync<MongoError>(() =>
            backend.ExecuteAsync("admin", new BsonDocument("ping", 1), timeout.Token));
        Assert.Contains("correlation", correlation.Message);
        MongoError poisoned = await Assert.ThrowsAsync<MongoError>(() =>
            backend.ExecuteAsync("admin", new BsonDocument("ping", 1), timeout.Token));
        Assert.Equal(6, poisoned.Code);
        await server;
    }

    [Fact]
    public async Task FrontendTlsRequiresTrustAndAcceptsValidHostname()
    {
        using X509Certificate2 certificate = CreateCertificate();
        string path = Path.Combine(Path.GetTempPath(), $"legacy-proxy-test-{Guid.NewGuid():N}.pfx");
        try
        {
            await File.WriteAllBytesAsync(path, certificate.Export(X509ContentType.Pfx));
            await using ProxyServer proxy = new(new ProxyOptions
            {
                ListenPort = 0, FrontendCertificatePath = path
            }, NullLogger.Instance);
            proxy.Start();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            using (TcpClient untrusted = new())
            {
                await untrusted.ConnectAsync("127.0.0.1", proxy.Port, timeout.Token);
                await using SslStream tls = new(untrusted.GetStream());
                await Assert.ThrowsAsync<AuthenticationException>(() => tls.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions { TargetHost = "localhost" }, timeout.Token));
            }
            using TcpClient trusted = new();
            await trusted.ConnectAsync("127.0.0.1", proxy.Port, timeout.Token);
            await using SslStream validTls = new(trusted.GetStream());
            X509ChainPolicy policy = new()
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            policy.CustomTrustStore.Add(certificate);
            await validTls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost", CertificateChainPolicy = policy
            }, timeout.Token);
            Assert.True(validTls.IsAuthenticated);
            Assert.True(validTls.IsEncrypted);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task BackendTlsNeverAcceptsUntrustedCertificate()
    {
        using X509Certificate2 certificate = CreateCertificate();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Task server = Task.Run(async () =>
        {
            using TcpClient peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using SslStream stream = new(peer.GetStream());
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate
                }, timeout.Token);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                // The client is expected to reject this test-only, untrusted certificate.
            }
        });
        await Assert.ThrowsAsync<AuthenticationException>(() => BackendConnection.ConnectAsync(new ProxyOptions
        {
            BackendHost = "localhost", BackendPort = ((IPEndPoint)listener.LocalEndpoint).Port, BackendTls = true
        }, timeout.Token));
        await server;
    }

    private static X509Certificate2 CreateCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
