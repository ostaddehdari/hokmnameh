using System;
using System.Net;

namespace Hokmnameh.Unity
{
    public static class DevPhoneEndpointGuard
    {
        public static bool IsLocalDevelopmentUrl(string baseUrl)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttp ||
                !string.IsNullOrEmpty(url.UserInfo)) return false;
            return url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                (IPAddress.TryParse(url.Host, out var ip) && IPAddress.IsLoopback(ip));
        }
    }
}
