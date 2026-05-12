using Android.App;
using Android.Content;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using Android.Runtime;
using System;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

namespace N2nBindings
{
    /// <summary>
    /// Android VpnService implementation for n2n edge client.
    /// This service manages the VPN lifecycle and integrates with the native n2n library.
    /// </summary>
    [Service(
        Name = "n2nbindings.N2nVpnService",
        Permission = "android.permission.BIND_VPN_SERVICE",
        Exported = false)]
    [IntentFilter(new[] { "android.net.VpnService" })]
    public class N2nVpnService : VpnService
    {
        #region Constants

        private const int NotificationId = 1;
        private const string ChannelId = "n2n_vpn_channel";
        private const string ChannelName = "N2N VPN Service";

        // Intent actions
        public const string ActionStart = "n2n.action.START";
        public const string ActionStop = "n2n.action.STOP";

        // Intent extras
        public const string ExtraCommunity = "n2n.extra.COMMUNITY";
        public const string ExtraSecretKey = "n2n.extra.SECRET_KEY";
        public const string ExtraSupernode = "n2n.extra.SUPERNODE";
        public const string ExtraIpAddress = "n2n.extra.IP_ADDRESS";
        public const string ExtraNetmask = "n2n.extra.NETMASK";
        public const string ExtraMtu = "n2n.extra.MTU";
        public const string ExtraEncryption = "n2n.extra.ENCRYPTION";
        public const string ExtraIpMode = "n2n.extra.IP_MODE";
        public const string ExtraMacAddress = "n2n.extra.MAC_ADDRESS";
        public const string ExtraRegisterInterval = "n2n.extra.REGISTER_INTERVAL";
        public const string ExtraRegisterTtl = "n2n.extra.REGISTER_TTL";
        public const string ExtraMacAddressMode = "n2n.extra.MAC_ADDRESS_MODE";

        // SharedPreferences
        private const string PrefName = "n2n_prefs";
        private const string PrefKeyFixedMac = "n2n_fixed_mac";

        #endregion

        #region Fields

        private N2nEdge? _edge;
        private ParcelFileDescriptor? _vpnInterface;
        private N2nConfiguration? _config;
        private volatile bool _isRunning;
        private volatile bool _isStarting;
        private volatile bool _isDestroyed;
        private CancellationTokenSource? _startupCts;
        private readonly object _vpnLock = new object();
        private readonly object _androidApiLock = new object();

        // Handler for marshalling calls to main thread
        private Handler? _mainHandler;

        // Wake locks to prevent Android from suspending the VPN
        private PowerManager.WakeLock? _wakeLock;
        private WifiManager.WifiLock? _wifiLock;

        // Static instance tracking for proper event sender
        private static N2nVpnService? _currentInstance;
        private static readonly object _instanceLock = new object();

        #endregion

        #region Static State

        /// <summary>
        /// Gets the current VPN connection status.
        /// </summary>
        public static N2nNative.N2nStatus CurrentStatus { get; private set; } = N2nNative.N2nStatus.Stopped;

        /// <summary>
        /// Event raised when the VPN status changes.
        /// </summary>
        public static event EventHandler<N2nNative.N2nStatus>? StatusChanged;

        /// <summary>
        /// Event raised when an error occurs.
        /// </summary>
        public static event EventHandler<string>? ErrorOccurred;

        #endregion

        #region Service Lifecycle

        public override void OnCreate()
        {
            base.OnCreate();
            _isDestroyed = false;

            // Track current instance for proper event sender
            lock (_instanceLock)
            {
                _currentInstance = this;
            }

            // Create handler on main thread for safe Android API access
            _mainHandler = new Handler(Looper.MainLooper!);
            CreateNotificationChannel();
        }

        [return: GeneratedEnum]
        public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
        {
            var action = intent?.Action;

            switch (action)
            {
                case ActionStart:
                    StartVpn(intent);
                    break;

                case ActionStop:
                    StopVpn();
                    break;

                default:
                    // Unknown action, stop service
                    StopSelf();
                    break;
            }

            return StartCommandResult.Sticky;
        }

        public override void OnDestroy()
        {
            // Mark as destroyed FIRST to prevent background threads from accessing Android objects
            _isDestroyed = true;
            _mainHandler = null;

            // Clear current instance reference
            lock (_instanceLock)
            {
                if (_currentInstance == this)
                {
                    _currentInstance = null;
                }
            }

            StopVpn();
            base.OnDestroy();
        }

        public override IBinder? OnBind(Intent? intent)
        {
            // For VpnService.Prepare() to work
            return null;
        }

        #endregion

        #region VPN Control

        // Timeout for requesting IP from supernode (30 seconds)
        private const int AutoIpTimeoutMs = 30000;

        private void StartVpn(Intent? intent)
        {
            if (_isRunning || _isStarting)
            {
                return;
            }

            _isStarting = true;
            _startupCts = new CancellationTokenSource();

            // Run the async startup in a separate task with proper exception handling
            _ = Task.Run(async () =>
            {
                try
                {
                    await StartVpnAsync(intent, _startupCts.Token);
                }
                catch (System.OperationCanceledException)
                {
                    Android.Util.Log.Info("N2N", "VPN startup was cancelled");
                    OnError("Connection cancelled by user");
                    try
                    {
                        CleanupVpn();
                        StopSelf();
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
                catch (Exception ex)
                {
                    OnError($"Unhandled exception in VPN startup: {ex.Message}");
                    try
                    {
                        CleanupVpn();
                        StopSelf();
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
                finally
                {
                    _isStarting = false;
                }
            });
        }

        private async Task StartVpnAsync(Intent? intent, CancellationToken cancellationToken)
        {
            try
            {
                // Check if service was destroyed or cancelled before we started
                if (_isDestroyed) return;
                cancellationToken.ThrowIfCancellationRequested();

                // Extract configuration from intent
                _config = ExtractConfiguration(intent);

                Android.Util.Log.Info("N2N", $"StartVpn: Community={_config.Community}, Supernode={_config.Supernode}, IP={_config.IpAddress}, IpMode={_config.IpMode}, Encryption={_config.Encryption} ({(int)_config.Encryption})");

                // For Auto mode, we need to request IP first before validating
                // (validation would fail with empty/placeholder IP)
                if (_config.IpMode != N2nNative.N2nIpMode.Auto)
                {
                    var validationError = _config.Validate();
                    if (validationError != null)
                    {
                        OnError($"Invalid configuration: {validationError}");
                        if (!_isDestroyed) StopSelf();
                        return;
                    }
                }
                else
                {
                    // Validate required fields for Auto mode (community, supernode)
                    if (string.IsNullOrWhiteSpace(_config.Community))
                    {
                        OnError("Community name is required");
                        if (!_isDestroyed) StopSelf();
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(_config.Supernode))
                    {
                        OnError("Supernode address is required");
                        if (!_isDestroyed) StopSelf();
                        return;
                    }
                }

                // Check again before accessing Android APIs
                if (_isDestroyed) return;
                cancellationToken.ThrowIfCancellationRequested();

                // Start foreground service
                var notification = CreateNotification("Connecting...");
                if (notification != null && !_isDestroyed)
                {
                    StartForeground(NotificationId, notification);
                }
                UpdateStatus(N2nNative.N2nStatus.Starting);

                // Check before acquiring wake locks
                if (_isDestroyed) return;
                cancellationToken.ThrowIfCancellationRequested();

                // Acquire wake locks to prevent Android from suspending the VPN
                AcquireWakeLocks();

                // Initialize edge (for callbacks)
                _edge = new N2nEdge();
                _edge.StatusChanged += OnEdgeStatusChanged;
                _edge.ErrorOccurred += OnEdgeError;
                _edge.LogReceived += OnEdgeLog;
                _edge.SocketCreated += OnEdgeSocketCreated;

                // For Auto IP mode, request IP from supernode FIRST
                if (_config.IpMode == N2nNative.N2nIpMode.Auto)
                {
                    Android.Util.Log.Info("N2N", "Auto IP mode: Requesting IP from supernode...");
                    UpdateNotification("Requesting IP from supernode...");

                    try
                    {
                        // Use combined token: both user cancellation and timeout
                        using var timeoutCts = new CancellationTokenSource(AutoIpTimeoutMs);
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                        var (assignedIp, assignedNetmask) = await _edge.RequestIpAsync(_config, linkedCts.Token);

                        if (string.IsNullOrEmpty(assignedIp) || assignedIp == "0.0.0.0")
                        {
                            OnError("Failed to get valid IP from supernode");
                            CleanupVpn();
                            StopSelf();
                            return;
                        }

                        Android.Util.Log.Info("N2N", $"Auto IP mode: Received IP={assignedIp}, Netmask={assignedNetmask}");

                        // Update configuration with assigned IP
                        _config.IpAddress = assignedIp;
                        if (!string.IsNullOrEmpty(assignedNetmask))
                        {
                            _config.Netmask = assignedNetmask;
                        }
                    }
                    catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // User cancelled - rethrow to be handled by outer catch
                        throw;
                    }
                    catch (System.OperationCanceledException)
                    {
                        // Timeout
                        OnError($"Timeout waiting for IP assignment from supernode (>{AutoIpTimeoutMs / 1000}s)");
                        CleanupVpn();
                        StopSelf();
                        return;
                    }
                    catch (Exception ex)
                    {
                        OnError($"Failed to request IP from supernode: {ex.Message}");
                        CleanupVpn();
                        StopSelf();
                        return;
                    }
                }

                // Check cancellation before establishing interface
                cancellationToken.ThrowIfCancellationRequested();

                // Now establish VPN interface with the actual IP (static or auto-assigned)
                _vpnInterface = EstablishVpnInterface(_config);
                if (_vpnInterface == null)
                {
                    OnError("Failed to establish VPN interface");
                    CleanupVpn();
                    StopSelf();
                    return;
                }

                // Final cancellation check before starting edge
                cancellationToken.ThrowIfCancellationRequested();

                // Resolve MAC address based on mode before handing config to native
                _config.MacAddress = ResolveMacAddress(_config);

                int fd = _vpnInterface.Fd;
                int result = _edge.Start(_config, fd);

                if (result != 0)
                {
                    OnError($"Failed to start edge: {_edge.LastError}");
                    CleanupVpn();
                    StopSelf();
                    return;
                }

                _isRunning = true;
            }
            catch (System.OperationCanceledException)
            {
                // User cancelled - rethrow for outer handler
                throw;
            }
            catch (Exception ex)
            {
                OnError($"Exception starting VPN: {ex.Message}");
                CleanupVpn();
                StopSelf();
            }
        }

        private void StopVpn()
        {
            // Cancel any ongoing startup operation first
            try
            {
                _startupCts?.Cancel();
            }
            catch
            {
                // Ignore cancellation errors
            }

            lock (_vpnLock)
            {
                if (!_isRunning && _edge == null && !_isStarting)
                {
                    return;
                }

                try
                {
                    UpdateStatus(N2nNative.N2nStatus.Disconnecting);

                    try
                    {
                        _edge?.Stop();
                    }
                    catch (Exception ex)
                    {
                        Android.Util.Log.Warn("N2N", $"Error stopping edge: {ex.Message}");
                    }

                    CleanupVpn();

                    UpdateStatus(N2nNative.N2nStatus.Stopped);
                }
                catch (Exception ex)
                {
                    OnError($"Exception stopping VPN: {ex.Message}");
                }
                finally
                {
                    _isRunning = false;
                    ReleaseWakeLocks();

                    try
                    {
                        StopForeground(StopForegroundFlags.Remove);
                    }
                    catch (Exception ex)
                    {
                        Android.Util.Log.Warn("N2N", $"Error stopping foreground: {ex.Message}");
                    }

                    try
                    {
                        StopSelf();
                    }
                    catch (Exception ex)
                    {
                        Android.Util.Log.Warn("N2N", $"Error stopping self: {ex.Message}");
                    }
                }
            }
        }

        private void AcquireWakeLocks()
        {
            if (_isDestroyed) return;

            try
            {
                // CPU wake lock - keeps CPU running
                if (_wakeLock == null && !_isDestroyed)
                {
                    var powerManager = (PowerManager?)GetSystemService(PowerService);
                    if (powerManager != null && !_isDestroyed)
                    {
                        var wakeLock = powerManager.NewWakeLock(WakeLockFlags.Partial, "N2N::VpnWakeLock");
                        if (wakeLock != null)
                        {
                            wakeLock.SetReferenceCounted(false);
                            wakeLock.Acquire();
                            _wakeLock = wakeLock;
                            Android.Util.Log.Info("N2N", "CPU WakeLock acquired");
                        }
                    }
                }

                // WiFi lock - keeps WiFi radio active (important for VPN over WiFi)
                if (_wifiLock == null && !_isDestroyed)
                {
                    var wifiManager = (WifiManager?)GetSystemService(WifiService);
                    if (wifiManager != null && !_isDestroyed)
                    {
                        var wifiLock = wifiManager.CreateWifiLock(WifiMode.FullHighPerf, "N2N::VpnWifiLock");
                        if (wifiLock != null)
                        {
                            wifiLock.SetReferenceCounted(false);
                            wifiLock.Acquire();
                            _wifiLock = wifiLock;
                            Android.Util.Log.Info("N2N", "WiFi lock acquired");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_isDestroyed)
                {
                    Android.Util.Log.Warn("N2N", $"Failed to acquire wake locks: {ex.Message}");
                }
            }
        }

        private void ReleaseWakeLocks()
        {
            // Note: We still try to release locks even if destroyed, to prevent leaks
            try
            {
                var wakeLock = _wakeLock;
                _wakeLock = null;
                if (wakeLock != null)
                {
                    try
                    {
                        if (wakeLock.IsHeld)
                        {
                            wakeLock.Release();
                            Android.Util.Log.Info("N2N", "CPU WakeLock released");
                        }
                    }
                    catch
                    {
                        // Ignore - lock may already be invalid
                    }
                }

                var wifiLock = _wifiLock;
                _wifiLock = null;
                if (wifiLock != null)
                {
                    try
                    {
                        if (wifiLock.IsHeld)
                        {
                            wifiLock.Release();
                            Android.Util.Log.Info("N2N", "WiFi lock released");
                        }
                    }
                    catch
                    {
                        // Ignore - lock may already be invalid
                    }
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"Failed to release wake locks: {ex.Message}");
            }
        }

        private void OnEdgeSocketCreated(object? sender, SocketCreatedEventArgs e)
        {
            // Early exit if service is destroyed - prevents Java Interop crashes
            if (_isDestroyed) return;

            try
            {
                int sock = e.SocketFd;
                if (sock < 0)
                {
                    Android.Util.Log.Warn("N2N", "Socket created callback: invalid fd");
                    return;
                }

                // Use lock to synchronize Android API access and prevent race with OnDestroy
                bool protected_ = false;
                lock (_androidApiLock)
                {
                    // Double-check after acquiring lock
                    if (_isDestroyed) return;

                    protected_ = Protect(sock);
                }

                Android.Util.Log.Info("N2N", $"Socket created callback: protected fd={sock}: {protected_}");

                if (!protected_ && !_isDestroyed)
                {
                    Android.Util.Log.Error("N2N", "Failed to protect n2n socket - VPN traffic may loop!");
                }
            }
            catch (Java.Lang.IllegalStateException ex)
            {
                // Service was destroyed between check and Protect call
                if (!_isDestroyed)
                {
                    Android.Util.Log.Warn("N2N", $"Service destroyed during socket protection: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                if (!_isDestroyed)
                {
                    Android.Util.Log.Error("N2N", $"Exception in socket created callback: {ex.Message}");
                }
            }
        }

        private void CleanupVpn()
        {
            if (_edge != null)
            {
                _edge.StatusChanged -= OnEdgeStatusChanged;
                _edge.ErrorOccurred -= OnEdgeError;
                _edge.LogReceived -= OnEdgeLog;
                _edge.SocketCreated -= OnEdgeSocketCreated;
                _edge.Dispose();
                _edge = null;
            }

            if (_vpnInterface != null)
            {
                try
                {
                    _vpnInterface.Close();
                }
                catch { /* Ignore */ }
                _vpnInterface = null;
            }

            _config = null;
        }

        #endregion

        #region VPN Interface Setup

        private ParcelFileDescriptor? EstablishVpnInterface(N2nConfiguration config)
        {
            try
            {
                // Parse IP address and netmask to calculate prefix length
                int prefixLength = CalculatePrefixLength(config.Netmask);
                string networkAddress = CalculateNetworkAddress(config.IpAddress, config.Netmask);

                Android.Util.Log.Info("N2N", $"VPN Setup: IP={config.IpAddress}, Netmask={config.Netmask}, Prefix={prefixLength}, Network={networkAddress}, MTU={config.Mtu}");

                // Build VPN interface
                // NOTE: Use blocking mode. Non-blocking mode has issues with select() on Android
                // where the TUN fd stops being detected as ready after some time.
                var builder = new Builder(this)
                    .SetSession("N2N VPN")
                    .SetMtu(config.Mtu)
                    .AddAddress(config.IpAddress, prefixLength)
                    .SetBlocking(true);

                // Add route for the virtual network
                builder.AddRoute(networkAddress, prefixLength);

                // Also add a broader route for the entire private IP range to ensure
                // all n2n traffic is properly routed (helps with peer discovery)
                // Only if not already covered
                if (!networkAddress.StartsWith("10."))
                {
                    builder.AddRoute("10.0.0.0", 8);
                }

                // Add DNS server - Android may mark VPN as "bad" without DNS
                // Using a public DNS that's unlikely to be actually used
                builder.AddDnsServer("8.8.8.8");

                // Allow IPv4 traffic (required on some Android versions)
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Lollipop)
                {
                    builder.AllowFamily(Android.Systems.OsConstants.AfInet);
                }

                // Set metered hint to false to prevent Android from throttling
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                {
                    builder.SetMetered(false);
                }

                Android.Util.Log.Info("N2N", $"VPN Route added: {networkAddress}/{prefixLength} + DNS 8.8.8.8");

                // Allow apps to bypass VPN (optional)
                // builder.AddDisallowedApplication("com.example.app");

                var pfd = builder.Establish();
                if (pfd != null)
                {
                    Android.Util.Log.Info("N2N", $"VPN Interface established, FD={pfd.Fd}");
                }
                return pfd;
            }
            catch (Exception ex)
            {
                OnError($"Failed to establish VPN interface: {ex.Message}");
                return null;
            }
        }

        private static int CalculatePrefixLength(string netmask)
        {
            if (!System.Net.IPAddress.TryParse(netmask, out var maskAddr))
            {
                return 24; // Default to /24
            }

            byte[] bytes = maskAddr.GetAddressBytes();
            int prefixLength = 0;

            foreach (byte b in bytes)
            {
                for (int i = 7; i >= 0; i--)
                {
                    if ((b & (1 << i)) != 0)
                        prefixLength++;
                    else
                        return prefixLength;
                }
            }

            return prefixLength;
        }

        private static string CalculateNetworkAddress(string ipAddress, string netmask)
        {
            if (!System.Net.IPAddress.TryParse(ipAddress, out var ip) ||
                !System.Net.IPAddress.TryParse(netmask, out var mask))
            {
                return "10.0.0.0"; // Default
            }

            byte[] ipBytes = ip.GetAddressBytes();
            byte[] maskBytes = mask.GetAddressBytes();
            byte[] networkBytes = new byte[4];

            for (int i = 0; i < 4; i++)
            {
                networkBytes[i] = (byte)(ipBytes[i] & maskBytes[i]);
            }

            return new System.Net.IPAddress(networkBytes).ToString();
        }

        #endregion

        #region Configuration Extraction

        private N2nConfiguration ExtractConfiguration(Intent? intent)
        {
            var config = new N2nConfiguration
            {
                Community = intent?.GetStringExtra(ExtraCommunity) ?? "",
                SecretKey = intent?.GetStringExtra(ExtraSecretKey) ?? "",
                Supernode = intent?.GetStringExtra(ExtraSupernode) ?? "",
                IpAddress = intent?.GetStringExtra(ExtraIpAddress) ?? "",
                Netmask = intent?.GetStringExtra(ExtraNetmask) ?? "255.255.255.0",
                MacAddress = intent?.GetStringExtra(ExtraMacAddress) ?? "",
                Mtu = intent?.GetIntExtra(ExtraMtu, 1200) ?? 1200,
                Encryption = (N2nNative.N2nEncryption)(intent?.GetIntExtra(ExtraEncryption, (int)N2nNative.N2nEncryption.Twofish) ?? (int)N2nNative.N2nEncryption.Twofish),
                IpMode = (N2nNative.N2nIpMode)(intent?.GetIntExtra(ExtraIpMode, (int)N2nNative.N2nIpMode.Static) ?? (int)N2nNative.N2nIpMode.Static),
                MacMode = (MacAddressMode)(intent?.GetIntExtra(ExtraMacAddressMode, (int)MacAddressMode.RandomFixed) ?? (int)MacAddressMode.RandomFixed),
                RegisterInterval = intent?.GetIntExtra(ExtraRegisterInterval, 30) ?? 30,
                RegisterTtl = intent?.GetIntExtra(ExtraRegisterTtl, 64) ?? 64
            };

            return config;
        }

        #endregion

        #region MAC Resolution

        private string ResolveMacAddress(N2nConfiguration config)
        {
            switch (config.MacMode)
            {
                case MacAddressMode.FullRandom:
                    var mac = N2nConfiguration.GenerateRandomMac();
                    Android.Util.Log.Info("N2N", $"MAC: full-random → {mac}");
                    return mac;

                case MacAddressMode.Device:
                    var deviceMac = GetDeviceMac();
                    if (deviceMac != null)
                    {
                        Android.Util.Log.Info("N2N", $"MAC: device → {deviceMac}");
                        return deviceMac;
                    }
                    Android.Util.Log.Warn("N2N", "MAC: device MAC unavailable (Android restriction), falling back to RandomFixed");
                    return GetOrCreateFixedMac();

                case MacAddressMode.RandomFixed:
                default:
                    return GetOrCreateFixedMac();
            }
        }

        private string GetOrCreateFixedMac()
        {
            try
            {
                var prefs = GetSharedPreferences(PrefName, FileCreationMode.Private);
                var existing = prefs?.GetString(PrefKeyFixedMac, null);
                if (!string.IsNullOrEmpty(existing))
                {
                    Android.Util.Log.Info("N2N", $"MAC: random-fixed (persisted) → {existing}");
                    return existing;
                }
                var generated = N2nConfiguration.GenerateRandomMac();
                prefs?.Edit()?.PutString(PrefKeyFixedMac, generated)?.Apply();
                Android.Util.Log.Info("N2N", $"MAC: random-fixed (new) → {generated}");
                return generated;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"SharedPreferences failed: {ex.Message}");
                return N2nConfiguration.GenerateRandomMac();
            }
        }

        private static string? GetDeviceMac()
        {
            // Primary: sysfs — reliable on Android < 10, restricted on newer versions
            try
            {
                foreach (var name in new[] { "wlan0", "eth0", "wlan1" })
                {
                    var path = $"/sys/class/net/{name}/address";
                    if (File.Exists(path))
                    {
                        var raw = File.ReadAllText(path).Trim().ToUpperInvariant();
                        if (!string.IsNullOrEmpty(raw)
                            && raw != "02:00:00:00:00:00"
                            && raw != "00:00:00:00:00:00")
                            return raw;
                    }
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"MAC sysfs read failed: {ex.Message}");
            }

            // Fallback: .NET NetworkInterface
            try
            {
                foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    var bytes = iface.GetPhysicalAddress().GetAddressBytes();
                    if (bytes.Length != 6) continue;
                    if (bytes.All(b => b == 0)) continue;
                    // Skip Android privacy placeholder 02:00:00:00:00:00
                    if (bytes[0] == 0x02 && bytes.Skip(1).All(b => b == 0)) continue;
                    return string.Join(":", bytes.Select(b => b.ToString("X2")));
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"MAC NetworkInterface read failed: {ex.Message}");
            }

            return null;
        }

        #endregion

        #region Safe Main Thread Execution

        /// <summary>
        /// Safely runs an action on the main thread. Returns false if service is destroyed.
        /// </summary>
        private bool RunOnMainThreadSafe(Action action)
        {
            if (_isDestroyed)
            {
                return false;
            }

            var handler = _mainHandler;
            if (handler == null)
            {
                return false;
            }

            try
            {
                // Check if we're already on the main thread
                if (Looper.MainLooper == Looper.MyLooper())
                {
                    // Synchronize access to Android APIs
                    lock (_androidApiLock)
                    {
                        if (!_isDestroyed)
                        {
                            action();
                        }
                    }
                }
                else
                {
                    handler.Post(() =>
                    {
                        // Synchronize access to Android APIs
                        lock (_androidApiLock)
                        {
                            if (!_isDestroyed)
                            {
                                try
                                {
                                    action();
                                }
                                catch (Java.Lang.IllegalStateException ex)
                                {
                                    // Service was destroyed between check and action
                                    Android.Util.Log.Warn("N2N", $"Service destroyed during action: {ex.Message}");
                                }
                                catch (Exception ex)
                                {
                                    Android.Util.Log.Error("N2N", $"Exception in main thread action: {ex.Message}");
                                }
                            }
                        }
                    });
                }
                return true;
            }
            catch (Java.Lang.IllegalStateException ex)
            {
                // Handler might be invalid if service is being destroyed
                Android.Util.Log.Warn("N2N", $"Handler invalid: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Failed to run on main thread: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Notifications

        private void CreateNotificationChannel()
        {
            // This is called from OnCreate which is always on main thread
            if (_isDestroyed) return;

            try
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                {
                    var channel = new NotificationChannel(
                        ChannelId,
                        ChannelName,
                        NotificationImportance.Default)  // Higher importance to keep service alive
                    {
                        Description = "N2N VPN connection status",
                        LockscreenVisibility = NotificationVisibility.Public
                    };

                    var notificationManager = GetSystemService(NotificationService) as NotificationManager;
                    notificationManager?.CreateNotificationChannel(channel);
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Failed to create notification channel: {ex.Message}");
            }
        }

        /// <summary>
        /// Creates a notification. Must be called on main thread.
        /// </summary>
        private Notification? CreateNotificationInternal(string status)
        {
            if (_isDestroyed) return null;

            try
            {
                var builder = new Notification.Builder(this)
                    .SetContentTitle("N2N VPN")
                    .SetContentText(status)
                    .SetSmallIcon(Android.Resource.Drawable.SymDefAppIcon)
                    .SetOngoing(true)
                    .SetCategory(Notification.CategoryService)
                    .SetVisibility(NotificationVisibility.Public);

                if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                {
                    builder.SetChannelId(ChannelId);
                }

                // Mark as foreground service notification
                if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
                {
                    builder.SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate);
                }

                return builder.Build();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Failed to create notification: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Creates a notification, safe to call from any thread.
        /// </summary>
        private Notification? CreateNotification(string status)
        {
            if (_isDestroyed) return null;

            // If on main thread, create directly
            if (Looper.MainLooper == Looper.MyLooper())
            {
                return CreateNotificationInternal(status);
            }

            // Otherwise we can't return the notification synchronously from another thread
            // This method should only be called during startup which is on Task.Run
            // For that case, we'll create it directly but with extra safety checks
            try
            {
                return CreateNotificationInternal(status);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Failed to create notification from background: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Updates the notification, safe to call from any thread.
        /// </summary>
        private void UpdateNotification(string status)
        {
            if (_isDestroyed) return;

            RunOnMainThreadSafe(() =>
            {
                try
                {
                    var notification = CreateNotificationInternal(status);
                    if (notification != null)
                    {
                        var notificationManager = GetSystemService(NotificationService) as NotificationManager;
                        notificationManager?.Notify(NotificationId, notification);
                    }
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Error("N2N", $"Failed to update notification: {ex.Message}");
                }
            });
        }

        #endregion

        #region Event Handlers

        private void OnEdgeStatusChanged(object? sender, StatusChangedEventArgs e)
        {
            // Early exit if service is destroyed - prevents Java Interop crashes
            if (_isDestroyed) return;

            try
            {
                // UpdateStatus is safe - it only updates static state and invokes static event
                UpdateStatus(e.Status);

                // Check again after UpdateStatus in case service was destroyed
                if (_isDestroyed) return;

                string statusText = e.Status switch
                {
                    N2nNative.N2nStatus.Connecting => "Connecting...",
                    N2nNative.N2nStatus.Connected => "Connected",
                    N2nNative.N2nStatus.Disconnecting => "Disconnecting...",
                    N2nNative.N2nStatus.Error => "Error",
                    _ => "Unknown"
                };

                UpdateNotification(statusText);
            }
            catch (Java.Lang.IllegalStateException ex)
            {
                // Service was destroyed during callback
                if (!_isDestroyed)
                {
                    Android.Util.Log.Warn("N2N", $"Service destroyed in OnEdgeStatusChanged: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                if (!_isDestroyed)
                {
                    Android.Util.Log.Error("N2N", $"Exception in OnEdgeStatusChanged: {ex.Message}");
                }
            }
        }

        private void OnEdgeError(object? sender, ErrorEventArgs e)
        {
            // Early exit if service is destroyed - prevents Java Interop crashes
            if (_isDestroyed) return;

            try
            {
                // OnError is safe - it only logs and invokes static event
                OnError(e.Message);
            }
            catch (Java.Lang.IllegalStateException ex)
            {
                // Service was destroyed during callback
                if (!_isDestroyed)
                {
                    Android.Util.Log.Warn("N2N", $"Service destroyed in OnEdgeError: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                if (!_isDestroyed)
                {
                    Android.Util.Log.Error("N2N", $"Exception in OnEdgeError: {ex.Message}");
                }
            }
        }

        private void OnEdgeLog(object? sender, LogEventArgs e)
        {
            // Early exit if service is destroyed - prevents Java Interop crashes
            if (_isDestroyed) return;

            try
            {
                // Log messages can be forwarded to Android logging
                // Android.Util.Log is static and thread-safe
                Android.Util.Log.Debug("N2N", e.Message);
            }
            catch
            {
                // Ignore logging errors - logging should never cause crashes
            }
        }

        private static void UpdateStatus(N2nNative.N2nStatus status)
        {
            CurrentStatus = status;
            try
            {
                // Get current instance for proper sender (avoids null sender issues)
                N2nVpnService? sender;
                lock (_instanceLock)
                {
                    sender = _currentInstance;
                }
                StatusChanged?.Invoke(sender, status);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Exception in StatusChanged handler: {ex.Message}");
            }
        }

        private static void OnError(string message)
        {
            Android.Util.Log.Error("N2N", message);
            try
            {
                // Get current instance for proper sender (avoids null sender issues)
                N2nVpnService? sender;
                lock (_instanceLock)
                {
                    sender = _currentInstance;
                }
                ErrorOccurred?.Invoke(sender, message);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Exception in ErrorOccurred handler: {ex.Message}");
            }
        }

        #endregion

        #region Static Helper Methods

        /// <summary>
        /// Cancels an ongoing VPN connection attempt.
        /// This is useful when the connection is stuck (e.g., waiting for supernode).
        /// </summary>
        /// <param name="context">Android context</param>
        public static void CancelConnection(Context context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            Android.Util.Log.Info("N2N", "CancelConnection requested");

            // Cancel via the current instance's startup CTS
            N2nVpnService? instance;
            lock (_instanceLock)
            {
                instance = _currentInstance;
            }

            if (instance != null && instance._isStarting)
            {
                try
                {
                    instance._startupCts?.Cancel();
                    Android.Util.Log.Info("N2N", "Startup cancellation requested");
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Warn("N2N", $"Error cancelling startup: {ex.Message}");
                }
            }

            // Also send stop intent to ensure service stops
            try
            {
                var intent = CreateStopIntent(context);
                context.StartService(intent);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"Error sending stop intent: {ex.Message}");
            }
        }

        /// <summary>
        /// Gets whether a connection attempt is in progress.
        /// </summary>
        public static bool IsConnecting
        {
            get
            {
                N2nVpnService? instance;
                lock (_instanceLock)
                {
                    instance = _currentInstance;
                }
                return instance?._isStarting ?? false;
            }
        }

        /// <summary>
        /// Creates an intent to start the VPN service.
        /// </summary>
        /// <param name="context">Android context</param>
        /// <param name="config">VPN configuration</param>
        /// <returns>Intent to start the service</returns>
        /// <exception cref="ArgumentNullException">Thrown if context or config is null</exception>
        public static Intent CreateStartIntent(Context context, N2nConfiguration config)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            var intent = new Intent(context, typeof(N2nVpnService));
            intent.SetAction(ActionStart);
            intent.PutExtra(ExtraCommunity, config.Community ?? string.Empty);
            intent.PutExtra(ExtraSecretKey, config.SecretKey ?? string.Empty);
            intent.PutExtra(ExtraSupernode, config.Supernode ?? string.Empty);
            intent.PutExtra(ExtraIpAddress, config.IpAddress ?? string.Empty);
            intent.PutExtra(ExtraNetmask, config.Netmask ?? "255.255.255.0");
            intent.PutExtra(ExtraMtu, config.Mtu);
            intent.PutExtra(ExtraEncryption, (int)config.Encryption);
            intent.PutExtra(ExtraIpMode, (int)config.IpMode);
            intent.PutExtra(ExtraMacAddress, config.MacAddress ?? string.Empty);
            intent.PutExtra(ExtraRegisterInterval, config.RegisterInterval);
            intent.PutExtra(ExtraRegisterTtl, config.RegisterTtl);
            return intent;
        }

        /// <summary>
        /// Creates an intent to stop the VPN service.
        /// </summary>
        /// <param name="context">Android context</param>
        /// <returns>Intent to stop the service</returns>
        /// <exception cref="ArgumentNullException">Thrown if context is null</exception>
        public static Intent CreateStopIntent(Context context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            var intent = new Intent(context, typeof(N2nVpnService));
            intent.SetAction(ActionStop);
            return intent;
        }

        /// <summary>
        /// Checks if VPN permission is granted.
        /// </summary>
        /// <param name="context">Android context</param>
        /// <returns>True if permission is granted, false otherwise</returns>
        /// <exception cref="ArgumentNullException">Thrown if context is null</exception>
        public static bool HasVpnPermission(Context context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            try
            {
                var intent = VpnService.Prepare(context);
                return intent == null;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Error checking VPN permission: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Gets the intent to request VPN permission.
        /// Returns null if permission is already granted.
        /// </summary>
        /// <param name="context">Android context</param>
        /// <returns>Intent to request permission, or null if already granted</returns>
        /// <exception cref="ArgumentNullException">Thrown if context is null</exception>
        public static Intent? GetVpnPermissionIntent(Context context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            try
            {
                return VpnService.Prepare(context);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Error getting VPN permission intent: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Checks if the app is exempt from battery optimization.
        /// Battery optimization can cause the VPN to be suspended.
        /// </summary>
        /// <param name="context">Android context</param>
        /// <returns>True if exempt, false otherwise</returns>
        /// <exception cref="ArgumentNullException">Thrown if context is null</exception>
        public static bool IsIgnoringBatteryOptimizations(Context context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            if (Build.VERSION.SdkInt < BuildVersionCodes.M)
            {
                return true; // Not applicable before Android M
            }

            try
            {
                var powerManager = (PowerManager?)context.GetSystemService(PowerService);
                return powerManager?.IsIgnoringBatteryOptimizations(context.PackageName) ?? false;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Error checking battery optimization: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Gets the intent to request battery optimization exemption.
        /// Returns null if already exempt or not applicable.
        /// The user must grant this permission manually.
        /// </summary>
        /// <param name="context">Android context</param>
        /// <returns>Intent to request exemption, or null if not needed</returns>
        /// <exception cref="ArgumentNullException">Thrown if context is null</exception>
        public static Intent? GetBatteryOptimizationIntent(Context context)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            if (Build.VERSION.SdkInt < BuildVersionCodes.M)
            {
                return null; // Not applicable before Android M
            }

            try
            {
                if (IsIgnoringBatteryOptimizations(context))
                {
                    return null; // Already exempt
                }

                var intent = new Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations);
                intent.SetData(Android.Net.Uri.Parse("package:" + context.PackageName));
                return intent;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Error getting battery optimization intent: {ex.Message}");
                return null;
            }
        }

        #endregion
    }
}
