using System;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace N2nBindings
{
    /// <summary>
    /// Configuration for the n2n edge client.
    /// Provides a high-level, validated configuration class for C# applications.
    /// </summary>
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
        /// Required. Must be a valid IPv4 address.
        /// </summary>
        [Required(ErrorMessage = "IP address is required")]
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
        public int Mtu { get; set; } = 1400;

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
        /// Default: 20
        /// </summary>
        [Range(1, 3600, ErrorMessage = "Register interval must be between 1 and 3600 seconds")]
        public int RegisterInterval { get; set; } = 20;

        /// <summary>
        /// Registration TTL for NAT traversal.
        /// Default: 1
        /// </summary>
        [Range(1, 255, ErrorMessage = "Register TTL must be between 1 and 255")]
        public int RegisterTtl { get; set; } = 1;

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

            if (string.IsNullOrWhiteSpace(IpAddress))
                return "IP address is required";

            if (!IsValidIpAddress(IpAddress))
                return "IP address is not valid";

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

        #region Factory Methods

        /// <summary>
        /// Creates a configuration with default values.
        /// </summary>
        public static N2nConfiguration CreateDefault()
        {
            return new N2nConfiguration();
        }

        /// <summary>
        /// Creates a minimal configuration with the required fields.
        /// </summary>
        public static N2nConfiguration Create(
            string community,
            string supernode,
            string ipAddress,
            string? secretKey = null)
        {
            return new N2nConfiguration
            {
                Community = community,
                Supernode = supernode,
                IpAddress = ipAddress,
                SecretKey = secretKey ?? string.Empty
            };
        }

        #endregion
    }
}
