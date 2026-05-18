using System;
using System.Runtime.InteropServices;

namespace N2nBindings
{
    /// <summary>
    /// P/Invoke bindings for the n2n Android native library.
    /// This class provides direct access to the native n2n_android API.
    /// </summary>
    public static class N2nNative
    {
        private const string LibraryName = "n2n_android";

        #region Enumerations

        /// <summary>
        /// Edge connection status
        /// </summary>
        public enum N2nStatus
        {
            Stopped = 0,
            Starting = 1,
            Connecting = 2,
            Connected = 3,
            Disconnecting = 4,
            Error = 5
        }

        /// <summary>
        /// Encryption algorithms
        /// </summary>
        public enum N2nEncryption
        {
            None = 0,
            Twofish = 1,
            Aes = 2,
            ChaCha20 = 3,
            Speck = 4
        }

        /// <summary>
        /// IP address assignment mode
        /// </summary>
        public enum N2nIpMode
        {
            /// <summary>
            /// Static IP address (user-defined)
            /// </summary>
            Static = 0,

            /// <summary>
            /// Automatic IP from supernode
            /// </summary>
            Auto = 1
        }

        #endregion

        #region Structures

        /// <summary>
        /// Native configuration structure - must match n2n_android_config_t
        /// </summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct N2nConfig
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 20)]
            public string Community;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string SecretKey;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Supernode;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Supernode2;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
            public string IpAddress;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
            public string Netmask;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 18)]
            public string MacAddress;

            // Explicit padding for alignment - must be fixed array, not reference
            public byte _padding0;
            public byte _padding1;

            public int Mtu;
            public int LocalPort;
            public N2nEncryption Encryption;
            public N2nIpMode IpMode;

            [MarshalAs(UnmanagedType.I1)]
            public bool AllowP2P;

            [MarshalAs(UnmanagedType.I1)]
            public bool AllowRouting;

            [MarshalAs(UnmanagedType.I1)]
            public bool HeaderEncryption;

            [MarshalAs(UnmanagedType.I1)]
            public bool Compression;

            public int RegisterInterval;
            public int RegisterTtl;
        }

        /// <summary>
        /// Native statistics structure - must match n2n_android_stats_t
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct N2nStats
        {
            public ulong TxPackets;
            public ulong RxPackets;
            public ulong TxBytes;
            public ulong RxBytes;
            public uint TxP2P;
            public uint RxP2P;
            public uint TxSupernode;
            public uint RxSupernode;
            public uint ConnectedPeers;
            public long UptimeSeconds;
        }

        #endregion

        #region Callbacks

        /// <summary>
        /// Status change callback delegate
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void StatusCallback(N2nStatus status, IntPtr userData);

        /// <summary>
        /// Error callback delegate
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void ErrorCallback(int errorCode, IntPtr errorMessage, IntPtr userData);

        /// <summary>
        /// Log callback delegate
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void LogCallback(int level, IntPtr message, IntPtr userData);

        /// <summary>
        /// Socket created callback delegate.
        /// Called when a new UDP socket is created or recreated (e.g., on supernode reconnection).
        /// On Android, you MUST protect this socket using VpnService.Protect() to avoid routing loops.
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void SocketCallback(int socketFd, IntPtr userData);

        /// <summary>
        /// IP address assigned callback delegate.
        /// Called when an IP address has been assigned by the supernode (auto IP mode).
        /// Use this to configure the VPN interface with the assigned IP before calling Start().
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void IpAssignedCallback(IntPtr ipAddress, IntPtr netmask, IntPtr userData);

        #endregion

        #region Native Functions

        /// <summary>
        /// Initialize the n2n library
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_init();

        /// <summary>
        /// Clean up the n2n library
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_cleanup();

        /// <summary>
        /// Get default configuration values
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_config_defaults(ref N2nConfig config);

        /// <summary>
        /// Start the edge client
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_start(ref N2nConfig config, int tunFd);

        /// <summary>
        /// Stop the edge client
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_stop();

        /// <summary>
        /// Get current status
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern N2nStatus n2n_android_get_status();

        /// <summary>
        /// Get statistics
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_get_stats(ref N2nStats stats);

        /// <summary>
        /// Get last error message
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr n2n_android_get_error();

        /// <summary>
        /// Check if edge is running
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool n2n_android_is_running();

        /// <summary>
        /// Set status change callback
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_set_status_callback(StatusCallback callback, IntPtr userData);

        /// <summary>
        /// Set error callback
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_set_error_callback(ErrorCallback callback, IntPtr userData);

        /// <summary>
        /// Set log callback
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_set_log_callback(LogCallback callback, IntPtr userData);

        /// <summary>
        /// Set socket created callback.
        /// IMPORTANT: Register this callback before calling n2n_android_start().
        /// The callback will be called each time the socket is created or recreated.
        /// On Android, you MUST protect each socket using VpnService.protect().
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_set_socket_callback(SocketCallback callback, IntPtr userData);

        /// <summary>
        /// Set IP address assigned callback.
        /// Register this callback before calling n2n_android_request_ip() to receive
        /// the IP address assigned by the supernode.
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_set_ip_assigned_callback(IpAssignedCallback callback, IntPtr userData);

        /// <summary>
        /// Set log level
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void n2n_android_set_log_level(int level);

        /// <summary>
        /// Get library version string
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr n2n_android_get_version();

        /// <summary>
        /// Validate configuration
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_validate_config(
            ref N2nConfig config,
            [MarshalAs(UnmanagedType.LPStr)] System.Text.StringBuilder errorBuf,
            int errorBufSize);

        /// <summary>
        /// Get the UDP socket file descriptor for protecting from VPN
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_get_socket();

        /// <summary>
        /// Request IP address from supernode (auto IP mode).
        /// Connects to the supernode to request an automatic IP address assignment.
        /// The assigned IP will be delivered via the IpAssigned callback.
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_request_ip(ref N2nConfig config);

        /// <summary>
        /// Get the last assigned IP address (auto IP mode).
        /// Returns the IP address that was last assigned by the supernode.
        /// </summary>
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int n2n_android_get_assigned_ip(
            [MarshalAs(UnmanagedType.LPStr)] System.Text.StringBuilder ipBuf,
            int ipBufSize,
            [MarshalAs(UnmanagedType.LPStr)] System.Text.StringBuilder? netmaskBuf,
            int netmaskBufSize);

        #endregion

        #region Helper Methods

        /// <summary>
        /// Get the last error message as a managed string
        /// </summary>
        public static string GetErrorMessage()
        {
            IntPtr ptr = n2n_android_get_error();
            return ptr != IntPtr.Zero ? Marshal.PtrToStringAnsi(ptr) ?? string.Empty : string.Empty;
        }

        /// <summary>
        /// Get the library version as a managed string
        /// </summary>
        public static string GetVersion()
        {
            IntPtr ptr = n2n_android_get_version();
            return ptr != IntPtr.Zero ? Marshal.PtrToStringAnsi(ptr) ?? "unknown" : "unknown";
        }

        /// <summary>
        /// Get the assigned IP address and netmask as managed strings.
        /// </summary>
        /// <param name="ipAddress">Assigned IP address, or null if not assigned</param>
        /// <param name="netmask">Assigned netmask, or null if not assigned</param>
        /// <returns>true if IP has been assigned, false otherwise</returns>
        public static bool GetAssignedIp(out string? ipAddress, out string? netmask)
        {
            var ipBuf = new System.Text.StringBuilder(16);
            var netmaskBuf = new System.Text.StringBuilder(16);

            int result = n2n_android_get_assigned_ip(ipBuf, 16, netmaskBuf, 16);

            if (result == 0)
            {
                ipAddress = ipBuf.ToString();
                netmask = netmaskBuf.ToString();
                return true;
            }

            ipAddress = null;
            netmask = null;
            return false;
        }

        #endregion
    }
}
