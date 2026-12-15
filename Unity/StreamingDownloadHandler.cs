using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Networking;

namespace Modio.Unity
{
    internal class StreamingDownloadHandler : DownloadHandlerScript
    {
        readonly ChunkedStreamBuffer _streamBuffer;
        readonly CancellationTokenSource _cancellationTokenSource;
        readonly TaskCompletionSource<bool> _hasReceivedHeaders =  new TaskCompletionSource<bool>();

        UnityWebRequest _callingRequest;
        
        
        /// <summary>
        /// Creates a new DownloadHandlerToStream with a new buffer size of 1MB.
        /// </summary>
        /// <param name="bufferSize"> The size of the buffer to use for receiving data. Default is 1MB.</param>
        /// <param name="token"> Cancellation token to cancel the download operation.</param>
        internal StreamingDownloadHandler(
            int bufferSize = 1024 * 1024,
            CancellationToken token = default
        ) : this(new byte[bufferSize], token) { }

        /// <summary>
        /// Creates a new DownloadHandlerToStream with a specified buffer.
        /// </summary>
        /// <param name="buffer"> The buffer to use for receiving data.</param>
        /// <param name="token"> Cancellation token to cancel the download operation.</param>
        StreamingDownloadHandler(byte[] buffer, CancellationToken token = default) : base(buffer)
        {
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            _streamBuffer = new ChunkedStreamBuffer(_cancellationTokenSource.Token);
        }

        public void SetCallingRequest(UnityWebRequest request)
        {
            _callingRequest = request;
        }
        /// <summary>
        /// The stream that will receive the downloaded data.
        /// </summary>
        /// <returns> The stream that will receive the downloaded data.</returns>
        internal Stream GetStream() => _streamBuffer;

        protected override bool ReceiveData(byte[] dataReceived, int dataLength)
        {
            // Nothing will read the stream once its reader has disposed it, so stop the download instead of
            // buffering the rest of it
            if (_streamBuffer.IsDisposed && !_cancellationTokenSource.IsCancellationRequested)
            {
                ModioLog.Verbose?.Log("Download stream was disposed before the download finished; aborting it.");
                _cancellationTokenSource.Cancel();
            }

            if(_cancellationTokenSource.Token.IsCancellationRequested){
                _callingRequest?.Abort();
                _streamBuffer.Flush();
                _hasReceivedHeaders.TrySetCanceled();
                //returning false, logs Curl error 23 
                return true;
            }
            
            _streamBuffer.Write(dataReceived, 0, dataLength);
            _hasReceivedHeaders.TrySetResult(true);
            return true;
        }

        /// <summary>
        /// Asynchronously waits until the response headers have been received.
        /// </summary>
        public async Task ResponseReceived()
        {
            await _hasReceivedHeaders.Task;
        }

        /// <summary>
        /// Completes the content of the DownloadHandler.
        /// </summary>
        protected override void CompleteContent()
        {
            _hasReceivedHeaders.TrySetResult(true);
            base.CompleteContent();
            _streamBuffer.Complete();
        }

        public async Task WaitForComplete()
        {
            while (_callingRequest is { isDone: false, })
            {
                if (_cancellationTokenSource.Token.IsCancellationRequested)
                {
                    _callingRequest?.Abort();
                    _streamBuffer.Flush();
                    _hasReceivedHeaders.TrySetCanceled(_cancellationTokenSource.Token);
                    return;
                }
                await Task.Yield();
            }

            _streamBuffer.Complete();
        }

        /// <summary>
        /// Event called when the download is completed.
        /// </summary>
        /// <param name="_">The AsyncOperation that completed the download.</param>
        public void DownloadCompleted(AsyncOperation _)
        {
            // The request may have been disposed by a separate cleanup path (e.g. WaitToDispose /
            // DisposeWayLater) before this completion callback fired. Detaching nulls the reference,
            // so bail out rather than dereferencing a disposed request and throwing a NRE.
            if (_callingRequest == null)
                return;

            if (_callingRequest.result == UnityWebRequest.Result.Success)
                return;

            // An HTTP error is not a transport failure: the response still carries a body, and for mod.io
            // that body is the JSON error object the caller parses to build the real Error (and to spot an
            // expired token so it can re-authenticate). Unity doesn't call CompleteContent for these, so
            // close the stream here and let the reader drain what ReceiveData buffered. Poisoning it
            // instead would race the reader and lose the error.
            if (_callingRequest.result == UnityWebRequest.Result.ProtocolError)
            {
                _hasReceivedHeaders.TrySetResult(true);
                _streamBuffer.Complete();
                return;
            }

            //If this hasn't already been set, we've failed to get headers
            _hasReceivedHeaders.TrySetResult(false);

            if (_cancellationTokenSource.IsCancellationRequested)
                _streamBuffer.ThrowException = new OperationCanceledException();
            else
                //Ensure the stream throws an error on read if the request failed
                _streamBuffer.ThrowException = new IOException($"Download failed: {_callingRequest?.error}");
            
            _cancellationTokenSource.Cancel();
            _streamBuffer.Signal.Set();
        }

        public override void Dispose()
        {

            if (!string.IsNullOrEmpty(_callingRequest?.error))
            {
                _streamBuffer.SetError(_callingRequest?.error);
                _cancellationTokenSource.Cancel();
            }

            DetachRequest();
            base.Dispose();
            
        }

        /// <summary>
        /// A stream that receives data from the DownloadHandler.
        /// Backed by a queue of NativeArrays to handle data chunks.
        /// </summary>
        class ChunkedStreamBuffer : Stream
        {
            readonly ConcurrentQueue<BufferChunk> _dataQueue = new ConcurrentQueue<BufferChunk>();
            readonly CancellationToken _shutdownToken;
            internal readonly AsyncAutoResetEvent Signal = new AsyncAutoResetEvent();

            // Write runs on the main thread and Dispose wherever the reader finishes, so both take this lock to
            // make sure no chunk is queued after Dispose has freed the queue
            readonly object _queueLock = new object();
            volatile bool _disposed;

            /// <summary>True once the reader has disposed the stream; data written after that is dropped.</summary>
            internal bool IsDisposed => _disposed;
            
            internal ChunkedStreamBuffer(CancellationToken shutdownToken) => _shutdownToken = shutdownToken;

            protected override void Dispose(bool disposing)
            {
                ModioLog.Verbose?.Log("Disposing ChunkedStreamBuffer and its data chunks.");

                lock (_queueLock)
                {
                    _disposed = true;

                    while (_dataQueue.TryDequeue(out BufferChunk data))
                        data.Dispose();

                    _dataQueue.Clear();
                }

                Signal.Set();
            }

            /// <summary>
            /// Clears the stream, disposing of all queued data.
            /// </summary>
            public override void Flush()
            {
                // Only clear buffered data, do not dispose the stream itself
                ModioLog.Verbose?.Log("Flushing ChunkedStreamBuffer: clearing data chunks.");
                while (_dataQueue.TryDequeue(out BufferChunk data))
                    data.Dispose();
                _dataQueue.Clear();
                Signal.Set();
            }

            public override int Read(byte[] buffer, int offset, int count)
                => ReadAsync(buffer, offset, count, CancellationToken.None).Result;

            public override async Task<int> ReadAsync(
                byte[] buffer,
                int offset,
                int count,
                CancellationToken cancellationToken
            ) {
                cancellationToken.ThrowIfCancellationRequested();

                // Create a timeout cancellation token to avoid hanging indefinitely
                TimeSpan timeout = TimeSpan.FromSeconds(10);
                using var timeoutTokenSource = new CancellationTokenSource(timeout);

                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    timeoutTokenSource.Token,
                    _shutdownToken
                );
                
                var totalBytesRead = 0;

                while (totalBytesRead < count)
                {
                    BufferChunk data;

                    // Wait for data to be available in the queue
                    while (!_dataQueue.TryPeek(out data))
                    {

                        if (linkedTokenSource.Token.IsCancellationRequested)
                        {
                            if(ThrowException != null)
                                throw ThrowException;
                            
                            if(timeoutTokenSource.Token.IsCancellationRequested)
                                throw new TimeoutException("Read operation timed out after 10 seconds of inactivity.");
                            
                            linkedTokenSource.Token.ThrowIfCancellationRequested();
                        }


                        if ((IsDone && _dataQueue.IsEmpty) || totalBytesRead > 0)
                        {
                            Position += totalBytesRead;
                            return totalBytesRead;
                        }

                        await Signal.WaitAsync(linkedTokenSource.Token);

                    }

                    int bytesRead = Math.Min(data.RemainingLength, count - totalBytesRead);
                    NativeArray<byte>.Copy(data.Data, data.Offset, buffer, offset + totalBytesRead, bytesRead);
                    totalBytesRead += bytesRead;

                    data.Offset += bytesRead;

                    if (data.HasData)
                        continue;

                    _dataQueue.TryDequeue(out _);
                    data.Dispose();
                }

                Position += totalBytesRead;
                return totalBytesRead;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            /// <inheritdoc />
            public override void Write(byte[] buffer, int offset, int count)
            {
                lock (_queueLock)
                {
                    // Once cancelled or disposed nothing will read or free the data, so don't queue it
                    if (_shutdownToken.IsCancellationRequested || _disposed)
                        return;

                    int bytesToWrite = Math.Min(buffer.Length, count);
                    var data = new NativeArray<byte>(bytesToWrite, Allocator.Persistent);
                    NativeArray<byte>.Copy(buffer, offset, data, 0, bytesToWrite - offset);
                    _dataQueue.Enqueue(new BufferChunk(data, 0));
                }

                Signal.Set();

            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException(); // Length is unknown for this stream

            public override long Position { get; set; } = 0;
            bool IsDone { get; set; }
            public Exception ThrowException { get; set; }

            class BufferChunk : IDisposable
            {
                internal NativeArray<byte> Data { get; }
                internal int Offset { get; set; }
                internal int Length => Data.Length;

                internal bool HasData => Offset < Data.Length;

                internal int RemainingLength => Data.Length - Offset;

                internal BufferChunk(NativeArray<byte> data, int offset)
                {
                    Data = data;
                    Offset = offset;
                }

                
                public void Dispose() => Data.Dispose();
            }

            public void Complete()
            {
                IsDone = true;
                Signal.Set();
            }

            public void SetError(string callingRequestError)
            {
                if (string.IsNullOrEmpty(callingRequestError))
                    //No error message, no error
                    return;

                ThrowException = new Exception($"Download failed: {callingRequestError}");
                Signal.Set();
            }
        }
        
        /// <summary>
        /// Drops the reference to the calling request so completion callbacks don't touch it after
        /// it has been disposed. A disposed <see cref="UnityWebRequest"/> is non-null but throws a
        /// <see cref="NullReferenceException"/> from its native getters, so callers must detach
        /// before disposing rather than relying on a null check.
        /// </summary>
        internal void DetachRequest() => _callingRequest = null;
    }
}
