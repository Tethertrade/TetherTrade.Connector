using System.Net;
using System.Net.Sockets;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

internal enum AllowKind
{
    Name,
    Address,
    Network,
}

/// <summary>One parsed entry of the allowlist.</summary>
internal sealed record AllowEntry(string Text, AllowKind Kind, string? Name, IPAddress? Address, IPNetwork? Network, int PortFrom, int PortTo, AllowEntryConfig Config)
{
    public bool CoversPort(int port) => port >= PortFrom && port <= PortTo;

    public static AllowEntry Parse(AllowEntryConfig config)
    {
        var text = config.Target.Trim();
        if (text.Length == 0) throw new FormatException("An allow entry is empty.");
        var split = text.LastIndexOf(':');
        if (split < 0 || text.EndsWith(']')) throw new FormatException($"'{text}' has no port (host:port).");
        var host = text[..split].Trim();
        var portText = text[(split + 1)..].Trim();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];

        var (from, to) = ParsePortRange(text, portText);
        ValidateInject(text, config.Inject);
        return ParseTarget(text, host, from, to, config);
    }

    private static (int From, int To) ParsePortRange(string text, string portText)
    {
        int from, to;
        var dash = portText.IndexOf('-');
        if (dash > 0)
        {
            if (!int.TryParse(portText[..dash], out from) || !int.TryParse(portText[(dash + 1)..], out to)) throw new FormatException($"'{text}' has a port range that is not numbers.");
        }
        else if (!int.TryParse(portText, out from)) throw new FormatException($"'{text}' has a port that is not a number.");
        else to = from;
        if (from is < 1 or > 65535 || to is < 1 or > 65535 || to < from) throw new FormatException($"'{text}' has a port outside 1 to 65535.");
        return (from, to);
    }

    private static void ValidateInject(string text, InjectConfig? inject)
    {
        if (inject is null) return;
        if (string.IsNullOrWhiteSpace(inject.Header) || inject.Header.Any(c => c <= ' ' || c == ':' || c > '~')) throw new FormatException($"'{text}': the header name to inject is not valid.");
        if (inject.Value.Contains('\r') || inject.Value.Contains('\n')) throw new FormatException($"'{text}': the value to inject must be one line.");
    }

    private static AllowEntry ParseTarget(string text, string host, int from, int to, AllowEntryConfig config)
    {
        if (host.Contains('/'))
        {
            if (!IPNetwork.TryParse(host, out var network)) throw new FormatException($"'{text}' is not a network (address/length).");
            return new AllowEntry(text, AllowKind.Network, null, null, network, from, to, config);
        }
        if (IPAddress.TryParse(host, out var address)) return new AllowEntry(text, AllowKind.Address, null, Allowlist.Normalize(address), null, from, to, config);
        if (host.Length == 0 || host.Length > 253 || host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))) throw new FormatException($"'{text}' is not a host name, an address or a network.");
        return new AllowEntry(text, AllowKind.Name, host.TrimEnd('.').ToLowerInvariant(), null, null, from, to, config);
    }
}

internal interface IResolver
{
    ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

internal sealed class DnsResolver : IResolver
{
    public async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
}

/// <summary>What the allowlist says about one open.</summary>
internal sealed record AllowDecision(bool Allowed, RefusalReason Reason, AllowEntry? Entry, IReadOnlyList<IPAddress> Addresses, string? Detail)
{
    public static AllowDecision Allow(AllowEntry entry, IReadOnlyList<IPAddress> addresses) => new(true, 0, entry, addresses, null);
    public static AllowDecision Deny(string detail) => new(false, RefusalReason.Denied, null, [], detail);
    public static AllowDecision NoName(string detail) => new(false, RefusalReason.Dns, null, [], detail);
}

/// <summary>
/// What the agent may open, decided here and only here (docs/foundations/on-premises.md, "The allowlist"). A target is allowed when its name or address and its
/// port match an entry, after the agent resolved the name itself and checked <b>every</b> address it got: a name that resolves to an address nothing covers is
/// refused, so a name cannot be turned into somewhere else between the check and the connection (the agent connects to the addresses it checked). An empty list
/// reaches nothing. Loopback, link-local (the cloud metadata address included), multicast and unspecified addresses are never reached unless an entry names that
/// exact address; a network entry never covers them. Public hosts may be named too (a fixed outbound address): that is the customer's choice, per entry.
/// </summary>
internal sealed class Allowlist(IReadOnlyList<AllowEntry> entries, IResolver resolver)
{
    public IReadOnlyList<AllowEntry> Entries { get; } = entries;

    public static Allowlist Create(IEnumerable<AllowEntryConfig> configs, IResolver resolver) => new([.. configs.Select(AllowEntry.Parse)], resolver);

    public async ValueTask<AllowDecision> EvaluateAsync(string host, int port, CancellationToken cancellationToken)
    {
        host = host.Trim().TrimEnd('.');
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];

        if (IPAddress.TryParse(host, out var literal))
        {
            literal = Normalize(literal);
            var entry = Covering(literal, port);
            return entry is null ? AllowDecision.Deny("the address is not in the allowlist") : AllowDecision.Allow(entry, [literal]);
        }

        var lower = host.ToLowerInvariant();
        var named = Entries.FirstOrDefault(e => e.Kind == AllowKind.Name && e.CoversPort(port) && e.Name == lower);
        if (named is null && !Entries.Any(e => e.Kind != AllowKind.Name && e.CoversPort(port))) return AllowDecision.Deny("the name is not in the allowlist");

        var addresses = await TryResolveAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses is null || addresses.Length == 0) return AllowDecision.NoName("the name did not resolve");

        return named is not null ? DecideNamed(named, addresses, port) : DecideUnnamed(addresses, port);
    }

    private async ValueTask<IPAddress[]?> TryResolveAsync(string host, CancellationToken cancellationToken)
    {
        try { return [.. (await resolver.ResolveAsync(host, cancellationToken).ConfigureAwait(false)).Select(Normalize).Distinct()]; }
        catch (Exception e) when (e is SocketException or ArgumentException) { return null; }
    }

    private AllowDecision DecideNamed(AllowEntry named, IPAddress[] addresses, int port)
    {
        // The customer named this host: any address it resolves to is theirs, except the ones nobody may reach by name.
        if (addresses.Any(address => NeverByName(address) && !Entries.Any(e => e.Kind == AllowKind.Address && e.Address!.Equals(address) && e.CoversPort(port))))
            return AllowDecision.Deny("the name resolves to an address that is never reached by name");
        return AllowDecision.Allow(named, addresses);
    }

    private AllowDecision DecideUnnamed(IPAddress[] addresses, int port)
    {
        AllowEntry? first = null;
        foreach (var address in addresses)
        {
            var entry = Covering(address, port);
            if (entry is null) return AllowDecision.Deny("the name resolves to an address the allowlist does not cover");
            first ??= entry;
        }
        return AllowDecision.Allow(first!, addresses);
    }

    private AllowEntry? Covering(IPAddress address, int port)
    {
        var never = NeverByName(address);
        foreach (var entry in Entries)
        {
            if (!entry.CoversPort(port)) continue;
            if (entry.Kind == AllowKind.Address && entry.Address!.Equals(address)) return entry;
            if (!never && entry.Kind == AllowKind.Network && entry.Network!.Value.Contains(address)) return entry;
        }
        return null;
    }

    /// <summary>The addresses a broad entry never opens: the agent's own host, link-local (the cloud metadata address), multicast, the unspecified address.</summary>
    internal static bool NeverByName(IPAddress address)
    {
        address = Normalize(address);
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return (b[0] == 169 && b[1] == 254) || b[0] >= 224;
        }
        return address.IsIPv6LinkLocal || address.IsIPv6Multicast;
    }

    internal static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
