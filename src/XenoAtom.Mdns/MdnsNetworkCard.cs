// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns;

/// <summary>
/// A network card: its name and its addresses. A program needs it only to name its cards itself, with <see cref="MdnsNetwork(IEnumerable{MdnsNetworkCard})"/>.
/// </summary>
public sealed class MdnsNetworkCard
{
    private readonly CardAddress[] _addresses;

    /// <summary>Describes a card.</summary>
    /// <param name="name">The name in the system, such as <c>eth0</c>.</param>
    /// <param name="addresses">
    /// Its IPv4 and IPv6 addresses with the length of their network, such as <c>192.168.1.50/24</c> and <c>fe80::5054:ff:fe12:3456/64</c>. All of them are told to the network, and an address that is missing here is not. A card without addresses is not used.
    /// </param>
    /// <exception cref="ArgumentException">The name is empty, or an address is not valid. The message says which one.</exception>
    public MdnsNetworkCard(string name, params IEnumerable<string> addresses)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(addresses);
        Name = name;
        _addresses = [.. addresses.Select(static text => CardAddress.Parse(text, nameof(addresses))).Distinct()];
        Addresses = [.. _addresses.Select(static address => address.ToString())];
    }

    /// <summary>Gets the name in the system, such as <c>eth0</c>.</summary>
    public string Name { get; }

    /// <summary>Gets the addresses with the length of their network, such as <c>192.168.1.50/24</c>.</summary>
    public IReadOnlyList<string> Addresses { get; }

    /// <summary>
    /// Gets the number of the card in the system (the interface index). The default is 0: the number is looked up with <see cref="Name"/> when it is needed, which is only for IPv6.
    /// </summary>
    /// <remarks>
    /// On Linux the lookup needs no rights, but the system opens a socket for it, which a sandbox can refuse. <see cref="MdnsResponder.Problem"/> then has the name of the card, and the program has to give the number here.
    /// </remarks>
    public int Index { get; init { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; } }

    /// <summary>Gets the addresses for the library.</summary>
    internal ReadOnlySpan<CardAddress> CardAddresses => _addresses;

    internal bool HasAddress(bool isIPv4) => Array.Exists(_addresses, address => address.IsIPv4 == isIPv4);

    /// <summary>Gets the name and the addresses, such as <c>eth0 (192.168.1.50/24)</c>.</summary>
    /// <returns>A text for a person.</returns>
    public override string ToString() => $"{Name} ({string.Join(", ", Addresses)})";
}

/// <summary>An address of a card with the length of its network.</summary>
internal readonly record struct CardAddress(IPAddress Address, int PrefixLength)
{
    private readonly Peer _peer = Peer.Create(Address, 0);

    internal bool IsIPv4 => _peer.IsIPv4;

    internal bool IsSame(Peer other) => other.IsIPv4 == _peer.IsIPv4 && other.Address == _peer.Address;

    /// <summary>Gets whether another address is in the same network.</summary>
    internal bool Contains(Peer other)
    {
        if (other.IsIPv4 != _peer.IsIPv4) return false;
        var differentBits = _peer.Address ^ other.Address;
        var hostLength = (_peer.IsIPv4 ? 32 : 128) - PrefixLength;
        return hostLength == 128 || differentBits >> hostLength == 0; // A shift by 128 does nothing.
    }

    /// <summary>Gets whether a card can have this address in a network with this length.</summary>
    internal static bool IsValid(IPAddress address, int prefixLength)
    {
        var isIPv4 = address.AddressFamily == AddressFamily.InterNetwork;
        if (prefixLength < 0 || prefixLength > (isIPv4 ? 32 : 128)) return false;
        return isIPv4 ? !address.Equals(IPAddress.Any) && address.GetAddressBytes()[0] < 224 : !address.Equals(IPAddress.IPv6Any) && !address.IsIPv4MappedToIPv6 && !address.IsIPv6Multicast;
    }

    internal static CardAddress Parse(string? text, string parameter)
    {
        var slash = text?.IndexOf('/') ?? -1;
        if (slash < 0 || !IPAddress.TryParse(text.AsSpan(0, slash), out var address) || !int.TryParse(text.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            throw new ArgumentException($"'{text}' is not an address with the length of its network, such as '192.168.1.50/24' or 'fe80::1/64'.", parameter);
        }
        if (!IsValid(address, length))
        {
            throw new ArgumentException($"'{text}' cannot be the address of a network card.", parameter);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6) address.ScopeId = 0; // The card is known.
        return new CardAddress(address, length);
    }

    public override string ToString() => $"{Address}/{PrefixLength}";
}
