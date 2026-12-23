// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Text;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns.Tests;

/// <summary>
/// Creates messages of strangers: valid ones, broken ones, and those that are almost valid. The same seed gives the same messages.
/// </summary>
internal sealed class MessageGenerator(Random random)
{
    private static readonly string[] s_labels = ["local", "_tcp", "_udp", "_http", "_sub", "_services", "_dns-sd", "host", "lab-pc", "lab-pc (2)", "LAB-PC", "a.b\\c", "打印机", "x", "\u0001\u001b[31m", new string('m', 63)];
    private static readonly DnsType[] s_types = [DnsType.A, DnsType.Aaaa, DnsType.Ptr, DnsType.Srv, DnsType.Txt, DnsType.Nsec, DnsType.Any, (DnsType)5, (DnsType)13, (DnsType)41, (DnsType)65535];

    private readonly byte[] _buffer = new byte[DnsMessage.MaxLength + 100];

    /// <summary>Names that should be there more often, because the other side knows them.</summary>
    internal List<DnsName> Names { get; } = [];

    /// <summary>Records that should be there more often.</summary>
    internal List<DnsRecord> Records { get; } = [];

    /// <summary>Gets the next message. It is valid until the next call.</summary>
    internal Span<byte> Next()
    {
        var length = random.Next(8) switch
        {
            0 => CreateNoise(),
            1 => CreateHeaderWithNoise(),
            2 or 3 => CreateFromParts(),
            _ => CreateValid(),
        };
        if (random.Next(2) == 0) length = Change(length);
        return _buffer.AsSpan(0, length);
    }

    /// <summary>Creates a valid message with the writer of the library.</summary>
    internal int CreateValid()
    {
        var writer = new DnsMessageWriter(_buffer, random.Next(3) switch { 0 => 0, 1 => DnsMessage.ResponseFlag | DnsMessage.AuthoritativeFlag, _ => (ushort)random.Next(65536) }, (ushort)random.Next(3), random.Next(3) == 0 ? DnsMessage.MaxLength : DnsMessageWriter.NormalLength);
        for (var i = random.Next(4); i > 0; i--) writer.TryWriteQuestion(NextName().Bytes, NextType(), random.Next(4) == 0 ? DnsClass.Any : DnsClass.Internet, random.Next(2) == 0);
        var most = random.Next(20) == 0 ? 300 : 8;
        for (var section = DnsSection.Answer; section <= DnsSection.Additional; section++)
        {
            for (var i = random.Next(most); i > 0; i--)
            {
                var record = NextRecord();
                if (!writer.TryWriteRecord(section, record, random.Next(4) == 0 ? (uint)random.Next() : record.Ttl, random.Next(2) == 0, random.Next(4) == 0)) break;
            }
        }
        return writer.Written.Length;
    }

    internal DnsName NextName()
    {
        if (Names.Count > 0 && random.Next(2) == 0) return Names[random.Next(Names.Count)];
        var name = DnsName.Local;
        for (var i = random.Next(6); i > 0; i--)
        {
            var label = s_labels[random.Next(s_labels.Length)];
            if (name.Bytes.Length + Encoding.UTF8.GetByteCount(label) + 1 > DnsName.MaxLength) break;
            name = DnsName.Create(label, name);
        }
        return name;
    }

    private DnsRecord NextRecord()
    {
        if (Records.Count > 0 && random.Next(2) == 0) return Records[random.Next(Records.Count)];
        var name = NextName();
        var ttl = (uint)(random.Next(6) switch { 0 => 0, 1 => 1, 2 => 10, 3 => 120, 4 => 4500, _ => random.Next() });
        switch (random.Next(7))
        {
            case 0:
                return DnsRecord.CreateAddress(name, ttl, new IPAddress(NextBytes(4)));
            case 1:
                return DnsRecord.CreateAddress(name, ttl, new IPAddress(NextBytes(16)));
            case 2:
                return DnsRecord.CreatePointer(name, ttl, NextName());
            case 3:
                return DnsRecord.CreateService(name, ttl, random.Next(65536), NextName());
            case 4:
                return DnsRecord.CreateTypes(name, ttl, [.. Enumerable.Range(0, random.Next(4)).Select(_ => (DnsType)random.Next(256))]);
            case 5:
                return new DnsRecord(name, DnsType.Txt, ttl, NextBytes(random.Next(random.Next(10) == 0 ? 2000 : 40)));
            default:
                return new DnsRecord(name, (DnsType)(1000 + random.Next(1000)), ttl, NextBytes(random.Next(40)));
        }
    }

    private int CreateNoise()
    {
        var length = random.Next(random.Next(10) == 0 ? _buffer.Length : 100);
        random.NextBytes(_buffer.AsSpan(0, length));
        return length;
    }

    private int CreateHeaderWithNoise()
    {
        var length = Math.Max(DnsMessage.HeaderLength, CreateNoise());
        _buffer.AsSpan(0, DnsMessage.HeaderLength).Clear();
        _buffer[2] = (byte)(random.Next(2) * 0x84);
        for (var i = 4; i < 12; i += 2) BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(i), (ushort)(random.Next(8) == 0 ? 65535 : random.Next(4)));
        return length;
    }

    /// <summary>Creates a message whose names, types and lengths have the right form, but not always the right content.</summary>
    private int CreateFromParts()
    {
        var position = DnsMessage.HeaderLength;
        var limit = random.Next(10) == 0 ? DnsMessage.MaxLength : 500;
        Span<int> counts = stackalloc int[4];
        counts.Clear();
        for (var section = 0; section < 4; section++)
        {
            for (var i = random.Next(random.Next(10) == 0 ? 1000 : 6); i > 0 && position < limit - 60; i--)
            {
                WriteName(ref position);
                BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(position), (ushort)NextType());
                BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(position + 2), (ushort)(random.Next(10) == 0 ? random.Next(65536) : 1 + (random.Next(2) << 15)));
                position += 4;
                counts[section]++;
                if (section == 0) continue;
                BinaryPrimitives.WriteInt32BigEndian(_buffer.AsSpan(position), random.Next(3) == 0 ? random.Next() : 120);
                position += 6;
                var data = position;
                if (random.Next(3) == 0) position += 6;
                if (random.Next(3) != 0) WriteName(ref position);
                position += random.Next(4) * random.Next(4);
                BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(data - 2), (ushort)(position - data + (random.Next(20) == 0 ? random.Next(-3, 4) : 0)));
            }
        }
        _buffer.AsSpan(0, 4).Clear();
        _buffer[2] = (byte)(random.Next(2) * 0x84);
        for (var i = 0; i < 4; i++) BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(4 + 2 * i), (ushort)counts[i]);
        return position;
    }

    private void WriteName(ref int position)
    {
        for (var i = random.Next(4); i > 0; i--)
        {
            var label = Encoding.UTF8.GetBytes(s_labels[random.Next(s_labels.Length - 1)]); // Not the long one
            _buffer[position++] = (byte)label.Length;
            label.CopyTo(_buffer, position);
            position += label.Length;
        }
        if (random.Next(3) == 0)
        {
            _buffer[position++] = 0;
            return;
        }
        BinaryPrimitives.WriteUInt16BigEndian(_buffer.AsSpan(position), (ushort)(0xC000 | random.Next(random.Next(4) == 0 ? 0x4000 : Math.Min(0x4000, position))));
        position += 2;
    }

    /// <summary>Changes some bytes, cuts the message, or repeats a part of it.</summary>
    private int Change(int length)
    {
        for (var i = random.Next(4); i >= 0 && length > 0; i--)
        {
            switch (random.Next(5))
            {
                case 0:
                    length = random.Next(length + 1);
                    break;
                case 1:
                    _buffer[random.Next(length)] ^= (byte)(1 << random.Next(8));
                    break;
                case 2:
                    _buffer[random.Next(length)] = (byte)random.Next(256);
                    break;
                case 3:
                    // A length or a pointer that is a little wrong
                    _buffer[random.Next(length)] += (byte)random.Next(-2, 3);
                    break;
                default:
                    var count = random.Next(Math.Min(length, _buffer.Length - length) + 1);
                    _buffer.AsSpan(random.Next(length - count + 1), count).CopyTo(_buffer.AsSpan(length));
                    length += count;
                    break;
            }
        }
        return length;
    }

    private DnsType NextType() => s_types[random.Next(s_types.Length)];

    private byte[] NextBytes(int count)
    {
        var bytes = new byte[count];
        random.NextBytes(bytes);
        return bytes;
    }
}
