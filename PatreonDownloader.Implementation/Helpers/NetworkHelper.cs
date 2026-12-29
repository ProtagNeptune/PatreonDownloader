using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PatreonDownloader.Implementation.Helpers
{
    public static class NetworkHelper
    {
        private const string DisableIPv6Switch = "System.Net.DisableIPv6";
        private const string DisableIPv6Variable = "DOTNET_SYSTEM_NET_DISABLEIPV6";

        //Proxy auto-configuration scripts might use a proxy only for some of the websites used to log in
        private static readonly string[] LoginAddresses =
        {
            "https://www.patreon.com/",
            "https://challenges.cloudflare.com/",
            "https://accounts.google.com/",
            "https://appleid.apple.com/",
            "https://www.facebook.com/"
        };

        /// <summary>
        /// Check if a proxy server configured in the system is used for any of the websites required to log in
        /// </summary>
        public static bool IsSystemProxyUsed()
        {
            return LoginAddresses.Any(x => HttpClient.DefaultProxy.GetProxy(new Uri(x)) != null);
        }

        /// <summary>
        /// Make .NET use plain IPv4 sockets if this computer has an IPv4 connection.
        /// By default .NET uses dual-stack sockets, which are missed by the split tunneling of some VPN clients on Windows:
        /// the application is excluded from the VPN but its traffic still goes through it.
        /// Must be called before any other network code, the value is only read once.
        /// </summary>
        public static void PreferIPv4()
        {
            if (ShouldDisableIPv6(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable(DisableIPv6Variable), HasIPv4Gateway))
                AppContext.SetSwitch(DisableIPv6Switch, true);
        }

        /// <param name="isWindows">Is application running on Windows</param>
        /// <param name="userValue">Value of the .NET environment variable, always respected if set by the user</param>
        /// <param name="hasIPv4Gateway">Check if IPv4 connection is available</param>
        internal static bool ShouldDisableIPv6(bool isWindows, string userValue, Func<bool> hasIPv4Gateway)
        {
            return isWindows && string.IsNullOrEmpty(userValue) && hasIPv4Gateway();
        }

        private static bool HasIPv4Gateway()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(x => x.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(x => x.GetIPProperties().GatewayAddresses)
                    .Any(x => x.Address.AddressFamily == AddressFamily.InterNetwork && !x.Address.Equals(IPAddress.Any));
            }
            catch (NetworkInformationException)
            {
                return false;
            }
        }
    }
}
