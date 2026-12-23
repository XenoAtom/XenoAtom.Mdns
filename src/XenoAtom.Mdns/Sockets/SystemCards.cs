// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Net.NetworkInformation;

namespace XenoAtom.Mdns.Sockets;

/// <summary>Knows the cards of a system. The tests have their own one.</summary>
internal interface ISystemCards
{
    /// <summary>Asks the system for all cards that can be used. It can throw what <see cref="SystemCards.IsRefusal"/> knows.</summary>
    MdnsNetworkCard[] Get();

    /// <summary>Begins to tell when the cards may have changed. It can throw what <see cref="SystemCards.IsRefusal"/> knows.</summary>
    void Start(Action changed);

    void Stop();
}

/// <summary>The cards of the real system.</summary>
internal sealed class SystemCards : ISystemCards
{
    private Action? _changed;

    public MdnsNetworkCard[] Get()
    {
        List<MdnsNetworkCard> cards = [];
        foreach (var system in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (TryCreate(system) is { } card && cards.TrueForAll(other => other.Name != card.Name)) cards.Add(card);
        }
        return [.. cards];
    }

    public void Start(Action changed)
    {
        _changed = changed;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
    }

    public void Stop()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
    }

    /// <summary>Gets whether the system did not want or was not able to say something about its cards, for example in a sandbox.</summary>
    internal static bool IsRefusal(Exception exception) => exception is Win32Exception or IOException or UnauthorizedAccessException or PlatformNotSupportedException;

    private void OnAddressChanged(object? sender, EventArgs e) => _changed!();

    // Linux tells in this way that only an IPv6 address has changed.
    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => _changed!();

    internal static MdnsNetworkCard? TryCreate(NetworkInterface system)
    {
        try
        {
            // The state is not known for some virtual cards of Linux, which work.
            if (system.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown) || !system.SupportsMulticast) return null;
            // Tunnels have many different types, so these are the ones that reach the neighbours.
            if (system.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit)) return null;
            var properties = system.GetIPProperties();
            List<string> addresses = [];
            foreach (var unicast in properties.UnicastAddresses)
            {
                // While a system waits for an address, it can have 0.0.0.0 for a moment.
                if (!CardAddress.IsValid(unicast.Address, unicast.PrefixLength)) continue;
                // An address that is still being checked cannot be used, and the system tells when it can.
                if (OperatingSystem.IsWindows() && unicast.DuplicateAddressDetectionState is not (DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated)) continue;
                addresses.Add(FormattableString.Invariant($"{unicast.Address}/{unicast.PrefixLength}"));
            }
            return addresses.Count == 0 ? null : new MdnsNetworkCard(system.Name, addresses) { Index = GetIndex(properties) };
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return null; // The card has gone meanwhile.
        }
    }

    internal static int GetIndex(IPInterfaceProperties properties)
    {
        try
        {
            return properties.GetIPv4Properties()?.Index ?? properties.GetIPv6Properties()?.Index ?? 0;
        }
        catch (NetworkInformationException)
        {
            // Windows says so when the card has no IPv4.
            return properties.GetIPv6Properties()?.Index ?? 0;
        }
    }
}
