using NUnit.Framework;
using SciTech.Rpc.Client;
using SciTech.Rpc.Lightweight;
using SciTech.Rpc.Lightweight.Client;
using SciTech.Rpc.Lightweight.Internal;
using SciTech.Rpc.Lightweight.Server;
using SciTech.Rpc.Server;
using System;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
#if NET
using System.Runtime.Versioning;
#endif

namespace SciTech.Rpc.Tests.Lightweight
{
    /// <summary>
    /// Tests of <see cref="NamedPipeScope"/>. Tests that need an elevated process (or another process that can
    /// create global objects, e.g. a service) are in the "Elevated" category, and are ignored otherwise.
    /// </summary>
    public class NamedPipeScopeTests
    {
        private const string ElevatedCategory = "Elevated";

#if NET
        [SupportedOSPlatformGuard("windows")]
#endif
        private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        [TestCase(NamedPipeScope.Default)]
        [TestCase(NamedPipeScope.CurrentUser)]
        public async Task Call_Should_Succeed_WithSameScope(NamedPipeScope scope)
        {
            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, scope);

            await using var connection = new NamedPipeRpcConnection(pipeName, scope);
            Assert.AreEqual(scope, connection.Scope);

            var service = connection.GetServiceSingleton<ISimpleService>();
            Assert.AreEqual(5, await service.AddAsync(2, 3).DefaultTimeout());
        }

        [TestCase(NamedPipeScope.Default)]
        [TestCase(NamedPipeScope.CurrentUser)]
        public async Task Connect_Should_Fail_WithoutServer(NamedPipeScope scope)
        {
            await using var connection = new NamedPipeRpcConnection(CreatePipeName(), scope);
            var x = Assert.CatchAsync<RpcCommunicationException>(() => connection.ConnectAsync(CancellationToken.None).DefaultTimeout());
            Assert.AreEqual(RpcCommunicationStatus.Unavailable, x.Status);
        }

        [TestCase(NamedPipeScope.Default, NamedPipeScope.CurrentUser)]
        [TestCase(NamedPipeScope.CurrentUser, NamedPipeScope.Default)]
        public async Task Connect_Should_Fail_WithOtherScope(NamedPipeScope serverScope, NamedPipeScope clientScope)
        {
            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, serverScope);

            await using var connection = new NamedPipeRpcConnection(pipeName, clientScope);
            var x = Assert.CatchAsync<RpcCommunicationException>(() => connection.ConnectAsync(CancellationToken.None).DefaultTimeout());
            Assert.AreEqual(RpcCommunicationStatus.Unavailable, x.Status);
        }

        [Test]
        public void CurrentUserEndPoint_Should_OnlyBePublishedInLocalNamespace()
        {
            if (!IsWindows) throw new IgnoreException("Windows only.");

            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, NamedPipeScope.CurrentUser);

            string path = "/" + pipeName;
            Assert.Throws<System.IO.FileNotFoundException>(() => MemoryMappedFile.OpenExisting(PipeUri.CreateSharedMemoryName(path, true)).Dispose());
            Assert.Throws<System.IO.FileNotFoundException>(() => MemoryMappedFile.OpenExisting(PipeUri.CreateSharedMemoryName(path, false)).Dispose());

            string currentUserName = PipeUri.CreateCurrentUserSharedMemoryName(path);
            StringAssert.StartsWith(@"Local\", currentUserName);
            using var mappedFile = MemoryMappedFile.OpenExisting(currentUserName, MemoryMappedFileRights.Read | MemoryMappedFileRights.ReadPermissions);
        }

        [Test]
#if NET
        [SupportedOSPlatform("windows")]
#endif
        public void CurrentUserEndPoint_Should_OnlyGrantAccessToCurrentUser()
        {
            if (!IsWindows) throw new IgnoreException("Windows only.");

            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, NamedPipeScope.CurrentUser);

            using var identity = WindowsIdentity.GetCurrent();
            var userId = identity.User;
            var networkId = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);

            using var mappedFile = MemoryMappedFile.OpenExisting(
                PipeUri.CreateCurrentUserSharedMemoryName("/" + pipeName),
                MemoryMappedFileRights.Read | MemoryMappedFileRights.ReadPermissions);
            var mappedFileRules = PipeUri.GetMappedFileSecurity(mappedFile, AccessControlSections.Access)
                .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<AuthorizationRule>().ToList();
            AssertOnlyUserAllowed(mappedFileRules);

            var lookupResult = PipeUri.LookupPipeName(PipeUri.CreateUri(pipeName, NamedPipeScope.CurrentUser));
            Assert.AreEqual(PipeUri.GetCurrentDefaultOwner(), lookupResult.RequiredOwner);

            using var pipeStream = new NamedPipeClientStream(".", lookupResult.PipeName, PipeDirection.InOut);
            pipeStream.Connect(10000);
            var pipeSecurity = pipeStream.GetAccessControl();
            Assert.AreEqual(PipeUri.GetCurrentDefaultOwner(), pipeSecurity.GetOwner(typeof(SecurityIdentifier)));
            var pipeRules = pipeSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<AuthorizationRule>().ToList();
            AssertOnlyUserAllowed(pipeRules);

            void AssertOnlyUserAllowed(System.Collections.Generic.List<AuthorizationRule> rules)
            {
                foreach (var rule in rules)
                {
                    var accessType = ((AccessRule)rule).AccessControlType;
                    if (accessType == AccessControlType.Allow)
                    {
                        Assert.AreEqual(userId, rule.IdentityReference);
                    }
                    else
                    {
                        Assert.AreEqual(networkId, rule.IdentityReference);
                    }
                }

                Assert.IsTrue(rules.Any(r => r.IdentityReference.Equals(userId)));
            }
        }

        [Test]
#if NET
        [SupportedOSPlatform("windows")]
#endif
        public void VerifyPipeOwner_Should_Throw_ForOtherOwner()
        {
            if (!IsWindows) throw new IgnoreException("Windows only.");

            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, NamedPipeScope.CurrentUser);

            var uri = PipeUri.CreateUri(pipeName, NamedPipeScope.CurrentUser);
            var lookupResult = PipeUri.LookupPipeName(uri);
            using var pipeStream = new NamedPipeClientStream(".", lookupResult.PipeName, PipeDirection.InOut);
            pipeStream.Connect(10000);

            Assert.DoesNotThrow(() => PipeUri.VerifyPipeOwner(pipeStream, PipeUri.GetCurrentDefaultOwner(), uri));
            var x = Assert.Throws<RpcCommunicationException>(() => PipeUri.VerifyPipeOwner(pipeStream, new SecurityIdentifier(WellKnownSidType.WorldSid, null), uri));
            Assert.AreEqual(RpcCommunicationStatus.Unavailable, x.Status);
        }

        [Test]
        public void MachineEndPoint_Should_Fail_WithoutGlobalObjects()
        {
            string pipeName = CreatePipeName();
            if (IsWindows)
            {
                if (CanCreateGlobalObjects()) Assert.Ignore("The process can create global objects.");

                var x = Assert.Catch(() => CreateServer(pipeName, NamedPipeScope.Machine).Dispose());
                Assert.IsTrue(x is UnauthorizedAccessException || x.InnerException is UnauthorizedAccessException, x.ToString());
            }
            else
            {
                var x = Assert.Catch(() => CreateServer(pipeName, NamedPipeScope.Machine).Dispose());
                Assert.IsTrue(x is PlatformNotSupportedException || x.InnerException is PlatformNotSupportedException, x.ToString());
            }
        }

        [Test]
        public async Task MachineConnection_Should_NotFindLocalEndPoint()
        {
            if (!IsWindows) throw new IgnoreException("Windows only.");
            if (CanCreateGlobalObjects()) Assert.Ignore("A default end point would be published in the global namespace.");

            // A non-elevated default end point is published in the local namespace.
            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, NamedPipeScope.Default);

            await using var connection = new NamedPipeRpcConnection(pipeName, NamedPipeScope.Machine);
            var x = Assert.CatchAsync<RpcCommunicationException>(() => connection.ConnectAsync(CancellationToken.None).DefaultTimeout());
            Assert.AreEqual(RpcCommunicationStatus.Unavailable, x.Status);
        }

        [Test]
        [Category(ElevatedCategory)]
#if NET
        [SupportedOSPlatform("windows")]
#endif
        public async Task Call_Should_Succeed_WithMachineScope()
        {
            if (!IsWindows) throw new IgnoreException("Windows only.");
            if (!CanCreateGlobalObjects()) Assert.Ignore("The process cannot create global objects.");

            string pipeName = CreatePipeName();
            using var server = CreateServer(pipeName, NamedPipeScope.Machine);

            Assert.Throws<System.IO.FileNotFoundException>(() => MemoryMappedFile.OpenExisting(PipeUri.CreateSharedMemoryName("/" + pipeName, false)).Dispose());
            using (MemoryMappedFile.OpenExisting(PipeUri.CreateSharedMemoryName("/" + pipeName, true), MemoryMappedFileRights.Read)) { }

            await using var connection = new NamedPipeRpcConnection(pipeName, NamedPipeScope.Machine);
            var service = connection.GetServiceSingleton<ISimpleService>();
            Assert.AreEqual(5, await service.AddAsync(2, 3).DefaultTimeout());
        }

        [Test]
        [Category(ElevatedCategory)]
        public void CurrentUserEndPoint_Should_NotBeFound_ByDefaultEndPointInGlobalNamespace()
        {
            if (!IsWindows) throw new IgnoreException("Windows only.");
            if (!CanCreateGlobalObjects()) Assert.Ignore("The process cannot create global objects.");

            // An elevated default end point is published in the global namespace, and a current user end point with
            // the same name can be published at the same time.
            string pipeName = CreatePipeName();
            using var defaultServer = CreateServer(pipeName, NamedPipeScope.Default);
            using (MemoryMappedFile.OpenExisting(PipeUri.CreateSharedMemoryName("/" + pipeName, true), MemoryMappedFileRights.Read)) { }

            var lookupResult = PipeUri.LookupPipeName(PipeUri.CreateUri(pipeName, NamedPipeScope.CurrentUser));
            Assert.AreEqual("", lookupResult.PipeName);
        }

        [TestCase("lightweight.pipe://./test", NamedPipeScope.Default)]
        [TestCase("lightweight.pipe://./test?scope=default", NamedPipeScope.Default)]
        [TestCase("lightweight.pipe://./test?scope=machine", NamedPipeScope.Machine)]
        [TestCase("lightweight.pipe://./test?other=1&Scope=CurrentUser", NamedPipeScope.CurrentUser)]
        public void GetScope_Should_ParseQuery(string uri, NamedPipeScope expectedScope)
        {
            Assert.AreEqual(expectedScope, PipeUri.GetScope(new Uri(uri)));
            Assert.AreEqual(expectedScope, new NamedPipeRpcEndPoint(new Uri(uri)).Scope);
        }

        [TestCase("lightweight.pipe://./test?scope=")]
        [TestCase("lightweight.pipe://./test?scope=1")]
        [TestCase("lightweight.pipe://./test?scope=global")]
        public void InvalidScope_Should_Throw(string uri)
        {
            Assert.Throws<ArgumentException>(() => new NamedPipeRpcEndPoint(new Uri(uri)));
            Assert.Throws<ArgumentException>(() => new NamedPipeRpcConnection(new RpcConnectionInfo(new Uri(uri))));
        }

        /// <summary>
        /// A query or fragment delimiter in the name would change or remove the scope of the URI.
        /// </summary>
        [TestCase("app#instance", NamedPipeScope.CurrentUser)]
        [TestCase("app?scope=default", NamedPipeScope.CurrentUser)]
        [TestCase("app?scope=currentuser", NamedPipeScope.Default)]
        public void PipeName_Should_RejectQueryAndFragment(string pipeName, NamedPipeScope scope)
        {
            Assert.Throws<ArgumentException>(() => new NamedPipeRpcEndPoint(pipeName, scope));
            Assert.Throws<ArgumentException>(() => new NamedPipeRpcConnection(pipeName, scope));
            Assert.Throws<ArgumentException>(() => new NamedPipeRpcEndPoint(pipeName));
            Assert.Throws<ArgumentException>(() => new NamedPipeRpcConnection(pipeName));
        }

        [TestCase(NamedPipeScope.Default)]
        [TestCase(NamedPipeScope.Machine)]
        [TestCase(NamedPipeScope.CurrentUser)]
        public void ConnectionInfo_Should_KeepScope(NamedPipeScope scope)
        {
            var endPoint = new NamedPipeRpcEndPoint("test", scope);
            Assert.AreEqual(scope, endPoint.Scope);

            var connectionInfo = endPoint.GetConnectionInfo(RpcServerId.NewId());
            Assert.AreEqual(scope, PipeUri.GetScope(connectionInfo.HostUrl!));

            var connection = (NamedPipeRpcConnection)new LightweightConnectionProvider().CreateChannel(connectionInfo, null);
            Assert.AreEqual(scope, connection.Scope);
        }

        private static bool CanCreateGlobalObjects()
        {
            try
            {
                using (MemoryMappedFile.CreateNew($"Global\\{Guid.NewGuid()}", 16)) { }
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static string CreatePipeName() => $"{TestEndPoints.PipeName}.Scope.{Guid.NewGuid():N}";

        private static LightweightRpcServer CreateServer(string pipeName, NamedPipeScope scope)
        {
            var server = new LightweightRpcServer();
            try
            {
                server.AddEndPoint(new NamedPipeRpcEndPoint(pipeName, scope));
                server.PublishSingleton<ISimpleService>(new TestSimpleServiceImpl());
                server.Start();
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }
    }
}
