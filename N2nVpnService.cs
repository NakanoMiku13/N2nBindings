using Android.App;
using Android.Content;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using Android.Runtime;
using System;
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

        #endregion

        #region Fields

        private N2nEdge? _edge;
        private ParcelFileDescriptor? _vpnInterface;
        private N2nConfiguration? _config;
        private bool _isRunning;

        // Wake locks to prevent Android from suspending the VPN
        private PowerManager.WakeLock? _wakeLock;
        private WifiManager.WifiLock? _wifiLock;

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
            if (_isRunning)
            {
                return;
            }

            // Run the async startup in a separate task
            Task.Run(async () => await StartVpnAsync(intent));
        }

        private async Task StartVpnAsync(Intent? intent)
        {
            try
            {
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
                        StopSelf();
                        return;
                    }
                }
                else
                {
                    // Validate required fields for Auto mode (community, supernode)
                    if (string.IsNullOrWhiteSpace(_config.Community))
                    {
                        OnError("Community name is required");
                        StopSelf();
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(_config.Supernode))
                    {
                        OnError("Supernode address is required");
                        StopSelf();
                        return;
                    }
                }

                // Start foreground service
                StartForeground(NotificationId, CreateNotification("Connecting..."));
                UpdateStatus(N2nNative.N2nStatus.Starting);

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
                        using var cts = new CancellationTokenSource(AutoIpTimeoutMs);
                        var (assignedIp, assignedNetmask) = await _edge.RequestIpAsync(_config, cts.Token);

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
                    catch (System.OperationCanceledException)
                    {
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

                // Now establish VPN interface with the actual IP (static or auto-assigned)
                _vpnInterface = EstablishVpnInterface(_config);
                if (_vpnInterface == null)
                {
                    OnError("Failed to establish VPN interface");
                    CleanupVpn();
                    StopSelf();
                    return;
                }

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
            catch (Exception ex)
            {
                OnError($"Exception starting VPN: {ex.Message}");
                CleanupVpn();
                StopSelf();
            }
        }

        private void StopVpn()
        {
            if (!_isRunning && _edge == null)
            {
                return;
            }

            try
            {
                UpdateStatus(N2nNative.N2nStatus.Disconnecting);

                _edge?.Stop();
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
                StopForeground(StopForegroundFlags.Remove);
                StopSelf();
            }
        }

        private void AcquireWakeLocks()
        {
            try
            {
                // CPU wake lock - keeps CPU running
                if (_wakeLock == null)
                {
                    var powerManager = (PowerManager?)GetSystemService(PowerService);
                    if (powerManager != null)
                    {
                        _wakeLock = powerManager.NewWakeLock(WakeLockFlags.Partial, "N2N::VpnWakeLock");
                        _wakeLock.SetReferenceCounted(false);
                        _wakeLock.Acquire();
                        Android.Util.Log.Info("N2N", "CPU WakeLock acquired");
                    }
                }

                // WiFi lock - keeps WiFi radio active (important for VPN over WiFi)
                if (_wifiLock == null)
                {
                    var wifiManager = (WifiManager?)GetSystemService(WifiService);
                    if (wifiManager != null)
                    {
                        _wifiLock = wifiManager.CreateWifiLock(WifiMode.FullHighPerf, "N2N::VpnWifiLock");
                        _wifiLock.SetReferenceCounted(false);
                        _wifiLock.Acquire();
                        Android.Util.Log.Info("N2N", "WiFi lock acquired");
                    }
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"Failed to acquire wake locks: {ex.Message}");
            }
        }

        private void ReleaseWakeLocks()
        {
            try
            {
                if (_wakeLock != null)
                {
                    if (_wakeLock.IsHeld)
                    {
                        _wakeLock.Release();
                        Android.Util.Log.Info("N2N", "CPU WakeLock released");
                    }
                    _wakeLock = null;
                }

                if (_wifiLock != null)
                {
                    if (_wifiLock.IsHeld)
                    {
                        _wifiLock.Release();
                        Android.Util.Log.Info("N2N", "WiFi lock released");
                    }
                    _wifiLock = null;
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("N2N", $"Failed to release wake locks: {ex.Message}");
            }
        }

        private void OnEdgeSocketCreated(object? sender, SocketCreatedEventArgs e)
        {
            try
            {
                int sock = e.SocketFd;
                if (sock < 0)
                {
                    Android.Util.Log.Warn("N2N", "Socket created callback: invalid fd");
                    return;
                }

                bool protected_ = Protect(sock);
                Android.Util.Log.Info("N2N", $"Socket created callback: protected fd={sock}: {protected_}");

                if (!protected_)
                {
                    Android.Util.Log.Error("N2N", "Failed to protect n2n socket - VPN traffic may loop!");
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("N2N", $"Exception in socket created callback: {ex.Message}");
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
                Mtu = intent?.GetIntExtra(ExtraMtu, 1400) ?? 1400,
                Encryption = (N2nNative.N2nEncryption)(intent?.GetIntExtra(ExtraEncryption, (int)N2nNative.N2nEncryption.Twofish) ?? (int)N2nNative.N2nEncryption.Twofish),
                IpMode = (N2nNative.N2nIpMode)(intent?.GetIntExtra(ExtraIpMode, (int)N2nNative.N2nIpMode.Static) ?? (int)N2nNative.N2nIpMode.Static)
            };

            return config;
        }

        #endregion

        #region Notifications

        private void CreateNotificationChannel()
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

        private Notification CreateNotification(string status)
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

        private void UpdateNotification(string status)
        {
            var notificationManager = GetSystemService(NotificationService) as NotificationManager;
            notificationManager?.Notify(NotificationId, CreateNotification(status));
        }

        #endregion

        #region Event Handlers

        private void OnEdgeStatusChanged(object? sender, StatusChangedEventArgs e)
        {
            UpdateStatus(e.Status);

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

        private void OnEdgeError(object? sender, ErrorEventArgs e)
        {
            OnError(e.Message);
        }

        private void OnEdgeLog(object? sender, LogEventArgs e)
        {
            // Log messages can be forwarded to Android logging
            Android.Util.Log.Debug("N2N", e.Message);
        }

        private static void UpdateStatus(N2nNative.N2nStatus status)
        {
            CurrentStatus = status;
            StatusChanged?.Invoke(null, status);
        }

        private static void OnError(string message)
        {
            Android.Util.Log.Error("N2N", message);
            ErrorOccurred?.Invoke(null, message);
        }

        #endregion

        #region Static Helper Methods

        /// <summary>
        /// Creates an intent to start the VPN service.
        /// </summary>
        public static Intent CreateStartIntent(Context context, N2nConfiguration config)
        {
            var intent = new Intent(context, typeof(N2nVpnService));
            intent.SetAction(ActionStart);
            intent.PutExtra(ExtraCommunity, config.Community);
            intent.PutExtra(ExtraSecretKey, config.SecretKey);
            intent.PutExtra(ExtraSupernode, config.Supernode);
            intent.PutExtra(ExtraIpAddress, config.IpAddress);
            intent.PutExtra(ExtraNetmask, config.Netmask);
            intent.PutExtra(ExtraMtu, config.Mtu);
            intent.PutExtra(ExtraEncryption, (int)config.Encryption);
            intent.PutExtra(ExtraIpMode, (int)config.IpMode);
            return intent;
        }

        /// <summary>
        /// Creates an intent to stop the VPN service.
        /// </summary>
        public static Intent CreateStopIntent(Context context)
        {
            var intent = new Intent(context, typeof(N2nVpnService));
            intent.SetAction(ActionStop);
            return intent;
        }

        /// <summary>
        /// Checks if VPN permission is granted.
        /// </summary>
        public static bool HasVpnPermission(Context context)
        {
            var intent = VpnService.Prepare(context);
            return intent == null;
        }

        /// <summary>
        /// Gets the intent to request VPN permission.
        /// Returns null if permission is already granted.
        /// </summary>
        public static Intent? GetVpnPermissionIntent(Context context)
        {
            return VpnService.Prepare(context);
        }

        /// <summary>
        /// Checks if the app is exempt from battery optimization.
        /// Battery optimization can cause the VPN to be suspended.
        /// </summary>
        public static bool IsIgnoringBatteryOptimizations(Context context)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.M)
            {
                return true; // Not applicable before Android M
            }

            var powerManager = (PowerManager?)context.GetSystemService(PowerService);
            return powerManager?.IsIgnoringBatteryOptimizations(context.PackageName) ?? false;
        }

        /// <summary>
        /// Gets the intent to request battery optimization exemption.
        /// Returns null if already exempt or not applicable.
        /// The user must grant this permission manually.
        /// </summary>
        public static Intent? GetBatteryOptimizationIntent(Context context)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.M)
            {
                return null; // Not applicable before Android M
            }

            if (IsIgnoringBatteryOptimizations(context))
            {
                return null; // Already exempt
            }

            var intent = new Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations);
            intent.SetData(Android.Net.Uri.Parse("package:" + context.PackageName));
            return intent;
        }

        #endregion
    }
}
