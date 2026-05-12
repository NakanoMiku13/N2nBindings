using System;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace N2nBindings
{
    /// <summary>
    /// Configuration for the n2n edge client.
    /// Provides a high-level, validated configuration class for C# applications.
    /// </summary>
    /// <summary>
    /// Controls how the virtual interface MAC address is determined on each connection.
    /// </summary>
    public enum MacAddressMode
    {
        /// <summary>
        /// Generate a random MAC once and persist it globally across all connections and restarts.
        /// Recommended default: stable virtual identity that prevents supernode peer table churn.
        /// </summary>
        RandomFixed = 0,

        /// <summary>
        /// Generate a brand new random MAC on every connection attempt.
        /// Maximum anonymity; will cause supernode peer table churn on retries.
        /// </summary>
        FullRandom = 1,

        /// <summary>
        /// Use the device's hardware MAC address.
        /// On Android 10+, hardware MAC access is restricted by the OS;
        /// falls back to RandomFixed behavior if unavailable.
        /// </summary>
        Device = 2
    }

    public class N2nConfiguration
    {
        #region Network Identification

        /// <summary>
        /// Community name (virtual network identifier).
        /// Required. Maximum 19 characters.
        /// </summary>
        [Required(ErrorMessage = "Community name is required")]
        [StringLength(19, MinimumLength = 1, ErrorMessage = "Community must be 1-19 characters")]
        public string Community { get; set; } = string.Empty;

        /// <summary>
        /// Encryption key/password for the community.
        /// Optional but recommended for security.
        /// </summary>
        [StringLength(255, ErrorMessage = "Secret key must be less than 256 characters")]
        public string SecretKey { get; set; } = string.Empty;

        #endregion

        #region Supernode Configuration

        /// <summary>
        /// Primary supernode address in format "host:port".
        /// Required.
        /// </summary>
        [Required(ErrorMessage = "Supernode address is required")]
        public string Supernode { get; set; } = string.Empty;

        /// <summary>
        /// Backup supernode address in format "host:port".
        /// Optional.
        /// </summary>
        public string? Supernode2 { get; set; }

        #endregion

        #region Local Network Configuration

        /// <summary>
        /// Local IP address for this edge node.
        /// Required for Static IP mode. Must be a valid IPv4 address.
        /// For Auto IP mode, this can be empty and will be filled after RequestIpAsync() succeeds.
        /// </summary>
        public string IpAddress { get; set; } = string.Empty;

        /// <summary>
        /// Network mask for the virtual network.
        /// Default: "255.255.255.0"
        /// </summary>
        public string Netmask { get; set; } = "255.255.255.0";

        /// <summary>
        /// MAC address for the virtual interface.
        /// Optional. If empty, a random MAC will be generated.
        /// Format: "AA:BB:CC:DD:EE:FF"
        /// </summary>
        public string? MacAddress { get; set; }

        #endregion

        #region Connection Options

        /// <summary>
        /// Maximum Transmission Unit size.
        /// Default: 1400. Valid range: 100-65535.
        /// </summary>
        [Range(100, 65535, ErrorMessage = "MTU must be between 100 and 65535")]
        public int Mtu { get; set; } = 1200;

        /// <summary>
        /// Local UDP port for n2n traffic.
        /// Default: 0 (auto-select).
        /// </summary>
        [Range(0, 65535, ErrorMessage = "Port must be between 0 and 65535")]
        public int LocalPort { get; set; } = 0;

        /// <summary>
        /// Encryption algorithm to use.
        /// Default: Twofish
        /// </summary>
        public N2nNative.N2nEncryption Encryption { get; set; } = N2nNative.N2nEncryption.Twofish;

        /// <summary>
        /// IP address assignment mode.
        /// Static: Use the IpAddress property (user-defined).
        /// Auto: Request IP from supernode using RequestIpAsync().
        /// Default: Static
        /// </summary>
        public N2nNative.N2nIpMode IpMode { get; set; } = N2nNative.N2nIpMode.Static;

        /// <summary>
        /// Controls how the virtual interface MAC address is determined.
        /// Default: RandomFixed — generates once and persists, preventing supernode churn.
        /// </summary>
        public MacAddressMode MacMode { get; set; } = MacAddressMode.RandomFixed;

        #endregion

        #region Behavior Flags

        /// <summary>
        /// Allow direct peer-to-peer connections.
        /// Default: true. Recommended for performance.
        /// </summary>
        public bool AllowP2P { get; set; } = true;

        /// <summary>
        /// Accept packets that are not destined for this interface.
        /// Default: false. Enable for routing scenarios.
        /// </summary>
        public bool AllowRouting { get; set; } = false;

        /// <summary>
        /// Enable header encryption for additional security.
        /// Default: false. Requires all edges to use the same setting.
        /// </summary>
        public bool HeaderEncryption { get; set; } = false;

        /// <summary>
        /// Enable packet compression.
        /// Default: false. Can reduce bandwidth but increases CPU usage.
        /// </summary>
        public bool Compression { get; set; } = false;

        #endregion

        #region Advanced Options

        /// <summary>
        /// Supernode registration interval in seconds.
        /// Default: 20 (matches REGISTER_SUPER_INTERVAL_DFL in the native library).
        ///
        /// This value controls two timers in the native edge loop:
        ///   - Normal renewal:  fires every register_interval seconds
        ///   - Fast retry:      fires every register_interval / 10 seconds while sn_wait=1
        ///
        /// IMPORTANT: integer division applies to the fast-retry path.
        /// Setting this to a value below 10 truncates the fast-retry interval to 0,
        /// causing the edge to hammer the supernode on every main loop iteration
        /// while waiting for a registration ACK.
        /// </summary>
        [Range(1, 3600, ErrorMessage = "Register interval must be between 1 and 3600 seconds")]
        public int RegisterInterval { get; set; } = 30;

        /// <summary>
        /// IP TTL for UDP registration packets sent to the supernode and peers.
        /// Default: 64. Controls how many router hops the registration packet can traverse.
        /// A value of 1 means the packet cannot cross any router — only valid if the
        /// supernode is on the same local subnet, which is almost never the case.
        /// </summary>
        [Range(1, 255, ErrorMessage = "Register TTL must be between 1 and 255")]
        public int RegisterTtl { get; set; } = 64;

        #endregion

        #region Validation

        /// <summary>
        /// Validates the configuration and returns any error messages.
        /// </summary>
        /// <returns>Null if valid, error message if invalid</returns>
        public string? Validate()
        {
            if (string.IsNullOrWhiteSpace(Community))
                return "Community name is required";

            if (Community.Length > 19)
                return "Community name must be 19 characters or less";

            if (string.IsNullOrWhiteSpace(Supernode))
                return "Supernode address is required";

            if (!IsValidSupernodeAddress(Supernode))
                return "Supernode address must be in format 'host:port'";

            if (!string.IsNullOrEmpty(Supernode2) && !IsValidSupernodeAddress(Supernode2))
                return "Supernode2 address must be in format 'host:port'";

            // IP address validation depends on mode
            if (IpMode == N2nNative.N2nIpMode.Static)
            {
                if (string.IsNullOrWhiteSpace(IpAddress))
                    return "IP address is required for Static IP mode";

                if (!IsValidIpAddress(IpAddress))
                    return "IP address is not valid";
            }
            else if (IpMode == N2nNative.N2nIpMode.Auto)
            {
                // In Auto mode, IP can be empty (will be assigned by supernode)
                // If IP is provided, validate it
                if (!string.IsNullOrWhiteSpace(IpAddress) && !IsValidIpAddress(IpAddress))
                    return "IP address is not valid";
            }

            if (!IsValidIpAddress(Netmask))
                return "Netmask is not valid";

            if (!string.IsNullOrEmpty(MacAddress) && !IsValidMacAddress(MacAddress))
                return "MAC address must be in format 'AA:BB:CC:DD:EE:FF'";

            if (Mtu < 100 || Mtu > 65535)
                return "MTU must be between 100 and 65535";

            if (LocalPort < 0 || LocalPort > 65535)
                return "Local port must be between 0 and 65535";

            return null;
        }

        /// <summary>
        /// Returns true if the configuration is valid.
        /// </summary>
        public bool IsValid => Validate() == null;

        private static bool IsValidSupernodeAddress(string address)
        {
            // Simple check for host:port format
            var parts = address.Split(':');
            if (parts.Length != 2) return false;

            if (string.IsNullOrWhiteSpace(parts[0])) return false;

            return int.TryParse(parts[1], out int port) && port > 0 && port <= 65535;
        }

        private static bool IsValidIpAddress(string ip)
        {
            return System.Net.IPAddress.TryParse(ip, out var addr) &&
                   addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        }

        private static bool IsValidMacAddress(string mac)
        {
            return Regex.IsMatch(mac, @"^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$");
        }

        #endregion

        #region Conversion

        /// <summary>
        /// Converts this configuration to the native structure.
        /// </summary>
        internal N2nNative.N2nConfig ToNative()
        {
            var native = new N2nNative.N2nConfig
            {
                Community = Community ?? string.Empty,
                SecretKey = SecretKey ?? string.Empty,
                Supernode = Supernode ?? string.Empty,
                Supernode2 = Supernode2 ?? string.Empty,
                IpAddress = IpAddress ?? string.Empty,
                Netmask = Netmask ?? "255.255.255.0",
                MacAddress = MacAddress ?? string.Empty,
                Mtu = Mtu,
                LocalPort = LocalPort,
                Encryption = Encryption,
                IpMode = IpMode,
                AllowP2P = AllowP2P,
                AllowRouting = AllowRouting,
                HeaderEncryption = HeaderEncryption,
                Compression = Compression,
                RegisterInterval = RegisterInterval,
                RegisterTtl = RegisterTtl
            };

            return native;
        }

        #endregion

        #region MAC

        /// <summary>
        /// Generates a random locally administered unicast MAC address.
        /// </summary>
        public static string GenerateRandomMac()
        {
            var bytes = new byte[6];
            Random.Shared.NextBytes(bytes);
            // Set locally administered bit (bit 1) and clear multicast bit (bit 0) of first octet
            bytes[0] = (byte)((bytes[0] | 0x02) & 0xFE);
            return string.Join(":", bytes.Select(b => b.ToString("X2")));
        }

        #endregion

        #region Factory Methods

        /// <summary>
        /// Creates a configuration with default values.
        /// </summary>
        public static N2nConfiguration CreateDefault()
        {
            return new N2nConfiguration();
        }

        /// <summary>
        /// Creates a minimal configuration with the required fields (static IP mode).
        /// </summary>
        /// <param name="community">Community name (required)</param>
        /// <param name="supernode">Supernode address in host:port format (required)</param>
        /// <param name="ipAddress">Local IP address (required for static mode)</param>
        /// <param name="secretKey">Encryption key (optional)</param>
        /// <returns>Configuration instance</returns>
        /// <exception cref="ArgumentNullException">Thrown if required parameters are null</exception>
        /// <exception cref="ArgumentException">Thrown if required parameters are empty or whitespace</exception>
        public static N2nConfiguration Create(
            string community,
            string supernode,
            string ipAddress,
            string? secretKey = null)
        {
            if (community == null)
                throw new ArgumentNullException(nameof(community));
            if (supernode == null)
                throw new ArgumentNullException(nameof(supernode));
            if (ipAddress == null)
                throw new ArgumentNullException(nameof(ipAddress));

            if (string.IsNullOrWhiteSpace(community))
                throw new ArgumentException("Community name cannot be empty", nameof(community));
            if (string.IsNullOrWhiteSpace(supernode))
                throw new ArgumentException("Supernode address cannot be empty", nameof(supernode));
            if (string.IsNullOrWhiteSpace(ipAddress))
                throw new ArgumentException("IP address cannot be empty for static IP mode", nameof(ipAddress));

            return new N2nConfiguration
            {
                Community = community,
                Supernode = supernode,
                IpAddress = ipAddress,
                SecretKey = secretKey ?? string.Empty,
                IpMode = N2nNative.N2nIpMode.Static
            };
        }

        /// <summary>
        /// Creates a configuration for automatic IP assignment from supernode.
        /// Use RequestIpAsync() to get the IP before starting the edge.
        /// </summary>
        /// <param name="community">Community name (required)</param>
        /// <param name="supernode">Supernode address in host:port format (required)</param>
        /// <param name="secretKey">Encryption key (optional)</param>
        /// <returns>Configuration instance</returns>
        /// <exception cref="ArgumentNullException">Thrown if required parameters are null</exception>
        /// <exception cref="ArgumentException">Thrown if required parameters are empty or whitespace</exception>
        public static N2nConfiguration CreateAutoIp(
            string community,
            string supernode,
            string? secretKey = null)
        {
            if (community == null)
                throw new ArgumentNullException(nameof(community));
            if (supernode == null)
                throw new ArgumentNullException(nameof(supernode));

            if (string.IsNullOrWhiteSpace(community))
                throw new ArgumentException("Community name cannot be empty", nameof(community));
            if (string.IsNullOrWhiteSpace(supernode))
                throw new ArgumentException("Supernode address cannot be empty", nameof(supernode));

            return new N2nConfiguration
            {
                Community = community,
                Supernode = supernode,
                SecretKey = secretKey ?? string.Empty,
                IpMode = N2nNative.N2nIpMode.Auto
            };
        }

        #endregion
    }
}
