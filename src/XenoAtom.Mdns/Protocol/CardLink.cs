// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// One network card with IPv4 or with IPv6: its socket, and the time of the next attempt when it cannot be opened.
/// </summary>
internal abstract class CardLink(IMdnsSystem system, MdnsNetworkCard card, bool isIPv4, bool isResponder)
{
    private static readonly long s_firstRetry = TimeSpan.TicksPerSecond;
    private static readonly long s_longestRetry = TimeSpan.TicksPerMinute;

    private MdnsSocket? _socket;
    private long _retryDelay = s_firstRetry;

    internal MdnsNetworkCard Card { get; private set; } = card;

    internal bool IsIPv4 { get; } = isIPv4;

    internal bool IsOpen => _socket is not null;

    /// <summary>Gets what is wrong with the card, for a person.</summary>
    internal string? Problem { get; private set; }

    /// <summary>Gets why the card could not be used the last time.</summary>
    internal SocketError Error { get; private set; }

    /// <summary>Gets the number of the card in the system, or 0 when it is not known.</summary>
    internal long Index => _socket?.Index ?? 0;

    /// <summary>Gets when it is tried again to open the socket.</summary>
    internal long RetryTime { get; private set; }

    /// <summary>Gets whether a source is in the network of this card, so that an answer to it stays there.</summary>
    internal bool IsOnLink(Peer source)
    {
        if (source.IsIPv4 != IsIPv4) return false;
        if (!IsIPv4 && source.IsLinkLocal) return true;
        foreach (var address in Card.CardAddresses)
        {
            if (address.Contains(source)) return true;
        }
        return false;
    }

    /// <summary>Takes the new addresses of the card. The socket has to be opened again.</summary>
    internal void Change(MdnsNetworkCard card)
    {
        Card = card;
        Close();
        RetryTime = 0;
        _retryDelay = s_firstRetry;
    }

    /// <summary>Takes other addresses for which the socket can stay.</summary>
    protected void SetCard(MdnsNetworkCard card) => Card = card;

    internal bool TryOpen(long now)
    {
        try
        {
            _socket = system.Open(Card, IsIPv4, isResponder, OnMessage);
            RetryTime = long.MaxValue;
            return true;
        }
        catch (SocketException exception)
        {
            Fail(now, exception.SocketErrorCode, exception.SocketErrorCode == SocketError.AddressAlreadyInUse ? $"another program uses the port {Peer.MdnsPort} and does not share it" : exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            Fail(now, SocketError.AddressNotAvailable, exception.Message);
        }
        return false;
    }

    /// <summary>Sends a message to the group. When the card cannot send, the socket is closed, and opened again later.</summary>
    internal bool TrySend(ReadOnlySpan<byte> message, long now)
    {
        if (_socket is null) return false;
        var error = _socket.Send(message, null);
        if (error == SocketError.Success)
        {
            Problem = null; // Not before: Linux also opens a socket for an address that it still checks and cannot send from.
            _retryDelay = s_firstRetry;
            return true;
        }
        Fail(now, error, new SocketException((int)error).Message);
        return false;
    }

    /// <summary>Sends a message to one machine. That this one cannot be reached says nothing about the card.</summary>
    internal void SendTo(ReadOnlySpan<byte> message, Peer target) => _socket?.Send(message, target);

    internal void Close()
    {
        _socket?.Dispose();
        _socket = null;
    }

    protected bool IsGroupOnly => _socket is { IsGroupOnly: true };

    /// <summary>Takes a message, on any thread. The socket can already be closed.</summary>
    protected abstract void OnMessage(ReadOnlySpan<byte> message, Peer source);

    private void Fail(long now, SocketError error, string reason)
    {
        Close();
        Error = error;
        Problem = $"The network card {Card.Name} cannot be used with {(IsIPv4 ? "IPv4" : "IPv6")}: {reason}";
        RetryTime = now + _retryDelay;
        _retryDelay = Math.Min(2 * _retryDelay, s_longestRetry);
    }
}
