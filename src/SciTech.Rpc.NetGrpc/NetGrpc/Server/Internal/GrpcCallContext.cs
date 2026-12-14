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

using Grpc.Core;
using SciTech.Collections;
using SciTech.Rpc.Server;
using SciTech.Rpc.Server.Internal;
using System;
using System.Collections.Immutable;
using System.Net;
using System.Security.Principal;
using System.Threading;

namespace SciTech.Rpc.NetGrpc.Server.Internal
{
    internal class GrpcCallContext : IRpcServerContext, IRpcServerContextBuilder
    {
        private readonly ServerCallContext callContext;

        private EstablishedConnection? establishedConnection;

        internal GrpcCallContext(ServerCallContext callContext)
        {
            this.callContext = callContext;
        }

        public CancellationToken CancellationToken => this.callContext.CancellationToken;

        public IPrincipal? User { get; set; }

        public EstablishedConnection? EstablishedConnection => this.establishedConnection ??= CreateEstablishedConnection(this.callContext);

        public string? GetHeaderString(string key)
        {
            var metadata = this.callContext.RequestHeaders;
            for (int i = 0; i < metadata.Count; i++)
            {
                var entry = metadata[i];
                // gRPC metadata keys are case-insensitive (and normalized to lower case).
                if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Value;
                }
            }

            return null;
        }


        public ImmutableArray<byte> GetBinaryHeader(string key)
        {
            var metadata = this.callContext.RequestHeaders;
            for (int i = 0; i < metadata.Count; i++)
            {
                var entry = metadata[i];
                // gRPC metadata keys are case-insensitive (and normalized to lower case).
                if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.ValueBytes.ToImmutableArray();
                }
            }

            return default;
        }

        private static EstablishedConnection? CreateEstablishedConnection(ServerCallContext callContext)
        {
            Microsoft.AspNetCore.Http.HttpContext httpContext;
            try
            {
                httpContext = callContext.GetHttpContext();
            }
            catch (InvalidOperationException)
            {
                // Not an ASP.NET Core call, e.g. a call context created by a test.
                return null;
            }

            var connection = httpContext.Connection;
            bool isHttps = httpContext.Request.IsHttps;
            var clientCertificate = isHttps ? connection.ClientCertificate : null;
            string? remoteName = connection.RemoteIpAddress is IPAddress remoteAddress
                ? new IPEndPoint(remoteAddress, connection.RemotePort).ToString()
                : null;

            // The client certificate has been validated according to the HTTPS configuration of the server,
            // e.g. Kestrel. The server has no IRpcServerEndPoint, since its end points are configured in ASP.NET Core.
            return new EstablishedConnection(
                user: null,
                remoteName: remoteName,
                endPoint: null,
                authenticationKind: isHttps ? AuthenticationKind.Tls : AuthenticationKind.None,
                remoteCertificate: clientCertificate,
                isMutuallyAuthenticated: clientCertificate != null,
                isEncrypted: isHttps,
                isSigned: isHttps,
                headers: null);
        }
    }
}
