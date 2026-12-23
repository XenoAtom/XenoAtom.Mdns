// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// Writes a message into a buffer. Names that were there before are replaced by a pointer. What does not fit is not written at all, and the caller sends the message and begins another one.
/// </summary>
internal ref struct DnsMessageWriter
{
    /// <summary>The length that fits into one packet of every network with IPv6: 1,280 bytes without the headers of IPv6 and UDP. A single record that is larger goes alone.</summary>
    internal const int NormalLength = 1232;

    /// <summary>The length that fits into one packet of an Ethernet, with IPv6. All records of this library do.</summary>
    internal const int EthernetLength = 1452;

    private readonly Span<byte> _buffer;
    private int _normalLimit;
    private int _limit;
    private int _position;
    private DnsSection _section;
    private LabelOffsets _labels;
    private int _labelCount;

    /// <summary>Begins a message.</summary>
    /// <param name="buffer">Where it is written. It has at most <see cref="DnsMessage.MaxLength"/> bytes, so a pointer can go to each place.</param>
    /// <param name="flags">The flags, such as <see cref="DnsMessage.ResponseFlag"/>.</param>
    /// <param name="id">The number of the question that is answered. It is 0 in mDNS, except for simple DNS clients.</param>
    /// <param name="limit">The largest length. More than the normal one is for what belongs together and cannot be sent in two messages.</param>
    internal DnsMessageWriter(Span<byte> buffer, ushort flags, ushort id = 0, int limit = NormalLength)
    {
        _buffer = buffer;
        _limit = _normalLimit = Math.Min(buffer.Length, limit);
        _position = DnsMessage.HeaderLength;
        _section = DnsSection.Answer;
        buffer[..DnsMessage.HeaderLength].Clear();
        BinaryPrimitives.WriteUInt16BigEndian(buffer, id);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[2..], flags);
    }

    /// <summary>Gets the message as it is now.</summary>
    internal readonly ReadOnlySpan<byte> Written => _buffer[.._position];

    /// <summary>Changes the largest length for what is written from now on.</summary>
    internal void SetLimit(int limit) => _limit = _normalLimit = Math.Min(_buffer.Length, limit);

    /// <summary>Says that more follows in the next message.</summary>
    internal readonly void SetTruncated() => _buffer[2] |= DnsMessage.TruncatedFlag >> 8;

    /// <summary>Writes a question, before all records.</summary>
    /// <param name="name">The bytes of a complete name.</param>
    /// <param name="type">The type.</param>
    /// <param name="class">The class.</param>
    /// <param name="wantsUnicast">Whether the answer should come directly.</param>
    internal bool TryWriteQuestion(scoped ReadOnlySpan<byte> name, DnsType type, ushort @class = DnsClass.Internet, bool wantsUnicast = false)
    {
        Debug.Assert(GetCount(1) + GetCount(2) + GetCount(3) == 0);
        var start = (_position, _labelCount);
        if (!TryWriteName(name, canPoint: true) || _limit - _position < 4)
        {
            (_position, _labelCount) = start;
            return false;
        }
        BinaryPrimitives.WriteUInt16BigEndian(_buffer[_position..], (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(_buffer[(_position + 2)..], (ushort)(@class | (wantsUnicast ? 0x8000 : 0)));
        _position += 4;
        SetCount(0, GetCount(0) + 1);
        return true;
    }

    /// <summary>Writes a record.</summary>
    /// <param name="section">The section. It can be the one of the last record, or one after it.</param>
    /// <param name="record">The record.</param>
    /// <param name="ttl">How long others can keep it, in seconds.</param>
    /// <param name="flushesCache">Whether older records with this name and type are not valid any more.</param>
    /// <param name="isLegacy">Whether this is for a simple DNS client, which does not know that the name in a <see cref="DnsType.Srv"/> can have a pointer (RFC 6762, section 18.14).</param>
    internal bool TryWriteRecord(DnsSection section, DnsRecord record, uint ttl, bool flushesCache = false, bool isLegacy = false)
    {
        Debug.Assert(section >= _section);
        var start = (_position, _labelCount);
        if (IsAlone) _limit = Math.Min(_buffer.Length, Math.Max(_normalLimit, EthernetLength));
        var isWritten = TryWriteCore(record, ttl, flushesCache, isLegacy);
        _limit = _normalLimit;
        if (!isWritten)
        {
            (_position, _labelCount) = start;
            return false;
        }
        _section = section;
        SetCount(1 + (int)section, GetCount(1 + (int)section) + 1);
        return true;
    }

    /// <summary>Writes all records of a name and a type, or none of them: others must never see a part of what they replace the older ones with (RFC 6762, section 10.2).</summary>
    internal bool TryWriteRecords(DnsSection section, ReadOnlySpan<DnsRecord> records, uint largestTtl, bool flushesCache, bool isLegacy)
    {
        var start = (_position, _labelCount);
        var count = GetCount(1 + (int)section);
        foreach (var record in records)
        {
            if (TryWriteRecord(section, record, Math.Min(record.Ttl, largestTtl), flushesCache, isLegacy)) continue;
            (_position, _labelCount) = start;
            SetCount(1 + (int)section, count);
            return false;
        }
        return true;
    }

    /// <summary>Gets whether there is no record yet. The first one can be larger than a normal packet, because it cannot be cut.</summary>
    internal readonly bool IsAlone => GetCount(1) + GetCount(2) + GetCount(3) == 0;

    private bool TryWriteCore(DnsRecord record, uint ttl, bool flushesCache, bool isLegacy)
    {
        if (!TryWriteName(record.Name.Bytes, canPoint: true) || _limit - _position < 10) return false;
        var fields = _buffer[_position..];
        BinaryPrimitives.WriteUInt16BigEndian(fields, (ushort)record.Type);
        BinaryPrimitives.WriteUInt16BigEndian(fields[2..], (ushort)(DnsClass.Internet | (flushesCache ? 0x8000 : 0)));
        BinaryPrimitives.WriteUInt32BigEndian(fields[4..], ttl);
        _position += 10;
        var dataStart = _position;
        var nameOffset = DnsRecord.GetNameOffset(record.Type);
        if (nameOffset < 0)
        {
            if (!TryWriteBytes(record.Data)) return false;
        }
        else
        {
            var nameEnd = nameOffset;
            DnsNameRef.TrySkip(record.Data, ref nameEnd);
            if (!TryWriteBytes(record.Data[..nameOffset])
                || !TryWriteName(record.Data[nameOffset..nameEnd], canPoint: record.Type != DnsType.Srv || !isLegacy)
                || !TryWriteBytes(record.Data[nameEnd..]))
            {
                return false;
            }
        }
        BinaryPrimitives.WriteUInt16BigEndian(fields[8..], (ushort)(_position - dataStart));
        return true;
    }

    private bool TryWriteBytes(scoped ReadOnlySpan<byte> bytes)
    {
        if (_limit - _position < bytes.Length) return false;
        bytes.CopyTo(_buffer[_position..]);
        _position += bytes.Length;
        return true;
    }

    private bool TryWriteName(scoped ReadOnlySpan<byte> name, bool canPoint)
    {
        var finished = _labelCount; // The rest of this name is not there yet, so nothing can point to it.
        while (name[0] != 0)
        {
            if (canPoint && FindName(name, finished) is var target and > 0)
            {
                if (_limit - _position < 2) return false;
                BinaryPrimitives.WriteUInt16BigEndian(_buffer[_position..], (ushort)(0xC000 | target));
                _position += 2;
                return true;
            }
            if (_labelCount < LabelOffsets.Length) _labels[_labelCount++] = (ushort)_position;
            var length = 1 + name[0];
            if (!TryWriteBytes(name[..length])) return false;
            name = name[length..];
        }
        return TryWriteBytes([0]);
    }

    /// <summary>Finds a place where exactly this name was written, with the same upper and lower case.</summary>
    private readonly int FindName(ReadOnlySpan<byte> name, int count)
    {
        for (var i = 0; i < count; i++)
        {
            int at = _labels[i];
            var rest = name;
            while (true)
            {
                while (_buffer[at] >= 0xC0) at = ((_buffer[at] & 0x3F) << 8) | _buffer[at + 1];
                var length = 1 + _buffer[at];
                if (rest.Length < length || !rest[..length].SequenceEqual(_buffer.Slice(at, length))) break;
                if (length == 1) return _labels[i];
                rest = rest[length..];
                at += length;
            }
        }
        return 0;
    }

    private readonly int GetCount(int index) => BinaryPrimitives.ReadUInt16BigEndian(_buffer[(4 + 2 * index)..]);

    private readonly void SetCount(int index, int count) => BinaryPrimitives.WriteUInt16BigEndian(_buffer[(4 + 2 * index)..], (ushort)count);

    /// <summary>Where the parts of the names begin. With more names than that, the later ones are only longer.</summary>
    [InlineArray(Length)]
    private struct LabelOffsets
    {
        internal const int Length = 128;

        private ushort _first;
    }
}
