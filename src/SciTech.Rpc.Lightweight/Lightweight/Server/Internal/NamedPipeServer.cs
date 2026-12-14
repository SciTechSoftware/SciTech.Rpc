#region Copyright notice and license
// Copyright (c) SciTech Software AB and contributors.
// All rights reserved.
//
// Licensed under the BSD 3-Clause License. 
// You may obtain a copy of the License at:
//
//     https://github.com/SciTechSoftware/SciTech.Rpc/blob/master/LICENSE
//

// Based on Pipelines.Sockets.Unofficial.SocketServer (https://github.com/mgravell/Pipelines.Sockets.Unofficial)
//
// Copyright (c) 2018 Marc Gravell
// Licensed under the MIT license. See LICENSE.txt file in the project root for full license information.
#endregion

using SciTech.Diagnostics;
using SciTech.Rpc.Lightweight.Internal;
using SciTech.Threading;
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SciTech.Rpc.Lightweight.Server.Internal
{
    /// <summary>
    /// A named pipe server, inspired by the "Pipelines.Unofficial.SocketServer" implementation.
    /// </summary>
    internal abstract class NamedPipeServer : IAsyncDisposable
    {
        private readonly Action<object?> RunClientAsync;

#pragma warning disable CA2213  // Disposable fields should be disposed
        // TODO: Try to dispose safely.
        private CancellationTokenSource? listenerCts;
#pragma warning restore CA2213  // Disposable fields should be disposed

        private PipeNameHolder? pipeNameHolder;

        private Uri serverUri;

        private readonly NamedPipeScope scope;

        [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Cleanup")]
        protected NamedPipeServer(Uri serverUri)
        {
            this.serverUri = serverUri;
            this.scope = PipeUri.GetScope(serverUri);

            this.RunClientAsync = async oClient =>
            {
                if (oClient is ClientConnection client)
                {
                    try
                    {
                        await this.OnClientConnectedAsync(in client).ContextFree();
                        try { client.Transport.Input.Complete(); } catch { }
                        try { client.Transport.Output.Complete(); } catch { }
                    }
                    catch (Exception ex)
                    {
                        try { client.Transport.Input.Complete(ex); } catch { }
                        try { client.Transport.Output.Complete(ex); } catch { }
                        this.OnClientFaulted(in client, ex);
                    }
                    finally
                    {
                        if (client.Transport is IDisposable d)
                        {
                            try { d.Dispose(); } catch { }
                        }
                    }
                }
            };
        }

        public string PipeName => this.pipeNameHolder?.PipeName ?? "";


        /// <summary>
        /// Start listening as a server
        /// </summary>
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Transferred ownership")]
        [SuppressMessage("Reliability", "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed", Justification = "Transferred ownership")]
        public void Listen(int listenBacklog = -1)
        {
            if (this.pipeNameHolder != null) throw new InvalidOperationException("Server is already running");

            var pipeNameHolder = PipeUri.CreatePipeName(this.serverUri);
            string pipeName = pipeNameHolder.PipeName;
            NamedPipeServerStream? firstPipeServerStream = null;
            try
            {
                firstPipeServerStream = CreatePipeServerStream(pipeName, listenBacklog, this.scope, true);
                // The pipe name is only published once the pipe exists, so that no other process can create
                // a pipe with the same name.
                pipeNameHolder.Publish();
            }
            catch
            {
                firstPipeServerStream?.Dispose();
                pipeNameHolder.Dispose();
                throw;
            }

            this.pipeNameHolder = pipeNameHolder;
            this.listenerCts = new CancellationTokenSource();
            var cancellationToken = this.listenerCts.Token;
            var listenerPipeServerStream = firstPipeServerStream;
            Task.Run(() => this.ListenForConnectionsAsync(pipeNameHolder, listenerPipeServerStream, listenBacklog, cancellationToken)).Forget();

            this.OnStarted();
        }

        public void Stop()
        {
            this.pipeNameHolder?.Dispose();
            this.pipeNameHolder = null;

            this.listenerCts?.Cancel();
            this.listenerCts = null;
        }

        /// <summary>
        /// Invoked when a new client connects
        /// </summary>
        protected abstract Task OnClientConnectedAsync(in ClientConnection client);

        /// <summary>
        /// Invoked when a client has faulted
        /// </summary>
        protected virtual void OnClientFaulted(in ClientConnection client, Exception exception) { }

        /// <summary>
        /// Invoked when the server has faulted
        /// </summary>
        protected virtual void OnServerFaulted(Exception exception) { }

        /// <summary>
        /// Invoked when the server starts
        /// </summary>
        protected virtual void OnStarted() { }

        /// <summary>
        /// Creates an instance of the pipe.
        /// </summary>
        /// <param name="isFirstInstance"><c>true</c> if this is the first instance, which determines the security of the
        /// pipe.</param>
        private static NamedPipeServerStream CreatePipeServerStream(string pipeName, int listenBacklog, NamedPipeScope scope, bool isFirstInstance)
        {
            NamedPipeServerStream? pipeServerStream;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var pipeSecurity = scope == NamedPipeScope.CurrentUser ? CreateCurrentUserSecurity() : CreateDefaultSecurity();

                // An elevated (or otherwise higher integrity level) current user pipe gets a mandatory label with its
                // integrity level, so that processes with a lower integrity level can't connect, even though they run
                // as the same user. Setting the label requires WRITE_OWNER access.
                SecurityIdentifier? integrityLevel = null;
                if (scope == NamedPipeScope.CurrentUser && isFirstInstance)
                {
                    var currentIntegrityLevel = NativeMethods.GetCurrentIntegrityLevel();
                    if (NativeMethods.GetIntegrityLevelRid(currentIntegrityLevel) > NativeMethods.MediumIntegrityLevelRid)
                    {
                        integrityLevel = currentIntegrityLevel;
                    }
                }

                var additionalAccessRights = integrityLevel != null ? PipeAccessRights.TakeOwnership : 0;
#if NET
                pipeServerStream = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, listenBacklog, PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous,0,0,pipeSecurity, HandleInheritability.None, additionalAccessRights);
#else
                pipeServerStream = new NamedPipeServerStream(pipeName, PipeDirection.InOut, listenBacklog,
                    PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous,
                    0, 0,
                    pipeSecurity, HandleInheritability.None, additionalAccessRights);
#endif
                if (integrityLevel != null)
                {
                    try
                    {
                        // The label belongs to the pipe, so it also applies to later instances.
                        NativeMethods.SetMandatoryLabel(pipeServerStream.SafePipeHandle, integrityLevel);
                    }
                    catch
                    {
                        pipeServerStream.Dispose();
                        throw;
                    }
                }
            }
            else
            {
                var options = System.IO.Pipes.PipeOptions.Asynchronous;
#if NET
                if (scope == NamedPipeScope.CurrentUser)
                {
                    // Restricts the pipe to the current user, and verifies the user of connecting clients.
                    options |= System.IO.Pipes.PipeOptions.CurrentUserOnly;
                }
#endif
                pipeServerStream = new NamedPipeServerStream(pipeName, PipeDirection.InOut, listenBacklog, PipeTransmissionMode.Byte, options);
            }

            return pipeServerStream;
        }

        /// <summary>
        /// Creates the security of a <see cref="NamedPipeScope.CurrentUser"/> pipe, which only the current user can access.
        /// </summary>
#if NET
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
        private static PipeSecurity CreateCurrentUserSecurity()
        {
            var sec = new PipeSecurity();
            // Deny network access
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            using var identity = WindowsIdentity.GetCurrent();
            var userId = identity.User ?? throw new InvalidOperationException("The current process has no user.");
            sec.AddAccessRule(new PipeAccessRule(userId, PipeAccessRights.FullControl, AccessControlType.Allow));
            return sec;
        }

#if NET
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
        private static PipeSecurity CreateDefaultSecurity()
        {
            var sec = new PipeSecurity();
            // Deny network access
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            // Allow everyone on the machine to connect
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            // The current user should have full control.
            if (WindowsIdentity.GetCurrent().User is SecurityIdentifier userId)
            {
                sec.AddAccessRule(new PipeAccessRule(userId, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            return sec;
        }


        ValueTask IAsyncDisposable.DisposeAsync()
        {
            this.Stop();
            return default;
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types")]
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Transferred ownership")]
        private async Task ListenForConnectionsAsync(PipeNameHolder pipeNameHolder, NamedPipeServerStream firstPipeServerStream, int listenBacklog, CancellationToken cancellationToken)
        {
            string pipeName = pipeNameHolder.PipeName;
            NamedPipeServerStream? pipeServerStream = firstPipeServerStream;
            try
            {
                Debug.Assert(!string.IsNullOrEmpty(pipeName));

                while (!cancellationToken.IsCancellationRequested)
                {
                    await pipeServerStream.WaitForConnectionAsync(cancellationToken).ContextFree();

                    var pipe = new StreamDuplexPipe(pipeServerStream);//, sendOptions, receiveOptions);
                    pipeServerStream = null;
                    try
                    {
                        // The next instance is created before the connected one is passed on (and can be closed).
                        // As long as an instance of the pipe exists, no other process can create a pipe with the
                        // same name.
                        pipeServerStream = CreatePipeServerStream(pipeName, listenBacklog, this.scope, false);
                    }
                    catch
                    {
                        // The pipe disappears when the connected instance is closed, so its name must not stay published.
                        pipeNameHolder.Dispose();
                        throw;
                    }
                    finally
                    {
                        PipeScheduler.ThreadPool.Schedule(this.RunClientAsync, new ClientConnection(pipe));
                    }
                }
            }
            catch (Exception ex)
            {
                // The listening instance is disposed below, so the pipe name must not stay published.
                pipeNameHolder.Dispose();
                this.OnServerFaulted(ex);
            }
            finally
            {
                if (pipeServerStream != null)
                {
                    try { await pipeServerStream.DisposeAsync().ContextFree(); } catch { }
                }
            }
        }

        /// <summary>
        /// The state of a client connection
        /// </summary>
        protected readonly struct ClientConnection
        {
            internal ClientConnection(IDuplexPipe transport)
            {
                this.Transport = transport;
            }

            /// <summary>
            /// The transport to use for this connection
            /// </summary>
            public IDuplexPipe Transport { get; }
        }
    }
}
