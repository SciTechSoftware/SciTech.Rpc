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

namespace SciTech.Rpc.Lightweight
{
    /// <summary>
    /// Specifies which processes can find and connect to a named pipe end point. The scope is part of the end point
    /// URI, e.g. <c>lightweight.pipe://./name?scope=currentuser</c>, and the server and the client must use the same
    /// scope.
    /// </summary>
    public enum NamedPipeScope
    {
        /// <summary>
        /// The end point can be used by any process on the machine. On Windows, it is published machine wide if the
        /// server process can create global objects (e.g. an elevated process or a service), otherwise in the Windows
        /// session of the server. A client looks for a machine wide end point first, then for one in its own session.
        /// </summary>
        Default,

        /// <summary>
        /// The end point is published machine wide, and can be used by any process on the machine. The server process
        /// must be allowed to create global objects (e.g. an elevated process or a service), and a client only looks
        /// for a machine wide end point. The client verifies that the pipe is owned by the same account as the
        /// published end point. Only supported on Windows.
        /// </summary>
        Machine,

        /// <summary>
        /// The end point can only be used by processes of the current user. On Windows, it is also restricted to the
        /// current Windows session and to processes with the same integrity level, so an elevated and a non-elevated
        /// process of the same user don't find or connect to each other. The client verifies that the pipe server runs
        /// as the same user. On other platforms, the end point is restricted to processes with the same effective user
        /// id, in any session.
        /// </summary>
        CurrentUser,
    }
}
