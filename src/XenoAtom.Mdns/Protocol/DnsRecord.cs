// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// A record of its own, outside of a message. The names in its data are complete, without pointers.
/// </summary>
internal sealed class DnsRecord
{
    private readonly byte[] _data;

    /// <summary>Creates a record.</summary>
    /// <param name="name">The name of the record.</param>
    /// <param name="type">Its type.</param>
    /// <param name="ttl">How long others can keep it, in seconds.</param>
    /// <param name="data">Its data. The one of <see cref="DnsType.Ptr"/>, <see cref="DnsType.Srv"/> and <see cref="DnsType.Nsec"/> contains a name.</param>
    internal DnsRecord(DnsName name, DnsType type, uint ttl, byte[] data)
    {
        Name = name;
        Type = type;
        Ttl = ttl;
        _data = data;
    }

    internal DnsName Name { get; }

    internal DnsType Type { get; }

    internal uint Ttl { get; }

    internal ReadOnlySpan<byte> Data => _data;

    /// <summary>Only one machine has this record: the name is its own. A pointer is shared by all that have such a service.</summary>
    internal bool IsUnique => Type != DnsType.Ptr;

    internal static DnsRecord CreateAddress(DnsName name, uint ttl, IPAddress address) => new(name, address.AddressFamily == AddressFamily.InterNetwork ? DnsType.A : DnsType.Aaaa, ttl, address.GetAddressBytes());

    internal static DnsRecord CreatePointer(DnsName name, uint ttl, DnsName target) => new(name, DnsType.Ptr, ttl, target.Bytes.ToArray());

    internal static DnsRecord CreateService(DnsName name, uint ttl, int port, DnsName host)
    {
        var data = new byte[6 + host.Bytes.Length]; // The priority and the weight are 0.
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), (ushort)port);
        host.Bytes.CopyTo(data.AsSpan(6));
        return new DnsRecord(name, DnsType.Srv, ttl, data);
    }

    internal static DnsRecord CreateText(DnsName name, uint ttl, IReadOnlyList<MdnsTextEntry> entries)
    {
        if (entries.Count == 0) return new DnsRecord(name, DnsType.Txt, ttl, [0]); // It cannot be empty (RFC 6763, section 6.1).
        var data = new byte[entries.Sum(static entry => 1 + entry.Length)];
        var position = 0;
        foreach (var entry in entries)
        {
            data[position++] = (byte)entry.Length;
            position += Encoding.ASCII.GetBytes(entry.Key, data.AsSpan(position));
            if (entry.Value is null) continue;
            data[position++] = (byte)'=';
            entry.ValueBytes.Span.CopyTo(data.AsSpan(position));
            position += entry.ValueBytes.Length;
        }
        return new DnsRecord(name, DnsType.Txt, ttl, data);
    }

    /// <summary>Creates the record that says which types a name has, and that it has no others (RFC 6762, section 6.1).</summary>
    internal static DnsRecord CreateTypes(DnsName name, uint ttl, params ReadOnlySpan<DnsType> types)
    {
        Span<byte> bits = stackalloc byte[32];
        bits.Clear();
        var length = 0;
        foreach (var type in types)
        {
            bits[(int)type >> 3] |= (byte)(0x80 >> ((int)type & 7));
            length = Math.Max(length, ((int)type >> 3) + 1);
        }
        return new DnsRecord(name, DnsType.Nsec, ttl, [.. name.Bytes, 0, (byte)length, .. bits[..length]]);
    }

    /// <summary>Gets where the name in the data of a type begins, or -1.</summary>
    internal static int GetNameOffset(DnsType type) => type switch
    {
        DnsType.Ptr or DnsType.Nsec => 0,
        DnsType.Srv => 6,
        _ => -1,
    };

    public override string ToString() => $"{Name} {Type} {Ttl} {Convert.ToHexString(_data)}";
}
