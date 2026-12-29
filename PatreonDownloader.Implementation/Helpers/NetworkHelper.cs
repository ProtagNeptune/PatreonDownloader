using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;

namespace PatreonDownloader.Implementation.Helpers
{
    public static class NetworkHelper
    {
        private const string DisableIPv6Switch = "System.Net.DisableIPv6";
        private const string DisableIPv6Variable = "DOTNET_SYSTEM_NET_DISABLEIPV6";

        //Windows Network List Manager and its NLM_CONNECTIVITY flags
        private static readonly Guid NetworkListManagerId = new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
        private const int ConnectivityIPv4Internet = 0x40;
        private const int ConnectivityIPv6Internet = 0x400;

        //If any of these is set .NET ignores the proxy settings of Windows
        private static readonly string[] ProxyVariables = { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" };

        //Automatically detected proxy configuration might use a proxy only for some of the websites used to log in
        private static readonly string[] LoginAddresses =
        {
            "https://www.patreon.com/",
            "https://challenges.cloudflare.com/",
            "https://accounts.google.com/",
            "https://appleid.apple.com/",
            "https://www.facebook.com/"
        };

        /// <summary>
        /// Check if a proxy server is configured in Windows or in the environment variables.
        /// Automatic proxy detection is enabled by default, so it only counts if it finds a proxy for any of the websites required to log in.
        /// </summary>
        public static bool IsSystemProxyUsed()
        {
            (string configurationUrl, string proxy) = WindowsProxyHelper.GetProxySettings();
            return HasProxySettings(Environment.GetEnvironmentVariable, configurationUrl, proxy) ||
                   LoginAddresses.Any(x => HttpClient.DefaultProxy.GetProxy(new Uri(x)) != null);
        }

        /// <param name="getVariable">Get value of the environment variable</param>
        /// <param name="configurationUrl">Address of the proxy auto-configuration script set in Windows</param>
        /// <param name="proxy">Proxy servers set in Windows</param>
        internal static bool HasProxySettings(Func<string, string> getVariable, string configurationUrl, string proxy)
        {
            return !string.IsNullOrEmpty(configurationUrl) ||
                   !string.IsNullOrEmpty(proxy) ||
                   ProxyVariables.Any(x => !string.IsNullOrEmpty(getVariable(x)));
        }

        /// <summary>
        /// Make .NET use plain IPv4 sockets if this computer has an IPv4 connection.
        /// By default .NET uses dual-stack sockets, which are missed by the split tunneling of some VPN clients on Windows:
        /// the application is excluded from the VPN but its traffic still goes through it.
        /// Must be called before any other network code, the value is only read once.
        /// </summary>
        public static void PreferIPv4()
        {
            if (ShouldDisableIPv6(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable(DisableIPv6Variable), () => HasIPv4Gateway() && !IsOnlyIPv6Online()))
                AppContext.SetSwitch(DisableIPv6Switch, true);
        }

        /// <param name="isWindows">Is application running on Windows</param>
        /// <param name="userValue">Value of the .NET environment variable, always respected if set by the user</param>
        /// <param name="hasIPv4Connection">Check if IPv4 connection is available</param>
        internal static bool ShouldDisableIPv6(bool isWindows, string userValue, Func<bool> hasIPv4Connection)
        {
            return isWindows && string.IsNullOrEmpty(userValue) && hasIPv4Connection();
        }

        /// <summary>
        /// Check if Windows has detected internet access over IPv6 but not over IPv4.
        /// A test connection is not possible here: .NET would read the IPv6 switch before it is set.
        /// </summary>
        private static bool IsOnlyIPv6Online()
        {
            try
            {
                Type type = Type.GetTypeFromCLSID(NetworkListManagerId, true);
                object manager = Activator.CreateInstance(type);
                return IsOnlyIPv6Online(Convert.ToInt32(type.InvokeMember("GetConnectivity", BindingFlags.InvokeMethod, null, manager, null)));
            }
            catch (Exception)
            {
                //The service might be disabled, rely only on the IPv4 gateway in this case
                return false;
            }
        }

        /// <param name="connectivity">NLM_CONNECTIVITY flags</param>
        internal static bool IsOnlyIPv6Online(int connectivity)
        {
            return (connectivity & ConnectivityIPv4Internet) == 0 && (connectivity & ConnectivityIPv6Internet) != 0;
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
