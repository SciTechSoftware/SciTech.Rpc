#region Copyright notice and license

// Copyright (c) SciTech Software AB and contributors.
// All rights reserved.
//
// Licensed under the BSD 3-Clause License.
// You may obtain a copy of the License at:
//
//     https://github.com/SciTechSoftware/SciTech.Rpc/blob/master/LICENSE
//

#endregion Copyright notice and license

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace SciTech.Rpc.Server
{
    /// <summary>
    /// Provides information about an established connection to a server, e.g. how it was authenticated.
    /// </summary>
    /// <seealso cref="IRpcServerContext.EstablishedConnection"/>
    public class EstablishedConnection
    {
        public static readonly EstablishedConnection Empty = new EstablishedConnection(null, null, null, null, null, null);

        /// <summary>
        /// Initializes a new instance of an <see cref="EstablishedConnection"/>, with the <see cref="AuthenticationKind"/>
        /// <see cref="Server.AuthenticationKind.None"/> and no <see cref="RemoteCertificate"/>.
        /// </summary>
        public EstablishedConnection(IPrincipal? user, string? remoteName, bool? isMutuallyAuthenticated, bool? isEncrypted, bool? isSigned, IReadOnlyCollection<KeyValuePair<string, ImmutableArray<byte>>>? headers)
            : this(user, remoteName, null, AuthenticationKind.None, null, isMutuallyAuthenticated, isEncrypted, isSigned, headers)
        {
        }

        public EstablishedConnection(
            IPrincipal? user, string? remoteName, IRpcServerEndPoint? endPoint,
            AuthenticationKind authenticationKind, X509Certificate2? remoteCertificate,
            bool? isMutuallyAuthenticated, bool? isEncrypted, bool? isSigned,
            IReadOnlyCollection<KeyValuePair<string, ImmutableArray<byte>>>? headers)
        {
            this.User = user;
            this.RemoteName = remoteName;
            this.EndPoint = endPoint;
            this.AuthenticationKind = authenticationKind;
            this.RemoteCertificate = remoteCertificate;
            this.IsMutuallyAuthenticated = isMutuallyAuthenticated;
            this.IsEncrypted = isEncrypted;
            this.IsSigned = isSigned;
            this.Headers = headers;
        }

        public IPrincipal? User { get; }

        public string? RemoteName { get; }

        /// <summary>
        /// Gets the end point that the connection was established through, e.g. to restrict a service to a local named
        /// pipe end point of a server that also has a TCP end point. <c>null</c> if not available, e.g. for a NetGrpc
        /// server, whose end points are configured in ASP.NET Core.
        /// </summary>
        public IRpcServerEndPoint? EndPoint { get; }

        /// <summary>
        /// Gets how the connection was authenticated.
        /// </summary>
        public AuthenticationKind AuthenticationKind { get; }

        /// <summary>
        /// Gets the certificate that the client presented, if the connection was authenticated using
        /// <see cref="Server.AuthenticationKind.Tls"/>; otherwise <c>null</c>.
        /// </summary>
        /// <remarks>
        /// The certificate passed the validation of the server: the default validation, or the
        /// <see cref="SslServerOptions.RemoteCertificateValidationCallback"/> if one is specified. For a NetGrpc server,
        /// it is validated according to the HTTPS configuration of the ASP.NET Core server, e.g. Kestrel. Check e.g. its
        /// subject or enhanced key usage to decide what kind of client it identifies.
        /// </remarks>
        public X509Certificate2? RemoteCertificate { get; }

        /// <summary>
        /// Gets whether both the client and the server were authenticated, or <c>null</c> if unknown. The meaning
        /// depends on the <see cref="AuthenticationKind"/>:
        /// <list type="bullet">
        /// <item><description><see cref="Server.AuthenticationKind.Tls"/>: the client presented a certificate that passed
        /// the validation of the server (see <see cref="RemoteCertificate"/>).</description></item>
        /// <item><description><see cref="Server.AuthenticationKind.Negotiate"/>: Kerberos was used, so the client also
        /// authenticated the server. The client decides this, e.g. by specifying the service principal name of the
        /// server as target name. It says nothing about a client certificate; the client is identified by
        /// <see cref="User"/>.</description></item>
        /// <item><description><see cref="Server.AuthenticationKind.Inproc"/>: as specified when the in-process
        /// connection was created.</description></item>
        /// </list>
        /// Never use it on its own to decide that a caller is trusted; check the <see cref="AuthenticationKind"/> as well.
        /// </summary>
        public bool? IsMutuallyAuthenticated { get; }

        public bool? IsEncrypted { get; }

        public bool? IsSigned { get; }

        public IReadOnlyCollection<KeyValuePair<string, ImmutableArray<byte>>>? Headers { get; }
    }

}
