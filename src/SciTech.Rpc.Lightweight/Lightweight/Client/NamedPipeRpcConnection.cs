#region Copyright notice and license
// Copyright (c) SciTech Software AB and contributors.
// All rights reserved.
//
// Licensed under the BSD 3-Clause License. 
// You may obtain a copy of the License at:
//
//     https://github.com/SciTechSoftware/SciTech.Rpc/blob/master/LICENSE
//
#endregion

using SciTech.Diagnostics;
using SciTech.Rpc.Client;
using SciTech.Rpc.Lightweight.Client.Internal;
using SciTech.Rpc.Lightweight.Internal;
using SciTech.Threading;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SciTech.Rpc.Lightweight.Client
{
    public class NamedPipeRpcConnection : LightweightRpcConnection
    {
        public NamedPipeRpcConnection(
            RpcConnectionInfo connectionInfo,
            IRpcClientOptions? options = null,
            LightweightOptions? lightweightOptions = null)
            : this(connectionInfo, options,
                  LightweightProxyGenerator.Default,
                  lightweightOptions)
        {
        }
        
        /// <summary>
        /// Initializes a new connection to the named pipe end point <paramref name="path"/>, with the
        /// <see cref="NamedPipeScope.Default"/> scope.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="path"/> contains '?' or '#'.</exception>
        public NamedPipeRpcConnection(
            string path,
            IRpcClientOptions? options = null,
            LightweightOptions? lightweightOptions = null)
            : this(path, NamedPipeScope.Default, options, lightweightOptions)
        {
        }

        /// <summary>
        /// Initializes a new connection to the named pipe end point <paramref name="path"/>, with the specified
        /// <paramref name="scope"/>, which must be the same as the scope of the end point.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="path"/> contains '?' or '#'.</exception>
        public NamedPipeRpcConnection(
            string path,
            NamedPipeScope scope,
            IRpcClientOptions? options = null,
            LightweightOptions? lightweightOptions = null)
            : this( 
                  new RpcConnectionInfo(PipeUri.CreateUri(path ?? throw new ArgumentNullException(nameof(path)), scope)),
                  options,
                  LightweightProxyGenerator.Default,
                  lightweightOptions)
        {
        }

        internal NamedPipeRpcConnection(
            RpcConnectionInfo connectionInfo,
            IRpcClientOptions? options,
            LightweightProxyGenerator proxyGenerator,
            LightweightOptions? lightweightOptions)
            : base(connectionInfo, options,
                  proxyGenerator,
                  lightweightOptions)
        {
            this.Scope = connectionInfo?.HostUrl is Uri url ? PipeUri.GetScope(url) : NamedPipeScope.Default;
        }


        public override bool IsEncrypted => false;

        public override bool IsMutuallyAuthenticated => false;

        public override bool IsSigned => false;

        /// <summary>
        /// Gets the scope of the named pipe end point, as specified by the "scope" query parameter of the end point URI.
        /// </summary>
        public NamedPipeScope Scope { get; }

        [EditorBrowsable(EditorBrowsableState.Never)]
        protected override async Task<IDuplexPipe> ConnectPipelineAsync(int sendMaxMessageSize, int receiveMaxMessageSize, CancellationToken cancellationToken)
        {
            // TODO: The URL should be parsed in RpConnectionInfo constructor .
            // If invalid an ArgumentException should be thrown there.

            if (this.ConnectionInfo.HostUrl is Uri url)
            {
#pragma warning disable CA2000 // Dispose objects before losing scope
                var lookupResult = PipeUri.LookupPipeName(url);
                string pipeName = lookupResult.PipeName;
                if( string.IsNullOrEmpty(pipeName ))
                {
                    throw new RpcCommunicationException(RpcCommunicationStatus.Unavailable, $"Failed to connect to named pipe at '{url}'");
                }

                var pipeOptions = System.IO.Pipes.PipeOptions.Asynchronous;
                var impersonationLevel = TokenImpersonationLevel.None;
                if (this.Scope != NamedPipeScope.Default)
                {
                    // Only lets the server identify the client, not impersonate it.
                    impersonationLevel = TokenImpersonationLevel.Identification;
                }
#if NET
                if (this.Scope == NamedPipeScope.CurrentUser && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // Verifies that the server runs as the current user. On Windows, the owner of the pipe is verified
                    // instead (see PipeLookupResult.RequiredOwner), the same way for all target frameworks.
                    pipeOptions |= System.IO.Pipes.PipeOptions.CurrentUserOnly;
                }
#endif

                NamedPipeClientStream? pipeClientStream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, pipeOptions, impersonationLevel);

                try
                {
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        await pipeClientStream.ConnectAsync(cancellationToken).ContextFree();
                    }
                    else
                    {
                        // On Unix, the pipe name is not looked up, so a missing end point is only detected when
                        // connecting, which is retried until the timeout. A listening Unix domain socket queues
                        // connection attempts, so a single attempt is enough.
                        try
                        {
                            await pipeClientStream.ConnectAsync(0, cancellationToken).ContextFree();
                        }
                        catch (TimeoutException x)
                        {
                            throw new RpcCommunicationException(RpcCommunicationStatus.Unavailable, $"Failed to connect to named pipe at '{url}'", x);
                        }
                    }

                    if (lookupResult.RequiredOwner is SecurityIdentifier requiredOwner && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        PipeUri.VerifyPipeOwner(pipeClientStream, requiredOwner, url);
                    }

                    //var sendOptions = new System.IO.Pipelines.PipeOptions(
                    //    pauseWriterThreshold: sendMaxMessageSize * 2, resumeWriterThreshold: sendMaxMessageSize,
                    //    readerScheduler: System.IO.Pipelines.PipeScheduler.Inline,
                    //    useSynchronizationContext: false);
                    //var receiveOptions = new System.IO.Pipelines.PipeOptions(
                    //    pauseWriterThreshold: receiveMaxMessageSize * 2, resumeWriterThreshold: receiveMaxMessageSize,
                    //    readerScheduler: System.IO.Pipelines.PipeScheduler.Inline,
                    //    useSynchronizationContext: false);

                    var connection = new StreamDuplexPipe(pipeClientStream);//, sendOptions, receiveOptions);

                    pipeClientStream = null;    // Prevent disposal

                    return connection;
                }
                finally
                {
                    if( pipeClientStream != null )
                    {
                        await pipeClientStream.DisposeAsync().ContextFree();
                    }
                }
#pragma warning restore CA2000 // Dispose objects before losing scope
            } else
            {
                throw new InvalidOperationException("Missing connection URL.");
            }
        }

        private static string GetComputerFromUrl(Uri url)
        {
            if( url.IsLoopback || string.IsNullOrEmpty(url.Host) || url.Host == "." )
            {
                return ".";
            }

            return url.Host;
        }
    }
}
