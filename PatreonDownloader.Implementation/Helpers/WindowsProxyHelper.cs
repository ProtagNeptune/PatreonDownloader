using System;
using System.Runtime.InteropServices;

namespace PatreonDownloader.Implementation.Helpers
{
    internal static class WindowsProxyHelper
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ProxyConfig
        {
            public int AutoDetect;
            public IntPtr AutoConfigUrl;
            public IntPtr Proxy;
            public IntPtr ProxyBypass;
        }

        [DllImport("winhttp.dll", SetLastError = true)]
        private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out ProxyConfig config);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr handle);

        /// <summary>
        /// Get the proxy settings of the current user, values are null if they are not set or not available
        /// </summary>
        public static (string ConfigurationUrl, string Proxy) GetProxySettings()
        {
            if (!WinHttpGetIEProxyConfigForCurrentUser(out ProxyConfig config))
                return (null, null);

            try
            {
                return (Marshal.PtrToStringUni(config.AutoConfigUrl), Marshal.PtrToStringUni(config.Proxy));
            }
            finally
            {
                GlobalFree(config.AutoConfigUrl);
                GlobalFree(config.Proxy);
                GlobalFree(config.ProxyBypass);
            }
        }
    }
}
