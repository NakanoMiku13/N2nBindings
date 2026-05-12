using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Android.Util;

namespace N2nBindings
{
    /// <summary>
    /// High-level wrapper for the n2n edge client.
    /// Provides a managed interface with events and async operations.
    /// </summary>
    public class N2nEdge : IDisposable
    {
        #region Fields

        private volatile bool _disposed;
        private volatile bool _initialized;
        private readonly object _initLock = new object();
        private readonly object _callbackLock = new object();

        // Delegate instances - kept alive to prevent GC
        private N2nNative.StatusCallback? _statusCallbackDelegate;
        private N2nNative.ErrorCallback? _errorCallbackDelegate;
        private N2nNative.LogCallback? _logCallbackDelegate;
        private N2nNative.SocketCallback? _socketCallbackDelegate;
        private N2nNative.IpAssignedCallback? _ipAssignedCallbackDelegate;

        // GCHandles to pin delegates and prevent garbage collection during native calls
        private GCHandle _statusCallbackHandle;
        private GCHandle _errorCallbackHandle;
        private GCHandle _logCallbackHandle;
        private GCHandle _socketCallbackHandle;
        private GCHandle _ipAssignedCallbackHandle;

        // No-op callbacks for safe cleanup (avoids passing null to native code)
        private static readonly N2nNative.StatusCallback NoOpStatusCallback = (_, __) => { };
        private static readonly N2nNative.ErrorCallback NoOpErrorCallback = (_, __, ___) => { };
        private static readonly N2nNative.LogCallback NoOpLogCallback = (_, __, ___) => { };
        private static readonly N2nNative.SocketCallback NoOpSocketCallback = (_, __) => { };
        private static readonly N2nNative.IpAssignedCallback NoOpIpAssignedCallback = (_, __, ___) => { };

        #endregion

        #region Events

        /// <summary>
        /// Raised when the connection status changes.
        /// </summary>
        public event EventHandler<StatusChangedEventArgs>? StatusChanged;

        /// <summary>
        /// Raised when an error occurs.
        /// </summary>
        public event EventHandler<ErrorEventArgs>? ErrorOccurred;

        /// <summary>
        /// Raised when a log message is received.
        /// </summary>
        public event EventHandler<LogEventArgs>? LogReceived;

        /// <summary>
        /// Raised when a new socket is created or recreated.
        /// On Android, you MUST protect this socket using VpnService.Protect() to avoid routing loops.
        /// This event may be raised multiple times during a session (e.g., on supernode reconnection).
        /// </summary>
        public event EventHandler<SocketCreatedEventArgs>? SocketCreated;

        /// <summary>
        /// Raised when an IP address has been assigned by the supernode (auto IP mode).
        /// Use this to configure the VPN interface with the assigned IP before calling StartAsync().
        /// </summary>
        public event EventHandler<IpAssignedEventArgs>? IpAssigned;

        #endregion

        #region Properties

        /// <summary>
        /// Gets the current connection status.
        /// </summary>
        public N2nNative.N2nStatus Status => N2nNative.n2n_android_get_status();

        /// <summary>
        /// Gets whether the edge client is currently running.
        /// </summary>
        public bool IsRunning => N2nNative.n2n_android_is_running();

        /// <summary>
        /// Gets whether the edge is connected to a supernode.
        /// </summary>
        public bool IsConnected => Status == N2nNative.N2nStatus.Connected;

        /// <summary>
        /// Gets the last error message.
        /// </summary>
        public string LastError => N2nNative.GetErrorMessage();

        /// <summary>
        /// Gets the native library version.
        /// </summary>
        public static string Version => N2nNative.GetVersion();

        #endregion

        #region Constructor / Destructor

        /// <summary>
        /// Creates a new N2nEdge instance.
        /// </summary>
        public N2nEdge()
        {
            Initialize();
        }

        /// <summary>
        /// Finalizer
        /// </summary>
        ~N2nEdge()
        {
            Dispose(false);
        }

        #endregion

        #region Initialization

        private void Initialize()
        {
            if (_initialized) return;

            lock (_initLock)
            {
                if (_initialized) return;

                int result = N2nNative.n2n_android_init();
                if (result != 0)
                {
                    throw new InvalidOperationException($"Failed to initialize n2n library: error {result}");
                }

                // Set up callbacks
                SetupCallbacks();

                _initialized = true;
            }
        }

        private void SetupCallbacks()
        {
            lock (_callbackLock)
            {
                // Create delegates and pin them with GCHandle to prevent garbage collection
                _statusCallbackDelegate = OnNativeStatusCallback;
                _errorCallbackDelegate = OnNativeErrorCallback;
                _logCallbackDelegate = OnNativeLogCallback;
                _socketCallbackDelegate = OnNativeSocketCallback;
                _ipAssignedCallbackDelegate = OnNativeIpAssignedCallback;

                // Pin delegates to prevent GC from moving/collecting them during native calls
                _statusCallbackHandle = GCHandle.Alloc(_statusCallbackDelegate);
                _errorCallbackHandle = GCHandle.Alloc(_errorCallbackDelegate);
                _logCallbackHandle = GCHandle.Alloc(_logCallbackDelegate);
                _socketCallbackHandle = GCHandle.Alloc(_socketCallbackDelegate);
                _ipAssignedCallbackHandle = GCHandle.Alloc(_ipAssignedCallbackDelegate);

                N2nNative.n2n_android_set_status_callback(_statusCallbackDelegate, IntPtr.Zero);
                N2nNative.n2n_android_set_error_callback(_errorCallbackDelegate, IntPtr.Zero);
                N2nNative.n2n_android_set_log_callback(_logCallbackDelegate, IntPtr.Zero);
                N2nNative.n2n_android_set_socket_callback(_socketCallbackDelegate, IntPtr.Zero);
                N2nNative.n2n_android_set_ip_assigned_callback(_ipAssignedCallbackDelegate, IntPtr.Zero);
            }
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Starts the edge client with the specified configuration.
        /// </summary>
        /// <param name="config">Edge configuration</param>
        /// <param name="tunFd">TUN file descriptor from VpnService</param>
        /// <returns>0 on success, negative on error</returns>
        public int Start(N2nConfiguration config, int tunFd)
        {
            ThrowIfDisposed();

            var validationError = config.Validate();
            if (validationError != null)
            {
                throw new ArgumentException(validationError, nameof(config));
            }

            if (tunFd < 0)
            {
                throw new ArgumentException("Invalid TUN file descriptor", nameof(tunFd));
            }

            var nativeConfig = config.ToNative();
            return N2nNative.n2n_android_start(ref nativeConfig, tunFd);
        }

        /// <summary>
        /// Starts the edge client asynchronously.
        /// </summary>
        /// <param name="config">Edge configuration</param>
        /// <param name="tunFd">TUN file descriptor from VpnService</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Task that completes when the edge is connected or fails</returns>
        public async Task<bool> StartAsync(N2nConfiguration config, int tunFd,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            int result = Start(config, tunFd);
            if (result != 0)
            {
                return false;
            }

            // Wait for connection or error
            var tcs = new TaskCompletionSource<bool>();

            void OnStatusChanged(object? sender, StatusChangedEventArgs e)
            {
                if (e.Status == N2nNative.N2nStatus.Connected)
                {
                    tcs.TrySetResult(true);
                }
                else if (e.Status == N2nNative.N2nStatus.Error ||
                         e.Status == N2nNative.N2nStatus.Stopped)
                {
                    tcs.TrySetResult(false);
                }
            }

            StatusChanged += OnStatusChanged;

            try
            {
                using (cancellationToken.Register(() => tcs.TrySetCanceled()))
                {
                    return await tcs.Task;
                }
            }
            finally
            {
                StatusChanged -= OnStatusChanged;
            }
        }

        /// <summary>
        /// Stops the edge client.
        /// </summary>
        /// <returns>0 on success, negative on error</returns>
        public int Stop()
        {
            ThrowIfDisposed();
            return N2nNative.n2n_android_stop();
        }

        /// <summary>
        /// Stops the edge client asynchronously.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (!IsRunning)
            {
                return;
            }

            var tcs = new TaskCompletionSource<bool>();

            void OnStatusChanged(object? sender, StatusChangedEventArgs e)
            {
                if (e.Status == N2nNative.N2nStatus.Stopped)
                {
                    tcs.TrySetResult(true);
                }
            }

            StatusChanged += OnStatusChanged;

            try
            {
                Stop();

                using (cancellationToken.Register(() => tcs.TrySetCanceled()))
                {
                    await tcs.Task;
                }
            }
            finally
            {
                StatusChanged -= OnStatusChanged;
            }
        }

        /// <summary>
        /// Gets current statistics.
        /// </summary>
        public N2nStatistics GetStatistics()
        {
            ThrowIfDisposed();

            var nativeStats = new N2nNative.N2nStats();
            N2nNative.n2n_android_get_stats(ref nativeStats);

            return new N2nStatistics
            {
                TxPackets = nativeStats.TxPackets,
                RxPackets = nativeStats.RxPackets,
                TxBytes = nativeStats.TxBytes,
                RxBytes = nativeStats.RxBytes,
                TxP2P = nativeStats.TxP2P,
                RxP2P = nativeStats.RxP2P,
                TxSupernode = nativeStats.TxSupernode,
                RxSupernode = nativeStats.RxSupernode,
                ConnectedPeers = nativeStats.ConnectedPeers,
                Uptime = TimeSpan.FromSeconds(nativeStats.UptimeSeconds)
            };
        }

        /// <summary>
        /// Sets the log level.
        /// </summary>
        /// <param name="level">Log level (0=error only, 4=debug)</param>
        public void SetLogLevel(int level)
        {
            ThrowIfDisposed();
            N2nNative.n2n_android_set_log_level(level);
        }

        /// <summary>
        /// Gets the UDP socket file descriptor.
        /// This should be protected from the VPN using VpnService.Protect() to avoid routing loops.
        /// </summary>
        /// <returns>Socket file descriptor, or -1 if not running</returns>
        public int GetSocket()
        {
            ThrowIfDisposed();
            return N2nNative.n2n_android_get_socket();
        }

        /// <summary>
        /// Default timeout for IP request from supernode (30 seconds).
        /// </summary>
        private const int DefaultIpRequestTimeoutMs = 30000;

        /// <summary>
        /// Requests an IP address from the supernode (auto IP mode).
        /// This method connects to the supernode to request an automatic IP assignment.
        /// The IpAssigned event will be raised when the IP is assigned.
        /// </summary>
        /// <param name="config">Configuration with IpMode set to Auto</param>
        /// <param name="cancellationToken">Cancellation token (default timeout of 30 seconds if not provided)</param>
        /// <returns>The assigned IP address and netmask</returns>
        /// <exception cref="OperationCanceledException">Thrown if the operation times out or is cancelled</exception>
        /// <exception cref="InvalidOperationException">Thrown if IpMode is not Auto or if the request fails</exception>
        public async Task<(string IpAddress, string Netmask)> RequestIpAsync(
            N2nConfiguration config,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (config.IpMode != N2nNative.N2nIpMode.Auto)
            {
                throw new InvalidOperationException("RequestIpAsync requires IpMode to be Auto");
            }

            var tcs = new TaskCompletionSource<(string, string)>();

            void OnIpAssigned(object? sender, IpAssignedEventArgs e)
            {
                tcs.TrySetResult((e.IpAddress, e.Netmask));
            }

            void OnError(object? sender, ErrorEventArgs e)
            {
                tcs.TrySetException(new InvalidOperationException($"Failed to get IP: {e.Message}"));
            }

            IpAssigned += OnIpAssigned;
            ErrorOccurred += OnError;

            // Create a linked token with default timeout if no cancellation token provided
            using var timeoutCts = new CancellationTokenSource(DefaultIpRequestTimeoutMs);
            using var linkedCts = cancellationToken == default
                ? timeoutCts
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                var nativeConfig = config.ToNative();
                int result = N2nNative.n2n_android_request_ip(ref nativeConfig);

                if (result != 0)
                {
                    throw new InvalidOperationException($"Failed to request IP: error {result}, {LastError}");
                }

                using (linkedCts.Token.Register(() => tcs.TrySetCanceled(linkedCts.Token)))
                {
                    return await tcs.Task;
                }
            }
            finally
            {
                IpAssigned -= OnIpAssigned;
                ErrorOccurred -= OnError;
            }
        }

        /// <summary>
        /// Gets the last assigned IP address (auto IP mode).
        /// </summary>
        /// <param name="ipAddress">The assigned IP address, or null if not assigned</param>
        /// <param name="netmask">The assigned netmask, or null if not assigned</param>
        /// <returns>true if an IP has been assigned, false otherwise</returns>
        public bool GetAssignedIp(out string? ipAddress, out string? netmask)
        {
            return N2nNative.GetAssignedIp(out ipAddress, out netmask);
        }

        #endregion

        #region Native Callbacks

        /// <summary>
        /// Safely marshals a string from an IntPtr, handling potential invalid pointers.
        /// </summary>
        private static string SafeMarshalString(IntPtr ptr, string defaultValue)
        {
            if (ptr == IntPtr.Zero)
                return defaultValue;

            try
            {
                return Marshal.PtrToStringAnsi(ptr) ?? defaultValue;
            }
            catch (AccessViolationException)
            {
                // Pointer was invalid or memory was freed
                Log.Warn("N2nEdge", "AccessViolationException during string marshalling");
                return defaultValue;
            }
            catch (Exception ex)
            {
                Log.Warn("N2nEdge", $"Exception during string marshalling: {ex.Message}");
                return defaultValue;
            }
        }

        private void OnNativeStatusCallback(N2nNative.N2nStatus status, IntPtr userData)
        {
            // Check disposed state FIRST to prevent use-after-free
            if (_disposed) return;

            try
            {
                lock (_callbackLock)
                {
                    // Double-check after acquiring lock
                    if (_disposed) return;
                    StatusChanged?.Invoke(this, new StatusChangedEventArgs(status));
                }
            }
            catch (Exception ex)
            {
                Log.Error("N2nEdge", $"Exception in StatusChanged handler: {ex.Message}");
            }
        }

        private void OnNativeErrorCallback(int errorCode, IntPtr errorMessage, IntPtr userData)
        {
            // Check disposed state FIRST to prevent use-after-free
            if (_disposed) return;

            try
            {
                // Marshal string before acquiring lock to minimize lock time
                string message = SafeMarshalString(errorMessage, "Unknown error");

                lock (_callbackLock)
                {
                    // Double-check after acquiring lock
                    if (_disposed) return;
                    ErrorOccurred?.Invoke(this, new ErrorEventArgs(errorCode, message));
                }
            }
            catch (Exception ex)
            {
                Log.Error("N2nEdge", $"Exception in ErrorOccurred handler: {ex.Message}");
            }
        }

        private void OnNativeLogCallback(int level, IntPtr message, IntPtr userData)
        {
            // Check disposed state FIRST to prevent use-after-free
            if (_disposed) return;

            try
            {
                // Marshal string before acquiring lock to minimize lock time
                string logMessage = SafeMarshalString(message, string.Empty);

                lock (_callbackLock)
                {
                    // Double-check after acquiring lock
                    if (_disposed) return;
                    LogReceived?.Invoke(this, new LogEventArgs(level, logMessage));
                }
            }
            catch (Exception ex)
            {
                Log.Error("N2nEdge", $"Exception in LogReceived handler: {ex.Message}");
            }
        }

        private void OnNativeSocketCallback(int socketFd, IntPtr userData)
        {
            // Check disposed state FIRST to prevent use-after-free
            if (_disposed) return;

            try
            {
                lock (_callbackLock)
                {
                    // Double-check after acquiring lock
                    if (_disposed) return;
                    SocketCreated?.Invoke(this, new SocketCreatedEventArgs(socketFd));
                }
            }
            catch (Exception ex)
            {
                Log.Error("N2nEdge", $"Exception in SocketCreated handler: {ex.Message}");
            }
        }

        private void OnNativeIpAssignedCallback(IntPtr ipAddress, IntPtr netmask, IntPtr userData)
        {
            // Check disposed state FIRST to prevent use-after-free
            if (_disposed) return;

            try
            {
                // Marshal strings before acquiring lock to minimize lock time
                string ip = SafeMarshalString(ipAddress, string.Empty);
                string mask = SafeMarshalString(netmask, "255.255.255.0");

                lock (_callbackLock)
                {
                    // Double-check after acquiring lock
                    if (_disposed) return;
                    IpAssigned?.Invoke(this, new IpAssignedEventArgs(ip, mask));
                }
            }
            catch (Exception ex)
            {
                Log.Error("N2nEdge", $"Exception in IpAssigned handler: {ex.Message}");
            }
        }

        #endregion

        #region IDisposable

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(N2nEdge));
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            lock (_initLock)
            {
                if (_disposed) return;

                // Mark as disposed immediately to signal callbacks to stop processing
                _disposed = true;

                if (disposing)
                {
                    // Stop if running - check _initialized to avoid calling native code unnecessarily
                    if (_initialized)
                    {
                        try
                        {
                            if (N2nNative.n2n_android_is_running())
                            {
                                N2nNative.n2n_android_stop();
                            }
                        }
                        catch
                        {
                            // Ignore errors during dispose
                        }
                    }
                }

                // Clear native callbacks using no-op callbacks instead of null
                // This prevents null pointer dereference in native code
                if (_initialized)
                {
                    lock (_callbackLock)
                    {
                        try
                        {
                            // Replace with no-op callbacks to prevent crashes if native code
                            // tries to invoke callbacks during or after cleanup
                            N2nNative.n2n_android_set_status_callback(NoOpStatusCallback, IntPtr.Zero);
                            N2nNative.n2n_android_set_error_callback(NoOpErrorCallback, IntPtr.Zero);
                            N2nNative.n2n_android_set_log_callback(NoOpLogCallback, IntPtr.Zero);
                            N2nNative.n2n_android_set_socket_callback(NoOpSocketCallback, IntPtr.Zero);
                            N2nNative.n2n_android_set_ip_assigned_callback(NoOpIpAssignedCallback, IntPtr.Zero);
                        }
                        catch
                        {
                            // Ignore errors clearing callbacks
                        }

                        // Free GCHandles to allow garbage collection of delegates
                        FreeGCHandle(ref _statusCallbackHandle);
                        FreeGCHandle(ref _errorCallbackHandle);
                        FreeGCHandle(ref _logCallbackHandle);
                        FreeGCHandle(ref _socketCallbackHandle);
                        FreeGCHandle(ref _ipAssignedCallbackHandle);

                        // Now safe to null the delegates
                        _statusCallbackDelegate = null;
                        _errorCallbackDelegate = null;
                        _logCallbackDelegate = null;
                        _socketCallbackDelegate = null;
                        _ipAssignedCallbackDelegate = null;
                    }

                    // Now cleanup native library
                    try
                    {
                        N2nNative.n2n_android_cleanup();
                    }
                    catch
                    {
                        // Ignore errors during cleanup
                    }

                    _initialized = false;
                }
            }
        }

        /// <summary>
        /// Safely frees a GCHandle if it is allocated.
        /// </summary>
        private static void FreeGCHandle(ref GCHandle handle)
        {
            if (handle.IsAllocated)
            {
                try
                {
                    handle.Free();
                }
                catch
                {
                    // Ignore - handle may already be freed
                }
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        #endregion
    }

    #region Event Args Classes

    /// <summary>
    /// Event arguments for status changes.
    /// </summary>
    public class StatusChangedEventArgs : EventArgs
    {
        public N2nNative.N2nStatus Status { get; }

        public StatusChangedEventArgs(N2nNative.N2nStatus status)
        {
            Status = status;
        }
    }

    /// <summary>
    /// Event arguments for errors.
    /// </summary>
    public class ErrorEventArgs : EventArgs
    {
        public int ErrorCode { get; }
        public string Message { get; }

        public ErrorEventArgs(int errorCode, string message)
        {
            ErrorCode = errorCode;
            Message = message;
        }
    }

    /// <summary>
    /// Event arguments for log messages.
    /// </summary>
    public class LogEventArgs : EventArgs
    {
        public int Level { get; }
        public string Message { get; }

        public LogEventArgs(int level, string message)
        {
            Level = level;
            Message = message;
        }
    }

    /// <summary>
    /// Event arguments for socket creation.
    /// </summary>
    public class SocketCreatedEventArgs : EventArgs
    {
        /// <summary>
        /// The file descriptor of the newly created socket.
        /// On Android, this socket MUST be protected using VpnService.Protect() to avoid routing loops.
        /// </summary>
        public int SocketFd { get; }

        public SocketCreatedEventArgs(int socketFd)
        {
            SocketFd = socketFd;
        }
    }

    /// <summary>
    /// Event arguments for IP address assignment (auto IP mode).
    /// </summary>
    public class IpAssignedEventArgs : EventArgs
    {
        /// <summary>
        /// The assigned IP address (e.g., "10.128.0.5").
        /// </summary>
        public string IpAddress { get; }

        /// <summary>
        /// The assigned network mask (e.g., "255.255.255.0").
        /// </summary>
        public string Netmask { get; }

        public IpAssignedEventArgs(string ipAddress, string netmask)
        {
            IpAddress = ipAddress;
            Netmask = netmask;
        }
    }

    #endregion

    #region Statistics Class

    /// <summary>
    /// Runtime statistics for the edge client.
    /// </summary>
    public class N2nStatistics
    {
        public ulong TxPackets { get; set; }
        public ulong RxPackets { get; set; }
        public ulong TxBytes { get; set; }
        public ulong RxBytes { get; set; }
        public uint TxP2P { get; set; }
        public uint RxP2P { get; set; }
        public uint TxSupernode { get; set; }
        public uint RxSupernode { get; set; }
        public uint ConnectedPeers { get; set; }
        public TimeSpan Uptime { get; set; }

        public override string ToString()
        {
            return $"Packets: TX={TxPackets}, RX={RxPackets} | " +
                   $"Bytes: TX={TxBytes}, RX={RxBytes} | " +
                   $"Peers: {ConnectedPeers} | " +
                   $"Uptime: {Uptime}";
        }
    }

    #endregion
}
