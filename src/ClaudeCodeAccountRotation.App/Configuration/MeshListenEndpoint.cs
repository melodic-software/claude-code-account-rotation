using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace ClaudeCodeAccountRotation.App.Configuration;

/// <summary>
/// Parsed and validated <c>machine.meshListenAddress</c> endpoint (<c>&lt;ip&gt;:&lt;port&gt;</c>,
/// <c>[&lt;ipv6&gt;]:&lt;port&gt;</c>, or <c>&lt;host&gt;:&lt;port&gt;</c>), refusing wildcard binds.
/// </summary>
internal sealed record MeshListenEndpoint(string Host, IPAddress? Address, int Port)
{
    /// <summary>
    /// Host token formatted for ASP.NET Core <c>HostFilteringOptions.AllowedHosts</c>
    /// and HTTP <c>Host</c> header matching (IPv6 literals carry brackets).
    /// </summary>
    public string AllowedHost => Address is { AddressFamily: AddressFamily.InterNetworkV6 }
        ? "[" + Address + "]"
        : Address?.ToString() ?? Host;

    public bool MatchesHost(string requestHost)
    {
        if (string.IsNullOrWhiteSpace(requestHost))
        {
            return false;
        }

        if (string.Equals(requestHost, AllowedHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Address is not null
            && IPAddress.TryParse(UnwrapBrackets(requestHost), out IPAddress? parsed))
        {
            return Address.Equals(parsed);
        }

        return false;
    }

    public static Result<MeshListenEndpoint, string> Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return Result<MeshListenEndpoint, string>.Failure(
                "machine.meshListenAddress must be <host>:<port> with no whitespace or control characters");
        }

        Result<(string Host, bool Bracketed, string PortText), string> split = SplitHostAndPort(value);
        if (split.IsFailure)
        {
            return Result<MeshListenEndpoint, string>.Failure(split.Error);
        }

        (string rawHost, bool bracketed, string portText) = split.Value;
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65535)
        {
            return Result<MeshListenEndpoint, string>.Failure(
                "machine.meshListenAddress port must be between 1 and 65535");
        }

        return ValidateHost(rawHost, bracketed, port);
    }

    private static Result<(string Host, bool Bracketed, string PortText), string> SplitHostAndPort(string value)
    {
        if (value[0] == '[')
        {
            int closing = value.IndexOf(']');
            if (closing <= 1 || closing + 2 > value.Length || value[closing + 1] != ':')
            {
                return Result<(string, bool, string), string>.Failure(
                    "machine.meshListenAddress IPv6 literal must use [<ipv6>]:<port>");
            }

            return Result<(string, bool, string), string>.Success(
                (value[1..closing], true, value[(closing + 2)..]));
        }

        int colon = value.LastIndexOf(':');
        if (colon <= 0 || value.IndexOf(':') != colon)
        {
            return Result<(string, bool, string), string>.Failure(
                "machine.meshListenAddress must use <host>:<port> or [<ipv6>]:<port>");
        }

        return Result<(string, bool, string), string>.Success(
            (value[..colon], false, value[(colon + 1)..]));
    }

    private static Result<MeshListenEndpoint, string> ValidateHost(string rawHost, bool bracketed, int port)
    {
        if (rawHost is "*" or "+")
        {
            return Result<MeshListenEndpoint, string>.Failure(
                "machine.meshListenAddress must not bind a wildcard host");
        }

        if (IPAddress.TryParse(rawHost, out IPAddress? ip))
        {
            if (bracketed && ip.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return Result<MeshListenEndpoint, string>.Failure(
                    "machine.meshListenAddress brackets are valid only for IPv6 addresses");
            }

            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            {
                return Result<MeshListenEndpoint, string>.Failure(
                    "machine.meshListenAddress must not bind a wildcard address");
            }

            return Result<MeshListenEndpoint, string>.Success(new MeshListenEndpoint(ip.ToString(), ip, port));
        }

        if (bracketed || Uri.CheckHostName(rawHost) != UriHostNameType.Dns)
        {
            return Result<MeshListenEndpoint, string>.Failure(
                "machine.meshListenAddress host must be a valid IP address or DNS hostname");
        }

        return Result<MeshListenEndpoint, string>.Success(new MeshListenEndpoint(rawHost, null, port));
    }

    public static IReadOnlyList<string> BuildAllowedHosts(ClaudeCodeAccountRotationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        List<string> hosts = ["localhost", "127.0.0.1", "[::1]"];
        if (configuration.Machine?.MeshListenAddress is string meshListen)
        {
            Result<MeshListenEndpoint, string> parsed = Parse(meshListen);
            if (parsed.IsSuccess && !hosts.Contains(parsed.Value.AllowedHost, StringComparer.OrdinalIgnoreCase))
            {
                hosts.Add(parsed.Value.AllowedHost);
            }
        }

        return hosts;
    }

    public static void ConfigureKestrelListeners(
        KestrelServerOptions kestrel,
        int port,
        MeshListenEndpoint? meshEndpoint,
        X509Certificate2? meshCertificate = null,
        Func<string, IPAddress[]>? resolveHost = null)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        if (port == 0)
        {
            kestrel.Listen(IPAddress.Loopback, 0);
        }
        else
        {
            kestrel.ListenLocalhost(port);
        }

        if (meshEndpoint is null)
        {
            return;
        }

        if (meshCertificate is null)
        {
            throw new InvalidOperationException("HTTPS certificate is required for machine.meshListenAddress");
        }

        if (meshEndpoint.Address is null
            && string.Equals(meshEndpoint.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            if (port == 0 || meshEndpoint.Port != port)
            {
                kestrel.ListenLocalhost(meshEndpoint.Port, listenOptions => listenOptions.UseHttps(meshCertificate));
            }

            return;
        }

        foreach (IPEndPoint endpoint in ResolveBindEndpoints(port, meshEndpoint, resolveHost))
        {
            kestrel.Listen(endpoint, listenOptions => listenOptions.UseHttps(meshCertificate));
        }
    }

    public static IReadOnlyList<IPEndPoint> ResolveBindEndpoints(
        int loopbackPort,
        MeshListenEndpoint meshEndpoint,
        Func<string, IPAddress[]>? resolveHost = null)
    {
        ArgumentNullException.ThrowIfNull(meshEndpoint);
        if (meshEndpoint.Address is IPAddress ip)
        {
            return IPAddress.IsLoopback(ip) && loopbackPort != 0 && meshEndpoint.Port == loopbackPort
                ? []
                : [new IPEndPoint(ip, meshEndpoint.Port)];
        }

        if (string.Equals(meshEndpoint.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return loopbackPort != 0 && meshEndpoint.Port == loopbackPort
                ? []
                : [new IPEndPoint(IPAddress.Loopback, meshEndpoint.Port)];
        }

        IPAddress[] resolved = [.. (resolveHost ?? Dns.GetHostAddresses)(meshEndpoint.Host)
            .Where(static address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
            .Distinct()];
        if (resolved.Length == 0)
        {
            throw new InvalidOperationException(
                "machine.meshListenAddress '" + meshEndpoint.Host + "' did not resolve to any bindable non-wildcard IP address");
        }

        List<IPEndPoint> endpoints = [];
        foreach (IPAddress address in resolved)
        {
            if (IPAddress.IsLoopback(address) && loopbackPort != 0 && meshEndpoint.Port == loopbackPort)
            {
                continue;
            }

            endpoints.Add(new IPEndPoint(address, meshEndpoint.Port));
        }

        return endpoints;
    }

    private static string UnwrapBrackets(string host) =>
        host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
}
