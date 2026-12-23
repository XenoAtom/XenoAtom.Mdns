// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace XenoAtom.Mdns.Sockets;

/// <summary>The cards of the system, and what happens when they change.</summary>
internal sealed class SystemCards(Action changed)
{
    /// <summary>Asks the system for all cards that can be used.</summary>
    internal static MdnsNetworkCard[] Get()
    {
        List<MdnsNetworkCard> cards = [];
        foreach (var system in GetInterfaces())
        {
            if (TryCreate(system) is { } card && cards.TrueForAll(other => other.Name != card.Name)) cards.Add(card);
        }
        return [.. cards];
    }

    internal void Start()
    {
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
    }

    internal void Stop()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
    }

    private void OnAddressChanged(object? sender, EventArgs e) => changed();

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => changed();

    private static NetworkInterface[] GetInterfaces()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return []; // The system refuses it, for example in a sandbox. The program can name its cards then.
        }
    }

    private static MdnsNetworkCard? TryCreate(NetworkInterface system)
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
                if (unicast.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) continue;
                // An address that is still being checked cannot be used, and the system tells when it can.
                if (OperatingSystem.IsWindows() && unicast.DuplicateAddressDetectionState is not (DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated)) continue;
                addresses.Add(FormattableString.Invariant($"{unicast.Address}/{unicast.PrefixLength}"));
            }
            return addresses.Count == 0 ? null : new MdnsNetworkCard(system.Name, addresses) { Index = GetIndex(properties) };
        }
        catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException)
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
