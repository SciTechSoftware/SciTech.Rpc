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

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
#if NET
using System.Runtime.Versioning;
#endif

namespace SciTech.Rpc.Lightweight.Internal
{
    internal static class NativeMethods
    {
        /// <summary>
        /// RID of the medium mandatory integrity level (S-1-16-8192), used by non-elevated processes.
        /// </summary>
        internal const int MediumIntegrityLevelRid = 0x2000;

        private const int LabelSecurityInformation = 0x10;

        private const int SeKernelObject = 6;

        private const int TokenIntegrityLevel = 25;

        /// <summary>
        /// Gets the mandatory integrity level label of the current process, e.g. S-1-16-12288 for an elevated process.
        /// </summary>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static SecurityIdentifier GetCurrentIntegrityLevel()
        {
            using var identity = WindowsIdentity.GetCurrent();
            IntPtr token = identity.Token;

            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int length);
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _))
                {
                    throw new Win32Exception();
                }

                // TOKEN_MANDATORY_LABEL starts with the label SID pointer.
                return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// Gets the RID of an integrity level label, e.g. 0x3000 for S-1-16-12288.
        /// </summary>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static int GetIntegrityLevelRid(SecurityIdentifier integrityLevel)
        {
            // The RID is the last sub-authority, stored little endian at the end of the binary form.
            byte[] binaryForm = new byte[integrityLevel.BinaryLength];
            integrityLevel.GetBinaryForm(binaryForm, 0);
            return BitConverter.ToInt32(binaryForm, binaryForm.Length - sizeof(int));
        }

        /// <summary>
        /// Sets a mandatory label with "no write up" and "no read up" on a kernel object. The handle must have been
        /// opened with <c>WRITE_OWNER</c> access.
        /// </summary>
        /// <remarks>
        /// The label can't be included in the security descriptor passed when the object is created, since
        /// <see cref="ObjectSecurity"/> doesn't preserve mandatory label ACEs.
        /// </remarks>
#if NET
        [SupportedOSPlatform("windows")]
#endif
        internal static void SetMandatoryLabel(SafeHandle handle, SecurityIdentifier integrityLevel)
        {
            var labelDescriptor = new RawSecurityDescriptor(FormattableString.Invariant($"S:(ML;;NWNR;;;{integrityLevel.Value})"));
            var sacl = labelDescriptor.SystemAcl ?? throw new InvalidOperationException("Missing mandatory label.");
            byte[] binarySacl = new byte[sacl.BinaryLength];
            sacl.GetBinaryForm(binarySacl, 0);

            int error = SetSecurityInfo(handle, SeKernelObject, LabelSecurityInformation, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, binarySacl);
            if (error != 0)
            {
                throw new Win32Exception(error);
            }
        }

        [DllImport("libc", EntryPoint = "geteuid")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        internal static extern uint GetEffectiveUserId();

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SetSecurityInfo(SafeHandle handle, int objectType, int securityInfo, IntPtr owner, IntPtr group, IntPtr dacl, byte[] sacl);
    }
}
