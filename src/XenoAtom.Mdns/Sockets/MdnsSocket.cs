// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Mdns.Sockets;

/// <summary>An address and a port in the network of a card. It allocates nothing, and the card is known from the socket.</summary>
/// <param name="Address">The address. IPv4 has the lower 32 bits.</param>
/// <param name="Port">The port.</param>
/// <param name="IsIPv4">Whether it is IPv4.</param>
internal readonly record struct Peer(UInt128 Address, ushort Port, bool IsIPv4)
{
    /// <summary>The port of mDNS. Who asks from another one is a simple DNS client.</summary>
    internal const ushort MdnsPort = 5353;

    /// <summary>The group of mDNS with IPv4.</summary>
    internal static readonly IPAddress GroupIPv4 = new([224, 0, 0, 251]);

    /// <summary>The group of mDNS with IPv6, on one cable.</summary>
    internal static readonly IPAddress GroupIPv6 = new([0xFF, 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFB]);

    /// <summary>Gets whether the address is only valid on one cable.</summary>
    internal bool IsLinkLocal => IsIPv4 ? Address >> 16 == 0xA9FE : Address >> 118 == 0x3FA;

    internal bool IsLoopback => IsIPv4 ? Address >> 24 == 127 : Address == 1;

    internal static Peer Create(IPAddress address, int port)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out var length);
        return Create(bytes[..length], port);
    }

    /// <summary>Creates it from the 4 or 16 bytes of an address.</summary>
    internal static Peer Create(ReadOnlySpan<byte> address, int port)
        => address.Length == 4 ? new Peer(BinaryPrimitives.ReadUInt32BigEndian(address), (ushort)port, true) : new Peer(BinaryPrimitives.ReadUInt128BigEndian(address), (ushort)port, false);

    /// <summary>Writes the 4 or 16 bytes of the address.</summary>
    internal void WriteAddress(Span<byte> target)
    {
        if (IsIPv4) BinaryPrimitives.WriteUInt32BigEndian(target, (uint)Address);
        else BinaryPrimitives.WriteUInt128BigEndian(target, Address);
    }

    internal IPAddress ToAddress(long scope = 0)
    {
        Span<byte> bytes = stackalloc byte[IsIPv4 ? 4 : 16];
        WriteAddress(bytes);
        return IsIPv4 ? new IPAddress(bytes) : new IPAddress(bytes, IsLinkLocal ? scope : 0);
    }

    public override string ToString() => $"{ToAddress()} port {Port}";
}

/// <summary>Takes a message that has arrived. It is only valid during the call.</summary>
internal delegate void MessageHandler(ReadOnlySpan<byte> message, Peer source);

/// <summary>A socket on one network card, for IPv4 or IPv6.</summary>
internal abstract class MdnsSocket : IDisposable
{
    /// <summary>Gets whether only messages to the group arrive. They cannot come from another network, whatever their source says (RFC 6762, section 11).</summary>
    internal abstract bool IsGroupOnly { get; }

    /// <summary>Gets the number of the card, or 0 when it is not known.</summary>
    internal abstract long Index { get; }

    /// <summary>Sends a message, and does not wait. A message that is lost is no error, as in every network.</summary>
    /// <param name="message">The message.</param>
    /// <param name="target">Who gets it, or <see langword="null"/> for the group.</param>
    /// <returns><see cref="SocketError.Success"/>, or why this card cannot send.</returns>
    internal abstract SocketError Send(ReadOnlySpan<byte> message, Peer? target);

    /// <summary>Closes the socket. Nothing arrives after it, except what is already being handled.</summary>
    public abstract void Dispose();
}

/// <summary>What a responder and a browser need from the system. The tests have their own one.</summary>
internal interface IMdnsSystem
{
    TimeProvider Time { get; }

    Random CreateRandom();

    /// <summary>Opens a socket on a card.</summary>
    /// <param name="card">The card.</param>
    /// <param name="isIPv4">Whether it is for IPv4.</param>
    /// <param name="isResponder">Whether it hears the group on the port of mDNS, which it shares with other programs. Otherwise it has a free port, and only direct answers arrive.</param>
    /// <param name="handler">Takes the messages, one after the other.</param>
    /// <exception cref="SocketException">The card cannot be used now.</exception>
    /// <exception cref="InvalidOperationException">The card cannot be used, and the message says why.</exception>
    MdnsSocket Open(MdnsNetworkCard card, bool isIPv4, bool isResponder, MessageHandler handler);
}
