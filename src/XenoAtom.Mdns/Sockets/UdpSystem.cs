// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.NetworkInformation;

namespace XenoAtom.Mdns.Sockets;

/// <summary>The real network.</summary>
internal sealed class UdpSystem : IMdnsSystem
{
    internal static readonly UdpSystem Instance = new();

    private UdpSystem()
    {
    }

    public TimeProvider Time { get; } = new AwakeTime();

    public Random CreateRandom() => new();

    public MdnsSocket Open(MdnsNetworkCard card, bool isIPv4, bool isResponder, MessageHandler handler) => new UdpSocket(card, isIPv4, isResponder, handler);

    /// <summary>Gets the number of a card in the system, or 0 when it is not known.</summary>
    internal static long GetIndex(MdnsNetworkCard card)
    {
        if (card.Index != 0) return card.Index;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return Array.Find(NetworkInterface.GetAllNetworkInterfaces(), system => system.Name == card.Name) is { } found ? SystemCards.GetIndex(found.GetIPProperties()) : 0;
            }
            catch (Exception exception) when (SystemCards.IsRefusal(exception))
            {
                return 0; // The card has gone meanwhile.
            }
        }
        // This asks the system for the number of a name, which needs no list of the cards and no rights.
        return !card.Name.Contains('/') && IPAddress.TryParse($"fe80::1%{card.Name}", out var address) ? address.ScopeId : 0;
    }

    /// <summary>A clock that stands still while the computer sleeps, as the timers do. On Windows, the one of <see cref="TimeProvider.System"/> goes on.</summary>
    private sealed class AwakeTime : TimeProvider
    {
        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Environment.TickCount64;
    }
}
