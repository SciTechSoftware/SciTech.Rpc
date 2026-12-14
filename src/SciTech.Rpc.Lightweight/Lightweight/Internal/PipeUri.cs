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

using SciTech.Rpc.Client;
using SciTech.Text;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
#if !NETFRAMEWORK
    using Microsoft.Win32.SafeHandles;
#if NET
        using System.Runtime.Versioning;
    #endif
#endif

namespace SciTech.Rpc.Lightweight.Internal
{
    /// <summary>
    /// Disposable wrapper for a pipe name that is stored in a memory mapped file.
    /// </summary>
    internal class PipeNameHolder : IDisposable
    {
        private readonly Guid pipeGuid;

        private MemoryMappedFile? mappedFile;

        internal PipeNameHolder(MemoryMappedFile mappedFile, Guid pipeGuid)
        {
            this.mappedFile = mappedFile;
            this.pipeGuid = pipeGuid;
            this.PipeName = pipeGuid.ToString();
        }

        internal PipeNameHolder(string pipeName)
        {
            this.PipeName = pipeName;
        }

        internal string PipeName { get; private set; }

        /// <summary>
        /// Withdraws the published pipe name. May be called more than once, and concurrently, e.g. by the server when
        /// it stops and by its listener when it fails.
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref this.mappedFile, null)?.Dispose();
            this.PipeName = "";
        }

        /// <summary>
        /// Makes the pipe name available to clients. Must be called after the first instance of the pipe has been
        /// created, so that no other process can create a pipe with the published name.
        /// </summary>
        internal void Publish()
        {
            if (this.mappedFile != null)
            {
                PipeUri.StorePipeName(this.mappedFile, this.pipeGuid);
            }
        }
    }

    /// <summary>
    /// The result of <see cref="PipeUri.LookupPipeName(Uri)"/>.
    /// </summary>
    internal readonly struct PipeLookupResult
    {
        internal PipeLookupResult(string pipeName, SecurityIdentifier? requiredOwner)
        {
            this.PipeName = pipeName;
            this.RequiredOwner = requiredOwner;
        }

        /// <summary>
        /// Gets the name of the pipe, or an empty string if no end point was found.
        /// </summary>
        internal string PipeName { get; }

        /// <summary>
        /// Gets the owner that the pipe must have, or <c>null</c> if the owner is not verified.
        /// </summary>
        internal SecurityIdentifier? RequiredOwner { get; }
    }

    /// <summary>
    /// Helper class to retrieve the pipe name for a named pipe binding. Inspired by the WCF NamedPipeBinding implementation.
    /// </summary>
    internal static class PipeUri
    {
        private const string ScopeQueryKey = "scope";

        private static readonly char[] KeyValueSeparator = { '=' };

        private static readonly char[] QueryAndFragmentDelimiters = { '?', '#' };

        internal static PipeNameHolder CreatePipeName(Uri uri)
        {
            string path = uri.AbsolutePath;
            var scope = GetScope(uri);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // On Windows, a unique pipe name is created and stored in a memory mapped file.
                // This prevents remote machines from connecting to the pipe (by hiding the name).
                MemoryMappedFile mappedFile = scope switch
                {
                    NamedPipeScope.Machine => CreateMachineMappedFile(uri, path),
                    NamedPipeScope.CurrentUser => CreateCurrentUserMappedFile(uri, path),
                    _ => CreateDefaultMappedFile(uri, path),
                };

                return new PipeNameHolder(mappedFile, Guid.NewGuid());
            }
            else
            {
                // On Unix pipes are always local, so we can just use the shared name directly (and memory mapped
                // files cannot be named)
                return new PipeNameHolder(CreateUnixPipeName(path, scope));
            }
        }

        internal static string CreateSharedMemoryName(string absolutePath, bool? useGlobal)
        {
            byte[] hash;
#if NET
            hash = SHA256.HashData(Encoding.UTF8.GetBytes(absolutePath));
#else
            using (var hashAlgorithm = SHA256.Create())
            {
                hash = hashAlgorithm.ComputeHash(Encoding.UTF8.GetBytes(absolutePath));
            }
#endif

            var scheme = WellKnownRpcSchemes.LightweightPipe;
            // Cannot use Convert.ToBase64String, since it may include invalid file name chars.
            string sharedMemoryName = $"{scheme}.{Base32Encoder.Default.Encode(hash)}";

            if (useGlobal != null && Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                return useGlobal.Value ? $"Global\\{sharedMemoryName}" : $"Local\\{sharedMemoryName}";
            }

            return sharedMemoryName;
        }

        /// <summary>
        /// Creates a named pipe URI for <paramref name="pipeName"/> with the specified <paramref name="scope"/>.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="pipeName"/> contains a query or fragment delimiter, which
        /// would change or remove the scope of the URI.</exception>
        internal static Uri CreateUri(string pipeName, NamedPipeScope scope)
        {
            if (pipeName.IndexOfAny(QueryAndFragmentDelimiters) >= 0)
            {
                throw new ArgumentException($"The named pipe name '{pipeName}' must not contain '?' or '#'.", nameof(pipeName));
            }

            string query = scope switch
            {
                NamedPipeScope.Default => "",
                NamedPipeScope.Machine => $"?{ScopeQueryKey}=machine",
                NamedPipeScope.CurrentUser => $"?{ScopeQueryKey}=currentuser",
                _ => throw new ArgumentOutOfRangeException(nameof(scope)),
            };

            return new Uri($"{WellKnownRpcSchemes.LightweightPipe}://./{pipeName}{query}");
        }

        /// <summary>
        /// Gets the <see cref="NamedPipeScope"/> specified by the "scope" query parameter of <paramref name="uri"/>.
        /// </summary>
        /// <exception cref="ArgumentException">The scope is not valid.</exception>
        internal static NamedPipeScope GetScope(Uri uri)
        {
            string query = uri.Query;
            if (query.Length > 1)
            {
                foreach (string parameter in query.Substring(1).Split('&'))
                {
                    string[] keyValue = parameter.Split(KeyValueSeparator, 2);
                    if (!string.Equals(Uri.UnescapeDataString(keyValue[0]), ScopeQueryKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string value = keyValue.Length > 1 ? Uri.UnescapeDataString(keyValue[1]) : "";
                    return value.ToUpperInvariant() switch
                    {
                        "DEFAULT" => NamedPipeScope.Default,
                        "MACHINE" => NamedPipeScope.Machine,
                        "CURRENTUSER" => NamedPipeScope.CurrentUser,
                        _ => throw new ArgumentException($"Invalid named pipe scope '{value}' in '{uri}'.", nameof(uri)),
                    };
                }
            }

            return NamedPipeScope.Default;
        }

        // UWP support not yet implemented.
        // internal const string PipeLocalPrefix = @"\\.\pipe\Local\";

        /// <summary>
        /// Looks up the pipe name for the  specified <paramref name="uri"/>. The pipe name is expected
        /// to be stored (by the server) in a memory mapped file with a name created by <see cref="CreateSharedMemoryName(string, bool?)"/> .
        /// Currently this implementation will not support UWP apps on Windows.
        /// </summary>
        /// <param name="uri"></param>
        /// <returns>The pipe name, and the owner that the pipe must have.</returns>
        internal static PipeLookupResult LookupPipeName(Uri uri)
        {
            var path = uri.AbsolutePath;
            var scope = GetScope(uri);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Note, GetPipeName will return an empty string if name cannot be retrieved, but
                // since the memory mapped file exists that's probably just a race condition, so
                // it doesn't make sense to try other memory mapped file names.
                switch (scope)
                {
                    case NamedPipeScope.Machine:
                        {
                            // The pipe must be owned by the same account as the memory mapped file. Only privileged
                            // processes can create global objects, so this prevents other processes from providing the pipe.
                            using var sharedMemory = TryOpenMappedFile(CreateSharedMemoryName(path, true), MemoryMappedFileRights.Read | MemoryMappedFileRights.ReadPermissions);
                            return sharedMemory != null
                                ? new PipeLookupResult(GetPipeName(sharedMemory), GetOwner(sharedMemory))
                                : new PipeLookupResult("", null);
                        }
                    case NamedPipeScope.CurrentUser:
                        {
                            using var sharedMemory = TryOpenMappedFile(CreateCurrentUserSharedMemoryName(path), MemoryMappedFileRights.Read);
                            return sharedMemory != null
                                ? new PipeLookupResult(GetPipeName(sharedMemory), GetCurrentDefaultOwner())
                                : new PipeLookupResult("", null);
                        }
                    default:
                        {
                            // See CreatePipeName. Try the global namespace first, then the local namespace.
                            using var sharedMemory = TryOpenMappedFile(CreateSharedMemoryName(path, true), MemoryMappedFileRights.Read)
                                ?? TryOpenMappedFile(CreateSharedMemoryName(path, false), MemoryMappedFileRights.Read);
                            return new PipeLookupResult(sharedMemory != null ? GetPipeName(sharedMemory) : "", null);
                        }
                }
            }

            // Unix
            return new PipeLookupResult(CreateUnixPipeName(path, scope), null);
        }

        internal static void StorePipeName(MemoryMappedFile mappedFile, Guid pipeGuid)
        {
            using (var va = mappedFile.CreateViewAccessor(0, Marshal.SizeOf<PipeNameData>(), MemoryMappedFileAccess.Write))
            {
                var nameData = new PipeNameData { pipeGuid = pipeGuid };
                // Write in two-steps, to make sure that the pipeGuid is correctly written
                // before the isInitialized flags. I assume that there will be a memory barrier
                // between the writes.
                va.Write(0, ref nameData);
                nameData.isInitialized = true;
                va.Write(0, ref nameData);
            }
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static ObjectSecurity<MemoryMappedFileRights> GetMappedFileSecurity(MemoryMappedFile sharedMemory, AccessControlSections includeSections)
        {
#if NETFRAMEWORK
            return sharedMemory.GetAccessControl();
#else
            return new MemoryMappedFileSecurity(sharedMemory.SafeMemoryMappedFileHandle, includeSections);
#endif
        }

        /// <summary>
        /// Verifies that the connected <paramref name="pipeStream"/> is owned by <paramref name="requiredOwner"/>.
        /// </summary>
        /// <exception cref="RpcCommunicationException">The pipe has another owner.</exception>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static void VerifyPipeOwner(PipeStream pipeStream, SecurityIdentifier requiredOwner, Uri uri)
        {
            var owner = pipeStream.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (!requiredOwner.Equals(owner))
            {
                throw new RpcCommunicationException(RpcCommunicationStatus.Unavailable, $"The named pipe at '{uri}' is not owned by the expected account.");
            }
        }

        /// <summary>
        /// Gets the owner of objects created by the current process, i.e. the user, or the Administrators group for an
        /// elevated process.
        /// </summary>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static SecurityIdentifier GetCurrentDefaultOwner()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Owner ?? throw new InvalidOperationException("The current process has no default owner.");
        }

        private static bool CanCreateAnyGlobal()
        {
            bool canCreateAnyGlobal = false;
            try
            {
                using (MemoryMappedFile.CreateNew($"Global\\{Guid.NewGuid()}", Marshal.SizeOf<PipeNameData>(), MemoryMappedFileAccess.ReadWrite)) { }

                canCreateAnyGlobal = true;
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception)
            {
            }
#pragma warning restore CA1031 // Do not catch general exception types

            return canCreateAnyGlobal;
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFile CreateCurrentUserMappedFile(Uri uri, string path)
        {
            try
            {
                return CreateMappedFile(CreateCurrentUserSharedMemoryName(path), CreateCurrentUserSecurity());
            }
            catch (Exception e)
            {
                throw new RpcFailureException(RpcFailure.AddressInUse, $"A named pipe server already exists for the URI '{uri}'", e);
            }
        }

        /// <summary>
        /// Creates the name of the memory mapped file of a <see cref="NamedPipeScope.CurrentUser"/> end point. It's
        /// in the local namespace, i.e. the current Windows session, and includes the user and the integrity level, so
        /// that other users, and processes with another integrity level, can have end points with the same name.
        /// </summary>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static string CreateCurrentUserSharedMemoryName(string absolutePath)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var integrityLevelRid = NativeMethods.GetIntegrityLevelRid(NativeMethods.GetCurrentIntegrityLevel());
            return FormattableString.Invariant($"Local\\{CreateSharedMemoryName(absolutePath, null)}.{identity.User}.{integrityLevelRid}");
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFile CreateDefaultMappedFile(Uri uri, string path)
        {
            bool useGlobal = true;
            while (true)
            {
                string sharedMemoryName = CreateSharedMemoryName(path, useGlobal);
                try
                {
                    return CreateMappedFile(sharedMemoryName, CreateDefaultSecurity(MemoryMappedFileRights.Read));
                }
                catch (Exception e)
                {
                    if (!useGlobal || CanCreateAnyGlobal())
                    {
                        throw new RpcFailureException(RpcFailure.AddressInUse, $"A named pipe server already exists for the URI '{uri}'", e);
                    }
                }

                Debug.Assert(useGlobal);
                // Try again in the local namespace.
                useGlobal = false;
            }
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFile CreateMachineMappedFile(Uri uri, string path)
        {
            try
            {
                // Clients need to read the permissions, to verify the owner.
                return CreateMappedFile(CreateSharedMemoryName(path, true), CreateDefaultSecurity(MemoryMappedFileRights.Read | MemoryMappedFileRights.ReadPermissions));
            }
            catch (Exception e)
            {
                if (CanCreateAnyGlobal())
                {
                    throw new RpcFailureException(RpcFailure.AddressInUse, $"A named pipe server already exists for the URI '{uri}'", e);
                }

                throw new UnauthorizedAccessException(
                    $"The process is not allowed to create global objects, which is needed by the machine wide named pipe end point '{uri}'.", e);
            }
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFile CreateMappedFile(string sharedMemoryName, MemoryMappedFileSecurity security)
        {
#if !NETFRAMEWORK
            var mappedFile = MemoryMappedFile.CreateNew(sharedMemoryName, Marshal.SizeOf<PipeNameData>(), MemoryMappedFileAccess.ReadWrite);
            try
            {
                security.PersistHandle(mappedFile.SafeMemoryMappedFileHandle);
            }
            catch
            {
                mappedFile.Dispose();
                throw;
            }

            return mappedFile;
#else
            return MemoryMappedFile.CreateNew(
                sharedMemoryName, Marshal.SizeOf<PipeNameData>(), MemoryMappedFileAccess.ReadWrite,
                MemoryMappedFileOptions.None, security, HandleInheritability.None);
#endif
        }

        private static string CreateUnixPipeName(string path, NamedPipeScope scope)
        {
            return scope switch
            {
                NamedPipeScope.Machine => throw new PlatformNotSupportedException("Machine wide named pipe end points are only supported on Windows."),
                // Includes the user, so that other users can have end points with the same name.
                NamedPipeScope.CurrentUser => FormattableString.Invariant($"{CreateSharedMemoryName(path, null)}.{NativeMethods.GetEffectiveUserId()}"),
                _ => CreateSharedMemoryName(path, null),
            };
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static SecurityIdentifier GetOwner(MemoryMappedFile sharedMemory)
        {
            return GetMappedFileSecurity(sharedMemory, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier
                ?? throw new InvalidOperationException("The memory mapped file has no owner.");
        }

        private static string GetPipeName(MemoryMappedFile sharedMemory)
        {
            using (var va = sharedMemory.CreateViewAccessor(0, Marshal.SizeOf<PipeNameData>(), MemoryMappedFileAccess.Read))
            {
                va.Read(0, out PipeNameData pipeNameData);
                if (pipeNameData.isInitialized)
                {
                    return pipeNameData.pipeGuid.ToString();
                }
            }

            return "";
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFile? TryOpenMappedFile(string sharedMemoryName, MemoryMappedFileRights rights)
        {
            try
            {
                return MemoryMappedFile.OpenExisting(sharedMemoryName, rights);
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception)
            {
                return null;
            }
#pragma warning restore CA1031 // Do not catch general exception types
        }


        [StructLayout(LayoutKind.Sequential)]
        private struct PipeNameData
        {
            public bool isInitialized;

            public Guid pipeGuid;
        }


#if !NETFRAMEWORK
#if NET
        [SupportedOSPlatform("windows")]
#endif
        private class MemoryMappedFileSecurity : ObjectSecurity<MemoryMappedFileRights>
        {
            public MemoryMappedFileSecurity()
                : base(false, ResourceType.KernelObject)
            { }

            [System.Security.SecuritySafeCritical]
            internal MemoryMappedFileSecurity(SafeMemoryMappedFileHandle safeHandle, AccessControlSections includeSections)
                : base(false, ResourceType.KernelObject, safeHandle, includeSections)
            { }

            [System.Security.SecuritySafeCritical]
            internal void PersistHandle(SafeHandle handle)
            {
                Persist(handle);
            }
        }
#endif

        /// <summary>
        /// Creates the security of a <see cref="NamedPipeScope.CurrentUser"/> memory mapped file, which only the
        /// current user can access.
        /// </summary>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFileSecurity CreateCurrentUserSecurity()
        {
            var sec = new MemoryMappedFileSecurity();
            // Deny network access (actually unnecessary, since the memory mapped file cannot be accessed over the network)
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), MemoryMappedFileRights.FullControl, AccessControlType.Deny));
            using var identity = WindowsIdentity.GetCurrent();
            var userId = identity.User ?? throw new InvalidOperationException("The current process has no user.");
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(userId, MemoryMappedFileRights.FullControl, AccessControlType.Allow));
            return sec;
        }

#if NET
        [SupportedOSPlatform("windows")]
#endif
        private static MemoryMappedFileSecurity CreateDefaultSecurity(MemoryMappedFileRights everyoneRights)
        {
            var sec = new MemoryMappedFileSecurity();
            // Deny network access (actually unnecessary, since the memory mapped file cannot be accessed over the network)
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), MemoryMappedFileRights.FullControl, AccessControlType.Deny));
            // Allow everyone on the machine to connect
            sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(new SecurityIdentifier(WellKnownSidType.WorldSid, null), everyoneRights, AccessControlType.Allow));
            // The current user should have full control.
            if (WindowsIdentity.GetCurrent().User is SecurityIdentifier userId)
            {
                sec.AddAccessRule(new AccessRule<MemoryMappedFileRights>(userId, MemoryMappedFileRights.FullControl, AccessControlType.Allow));
            }
            return sec;
        }
    }

}
