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

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SciTech.Rpc.Client;
using SciTech.Rpc.Internal;
using SciTech.Rpc.Lightweight.Internal;
using SciTech.Rpc.Lightweight.Server.Internal;
using SciTech.Rpc.Serialization;
using SciTech.Rpc.Server;
using SciTech.Threading;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SciTech.Rpc.Lightweight.Server
{
    public partial class LightweightRpcServer
    {
        /// <summary>
        /// Handles the communication with a connected client.
        /// </summary>
        private class ClientPipeline : RpcPipeline
        {
            private static readonly Action<ILogger, string, Exception?> LogBeginHandleStreamingRequest = LoggerMessage.Define<string>(LogLevel.Trace,
                new EventId(1, "BeginHandleStreamingRequest"),
                "Begin handle streaming request '{Operation}'.");

            private static readonly Action<ILogger, string, Exception?> LogBeginHandleUnaryRequest = LoggerMessage.Define<string>(LogLevel.Trace,
                new EventId(2, "BeginHandleUnaryRequest"),
                "Begin handle unary request '{Operation}'.");

            private static readonly Action<ILogger, string, Exception?> LogRequestCancelled = LoggerMessage.Define<string>(LogLevel.Information,
                new EventId(3, "RequestCancelled"),
                "Request '{Operation}' was cancelled.");

            private static readonly Action<ILogger, string, Exception?> LogRequestError = LoggerMessage.Define<string>(LogLevel.Information,
                new EventId(4, "RequestError"),
                "Request '{Operation}' threw exception.");

            private static readonly Action<ILogger, string, Exception?> LogRequestFailed = LoggerMessage.Define<string>(LogLevel.Warning,
                new EventId(5, "RequestFailed"),
                "Request '{Operation}' failed.");

            private static readonly Action<ILogger, string, Exception?> LogRequestHandledAsynchronously = LoggerMessage.Define<string>(LogLevel.Trace,
                new EventId(6, "RequestHandledAsynchronously"),
                "Request '{Operation}' handled asynchronously.");

            private static readonly Action<ILogger, string, Exception?> LogRequestHandledSynchronously = LoggerMessage.Define<string>(LogLevel.Trace,
                new EventId(7, "RequestHandledSynchronously"),
                "Request '{Operation}' handled synchronously.");

            private static readonly Action<ILogger, string, Exception?> LogRequestTimedOut = LoggerMessage.Define<string>(LogLevel.Information,
                new EventId(8, "RequestTimedOut"),
                "Request '{Operation}' timed out.");

            private static readonly Action<ILogger, string, int, int, Exception?> LogReceivedLargeFrame = LoggerMessage.Define<string, int, int>(LogLevel.Warning,
                new EventId(9, "ReceivedLargeFrame"),
                "Size of received request frame for operation '{Operation}' exceeds size limit(frame size={FrameLength}, max size={MaxReceiveFrameLength}).");

            private static readonly Action<ILogger, string, Exception?> LogClientConnected = LoggerMessage.Define<string>(LogLevel.Debug,
                new EventId(10, "ClientConnected"),
                "Client '{Client}' has been connected.");

            private static readonly Action<ILogger, string, Exception?> LogClientDisconnected = LoggerMessage.Define<string>(LogLevel.Debug,
                new EventId(10, "ClientDisconnected"),
                "Client '{Client}' has been disconnected.");

            private static readonly Action<ILogger, string, Exception?> LogReceiveLoopFault = LoggerMessage.Define<string>(LogLevel.Warning,
                new EventId(10, "ReceiveLoopFault"),
                "Error in receive loop for '{Client}'.");

            private readonly Dictionary<int, ActiveOperation> activeOperations = new Dictionary<int, ActiveOperation>();

            private readonly LightweightRpcServer server;

            private readonly object syncRoot = new object();
            private readonly EstablishedConnection? establishedConnection;
            private readonly LightweightRpcEndPoint endPoint;
            private readonly IRpcSerializer serializer;

            internal ClientPipeline(IDuplexPipe pipe, LightweightRpcServer server, LightweightRpcEndPoint endPoint, EstablishedConnection? establishedConnection, int? maxRequestSize, int? maxResponseSize, bool skipLargeFrames)
                : base(pipe, maxResponseSize, maxRequestSize, skipLargeFrames)
            {
                this.server = server;
                this.endPoint = endPoint;
                this.establishedConnection = establishedConnection;
                this.serializer = server.Serializer;
            }

            public Task RunAsync() => this.StartReceiveLoopAsync();

            protected override void OnClosed(Exception? ex)
            {
                base.OnClosed(ex);

                ActiveOperation[] activeOps;
                lock (this.syncRoot)
                {
                    activeOps = this.activeOperations.Values.ToArray();
                    this.activeOperations.Clear();
                }

                // Try to cancel the active operations (if
                // there's a cancellation token).
                foreach (var activeOp in activeOps)
                {
                    activeOp.Cancel();
                }
            }

            protected override sealed ValueTask OnReceiveAsync(in LightweightRpcFrame frame)
            {
                ValueTask handleRequestTask;
                switch (frame.FrameType)
                {
                    case RpcFrameType.UnaryRequest:
                    case RpcFrameType.ServerStreamingRequest:
                    case RpcFrameType.ClientStreamingRequest:
                        handleRequestTask = this.HandleRequestAsync(frame);
                        break;

                    case RpcFrameType.StreamingData:
                    case RpcFrameType.StreamingEnd:
                        handleRequestTask = this.HandleClientStreamFrameAsync(frame);
                        break;

                    case RpcFrameType.CancelRequest:
                        {
                            // It is possible that the PipeScheduler is set to Inline (which
                            // is a dangereous option), and then this cancellation may dead-lock-
                            // As a safety, handle the cancellation on a worker thread.
                            int messageId = frame.MessageNumber;
                            handleRequestTask = new ValueTask(Task.Run(() => this.HandleCancelRequestAsync(messageId)));
                            break;
                        }
                    default:
                        throw new NotImplementedException();
                }

                return handleRequestTask;
            }

            protected override ValueTask OnStartReceiveLoopAsync()
            {
                LogClientConnected(this.server.Logger, this.establishedConnection?.RemoteName ?? this.endPoint.DisplayName, null);
                return base.OnStartReceiveLoopAsync();
            }

            protected override ValueTask OnEndReceiveLoopAsync()
            {
                LogClientDisconnected(this.server.Logger, this.establishedConnection?.RemoteName ?? this.endPoint.DisplayName, null);
                return base.OnEndReceiveLoopAsync();
            }

            protected override Task OnReceiveLargeFrameAsync(LightweightRpcFrame frame)
            {
                LogReceivedLargeFrame(this.server.Logger, frame.RpcOperation, frame.FrameLength ?? 0, this.MaxReceiveFrameLength, null);

                string msg = $"Size of received request frame exceeds size limit (frame size={frame.FrameLength}, max size={this.MaxReceiveFrameLength}).";

                return this.WriteFailureResponseAsync(frame.MessageNumber, ResponseOperation.Empty, msg, RpcFailure.SizeLimitExceeded, null);
            }

            protected override async Task OnReceiveLoopFaultedAsync(ExceptionEventArgs e)
            {
                if( e.Exception is RpcCommunicationException rce && rce.Status == RpcCommunicationStatus.ConnectionLost)
                {
                    // A connection lost exception is expected when a client disconnects.
                }
                else
                {
                    LogReceiveLoopFault(this.server.Logger, this.endPoint.DisplayName, e.Exception);
                }

                await base.OnReceiveLoopFaultedAsync(e).ContextFree();
            }

            private void AddActiveOperation(ActiveOperation activeOperation)
            {
                lock (this.syncRoot)
                {
                    this.activeOperations.Add(activeOperation.MessageId, activeOperation);
                }
            }

            private ActiveOperation CreateActiveOperation(int messageId, ActiveOperation? activeOperation, CancellationTokenSource? cancellationSource)
            {
                if (activeOperation == null)
                {
                    activeOperation = new ActiveOperation(messageId, cancellationSource);
                    this.AddActiveOperation(activeOperation);
                }

                return activeOperation;
            }

            /// <summary>
            /// Handles an operation that could not be completed synchronously. Called when an operation handler has returned an unfinished task,
            /// or an error occurred.
            /// </summary>
            /// <param name="frame">The operation request frame.</param>
            /// <param name="activeOperation"></param>
            /// <param name="messageTask"></param>
            /// <returns>A task that should be awaited before the next frame is handled. Normally
            /// just the default ValueTask, unless active operations have been throttled.</returns>
            [SuppressMessage("Design", "CA1031:Do not catch general exception types")]
            private ValueTask HandleAsyncOperation(
                in LightweightRpcFrame frame, ActiveOperation activeOperation, IServiceScope? scope, LightweightMethodStub? methodStub, Task messageTask)
            {
                // TODO: Throttle the number of active operations.

                int messageId = frame.MessageNumber;
                string operationName = methodStub?.OperationName ?? frame.RpcOperation;
                var responseOperation = ResponseOperation.Create(frame, methodStub?.OperationNumber ?? 0);
                var serializer = methodStub?.Serializer;

                async void HandleCompletedAsyncOperation(Task t)
                {
                    try
                    {
                        if (t.IsCanceled)
                        {
                            if (activeOperation.IsCancellationRequested)
                            {
                                LogRequestCancelled(this.server.Logger, operationName, null);
                                await this.WriteCancelResponseAsync(messageId, responseOperation).ContextFree();
                            }
                            else
                            {
                                // If the operation is cancelled, but cancellation has not been requested, then
                                // it's actually a timeout.
                                LogRequestTimedOut(this.server.Logger, operationName, null);
                                await this.WriteTimeoutResponseAsync(messageId, responseOperation).ContextFree();
                            }
                        }
                        else if (t.IsFaulted)
                        {
                            // Note. It will currently get here if the operation handler failed to
                            // write the response as well. Most likely we will not succeed now either (and the
                            // pipe will be closed). Maybe the handler should close the pipe instead
                            // and not propagate the error?
                            LogRequestError(this.server.Logger, operationName, t.Exception?.InnerException ?? t.Exception);
                            await this.WriteExceptionResponseAsync(messageId, responseOperation, operationName, t.Exception!.InnerException ?? t.Exception, serializer).ContextFree();
                        }
                    }
                    catch (Exception e)
                    {
                        LogRequestFailed(this.server.Logger, operationName, e);
                        await this.CloseAsync(e).ContextFree();  // Will not throw.
                    }
                    finally
                    {
                        this.RemoveActiveOperation(messageId);
                        activeOperation.Dispose();
                        scope?.Dispose();
                        LogRequestHandledAsynchronously(this.server.Logger, operationName, null);
                    }
                }

                messageTask.ContinueWith(HandleCompletedAsyncOperation, TaskScheduler.Default);

                //if( needsToThrottle )
                //{
                //    return throttleTask;
                //}

                return default;
            }

            private ValueTask HandleCancelRequestAsync(int messageId)
            {
                ActiveOperation? activeOperation;
                lock (this.syncRoot)
                {
                    this.activeOperations.TryGetValue(messageId, out activeOperation);
                }

                activeOperation?.Cancel();

                return default;
            }

            [SuppressMessage("Design", "CA1031:Do not catch general exception types")]
            private ValueTask HandleClientStreamFrameAsync(in LightweightRpcFrame frame)
            {
                ActiveOperation? activeOperation;
                lock (this.syncRoot)
                {
                    this.activeOperations.TryGetValue(frame.MessageNumber, out activeOperation);
                }

                var feed = activeOperation?.ClientStreamFeed;
                if (feed == null)
                {
                    // No active client-streaming operation for this message; ignore the frame.
                    return default;
                }

                try
                {
                    if (frame.FrameType == RpcFrameType.StreamingData)
                    {
                        return feed.WriteDataAsync(frame);
                    }
                    else
                    {
                        // StreamingEnd
                        feed.CompleteData();
                    }
                }
                catch (Exception e)
                {
                    feed.Fault(e);
                }

                return default;
            }

            [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types")]
            private ValueTask HandleRequestAsync(in LightweightRpcFrame frame)
            {
                IServiceScope? scope = null;
                IDisposable? logScope = null;
                ActiveOperation? activeOperation = null;
                CancellationTokenSource? cancellationSource = null;
                LightweightMethodStub? methodStub = null;
                try
                {
                    methodStub = this.server.GetMethodDefinition(frame);
                    if (methodStub != null)
                    {
                        bool canCancel = (frame.OperationFlags & RpcOperationFlags.CanCancel) != 0;

                        if (canCancel || frame.Timeout > 0)
                        {
                            cancellationSource = new CancellationTokenSource();
                            if (canCancel)
                            {
                                activeOperation = this.CreateActiveOperation(frame.MessageNumber, activeOperation, cancellationSource);
                            }

                            if (frame.Timeout > 0)
                            {
                                cancellationSource.CancelAfter((int)frame.Timeout);
                            }
                        }

                        Task messageTask;

                        var context = new LightweightCallContext(this.endPoint, this.establishedConnection, frame.Headers, cancellationSource?.Token ?? default);
                        scope = this.server.ServiceProvider?.CreateScope();

                        switch (frame.FrameType)
                        {
                            case RpcFrameType.UnaryRequest:
                                LogBeginHandleUnaryRequest(this.server.Logger, methodStub.OperationName, null);

                                messageTask = methodStub.HandleMessage(this, frame, scope?.ServiceProvider, context);
                                break;

                            case RpcFrameType.ServerStreamingRequest:
                                LogBeginHandleStreamingRequest(this.server.Logger, methodStub.OperationName, null);

                                if (methodStub.IsClientStreaming)
                                {
                                    throw new RpcFailureException(RpcFailure.RemoteDefinitionError,
                                        $"Received a server-streaming request for client-streaming operation '{methodStub.OperationName}'.");
                                }

                                messageTask = methodStub.HandleStreamingMessage(this, frame, scope?.ServiceProvider, context);
                                break;

                            case RpcFrameType.ClientStreamingRequest:
                                LogBeginHandleStreamingRequest(this.server.Logger, methodStub.OperationName, null);

                                if (!methodStub.IsClientStreaming)
                                {
                                    throw new RpcFailureException(RpcFailure.RemoteDefinitionError,
                                        $"Received a client-streaming request for non-client-streaming operation '{methodStub.OperationName}'.");
                                }

                                // Client-streaming requests are kept active so that subsequent StreamingData/StreamingEnd
                                // frames can be routed to the running handler. The active operation must be registered
                                // before the handler starts producing, so create it up-front.
                                activeOperation = this.CreateActiveOperation(frame.MessageNumber, activeOperation, cancellationSource);
                                var feed = methodStub.BeginClientStreaming(this, frame, scope?.ServiceProvider, context);
                                activeOperation.ClientStreamFeed = feed;
                                messageTask = feed.RunAsync();
                                break;

                            default:
                                throw new NotImplementedException();
                        }

                        if (messageTask.Status != TaskStatus.RanToCompletion || activeOperation != null)
                        {
                            var activeScope = scope;
                            var activeLogScope = logScope;
                            activeOperation = this.CreateActiveOperation(frame.MessageNumber, activeOperation, cancellationSource);

                            // Make sure that the scope and cancellationSource are not disposed until the operation is finished.
                            scope = null;
                            logScope = null;
                            cancellationSource = null;
                            return this.HandleAsyncOperation(frame, activeOperation, activeScope, methodStub, messageTask);
                        }
                        else
                        {
                            LogRequestHandledSynchronously(this.server.Logger, methodStub.OperationName, null);
                        }
                    }
                    else
                    {
                        throw new RpcFailureException(RpcFailure.RemoteDefinitionError,
                            (frame.OperationFlags & RpcOperationFlags.HasOperationNumber) != 0
                            ? $"Unknown RPC operation number {frame.OperationNumber}."
                            : $"Unknown RPC operation '{frame.RpcOperation}'.");
                    }
                }
                catch (Exception e)
                {
                    // If it gets here, then a synchronous exception has been thrown,
                    // Let's handle it as if an incomplete task was returned.
                    activeOperation = this.CreateActiveOperation(frame.MessageNumber, activeOperation, cancellationSource);
                    var activeScope = scope;
                    var activeLogScope = logScope;

                    // Make sure that the scope and cancellationSource are not disposed until the operation is finished.
                    scope = null;
                    logScope = null;
                    cancellationSource = null;

                    return this.HandleAsyncOperation(frame, activeOperation, activeScope, methodStub, Task.FromException(e));
                }
                finally
                {
                    scope?.Dispose();
                    logScope?.Dispose();
                    cancellationSource?.Dispose();
                }

                // Return default task to allow receive loop to continue.
                return default;
            }

            private void RemoveActiveOperation(int messageId)
            {
                lock (this.syncRoot)
                {
                    this.activeOperations.Remove(messageId);
                }
            }

            private async Task WriteCancelResponseAsync(int messageId, ResponseOperation operation)
            {
                // TODO: Should any headers be returned?
                ImmutableArray<KeyValuePair<string, ImmutableArray<byte>>> headers = ImmutableArray<KeyValuePair<string, ImmutableArray<byte>>>.Empty;
                var cancelFrame = new LightweightRpcFrame(RpcFrameType.CancelResponse, messageId, operation, headers);

                var writeState = this.BeginWrite(cancelFrame);
                await this.EndWriteAsync(writeState, false).ContextFree();
            }

            private async Task WriteErrorResponseAsync(int messageId, ResponseOperation operation, RpcError rpcError, IRpcSerializer? serializer)
            {
                //// TODO: Should any additional headers be returned?
                List<KeyValuePair<string, ImmutableArray<byte>>> headers;
                if (serializer != null)
                {
                    headers = new List<KeyValuePair<string, ImmutableArray<byte>>>
                    {
                        new KeyValuePair<string, ImmutableArray<byte>>(WellKnownHeaderKeys.ErrorInfo, serializer.Serialize(rpcError).ToImmutableArray())
                    };
                }
                else
                {
                    headers = new List<KeyValuePair<string, ImmutableArray<byte>>>
                    {
                        new KeyValuePair<string, ImmutableArray<byte>>(WellKnownHeaderKeys.ErrorType, RpcRequestContext.ToHeaderBytes(rpcError.ErrorType)),
                        new KeyValuePair<string, ImmutableArray<byte>>(WellKnownHeaderKeys.ErrorCode, RpcRequestContext.ToHeaderBytes(rpcError.ErrorCode)),
                        new KeyValuePair<string, ImmutableArray<byte>>(WellKnownHeaderKeys.ErrorMessage , RpcRequestContext.ToHeaderBytes(rpcError.Message))
                    };

                    if (rpcError.ErrorDetails != null)
                    {
                        headers.Add(new KeyValuePair<string, ImmutableArray<byte>>(WellKnownHeaderKeys.ErrorDetails, rpcError.ErrorDetails.ToImmutableArray()));
                    }
                }

                var errorFrame = new LightweightRpcFrame(RpcFrameType.ErrorResponse, messageId, operation, headers);

                var writeState = this.BeginWrite(errorFrame);
                await this.EndWriteAsync(writeState, false).ContextFree();
            }

            private Task WriteExceptionResponseAsync(int messageId, ResponseOperation operation, string operationName, Exception e, IRpcSerializer? serializer)
            {
                RpcError? rpcError = RpcError.TryCreate(e, serializer);
                if (rpcError != null)
                {
                    return this.WriteErrorResponseAsync(messageId, operation, rpcError, serializer);
                }

                if (e is OperationCanceledException)
                {
                    return this.WriteCancelResponseAsync(messageId, operation);
                }
                else
                {
                    // TODO: Implement IncludeExceptionDetailInFaults (as in WCF), to optionally send the exception
                    // information back to the client, and mention it in the message.
                    string message = $"The server was unable to process the request for operation '{operationName}' due to an internal error. "
                        + "To return error information to the client, declare a fault with RpcFaultAttribute, or use an exception converter.";
                    return this.WriteFailureResponseAsync(messageId, operation, message, RpcFailure.Unknown, serializer);
                }
            }

            private Task WriteFailureResponseAsync(int messageId, ResponseOperation operation, string message, RpcFailure failure, IRpcSerializer? serializer)
            {
                RpcError rpcError = new RpcError
                {
                    ErrorType = WellKnownRpcErrors.Failure,
                    ErrorCode = failure.ToString(),
                    Message = message
                };

                return WriteErrorResponseAsync(messageId, operation, rpcError, serializer);
            }

            private async Task WriteTimeoutResponseAsync(int messageId, ResponseOperation operation)
            {
                // TODO: Should any headers be returned?
                ImmutableArray<KeyValuePair<string, ImmutableArray<byte>>> headers = ImmutableArray<KeyValuePair<string, ImmutableArray<byte>>>.Empty;
                var cancelFrame = new LightweightRpcFrame(RpcFrameType.TimeoutResponse, messageId, operation, headers);

                var writeState = this.BeginWrite(cancelFrame);
                await this.EndWriteAsync(writeState, false).ContextFree();
            }

            private sealed class ActiveOperation : IDisposable
            {
                private readonly object syncRoot = new object();

                private bool isDisposed;

                internal ActiveOperation(int messageId, CancellationTokenSource? cancellationSource)
                {
                    this.MessageId = messageId;
                    this.CancellationSource = cancellationSource;
                }

                internal bool IsCancellationRequested { get; private set; }

                internal int MessageId { get; }

                /// <summary>
                /// For client-streaming operations, the feed used to push uploaded stream data to the running handler.
                /// </summary>
                internal IClientStreamFeed? ClientStreamFeed { get; set; }

                private CancellationTokenSource? CancellationSource { get; }

                /// <summary>
                /// Cancels the operation, unless it has already finished. May be called concurrently with
                /// <see cref="Dispose"/>, e.g. when the connection is closed while the operation finishes.
                /// </summary>
                internal void Cancel()
                {
                    lock (this.syncRoot)
                    {
                        if (this.isDisposed)
                        {
                            return;
                        }

                        this.IsCancellationRequested = true;
                        this.CancellationSource?.Cancel();

                        // A cancellation callback may have finished the operation (on this thread).
                        if (!this.isDisposed)
                        {
                            // A client-streaming handler may be waiting for stream data that will never arrive, even
                            // if the operation is not cancellable (or the handler ignores the cancellation token).
                            this.ClientStreamFeed?.Fault(new OperationCanceledException());
                        }
                    }
                }

                public void Dispose()
                {
                    lock (this.syncRoot)
                    {
                        if (this.isDisposed)
                        {
                            return;
                        }

                        this.isDisposed = true;
                    }

                    this.ClientStreamFeed?.Dispose();
                    this.CancellationSource?.Dispose();
                }
            }
        }
    }
}