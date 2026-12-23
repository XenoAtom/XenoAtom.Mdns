// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Mdns;

/// <summary>
/// A service that a program offers: its name, its type and its port. <see cref="MdnsResponder.Add"/> tells it to the network.
/// </summary>
public sealed class MdnsService
{
    /// <summary>The largest text. The standard advises against more, and with it the record still fits into one packet of an Ethernet.</summary>
    private const int MaxTextLength = 1300;

    /// <summary>The largest length of one part of a name.</summary>
    internal const int MaxLabelLength = 63;

    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Describes a service.</summary>
    /// <param name="name">
    /// The name for people, such as <c>lab-pc</c> or <c>Printer, 2nd floor</c>. It can have any character that is not a control character, and 63 bytes as UTF-8.
    /// When another machine already has it, this one gets another name: see <see cref="MdnsAnnouncement.Name"/>.
    /// </param>
    /// <param name="type">
    /// What the service does, such as <c>_http._tcp</c>: an underscore, 1 to 15 letters, digits and hyphens, and <c>._tcp</c>. Everything that does not use TCP has <c>._udp</c>.
    /// </param>
    /// <param name="port">The port on which the service listens, from 1 to 65535.</param>
    /// <exception cref="ArgumentException">The name or the type is not valid. The message says why.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The port is not valid.</exception>
    public MdnsService(string name, string type, int port)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, ushort.MaxValue);
        Name = CheckLabel(name, nameof(name));
        if (!IsValidType(type)) throw new ArgumentException($"'{type}' is not the type of a service. It looks like '_http._tcp' or '_sample._udp', with 1 to 15 letters, digits and single hyphens, and at least one letter.", nameof(type));
        Type = type;
        Port = port;
    }

    /// <summary>Gets the name that the program wants, in the normalized form (NFC) that the standard asks for.</summary>
    public string Name { get; }

    /// <summary>Gets the type, such as <c>_http._tcp</c>.</summary>
    public string Type { get; }

    /// <summary>Gets the port on which the service listens.</summary>
    public int Port { get; }

    /// <summary>Gets what the service tells about itself before somebody connects. The default is nothing. All entries together can have 1,300 bytes, but 200 are a good limit.</summary>
    /// <exception cref="ArgumentException">A key is there twice, or the text is too long.</exception>
    public IReadOnlyList<MdnsTextEntry> Text { get; init => field = CheckText(value, nameof(value)); } = [];

    /// <summary>
    /// Gets the subtypes, such as <c>_printer</c>. A program that looks for <c>_printer._sub._http._tcp</c> finds only the services with it, and one that looks for <c>_http._tcp</c> finds all. The default is none.
    /// </summary>
    /// <exception cref="ArgumentException">A subtype is empty, is there twice, or has more than 63 bytes as UTF-8.</exception>
    public IReadOnlyList<string> Subtypes { get; init => field = CheckSubtypes(value); } = [];

    internal static MdnsTextEntry[] CheckText(IEnumerable<MdnsTextEntry> text, string parameter)
    {
        ArgumentNullException.ThrowIfNull(text, parameter);
        MdnsTextEntry[] entries = [.. text];
        var length = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i] ?? throw new ArgumentException("An entry is null.", parameter);
            length += 1 + entry.Length;
            for (var j = 0; j < i; j++)
            {
                if (entries[j].Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"The key '{entry.Key}' is there twice, and only the first one would count.", parameter);
            }
        }
        if (length > MaxTextLength) throw new ArgumentException($"The text has {length} bytes. It can have {MaxTextLength}.", parameter);
        return entries;
    }

    /// <summary>Checks a name that is one part of a full name, and gets it in the normalized form.</summary>
    internal static string CheckLabel(string label, string parameter)
    {
        if (label.AsSpan().ContainsAnyInRange('\0', '\x1F') || label.Contains('\x7F')) throw new ArgumentException("A name cannot have control characters.", parameter);
        try
        {
            s_strictUtf8.GetByteCount(label);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("The name is not valid Unicode.", parameter, exception);
        }
        var normalized = label.Normalize(NormalizationForm.FormC);
        var length = Encoding.UTF8.GetByteCount(normalized);
        if (length > MaxLabelLength) throw new ArgumentException($"The name '{label}' has {length} bytes as UTF-8. It can have {MaxLabelLength}.", parameter);
        return normalized;
    }

    private static string[] CheckSubtypes(IReadOnlyList<string> subtypes)
    {
        ArgumentNullException.ThrowIfNull(subtypes, "value");
        string[] checkedSubtypes = [.. subtypes];
        for (var i = 0; i < checkedSubtypes.Length; i++)
        {
            ArgumentException.ThrowIfNullOrEmpty(checkedSubtypes[i], "value");
            checkedSubtypes[i] = CheckLabel(checkedSubtypes[i], "value");
            if (checkedSubtypes.AsSpan(0, i).Contains(checkedSubtypes[i], StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"The subtype '{checkedSubtypes[i]}' is there twice.", "value");
        }
        return checkedSubtypes;
    }

    private static bool IsValidType(ReadOnlySpan<char> type)
    {
        // RFC 6335, section 5.1
        if (!type.EndsWith("._tcp", StringComparison.OrdinalIgnoreCase) && !type.EndsWith("._udp", StringComparison.OrdinalIgnoreCase)) return false;
        var name = type[..^5];
        if (name.Length is < 2 or > 16 || name[0] != '_') return false;
        name = name[1..];
        var hasLetter = false;
        foreach (var c in name)
        {
            if (char.IsAsciiLetter(c)) hasLetter = true;
            else if (!char.IsAsciiDigit(c) && c != '-') return false;
        }
        return hasLetter && name[0] != '-' && name[^1] != '-' && name.IndexOf("--", StringComparison.Ordinal) < 0;
    }
}
