// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns.Sockets;

/// <summary>
/// A real socket on one network card. It allocates nothing for a message that arrives.
/// </summary>
/// <remarks>
/// <para>The one of a responder shares the port with the other programs of the machine. Where the system allows it (not on Windows), it is bound to the address of the group. So it only gets what was sent to the group, and takes no direct answer away from another program.</para>
/// <para>The one of a browser has a free port and gets only direct answers.</para>
/// </remarks>
internal sealed class UdpSocket : MdnsSocket
{
    /// <summary>Linux: a socket only gets messages from the cards on which it has joined the group itself, and not from those on which another program has. It is missing in <see cref="SocketOptionName"/>.</summary>
    private const int LinuxMulticastAll = 49;

    /// <summary>Windows: an answer to somebody who has gone meanwhile must not make the next receive fail (SIO_UDP_CONNRESET).</summary>
    private const int WindowsConnectionReset = unchecked((int)0x9800000C);

    /// <summary>Windows: the same when a network cannot be reached (SIO_UDP_NETRESET). Everybody can send such a report.</summary>
    private const int WindowsNetworkReset = unchecked((int)0x9800000F);

    private static readonly TimeSpan s_pauseAfterError = TimeSpan.FromSeconds(1);

    private readonly Socket _socket;
    private readonly MessageHandler _handler;
    private readonly SocketAddress _group;
    private readonly SocketAddress _target;
    private readonly SocketAddress _source;
    private readonly CancellationTokenSource _closed = new();
    private readonly bool _isIPv4;

    // Windows has an error for a message that does not fit, and there would be an exception for it. All others cut it, and one byte too many shows that it was too long.
    private readonly byte[] _buffer = new byte[OperatingSystem.IsWindows() ? 65536 : DnsMessage.MaxLength + 1];

    internal UdpSocket(MdnsNetworkCard card, bool isIPv4, bool isResponder, MessageHandler handler)
    {
        _handler = handler;
        _isIPv4 = isIPv4;
        IsGroupOnly = isResponder && !OperatingSystem.IsWindows();
        // A responder needs the number only for IPv6. A browser gets IPv6 addresses also with IPv4, and those for one cable need it.
        var index = isIPv4 && isResponder ? 0 : UdpSystem.GetIndex(card);
        Index = index;
        if (!isIPv4 && index == 0) throw new InvalidOperationException($"the system does not say its number. Set {nameof(MdnsNetworkCard)}.{nameof(MdnsNetworkCard.Index)}.");
        var address = GetAddress(card, isIPv4, index);
        var group = isIPv4 ? Peer.GroupIPv4 : new IPAddress(Peer.GroupIPv6.GetAddressBytes(), index);

        _socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
        try
        {
            if (isResponder) _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (OperatingSystem.IsWindows())
            {
                _socket.IOControl(WindowsConnectionReset, [0, 0, 0, 0], null);
                _socket.IOControl(WindowsNetworkReset, [0, 0, 0, 0], null);
            }
            _socket.Bind(new IPEndPoint(IsGroupOnly ? group : address, isResponder ? Peer.MdnsPort : 0));

            var level = isIPv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6;
            // IPv4 finds the card by its address, and needs no number.
            _socket.SetSocketOption(level, SocketOptionName.MulticastInterface, isIPv4 ? BitConverter.ToInt32(address.GetAddressBytes()) : (int)index);
            // Others may ignore what has not 255: it could come from another network (RFC 6762, section 11).
            _socket.SetSocketOption(level, SocketOptionName.MulticastTimeToLive, 255);
            _socket.Ttl = 255;
            if (isResponder)
            {
                if (isIPv4 && OperatingSystem.IsLinux()) _socket.SetRawSocketOption((int)SocketOptionLevel.IP, LinuxMulticastAll, [0, 0, 0, 0]);
                _socket.SetSocketOption(level, SocketOptionName.AddMembership, isIPv4 ? new MulticastOption(group, address) : new IPv6MulticastOption(group, index));
            }
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
        _group = new IPEndPoint(group, Peer.MdnsPort).Serialize();
        _target = new IPEndPoint(isIPv4 ? address : new IPAddress(address.GetAddressBytes(), index), 0).Serialize();
        _source = new SocketAddress(address.AddressFamily);
        // On a thread of its own: while there is a next message, a receive ends at once, and the one who opens the socket would handle all of them.
        ThreadPool.UnsafeQueueUserWorkItem(static socket => _ = socket.ReceiveAsync(), this, preferLocal: false);
    }

    internal override bool IsGroupOnly { get; }

    internal override long Index { get; }

    internal override SocketError Send(ReadOnlySpan<byte> message, Peer? target)
    {
        var address = _group;
        if (target is { } peer)
        {
            address = _target;
            BinaryPrimitives.WriteUInt16BigEndian(address.Buffer.Span[2..], peer.Port);
            peer.WriteAddress(address.Buffer.Span[(_isIPv4 ? 4 : 8)..]);
            // The number of the card is only allowed for an address that needs it.
            if (!_isIPv4) _group.Buffer.Span.Slice(24, 4).CopyTo(address.Buffer.Span[24..]);
            if (!_isIPv4 && !peer.IsLinkLocal) address.Buffer.Span.Slice(24, 4).Clear();
        }
        try
        {
            _socket.SendTo(message, SocketFlags.None, address);
            return SocketError.Success;
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.WouldBlock or SocketError.NoBufferSpaceAvailable or SocketError.TryAgain)
        {
            return SocketError.Success; // The system is busy, and the message is lost as it can be in every network.
        }
        catch (SocketException exception)
        {
            return exception.SocketErrorCode;
        }
        catch (ObjectDisposedException)
        {
            return SocketError.OperationAborted;
        }
    }

    public override void Dispose()
    {
        _closed.Cancel();
        _socket.Dispose();
    }

    private async Task ReceiveAsync()
    {
        while (!_closed.IsCancellationRequested)
        {
            try
            {
                var length = await _socket.ReceiveFromAsync(_buffer, SocketFlags.None, _source).ConfigureAwait(false);
                Handle(length);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException) when (!_closed.IsCancellationRequested)
            {
                // The card can be away for a moment. This must not use the processor until it is back.
                await Task.Delay(s_pauseAfterError, _closed.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (SocketException)
            {
                return;
            }
        }
    }

    // Not in the method above: a span must not be in a method with an await.
    private void Handle(int length)
    {
        var address = _source.Buffer.Span;
        var port = BinaryPrimitives.ReadUInt16BigEndian(address[2..]);
        _handler(_buffer.AsSpan(0, length), Peer.Create(_isIPv4 ? address.Slice(4, 4) : address.Slice(8, 16), port));
    }

    /// <summary>Gets the address of the card for the socket. With IPv6, it is the one for this cable, which every card has.</summary>
    private static IPAddress GetAddress(MdnsNetworkCard card, bool isIPv4, long index)
    {
        IPAddress? first = null;
        foreach (var (address, _) in card.CardAddresses)
        {
            if ((address.AddressFamily == AddressFamily.InterNetwork) != isIPv4) continue;
            if (address.IsIPv6LinkLocal) return new IPAddress(address.GetAddressBytes(), index);
            first ??= address;
        }
        return first ?? throw new InvalidOperationException("it has no address.");
    }
}
