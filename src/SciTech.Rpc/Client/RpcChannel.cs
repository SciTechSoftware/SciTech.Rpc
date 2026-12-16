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

using SciTech.Rpc.Client.Internal;
using SciTech.Rpc.Serialization;
using SciTech.Threading;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SciTech.Rpc.Client
{
    /// <summary>
    /// Base implementation of <see cref="IRpcChannel"/>.
    /// </summary>
    public abstract class RpcChannel : IRpcChannel
    {
        //private static readonly ILog Logger = LogProvider.For<RpcChannel>();

        private readonly IRpcProxyGenerator proxyGenerator;

        private readonly Dictionary<RpcObjectId, List<WeakReference<RpcProxyBase>>> serviceInstances
            = new Dictionary<RpcObjectId, List<WeakReference<RpcProxyBase>>>();

        private bool isDisposed;

        private volatile IRpcSerializer? serializer;

        protected RpcChannel(
            RpcConnectionInfo connectionInfo,
            IRpcClientOptions? options,
            IRpcProxyGenerator proxyGenerator)
        {
            this.ConnectionInfo = connectionInfo;
            this.proxyGenerator = proxyGenerator;
            this.Options = options?.AsImmutable() ?? ImmutableRpcClientOptions.Empty;
        }

        /// <inheritdoc/>
        public RpcConnectionInfo ConnectionInfo { get; }

        /// <inheritdoc/>
        public ImmutableRpcClientOptions Options { get; }

        protected internal IRpcSerializer Serializer
        {
            get
            {
                if (this.serializer == null)
                {
                    this.serializer = this.Options.Serializer ?? this.CreateDefaultSerializer();
                }

                return this.serializer;
            }
        }

        protected object SyncRoot { get; } = new object();

        public void Dispose()
        {
            if (!this.isDisposed)
            {
                this.isDisposed = true;

                this.Dispose(true);
                GC.SuppressFinalize(this);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!this.isDisposed)
            {
                this.isDisposed = true;
                await DisposeAsyncCore().ContextFree();

                this.Dispose(false);
                GC.SuppressFinalize(this);
            }
        }

        /// <summary>
        /// Gets a proxy to the service instance specified by <paramref name="objectId"/>.
        /// </summary>
        /// <param name="implementedServices">All services implemented by the server side object, e.g. from an
        /// <see cref="RpcObjectRef"/>, or <c>null</c> if they are not known.</param>
        /// <exception cref="RpcDefinitionException">Thrown if the RPC definition of <typeparamref name="TService"/> is not correct.</exception>
        internal TService GetServiceInstance<TService>(
            RpcObjectId objectId,
            IReadOnlyCollection<string>? implementedServices, 
            SynchronizationContext? syncContext) where TService : class
        {
            if (objectId == RpcObjectId.Empty)
            {
                throw new ArgumentException("ObjectId should not be empty.", nameof(objectId));
            }

            return GetServiceInstanceCore<TService>(objectId, implementedServices, syncContext);
        }

        /// <summary>
        /// Gives the services implemented by an object, e.g. from a services query, to its proxies.
        /// </summary>
        /// <exception cref="RpcFailureException">Thrown with <see cref="RpcFailure.InvalidData"/> if the known services of the object don't match.</exception>
        internal void UpdateImplementedServices(RpcObjectId objectId, IReadOnlyCollection<string> implementedServices)
        {
            lock (this.SyncRoot)
            {
                if (this.serviceInstances.TryGetValue(objectId, out var servicesList))
                {
                    UpdateImplementedServices(servicesList, implementedServices);
                }
            }
        }

        public TService GetServiceSingleton<TService>(SynchronizationContext? syncContext) where TService : class
        {
            return GetServiceInstanceCore<TService>(RpcObjectId.Empty, null, syncContext);
        }

        /// <inheritdoc/>
        public abstract Task ShutdownAsync();

        protected abstract IRpcSerializer CreateDefaultSerializer();

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Shut down connection in case it's still connected, but let's
                // not wait for it to finish (to avoid dead-locks).
                this.ShutdownAsync().Forget();
            }
        }

        protected async virtual ValueTask DisposeAsyncCore()
        {
            await this.ShutdownAsync().ContextFree();
        }

        private TService GetServiceInstanceCore<TService>(
            RpcObjectId refObjectId,
            IReadOnlyCollection<string>? implementedServices,
            SynchronizationContext? syncContext) where TService : class
        {
            lock (this.SyncRoot)
            {
                var existingService = this.TryGetServiceInstance_Locked<TService>(refObjectId, ref implementedServices, syncContext);
                if (existingService != null)
                {
                    return existingService;
                }
            }

            RpcObjectProxyFactory serviceProxyCreator
                = this.proxyGenerator.GenerateObjectProxyFactory<TService>(implementedServices, this.Options.KnownServiceTypesDictionary);

            lock (this.SyncRoot)
            {
                var existingService = this.TryGetServiceInstance_Locked<TService>(refObjectId, ref implementedServices, syncContext);
                if (existingService != null)
                {
                    return existingService;
                }

                if (!this.serviceInstances.TryGetValue(refObjectId, out var servicesList))
                {
                    servicesList = new List<WeakReference<RpcProxyBase>>();
                    this.serviceInstances.Add(refObjectId, servicesList);
                }

                var serviceInstance = serviceProxyCreator(refObjectId, implementedServices, this, syncContext);
                servicesList.Add(new WeakReference<RpcProxyBase>(serviceInstance));

                return (TService)(object)serviceInstance;
            }
        }

        /// <summary>
        /// Gets an existing proxy of the object, if there's one for <typeparamref name="TService"/> and
        /// <paramref name="syncContext"/>. The services of a published object don't change, so the services known by
        /// any of its proxies are given to the others, and returned in <paramref name="implementedServices"/>.
        /// </summary>
        /// <exception cref="RpcFailureException">Thrown with <see cref="RpcFailure.InvalidData"/> if the known services of the object don't match.</exception>
        private TService? TryGetServiceInstance_Locked<TService>(
            RpcObjectId objectId,
            ref IReadOnlyCollection<string>? implementedServices,
            SynchronizationContext? syncContext) where TService : class
        {
            if (!this.serviceInstances.TryGetValue(objectId, out var servicesList))
            {
                return null;
            }

            var knownServices = implementedServices?.Count > 0 ? implementedServices : null;
            TService? existingService = null;
            foreach (var wService in servicesList)
            {
                if (!wService.TryGetTarget(out var proxyBase))
                {
                    continue;
                }

                if (knownServices == null && proxyBase.ImplementedServices.Count > 0)
                {
                    knownServices = proxyBase.ImplementedServices;
                }

                if (existingService == null && proxyBase is TService service && proxyBase.SyncContext == syncContext)
                {
                    existingService = service;
                }
            }

            if (knownServices != null)
            {
                UpdateImplementedServices(servicesList, knownServices);
                implementedServices = knownServices;

                if (existingService != null)
                {
                    RpcClientServiceNames<TService>.EnsureImplemented(knownServices);
                }
            }

            return existingService;
        }

        private static void UpdateImplementedServices(List<WeakReference<RpcProxyBase>> servicesList, IReadOnlyCollection<string> implementedServices)
        {
            foreach (var wService in servicesList)
            {
                if (wService.TryGetTarget(out var proxyBase))
                {
                    proxyBase.UpdateImplementedServices(implementedServices);
                }
            }
        }
    }
}