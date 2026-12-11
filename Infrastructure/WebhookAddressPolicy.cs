#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace DotnetConfigServer.Infrastructure;

/// <summary>
/// Server-side request forgery guard for outbound webhook deliveries. Classifies IP addresses that a
/// subscriber-supplied URL must not reach, and opens connections only to addresses that pass that check.
/// </summary>
public static class WebhookAddressPolicy
{
    /// <summary>
    /// Returns <c>true</c> for loopback (127.0.0.0/8, ::1), unspecified (0.0.0.0, ::), link-local (169.254.0.0/16, fe80::/10),
    /// RFC1918 private (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16) and IPv6 unique-local (fc00::/7) addresses.
    /// IPv4-mapped IPv6 addresses such as <c>::ffff:10.0.0.1</c> are classified by their embedded IPv4 address.
    /// </summary>
    /// <param name="address">The address to classify.</param>
    /// <returns><c>true</c> if webhook deliveries must not connect to <paramref name="address"/>; otherwise <c>false</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    public static bool IsBlockedAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();

        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
                return bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168)
                    || (bytes[0] == 169 && bytes[1] == 254);

            case AddressFamily.InterNetworkV6:
                return address.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC;

            default:
                return true;
        }
    }

    /// <summary>
    /// Connects to the first resolved address that is not blocked by <see cref="IsBlockedAddress"/>. Every
    /// resolved address is checked here, at connect time, so a host that changes its DNS answer between
    /// validation and delivery cannot reach an internal address.
    /// </summary>
    /// <param name="context">The connection request raised by <see cref="SocketsHttpHandler"/>.</param>
    /// <param name="cancellationToken">Cancels name resolution and the connect attempts.</param>
    /// <returns>A network stream connected to an allowed address.</returns>
    /// <exception cref="HttpRequestException">
    /// Every resolved address is blocked, or none of the allowed addresses accepted the connection.
    /// The message does not include the host or the address.
    /// </exception>
    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var endPoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endPoint.Host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(endPoint.Host, cancellationToken).ConfigureAwait(false);

        var allowed = addresses.Where(address => !IsBlockedAddress(address)).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException(
                "Webhook target resolves only to addresses that are not allowed. Set DotnetConfigServer:Webhook:AllowPrivateNetworkTargets to true to permit internal targets.");
        }

        SocketException? lastError = null;
        foreach (var address in allowed)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("Unable to connect to the webhook target.", lastError);
    }
}
