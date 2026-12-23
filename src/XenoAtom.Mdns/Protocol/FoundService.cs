// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>One machine that answers on a card, and what it says. Another one that claims the same names does not change it.</summary>
internal sealed class FoundSender(Peer source)
{
    /// <summary>How many services one machine can have. A stranger must not fill the memory.</summary>
    internal const int MaxServices = 256;

    /// <summary>How many addresses of each kind a machine can have.</summary>
    private const int MaxAddresses = 32;

    private readonly Dictionary<DnsName, FoundService> _services = new(DnsNameComparer.Instance);
    private readonly Dictionary<DnsName, FoundHost> _hosts = new(DnsNameComparer.Instance);
    private long _stamp;

    internal Peer Source { get; } = source;

    internal Dictionary<DnsName, FoundService>.ValueCollection Services => _services.Values;

    internal bool TryFind(DnsNameRef name, [NotNullWhen(true)] out FoundService? service) => _services.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out service);

    internal void Add(FoundService service) => _services.Add(service.Name, service);

    internal void Remove(FoundService service)
    {
        _services.Remove(service.Name);
        Release(service.Host);
    }

    /// <summary>Begins with the records of the next message. They replace older ones, and not each other.</summary>
    internal void BeginMessage() => _stamp++;

    /// <summary>Sets on which machine and port a service is. When a message has several, the one with the lowest priority counts (RFC 6763, section 5).</summary>
    internal void SetHost(FoundService service, DnsNameRef name, int port, int priority, long now)
    {
        if (service.HostStamp == _stamp && priority >= service.Priority) return;
        service.HostStamp = _stamp;
        service.Priority = priority;
        if (service.Host is null || !name.Equals(service.Host.Name))
        {
            if (!_hosts.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out var host))
            {
                host = new FoundHost(name.ToName());
                _hosts.Add(host.Name, host);
            }
            host.Services++;
            Release(service.Host);
            service.Host = host;
        }
        service.Port = port;
        service.HostTime = now;
    }

    /// <summary>Adds an address of a machine. All of a kind come together in one message.</summary>
    internal void AddAddress(DnsNameRef name, Peer address, long now)
    {
        if (!_hosts.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out var host)) return;
        ref var stamp = ref address.IsIPv4 ? ref host.StampIPv4 : ref host.StampIPv6;
        if (stamp != _stamp)
        {
            stamp = _stamp;
            host.Addresses.RemoveAll(other => other.IsIPv4 == address.IsIPv4);
        }
        host.Time = now;
        if (IsUsable(address) && !host.Addresses.Contains(address) && host.Addresses.Count(other => other.IsIPv4 == address.IsIPv4) < MaxAddresses) host.Addresses.Add(address);
    }

    /// <summary>Gets whether a program can connect to an address. The one of the own machine is only right when it has answered itself.</summary>
    private bool IsUsable(Peer address)
    {
        if (address.IsLoopback) return Source.IsLoopback;
        if (address.IsIPv4) return address.Address >> 24 != 0 && address.Address >> 28 != 0xE && address.Address != uint.MaxValue;
        // Not the empty one, not a group, and not an IPv4 address in the form of IPv6
        return address.Address != 0 && address.Address >> 120 != 0xFF && address.Address >> 32 != 0xFFFF;
    }

    private void Release(FoundHost? host)
    {
        if (host is not null && --host.Services == 0) _hosts.Remove(host.Name);
    }
}

/// <summary>The addresses of a machine.</summary>
internal sealed class FoundHost(DnsName name)
{
    internal long StampIPv4;
    internal long StampIPv6;

    internal DnsName Name { get; } = name;

    /// <summary>How many services are on it.</summary>
    internal int Services { get; set; }

    internal List<Peer> Addresses { get; } = [];

    /// <summary>When the last address came.</summary>
    internal long Time { get; set; } = RecordSet.Never;
}

/// <summary>A service, with the parts that are known.</summary>
internal sealed class FoundService(DnsName name, string label)
{
    internal DnsName Name { get; } = name;

    /// <summary>Gets the name for people.</summary>
    internal string Label { get; } = label;

    internal FoundHost? Host { get; set; }

    internal int Port { get; set; }

    internal int Priority { get; set; }

    internal long HostStamp { get; set; }

    /// <summary>When <see cref="Host"/> and <see cref="Port"/> came the last time.</summary>
    internal long HostTime { get; set; }

    /// <summary>The text as it was sent, or <see langword="null"/> when it did not come yet.</summary>
    internal byte[]? Text { get; set; }

    internal long TextTime { get; set; }

    /// <summary>Gets how often the text was asked for.</summary>
    internal int TextQuestions { get; private set; }

    /// <summary>Gets from when on the service is shown without its text: a little after the second question. The later ones do not change it, or the service would disappear for a moment.</summary>
    internal long TextEnd { get; private set; } = RecordSet.Never;

    /// <summary>When something about it came the last time.</summary>
    internal long LastSeen { get; set; }

    /// <summary>When it is checked whether something has to be asked.</summary>
    internal long NextCheck { get; set; } = RecordSet.Never;

    /// <summary>How often parts of it were asked for in this round.</summary>
    internal int Questions { get; set; }

    /// <summary>How often it was asked whether it is still there, without an answer.</summary>
    internal int Misses { get; set; }

    /// <summary>Gets whether a program can connect to it.</summary>
    internal bool HasAddress => Host is { Addresses.Count: > 0 };

    /// <summary>The text is asked for.</summary>
    /// <param name="end">How long the answer can take.</param>
    internal void OnTextAsked(long end)
    {
        if (++TextQuestions == 2) TextEnd = end;
    }

    /// <summary>Reads a text (RFC 6763, section 6.4). What does not follow the rules is left out, and only the first one of several with the same key counts.</summary>
    internal static MdnsTextEntry[] ReadText(ReadOnlySpan<byte> data)
    {
        List<MdnsTextEntry> entries = [];
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (data.Length > 0 && data.Length > data[0])
        {
            var entry = data.Slice(1, data[0]);
            data = data[(1 + entry.Length)..];
            var separator = entry.IndexOf((byte)'=');
            var key = Encoding.Latin1.GetString(separator < 0 ? entry : entry[..separator]);
            if (MdnsTextEntry.IsValidKey(key) && keys.Add(key)) entries.Add(new MdnsTextEntry(key, separator < 0 ? null : entry[(separator + 1)..].ToArray(), isChecked: true));
        }
        return [.. entries];
    }
}
