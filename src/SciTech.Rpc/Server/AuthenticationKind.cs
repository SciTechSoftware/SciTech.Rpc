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

namespace SciTech.Rpc.Server
{
    /// <summary>
    /// Specifies how a connection to a server was authenticated.
    /// </summary>
    /// <seealso cref="EstablishedConnection.AuthenticationKind"/>
    public enum AuthenticationKind
    {
        /// <summary>
        /// The connection was not authenticated, e.g. an anonymous TCP connection or a named pipe connection. Also used
        /// by an <see cref="EstablishedConnection"/> created without an authentication kind.
        /// </summary>
        None,

        /// <summary>
        /// The connection was authenticated using TLS, e.g. <see cref="SslServerOptions"/> or HTTPS for a NetGrpc server.
        /// The server was authenticated by its certificate, and the client by its certificate if it presented one (see
        /// <see cref="EstablishedConnection.RemoteCertificate"/>).
        /// </summary>
        Tls,

        /// <summary>
        /// The connection was authenticated using Negotiate, i.e. Kerberos or NTLM (<c>NegotiateServerOptions</c>).
        /// The client is identified by <see cref="EstablishedConnection.User"/>.
        /// </summary>
        Negotiate,

        /// <summary>
        /// An in-process connection, which never leaves the process.
        /// </summary>
        Inproc,
    }
}
