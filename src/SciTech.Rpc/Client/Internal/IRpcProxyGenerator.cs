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

using SciTech.Collections.Immutable;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace SciTech.Rpc.Client.Internal
{
    public delegate RpcProxyBase RpcObjectProxyFactory(RpcObjectId objectId, IReadOnlyCollection<string>? implementedServices, IRpcChannel connection, SynchronizationContext? synchronizationContext);

    public delegate RpcProxyBase RpcSingletonProxyFactory(RpcObjectId objectId, IRpcChannel connection, SynchronizationContext? synchronizationContext);

    public interface IRpcProxyGenerator
    {
        RpcObjectProxyFactory GenerateObjectProxyFactory<TService>(
            IReadOnlyCollection<string>? implementedServices,
            IReadOnlyDictionary<string, IReadOnlyList<Type>> knownServiceTypes) where TService : class;
    }
}
