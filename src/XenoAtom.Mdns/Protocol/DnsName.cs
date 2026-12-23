// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// A full name, such as <c>lab-pc._http._tcp.local</c>, in the form of a message: each part with its length before it, and a zero at the end. ASCII letters in upper and lower case are the same.
/// </summary>
internal sealed class DnsName : IEquatable<DnsName>
{
    /// <summary>The largest length: 255 bytes, and the zero at the end (RFC 6762, appendix C).</summary>
    internal const int MaxLength = 256;

    internal static readonly DnsName Local = new([5, .. "local"u8, 0]);

    private readonly byte[] _bytes;
    private readonly int _hash;

    private DnsName(byte[] bytes)
    {
        _bytes = bytes;
        _hash = new DnsNameRef(bytes, 0).GetHash();
    }

    internal ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>Gets the first part, without its length.</summary>
    internal ReadOnlySpan<byte> FirstLabel => _bytes.AsSpan(1, _bytes[0]);

    /// <summary>Gets whether it ends with <c>.local</c>.</summary>
    internal bool IsLocal
    {
        get
        {
            for (var name = new DnsNameRef(_bytes, 0); name.FirstLabel.Length > 0; name = name.Parent)
            {
                if (name.Equals(Local)) return true;
            }
            return false;
        }
    }

    /// <summary>Puts one part in front of a name. The program has checked the part before.</summary>
    internal static DnsName Create(string label, DnsName parent)
    {
        var length = Encoding.UTF8.GetByteCount(label);
        ArgumentOutOfRangeException.ThrowIfZero(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, MdnsService.MaxLabelLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(1 + length + parent._bytes.Length, MaxLength);
        var bytes = new byte[1 + length + parent._bytes.Length];
        bytes[0] = (byte)length;
        Encoding.UTF8.GetBytes(label, bytes.AsSpan(1));
        parent._bytes.CopyTo(bytes, 1 + length);
        return new DnsName(bytes);
    }

    /// <summary>Creates the name of a type or a subtype under <c>local</c>, such as <c>_printer._sub._http._tcp.local</c>. Each dot separates two parts.</summary>
    internal static DnsName CreateType(string type)
    {
        var name = Local;
        var labels = type.Split('.');
        for (var i = labels.Length - 1; i >= 0; i--) name = Create(labels[i], name);
        return name;
    }

    /// <summary>Creates a name from its bytes, which were checked before.</summary>
    internal static DnsName FromBytes(ReadOnlySpan<byte> bytes) => new(bytes.ToArray());

    public bool Equals([NotNullWhen(true)] DnsName? other) => other is not null && _hash == other._hash && EqualsIgnoreCase(_bytes, other._bytes);

    public override bool Equals(object? obj) => Equals(obj as DnsName);

    public override int GetHashCode() => _hash;

    public override string ToString() => new DnsNameRef(_bytes, 0).ToString();

    /// <summary>Compares parts of a name. <see cref="Ascii"/> has a method for it, but for that one, text with other characters is never the same.</summary>
    internal static bool EqualsIgnoreCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length) return false;
        // The length of a part is at most 63, and 'A' is 65. So this can also compare whole names.
        for (var i = left.CommonPrefixLength(right); i < left.Length; i++)
        {
            if (left[i] != right[i] && ToLower(left[i]) != ToLower(right[i])) return false;
        }
        return true;
    }

    internal static byte ToLower(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value | 0x20) : value;
}

/// <summary>
/// A name in a message, where the end of it can be somewhere before. Only <see cref="DnsMessage"/> creates it, after it has checked that the name ends and is not too long.
/// </summary>
internal readonly ref struct DnsNameRef(ReadOnlySpan<byte> message, int offset)
{
    // A stranger must not know which names have the same hash.
    private static readonly uint s_seed = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));

    /// <summary>More pointers than a name can have parts are only there to cost time.</summary>
    private const int MaxPointers = 128;

    private readonly ReadOnlySpan<byte> _message = message;
    private readonly int _offset = offset;

    /// <summary>Gets the first part. It is empty for the root.</summary>
    internal ReadOnlySpan<byte> FirstLabel
    {
        get
        {
            var at = GetLabel(_offset);
            return _message.Slice(at + 1, _message[at]);
        }
    }

    /// <summary>Gets the name without its first part.</summary>
    internal DnsNameRef Parent
    {
        get
        {
            var at = GetLabel(_offset);
            return new DnsNameRef(_message, _message[at] == 0 ? at : at + 1 + _message[at]);
        }
    }

    /// <summary>Checks that a name ends, is not too long, and that its pointers only go back. Then moves behind it.</summary>
    internal static bool TrySkip(ReadOnlySpan<byte> message, ref int position)
    {
        var at = position;
        var start = at; // Where the labels before the next pointer begin
        var end = -1;
        var length = 1;
        var pointers = 0;
        while (true)
        {
            if ((uint)at >= (uint)message.Length) return false;
            int value = message[at];
            if (value == 0)
            {
                position = end < 0 ? at + 1 : end;
                return true;
            }
            if (value <= MdnsService.MaxLabelLength)
            {
                length += 1 + value;
                if (length > DnsName.MaxLength) return false;
                at += 1 + value;
            }
            else if (value >= 0xC0)
            {
                if (at + 1 >= message.Length) return false;
                var target = ((value & 0x3F) << 8) | message[at + 1];
                // Each pointer goes to an earlier place than the last one, so this ends.
                if (target < DnsMessage.HeaderLength || target >= start || ++pointers > MaxPointers) return false;
                if (end < 0) end = at + 2;
                at = start = target;
            }
            else
            {
                return false;
            }
        }
    }

    internal bool Equals(DnsName other)
    {
        var bytes = other.Bytes;
        var at = _offset;
        while (true)
        {
            at = GetLabel(at);
            int length = _message[at];
            // The other name ends with a zero, so its length is reached together with the end of this one.
            if (length != bytes[0]) return false;
            if (length == 0) return true;
            if (!DnsName.EqualsIgnoreCase(_message.Slice(at + 1, length), bytes.Slice(1, length))) return false;
            bytes = bytes[(1 + length)..];
            at += 1 + length;
        }
    }

    internal int GetHash()
    {
        var hash = s_seed;
        var at = _offset;
        while (true)
        {
            at = GetLabel(at);
            int length = _message[at];
            if (length == 0) return (int)(hash ^ (hash >> 15));
            foreach (var value in _message.Slice(at, 1 + length)) hash = (hash ^ DnsName.ToLower(value)) * 16777619;
            at += 1 + length;
        }
    }

    /// <summary>Copies the name without pointers.</summary>
    /// <returns>The length, at most <see cref="DnsName.MaxLength"/>.</returns>
    internal int CopyTo(Span<byte> target)
    {
        var written = 0;
        var at = _offset;
        while (true)
        {
            at = GetLabel(at);
            var label = _message.Slice(at, 1 + _message[at]);
            label.CopyTo(target[written..]);
            written += label.Length;
            if (label.Length == 1) return written;
            at += label.Length;
        }
    }

    internal DnsName ToName()
    {
        Span<byte> bytes = stackalloc byte[DnsName.MaxLength];
        return DnsName.FromBytes(bytes[..CopyTo(bytes)]);
    }

    /// <summary>Gets the name for a test or a debugger. Dots in a part have a backslash.</summary>
    public override string ToString()
    {
        var text = new StringBuilder();
        for (var name = this; name.FirstLabel.Length > 0; name = name.Parent)
        {
            if (text.Length > 0) text.Append('.');
            text.Append(Encoding.UTF8.GetString(name.FirstLabel).Replace("\\", "\\\\", StringComparison.Ordinal).Replace(".", "\\.", StringComparison.Ordinal));
        }
        return text.Length == 0 ? "." : text.ToString();
    }

    private int GetLabel(int at)
    {
        while (_message[at] >= 0xC0) at = ((_message[at] & 0x3F) << 8) | _message[at + 1];
        return at;
    }
}

/// <summary>Finds a name of a message in a dictionary without creating it.</summary>
internal sealed class DnsNameComparer : IEqualityComparer<DnsName>, IAlternateEqualityComparer<DnsNameRef, DnsName>
{
    internal static readonly DnsNameComparer Instance = new();

    public bool Equals(DnsName? x, DnsName? y) => x is null ? y is null : x.Equals(y);

    public int GetHashCode(DnsName name) => name.GetHashCode();

    public bool Equals(DnsNameRef alternate, DnsName other) => alternate.Equals(other);

    public int GetHashCode(DnsNameRef alternate) => alternate.GetHash();

    public DnsName Create(DnsNameRef alternate) => alternate.ToName();
}
