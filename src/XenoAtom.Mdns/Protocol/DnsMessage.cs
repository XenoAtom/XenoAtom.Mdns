// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// A message that has arrived. A stranger wrote it, so <see cref="TryRead"/> checks all of it before anybody can see a part.
/// </summary>
internal readonly ref struct DnsMessage
{
    internal const int HeaderLength = 12;

    /// <summary>The largest message (RFC 6762, section 17).</summary>
    internal const int MaxLength = 9000;

    /// <summary>In <see cref="Flags"/>: this is an answer.</summary>
    internal const ushort ResponseFlag = 0x8000;

    /// <summary>In <see cref="Flags"/>: this answer comes from the one that owns the names.</summary>
    internal const ushort AuthoritativeFlag = 0x0400;

    /// <summary>In <see cref="Flags"/>: more follows in the next message.</summary>
    internal const ushort TruncatedFlag = 0x0200;

    private readonly ReadOnlySpan<byte> _bytes;
    private readonly int _recordsOffset;

    private DnsMessage(ReadOnlySpan<byte> bytes, int recordsOffset)
    {
        _bytes = bytes;
        _recordsOffset = recordsOffset;
    }

    internal ushort Id => BinaryPrimitives.ReadUInt16BigEndian(_bytes);

    internal ushort Flags => BinaryPrimitives.ReadUInt16BigEndian(_bytes[2..]);

    internal bool IsResponse => (Flags & ResponseFlag) != 0;

    internal bool IsTruncated => (Flags & TruncatedFlag) != 0;

    /// <summary>Gets whether this is a normal message without an error. All others are ignored (RFC 6762, sections 18.3 and 18.11).</summary>
    internal bool IsNormal => (Flags & 0x780F) == 0;

    internal int QuestionCount => GetCount(0);

    internal int AnswerCount => GetCount(1);

    internal int AuthorityCount => GetCount(2);

    internal int AdditionalCount => GetCount(3);

    internal DnsQuestionReader Questions => new(_bytes, QuestionCount);

    /// <summary>Gets the records of all sections, one after the other.</summary>
    internal DnsRecordReader Records => new(_bytes, _recordsOffset, AnswerCount, AnswerCount + AuthorityCount, AnswerCount + AuthorityCount + AdditionalCount);

    /// <summary>Checks a message: that all is there that it promises, that each name ends, and that the data of the types that the library knows has the right form.</summary>
    /// <returns><see langword="false"/> when something is wrong. It never throws. Bytes after the last record do not matter.</returns>
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out DnsMessage message)
    {
        message = default;
        if (bytes.Length is < HeaderLength or > MaxLength) return false;

        // The numbers of the header only say when the loops end. Each turn needs some bytes of the message, so they end early when a number is too large.
        var position = HeaderLength;
        for (int i = 0, count = BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]); i < count; i++)
        {
            if (!DnsNameRef.TrySkip(bytes, ref position) || bytes.Length - position < 4) return false;
            position += 4;
        }
        var recordsOffset = position;
        var recordCount = BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]) + BinaryPrimitives.ReadUInt16BigEndian(bytes[8..]) + BinaryPrimitives.ReadUInt16BigEndian(bytes[10..]);
        for (var i = 0; i < recordCount; i++)
        {
            if (!DnsNameRef.TrySkip(bytes, ref position) || bytes.Length - position < 10) return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[(position + 8)..]);
            var type = (DnsType)BinaryPrimitives.ReadUInt16BigEndian(bytes[position..]);
            var isInternet = (BinaryPrimitives.ReadUInt16BigEndian(bytes[(position + 2)..]) & 0x7FFF) == DnsClass.Internet;
            position += 10;
            if (bytes.Length - position < length || (isInternet && !IsValidData(bytes, type, position, length))) return false;
            position += length;
        }
        message = new DnsMessage(bytes, recordsOffset);
        return true;
    }

    private static bool IsValidData(ReadOnlySpan<byte> bytes, DnsType type, int offset, int length)
    {
        switch (type)
        {
            case DnsType.A:
                return length == 4;
            case DnsType.Aaaa:
                return length == 16;
            case DnsType.Ptr or DnsType.Srv:
                var position = offset + DnsRecord.GetNameOffset(type);
                return DnsNameRef.TrySkip(bytes, ref position) && position == offset + length;
            default:
                // An NSEC that we cannot read must not make the message invalid (RFC 6762, section 6.1).
                return true;
        }
    }

    private int GetCount(int index) => _bytes.IsEmpty ? 0 : BinaryPrimitives.ReadUInt16BigEndian(_bytes[(4 + 2 * index)..]);
}

/// <summary>A question in a message.</summary>
internal readonly ref struct DnsQuestion(DnsNameRef name, DnsType type, ushort @class)
{
    internal DnsNameRef Name { get; } = name;

    internal DnsType Type { get; } = type;

    /// <summary>Gets the class, without the bit of <see cref="WantsUnicast"/>.</summary>
    internal ushort Class { get; } = (ushort)(@class & 0x7FFF);

    /// <summary>Gets whether the asker wants a direct answer (RFC 6762, section 5.4).</summary>
    internal bool WantsUnicast { get; } = (@class & 0x8000) != 0;
}

/// <summary>Goes through the questions of a message that was checked.</summary>
internal ref struct DnsQuestionReader(ReadOnlySpan<byte> message, int count)
{
    private readonly ReadOnlySpan<byte> _message = message;
    private int _left = count;
    private int _position = DnsMessage.HeaderLength;

    public DnsQuestion Current { get; private set; }

    public readonly DnsQuestionReader GetEnumerator() => this;

    public bool MoveNext()
    {
        if (_left == 0) return false;
        _left--;
        var name = new DnsNameRef(_message, _position);
        DnsNameRef.TrySkip(_message, ref _position);
        Current = new DnsQuestion(name, (DnsType)BinaryPrimitives.ReadUInt16BigEndian(_message[_position..]), BinaryPrimitives.ReadUInt16BigEndian(_message[(_position + 2)..]));
        _position += 4;
        return true;
    }
}

internal enum DnsSection
{
    Answer,
    Authority,
    Additional,
}

/// <summary>A record in a message. Its names can have pointers to earlier places.</summary>
internal readonly ref struct DnsRecordRef
{
    private readonly ReadOnlySpan<byte> _message;
    private readonly int _dataOffset;

    internal DnsRecordRef(ReadOnlySpan<byte> message, int nameOffset, int fieldsOffset, DnsSection section)
    {
        _message = message;
        _dataOffset = fieldsOffset + 10;
        Section = section;
        Name = new DnsNameRef(message, nameOffset);
        Type = (DnsType)BinaryPrimitives.ReadUInt16BigEndian(message[fieldsOffset..]);
        var @class = BinaryPrimitives.ReadUInt16BigEndian(message[(fieldsOffset + 2)..]);
        Class = (ushort)(@class & 0x7FFF);
        FlushesCache = (@class & 0x8000) != 0;
        var ttl = BinaryPrimitives.ReadUInt32BigEndian(message[(fieldsOffset + 4)..]);
        Ttl = ttl > int.MaxValue ? 0 : ttl; // RFC 2181, section 8
        Data = message.Slice(_dataOffset, BinaryPrimitives.ReadUInt16BigEndian(message[(fieldsOffset + 8)..]));
    }

    internal DnsSection Section { get; }

    internal DnsNameRef Name { get; }

    internal DnsType Type { get; }

    /// <summary>Gets the class, without the bit of <see cref="FlushesCache"/>.</summary>
    internal ushort Class { get; }

    /// <summary>Gets whether older records with this name and type are not valid any more (RFC 6762, section 10.2).</summary>
    internal bool FlushesCache { get; }

    internal uint Ttl { get; }

    /// <summary>Gets the data as it is in the message. A name in it can have pointers.</summary>
    internal ReadOnlySpan<byte> Data { get; }

    /// <summary>Gets the name in the data of a <see cref="DnsType.Ptr"/> or a <see cref="DnsType.Srv"/>.</summary>
    internal DnsNameRef DataName => new(_message, _dataOffset + DnsRecord.GetNameOffset(Type));

    internal IPAddress Address => new(Data);

    /// <summary>Gets the port of a <see cref="DnsType.Srv"/>.</summary>
    internal int Port => BinaryPrimitives.ReadUInt16BigEndian(Data[4..]);

    /// <summary>Gets the priority of a <see cref="DnsType.Srv"/> record. The lowest one comes first.</summary>
    internal int Priority => BinaryPrimitives.ReadUInt16BigEndian(Data);

    /// <summary>Gets the weight of an SRV record.</summary>
    internal int Weight => BinaryPrimitives.ReadUInt16BigEndian(Data[2..]);

    /// <summary>Gets the data to compare it with records of this machine.</summary>
    /// <param name="buffer">Where it is written when it has a name, with <see cref="DnsRecordData.MaxLength"/> bytes.</param>
    internal DnsRecordData GetData(Span<byte> buffer)
    {
        if (!TryGetNameInData(out var start, out var end)) return new DnsRecordData(Data, 0, 0);
        Data[..start].CopyTo(buffer);
        var nameEnd = start + DataName.CopyTo(buffer[start..]);
        if (!Data[end..].TryCopyTo(buffer[nameEnd..])) return default; // An NSEC with types that no record of ours has
        return new DnsRecordData(buffer[..(nameEnd + Data.Length - end)], start, nameEnd);
    }

    /// <summary>Creates a copy that lives longer than the message. The names in it are complete.</summary>
    internal DnsRecord ToRecord()
    {
        byte[] data;
        if (TryGetNameInData(out var start, out var end))
        {
            Span<byte> name = stackalloc byte[DnsName.MaxLength];
            data = [.. Data[..start], .. name[..DataName.CopyTo(name)], .. Data[end..]];
        }
        else
        {
            data = Data.ToArray();
        }
        return new DnsRecord(Name.ToName(), Type, Ttl, data);
    }

    /// <summary>Gets where the name in the data begins and ends. There is none when the type or the class has none, or when an NSEC is not valid.</summary>
    private bool TryGetNameInData(out int start, out int end)
    {
        start = DnsRecord.GetNameOffset(Type);
        end = _dataOffset + start;
        if (start < 0 || Class != DnsClass.Internet || !DnsNameRef.TrySkip(_message, ref end) || end > _dataOffset + Data.Length) return false;
        end -= _dataOffset;
        return true;
    }
}

/// <summary>
/// The data of a record in a message, with the whole name in it. A stranger can make it slow to go through the pointers of a name, so this happens once, and not for each record that is compared with it.
/// </summary>
internal readonly ref struct DnsRecordData(ReadOnlySpan<byte> bytes, int nameStart, int nameEnd)
{
    /// <summary>The largest length of data with a name: the fields of an SRV before it, or the types of an NSEC behind it.</summary>
    internal const int MaxLength = 6 + DnsName.MaxLength + 34;

    private readonly ReadOnlySpan<byte> _bytes = bytes;

    /// <summary>Compares the data with the one of a record of the same type. Upper and lower case of names are the same.</summary>
    internal bool IsSame(DnsRecord record)
    {
        var other = record.Data;
        return _bytes.Length == other.Length
            && _bytes[..nameStart].SequenceEqual(other[..nameStart])
            && DnsName.EqualsIgnoreCase(_bytes[nameStart..nameEnd], other[nameStart..nameEnd])
            && _bytes[nameEnd..].SequenceEqual(other[nameEnd..]);
    }
}

/// <summary>Goes through the records of a message that was checked.</summary>
internal ref struct DnsRecordReader(ReadOnlySpan<byte> message, int position, int authorityIndex, int additionalIndex, int count)
{
    private readonly ReadOnlySpan<byte> _message = message;
    private int _position = position;
    private int _index;

    public DnsRecordRef Current { get; private set; }

    public readonly DnsRecordReader GetEnumerator() => this;

    public bool MoveNext()
    {
        if (_index == count) return false;
        var nameOffset = _position;
        DnsNameRef.TrySkip(_message, ref _position);
        Current = new DnsRecordRef(_message, nameOffset, _position, _index < authorityIndex ? DnsSection.Answer : _index < additionalIndex ? DnsSection.Authority : DnsSection.Additional);
        _index++;
        _position += 10 + Current.Data.Length;
        return true;
    }
}
