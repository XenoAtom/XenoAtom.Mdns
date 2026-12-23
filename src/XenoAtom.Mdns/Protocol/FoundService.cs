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
    /// <param name="name">The machine.</param>
    /// <param name="address">The address.</param>
    /// <param name="isIndexKnown">Whether the number of our card is known.</param>
    /// <param name="now">The time.</param>
    internal void AddAddress(DnsNameRef name, Peer address, bool isIndexKnown, long now)
    {
        if (!_hosts.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out var host)) return;
        var addresses = address.IsIPv4 ? host.IPv4 : host.IPv6;
        if (addresses.Stamp != _stamp)
        {
            addresses.Stamp = _stamp;
            addresses.List.Clear();
            addresses.Questions = 0;
            addresses.Time = now;
        }
        if (IsUsable(address, isIndexKnown) && !addresses.List.Contains(address) && addresses.List.Count < MaxAddresses) addresses.List.Add(address);
    }

    /// <summary>Gets whether a program can connect to an address. The one of the own machine is only right when it has answered itself.</summary>
    private bool IsUsable(Peer address, bool isIndexKnown)
    {
        if (address.IsLoopback) return Source.IsLoopback;
        if (address.IsIPv4) return address.Address >> 24 != 0 && address.Address >> 28 != 0xE && address.Address != uint.MaxValue;
        // An address for one cable is of no use without the number of the card.
        if (address.IsLinkLocal && !isIndexKnown) return false;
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
    internal DnsName Name { get; } = name;

    /// <summary>How many services are on it.</summary>
    internal int Services { get; set; }

    internal FoundAddresses IPv4 { get; } = new();

    internal FoundAddresses IPv6 { get; } = new();

    internal bool HasAddress => IPv4.List.Count + IPv6.List.Count > 0;

    internal IEnumerable<Peer> Addresses => IPv4.List.Concat(IPv6.List);
}

/// <summary>The addresses of a machine with IPv4, or those with IPv6.</summary>
internal sealed class FoundAddresses
{
    internal List<Peer> List { get; } = [];

    /// <summary>The message with which they came.</summary>
    internal long Stamp { get; set; }

    /// <summary>When they came the last time.</summary>
    internal long Time { get; set; }

    /// <summary>How often they were asked for since then, at most once in a second.</summary>
    internal int Questions { get; set; }

    internal long LastQuestion { get; set; }
}

/// <summary>
/// The text of a service as it was sent. Its entries are only created when the program reads them: they need much more memory, and strangers can send very many texts.
/// </summary>
internal sealed class FoundText : IEquatable<FoundText>
{
    /// <summary>The largest text that is kept. The standard advises against more than 1,300 bytes. Of a longer one, the first entries count.</summary>
    internal const int MaxLength = 4096;

    private readonly byte[] _bytes;
    private readonly int _hash;

    internal FoundText(ReadOnlySpan<byte> data)
    {
        _bytes = Cut(data).ToArray();
        var hash = new HashCode();
        hash.AddBytes(_bytes);
        _hash = hash.ToHashCode();
    }

    /// <summary>Gets whether it was made of this data.</summary>
    internal bool IsSame(ReadOnlySpan<byte> data) => Cut(data).SequenceEqual(_bytes);

    public bool Equals([NotNullWhen(true)] FoundText? other) => other is not null && _hash == other._hash && _bytes.AsSpan().SequenceEqual(other._bytes);

    public override bool Equals(object? obj) => Equals(obj as FoundText);

    public override int GetHashCode() => _hash;

    /// <summary>Compares the bytes, to have an order that is always the same.</summary>
    internal static int Compare(FoundText? left, FoundText? right) => left is null || right is null ? (left is null ? 0 : 1) - (right is null ? 0 : 1) : left._bytes.AsSpan().SequenceCompareTo(right._bytes);

    /// <summary>Reads the entries (RFC 6763, section 6.4). What does not follow the rules is left out, and only the first one of several with the same key counts.</summary>
    internal MdnsTextEntry[] Read()
    {
        List<MdnsTextEntry> entries = [];
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadOnlySpan<byte> data = _bytes;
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

    private static ReadOnlySpan<byte> Cut(ReadOnlySpan<byte> data) => data[..Math.Min(data.Length, MaxLength)];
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

    /// <summary>The text, or <see langword="null"/> when it did not come yet.</summary>
    internal FoundText? Text { get; set; }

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
    internal bool HasAddress => Host is { HasAddress: true };

    /// <summary>The text is asked for.</summary>
    /// <param name="end">How long the answer can take.</param>
    internal void OnTextAsked(long end)
    {
        if (++TextQuestions == 2) TextEnd = end;
    }
}
