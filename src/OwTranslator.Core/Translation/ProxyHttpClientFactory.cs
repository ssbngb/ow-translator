using System.Net;
using System.Text.RegularExpressions;
using OwTranslator.Core.Models;

namespace OwTranslator.Core.Translation;

public static partial class ProxyHttpClientFactory
{
    // Uri canonicalizes alternate IPv4 forms (127.1, hexadecimal, decimal).
    // Check the configured authority as written before allowing cleartext.
    [GeneratedRegex(@"^http://(?:localhost|127\.0\.0\.1|\[::1\])(?::[0-9]+)?(?:[/\?#]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CleartextLoopback();

    internal static bool IsSafeDestination(Uri uri) =>
        uri.IsAbsoluteUri && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        !uri.OriginalString.Contains('\\') && (uri.Scheme == Uri.UriSchemeHttps ||
        (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && CleartextLoopback().IsMatch(uri.OriginalString)));

    internal static Uri ValidateApiBase(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !IsSafeDestination(uri) || uri.Query.Length > 0 ||
            uri.GetComponents(UriComponents.StrongAuthority, UriFormat.UriEscaped).Contains('@'))
            throw new ArgumentException("Use an HTTPS or explicit HTTP loopback API endpoint without userinfo, query or fragment.");
        return uri;
    }

    internal static void ValidateProxy(ProxyConfig proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        if (proxy.Address is { } supplied &&
            (!supplied.IsAbsoluteUri || supplied.Scheme is not ("http" or "socks5") || supplied.Host.Length == 0 ||
             supplied.UserInfo.Length != 0 || supplied.OriginalString.Contains('@') || supplied.OriginalString.Contains('\\') ||
             supplied.AbsolutePath != "/" || supplied.Query.Length != 0 || supplied.Fragment.Length != 0))
            throw new ArgumentException("代理地址须为 http://主机:端口 或 socks5://主机:端口，不能包含用户名或密码。");
        if (proxy.Mode is ProxyMode.Direct or ProxyMode.System) return;
        string expectedScheme = proxy.Mode switch
        {
            ProxyMode.Http => "http",
            ProxyMode.Socks5 => "socks5",
            _ => throw new ArgumentException("Unknown proxy mode.")
        };
        if (proxy.Address?.Scheme != expectedScheme)
            throw new ArgumentException("The proxy address must match its selected proxy mode.");
    }

    public static SocketsHttpHandler CreateHandler(Uri destination, ProxyConfig proxy)
    {
        if (!IsSafeDestination(destination)) throw new ArgumentException("Unsafe transport destination.", nameof(destination));
        ValidateProxy(proxy);
        bool useProxy = !destination.IsLoopback && proxy.Mode != ProxyMode.Direct;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = useProxy,
            Proxy = useProxy && proxy.Mode is ProxyMode.Http or ProxyMode.Socks5 ? new WebProxy(proxy.Address!) : null,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
    }
}
