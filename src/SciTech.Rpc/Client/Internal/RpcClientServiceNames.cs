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

using SciTech.Rpc.Internal;
using System.Collections.Generic;
using System.Linq;

namespace SciTech.Rpc.Client.Internal
{
    /// <summary>
    /// The names of the client side services of <typeparamref name="TService"/>, i.e. the service itself and the
    /// services it inherits.
    /// </summary>
    /// <remarks>
    /// Must only be used for a valid service type, since an invalid type makes the type initializer fail.
    /// </remarks>
    internal static class RpcClientServiceNames<TService> where TService : class
    {
        internal static readonly IReadOnlyList<string> All
            = RpcBuilderUtil.GetAllServices(typeof(TService), RpcServiceDefinitionSide.Client, false)
                .Select(s => s.FullName)
                .ToArray();

        /// <summary>
        /// Ensures that the server side object implements all services of <typeparamref name="TService"/>.
        /// </summary>
        /// <exception cref="RpcServiceUnavailableException">Thrown if a service is not implemented.</exception>
        internal static void EnsureImplemented(IReadOnlyCollection<string> implementedServices)
        {
            foreach (var serviceName in All)
            {
                if (!implementedServices.Contains(serviceName))
                {
                    throw new RpcServiceUnavailableException($"Service '{serviceName}' is not implemented.");
                }
            }
        }
    }
}
