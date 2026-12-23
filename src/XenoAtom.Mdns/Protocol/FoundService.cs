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

    private readonly Dictionary<DnsName, FoundService> _services = new(DnsNameComparer.Instance);
    private readonly Dictionary<DnsName, FoundHost> _hosts = new(DnsNameComparer.Instance);

    internal Peer Source { get; } = source;

    internal Dictionary<DnsName, FoundService>.ValueCollection Services => _services.Values;

    internal bool TryFind(DnsNameRef name, [NotNullWhen(true)] out FoundService? service) => _services.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out service);

    internal void Add(FoundService service) => _services.Add(service.Name, service);

    internal void Remove(FoundService service)
    {
        _services.Remove(service.Name);
        Release(service.Host);
    }

    internal bool TryFindHost(DnsNameRef name, [NotNullWhen(true)] out FoundHost? host) => _hosts.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out host);

    /// <summary>Sets on which machine and port a service is. When a message has several, one of those with the lowest priority counts (RFC 6763, section 5).</summary>
    /// <param name="service">The service.</param>
    /// <param name="record">Its SRV record.</param>
    /// <param name="stamp">The message. Its records replace older ones, and not each other.</param>
    /// <param name="now">The time.</param>
    internal void SetHost(FoundService service, DnsRecordRef record, long stamp, long now)
    {
        var order = (record.Priority, GetWeightOrder(service, record));
        if (service.HostStamp == stamp && order.CompareTo(service.HostOrder) >= 0) return;
        service.HostStamp = stamp;
        service.HostOrder = order;
        var name = record.DataName;
        if (service.Host is null || !name.Equals(service.Host.Name))
        {
            if (!TryFindHost(name, out var host))
            {
                host = new FoundHost(name.ToName());
                _hosts.Add(host.Name, host);
            }
            host.Services++;
            Release(service.Host);
            service.Host = host;
        }
        service.Port = record.Port;
        service.HostTime = now;
    }

    /// <summary>
    /// Gets a random order in which each machine is the first one as often as its weight says (RFC 2782). It is always the same for one service, so that a list does not change without a reason.
    /// </summary>
    private static double GetWeightOrder(FoundService service, DnsRecordRef record)
    {
        var random = ((uint)HashCode.Combine(service.Name, record.DataName.GetHash(), record.Port) + 0.5) / (1L << 32);
        return -Math.Log(random) / Math.Max(record.Weight, 0.001); // One with the weight 0 only counts when there is no other.
    }

    private void Release(FoundHost? host)
    {
        if (host is not null && --host.Services == 0) _hosts.Remove(host.Name);
    }
}

/// <summary>A machine on which services are.</summary>
internal sealed class FoundHost(DnsName name)
{
    internal DnsName Name { get; } = name;

    /// <summary>How many services are on it.</summary>
    internal int Services { get; set; }

    /// <summary>Gets whether its name ends with <c>.local</c>.</summary>
    internal bool IsLocal { get; } = name.IsLocal;

    /// <summary>What the one that has told the service says.</summary>
    internal FoundAddresses Own { get; } = new();

    /// <summary>What others say. It is only asked for and only counts when <see cref="Own"/> is empty.</summary>
    internal FoundAddresses? Others { get; set; }

    /// <summary>Gets the addresses that count.</summary>
    internal FoundAddresses Addresses => Own.HasAny ? Own : Others ?? Own;
}

/// <summary>The addresses of a machine.</summary>
internal sealed class FoundAddresses
{
    internal FoundAddressList IPv4 { get; } = new();

    internal FoundAddressList IPv6 { get; } = new();

    internal bool HasAny => IPv4.Items.Count + IPv6.Items.Count > 0;

    internal IEnumerable<Peer> All => IPv4.Items.Concat(IPv6.Items);

    /// <summary>When they were asked for the last time.</summary>
    internal long LastQuestion { get; private set; } = -TimeSpan.TicksPerSecond;

    internal void OnAsked(long now)
    {
        if (now - LastQuestion < TimeSpan.TicksPerSecond) return; // Another service of the machine has asked for them.
        LastQuestion = now;
        IPv4.Questions++;
        IPv6.Questions++;
    }
}

/// <summary>The addresses of a machine with IPv4, or those with IPv6.</summary>
internal sealed class FoundAddressList
{
    /// <summary>How many addresses of each kind a machine can have.</summary>
    internal const int MaxCount = 32;

    internal List<Peer> Items { get; } = [];

    /// <summary>The message with which they came.</summary>
    internal long Stamp { get; private set; }

    /// <summary>The address of the one that has sent them.</summary>
    internal UInt128 Source { get; private set; }

    /// <summary>When they came the last time.</summary>
    internal long Time { get; private set; }

    /// <summary>How often they were asked for since then, at most once in a second.</summary>
    internal int Questions { get; set; }

    /// <summary>Begins with those of another message.</summary>
    internal void Begin(long stamp, UInt128 source, long now)
    {
        Items.Clear();
        Stamp = stamp;
        Source = source;
        Time = now;
        Questions = 0;
    }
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

    /// <summary>The message with which <see cref="Host"/> and <see cref="Port"/> came.</summary>
    internal long HostStamp { get; set; }

    /// <summary>Of several machines in this message, the one with the lowest value counts.</summary>
    internal (int Priority, double WeightOrder) HostOrder { get; set; }

    /// <summary>When <see cref="Host"/> and <see cref="Port"/> came the last time.</summary>
    internal long HostTime { get; set; }

    /// <summary>The text, or <see langword="null"/> when nobody tells it.</summary>
    internal FoundText? Text { get; set; }

    /// <summary>Gets when the text came the last time.</summary>
    internal long TextTime { get; private set; }

    /// <summary>Gets how often the text was asked for since then.</summary>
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
    internal bool HasAddress => Host is { Addresses.HasAny: true };

    /// <summary>The text has come.</summary>
    internal void OnTextReceived(long now)
    {
        TextTime = now;
        TextQuestions = 0;
    }

    /// <summary>The text is asked for.</summary>
    /// <param name="end">How long the answer can take.</param>
    internal void OnTextAsked(long end)
    {
        if (++TextQuestions == 2) TextEnd = end;
    }
}
