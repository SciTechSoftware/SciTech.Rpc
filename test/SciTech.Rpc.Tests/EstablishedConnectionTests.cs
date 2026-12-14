using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using SciTech.Rpc.Client;
using SciTech.Rpc.Lightweight.Client;
using SciTech.Rpc.Lightweight.Server;
using SciTech.Rpc.Serialization;
using SciTech.Rpc.Server;
using SciTech.Rpc.Server.Internal;
using SciTech.Threading;
using System;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace SciTech.Rpc.Tests
{
    [RpcService]
    public interface IEstablishedConnectionService
    {
        Task<bool> CaptureConnectionAsync();
    }

    /// <summary>
    /// Captures the <see cref="EstablishedConnection"/> of the latest call.
    /// </summary>
    public class EstablishedConnectionServiceImpl : IEstablishedConnectionService
    {
        private readonly IRpcContextAccessor contextAccessor = new RpcContextAccessor();

        public EstablishedConnection? Connection { get; private set; }

        public Task<bool> CaptureConnectionAsync()
        {
            this.Connection = this.contextAccessor.RpcContext?.EstablishedConnection;
            return Task.FromResult(this.Connection != null);
        }
    }

    [TestFixture(RpcConnectionType.LightweightInproc)]
    [TestFixture(RpcConnectionType.LightweightTcp)]
    [TestFixture(RpcConnectionType.LightweightSslTcp)]
    [TestFixture(RpcConnectionType.LightweightNamedPipe)]
#if NET
    [TestFixture(RpcConnectionType.NetGrpc)]
#endif
    public class EstablishedConnectionTests : ClientServerTestsBase
    {
        public EstablishedConnectionTests(RpcConnectionType connectionType)
            : base(new ProtobufRpcSerializer(), connectionType)
        {
        }

        [Test]
        public async Task EstablishedConnection_Should_DescribeConnection()
        {
            var builder = new RpcServiceDefinitionsBuilder();
            builder.RegisterService<IEstablishedConnectionService>();

            var (server, connection) = this.CreateServerAndConnection(builder, configureServices: s => s.AddRpcContextAccessor());
            var serviceImpl = new EstablishedConnectionServiceImpl();
            using var publishedService = server.ServicePublisher.PublishSingleton<IEstablishedConnectionService>(serviceImpl);
            try
            {
                server.Start();

                var service = connection.GetServiceSingleton<IEstablishedConnectionService>();
                Assert.IsTrue(await service.CaptureConnectionAsync().DefaultTimeout());

                var establishedConnection = serviceImpl.Connection!;
                Assert.IsNull(establishedConnection.RemoteCertificate);

                switch (this.ConnectionType)
                {
                    case RpcConnectionType.LightweightInproc:
                        Assert.AreEqual(AuthenticationKind.Inproc, establishedConnection.AuthenticationKind);
                        Assert.IsInstanceOf<InprocRpcEndPoint>(establishedConnection.EndPoint);
                        Assert.AreEqual(false, establishedConnection.IsMutuallyAuthenticated);
                        break;
                    case RpcConnectionType.LightweightTcp:
                        Assert.AreEqual(AuthenticationKind.None, establishedConnection.AuthenticationKind);
                        Assert.IsInstanceOf<TcpRpcEndPoint>(establishedConnection.EndPoint);
                        Assert.IsNotNull(establishedConnection.RemoteName);
                        Assert.AreEqual(false, establishedConnection.IsMutuallyAuthenticated);
                        Assert.AreEqual(false, establishedConnection.IsEncrypted);
                        break;
                    case RpcConnectionType.LightweightSslTcp:
                        Assert.AreEqual(AuthenticationKind.Tls, establishedConnection.AuthenticationKind);
                        Assert.IsInstanceOf<TcpRpcEndPoint>(establishedConnection.EndPoint);
                        Assert.IsNotNull(establishedConnection.RemoteName);
                        // No client certificate.
                        Assert.AreEqual(false, establishedConnection.IsMutuallyAuthenticated);
                        Assert.AreEqual(true, establishedConnection.IsEncrypted);
                        break;
                    case RpcConnectionType.LightweightNamedPipe:
                        Assert.AreEqual(AuthenticationKind.None, establishedConnection.AuthenticationKind);
                        Assert.IsInstanceOf<NamedPipeRpcEndPoint>(establishedConnection.EndPoint);
                        Assert.AreEqual(false, establishedConnection.IsMutuallyAuthenticated);
                        break;
                    case RpcConnectionType.NetGrpc:
                        // The NetGrpc test server uses HTTPS, without client certificates.
                        Assert.AreEqual(AuthenticationKind.Tls, establishedConnection.AuthenticationKind);
                        Assert.IsNull(establishedConnection.EndPoint);
                        Assert.IsNotNull(establishedConnection.RemoteName);
                        Assert.AreEqual(false, establishedConnection.IsMutuallyAuthenticated);
                        Assert.AreEqual(true, establishedConnection.IsEncrypted);
                        break;
                    default:
                        throw new NotSupportedException(this.ConnectionType.ToString());
                }
            }
            finally
            {
                await server.ShutdownAsync();
            }
        }
    }

    /// <summary>
    /// Tests of the <see cref="EstablishedConnection"/> of authenticated TCP connections.
    /// </summary>
    public class EstablishedConnectionAuthenticationTests
    {
        [Test]
        public async Task TlsClientCertificate_Should_BeAvailable()
        {
            using var clientCertificate = CreateClientCertificate();

            var serverOptions = new SslServerOptions(TestCertificates.ServerCertificate)
            {
                ClientCertificateRequired = true,
                // Just for testing! Accept any client certificate.
                RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) => certificate != null,
            };

            var clientOptions = new SslClientOptions
            {
                // Just for testing! Allow any server certificate.
                RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) => true,
            };
            clientOptions.ClientCertificates.Add(clientCertificate);
#if NETFRAMEWORK
            // The .NET Framework client only sends a certificate issued by an issuer that the server accepts.
            clientOptions.LocalCertificateSelectionCallback = (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) => localCertificates[0];
#endif

            var captured = await ConnectAndCaptureAsync(serverOptions, clientOptions);

            Assert.IsTrue(captured.IsClientMutuallyAuthenticated);
            var establishedConnection = captured.Connection;
            Assert.AreEqual(AuthenticationKind.Tls, establishedConnection.AuthenticationKind);
            Assert.AreEqual(true, establishedConnection.IsMutuallyAuthenticated);
            Assert.AreEqual(clientCertificate.Thumbprint, establishedConnection.RemoteCertificate?.Thumbprint);
            Assert.IsInstanceOf<TcpRpcEndPoint>(establishedConnection.EndPoint);
        }

        [Test]
        public async Task Negotiate_Should_IdentifyUser()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows only.");

            var captured = await ConnectAndCaptureAsync(new NegotiateServerOptions(), new NegotiateClientOptions());

            var establishedConnection = captured.Connection;
            Assert.AreEqual(AuthenticationKind.Negotiate, establishedConnection.AuthenticationKind);
            Assert.IsNull(establishedConnection.RemoteCertificate);
            Assert.IsNotNull(establishedConnection.User);
            // Without a target name, Kerberos is not used, so the client doesn't authenticate the server.
            Assert.AreEqual(false, establishedConnection.IsMutuallyAuthenticated);
            Assert.AreEqual(captured.IsClientMutuallyAuthenticated, establishedConnection.IsMutuallyAuthenticated);
        }

        /// <summary>
        /// A Kerberos connection is mutually authenticated, but has no client certificate. Requires a domain joined
        /// machine with access to a KDC, otherwise ignored.
        /// </summary>
        [Test]
        public async Task Kerberos_Should_BeMutuallyAuthenticated_WithoutCertificate()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Assert.Ignore("Windows only.");

            string hostName = Dns.GetHostEntry("").HostName;
            var clientOptions = new NegotiateClientOptions { TargetName = $"HOST/{hostName}" };

            var captured = await ConnectAndCaptureAsync(new NegotiateServerOptions(), clientOptions);
            if (!captured.IsClientMutuallyAuthenticated)
            {
                Assert.Ignore("Kerberos not available.");
            }

            var establishedConnection = captured.Connection;
            Assert.AreEqual(AuthenticationKind.Negotiate, establishedConnection.AuthenticationKind);
            Assert.AreEqual(true, establishedConnection.IsMutuallyAuthenticated);
            Assert.IsNull(establishedConnection.RemoteCertificate);
        }

        private static async Task<CapturedConnection> ConnectAndCaptureAsync(AuthenticationServerOptions serverOptions, AuthenticationClientOptions clientOptions)
        {
            var serviceImpl = new EstablishedConnectionServiceImpl();
            var server = new LightweightRpcServer(new ServiceCollection().AddRpcContextAccessor().BuildServiceProvider());
            try
            {
                server.AddEndPoint(new TcpRpcEndPoint("127.0.0.1", TestEndPoints.AuthenticationTcpPort, false, serverOptions));
                using var publishedService = server.PublishSingleton<IEstablishedConnectionService>(serviceImpl);
                server.Start();

                var connection = new TcpRpcConnection(new RpcConnectionInfo(new Uri($"lightweight.tcp://127.0.0.1:{TestEndPoints.AuthenticationTcpPort}")), clientOptions);
                try
                {
                    await connection.ConnectAsync(CancellationToken.None).DefaultTimeout();
                    var service = connection.GetServiceSingleton<IEstablishedConnectionService>();
                    Assert.IsTrue(await service.CaptureConnectionAsync().DefaultTimeout());
                    return new CapturedConnection(serviceImpl.Connection!, connection.IsMutuallyAuthenticated);
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            }
            finally
            {
                await server.ShutdownAsync().ContextFree();
            }
        }

        private sealed class CapturedConnection
        {
            internal CapturedConnection(EstablishedConnection connection, bool isClientMutuallyAuthenticated)
            {
                this.Connection = connection;
                this.IsClientMutuallyAuthenticated = isClientMutuallyAuthenticated;
            }

            internal EstablishedConnection Connection { get; }

            internal bool IsClientMutuallyAuthenticated { get; }
        }

        private static X509Certificate2 CreateClientCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=SciTech.Rpc.Tests client", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));    // Client authentication
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

            // SslStream on Windows can't use an ephemeral key, so the certificate is exported and imported again.
            byte[] pfx = certificate.Export(X509ContentType.Pfx, "");
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadPkcs12(pfx, "");
#else
            return new X509Certificate2(pfx, "");
#endif
        }
    }
}
