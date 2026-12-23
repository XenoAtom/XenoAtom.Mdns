// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Mdns;

/// <summary>
/// One entry of the text that a service tells about itself, such as <c>key=1f3a…</c> or only <c>key</c>.
/// </summary>
/// <remarks>
/// <para>A value is normally text, but the standard allows any bytes. An entry without a value is not the same as one with an empty value.</para>
/// <para>What a <see cref="MdnsBrowser"/> finds was written by a stranger: a value can contain any character, also those that control a terminal.</para>
/// </remarks>
public sealed class MdnsTextEntry
{
    /// <summary>The largest length of an entry, with the <c>=</c>.</summary>
    private const int MaxLength = 255;

    private readonly byte[]? _value;

    /// <summary>Creates an entry without a value. That it is there says everything.</summary>
    /// <param name="key">The key: at least one printable ASCII character, without <c>=</c>. Upper and lower case are the same. The standard recommends 9 characters at most.</param>
    /// <exception cref="ArgumentException">The key is empty, has another character, or is too long.</exception>
    public MdnsTextEntry(string key) : this(key, null, false)
    {
    }

    /// <summary>Creates an entry with a text.</summary>
    /// <param name="key">The key: at least one printable ASCII character, without <c>=</c>. Upper and lower case are the same. The standard recommends 9 characters at most.</param>
    /// <param name="value">The value. It is sent as UTF-8.</param>
    /// <exception cref="ArgumentException">The key is empty or has another character, or both together have more than 254 bytes.</exception>
    public MdnsTextEntry(string key, string value) : this(key, GetBytes(value), false)
    {
    }

    /// <summary>Creates an entry with bytes that are not text.</summary>
    /// <param name="key">The key: at least one printable ASCII character, without <c>=</c>. Upper and lower case are the same. The standard recommends 9 characters at most.</param>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentException">The key is empty or has another character, or both together have more than 254 bytes.</exception>
    public MdnsTextEntry(string key, ReadOnlySpan<byte> value) : this(key, value.ToArray(), false)
    {
    }

    /// <summary>Creates an entry from a message, which was checked before.</summary>
    internal MdnsTextEntry(string key, byte[]? value, bool isChecked)
    {
        if (!isChecked)
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            if (!IsValidKey(key)) throw new ArgumentException($"The key '{key}' can only have printable ASCII characters, and no '='.", nameof(key));
            if (key.Length + (value is null ? 0 : 1 + value.Length) > MaxLength) throw new ArgumentException($"The entry '{key}' is too long. The key and the value can have {MaxLength - 1} bytes together.", nameof(value));
        }
        Key = key;
        _value = value;
    }

    /// <summary>Gets the key. Upper and lower case are the same.</summary>
    public string Key { get; }

    /// <summary>Gets the value as text, or <see langword="null"/> when the entry has no value. Bytes that are not UTF-8 become U+FFFD.</summary>
    public string? Value => _value is null ? null : field ??= Encoding.UTF8.GetString(_value);

    /// <summary>Gets the bytes of the value. They are empty when the entry has no value.</summary>
    public ReadOnlyMemory<byte> ValueBytes => _value;

    /// <summary>Gets the length in the message, without the byte that contains it.</summary>
    internal int Length => Key.Length + (_value is null ? 0 : 1 + _value.Length);

    /// <summary>Gets the entry as it is sent, such as <c>key=value</c>.</summary>
    /// <returns>The key, and the value when there is one.</returns>
    public override string ToString() => _value is null ? Key : $"{Key}={Value}";

    internal bool IsSame(MdnsTextEntry other) => Key == other.Key && _value is null == other._value is null && _value.AsSpan().SequenceEqual(other._value);

    internal static bool IsValidKey(ReadOnlySpan<char> key) => key.Length > 0 && !key.ContainsAnyExceptInRange(' ', '~') && !key.Contains('=');

    private static byte[] GetBytes(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Encoding.UTF8.GetBytes(value);
    }
}
