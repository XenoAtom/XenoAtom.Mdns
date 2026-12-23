// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns;

/// <summary>
/// A service that <see cref="MdnsBrowser"/> has found, as it was at that moment.
/// </summary>
/// <remarks>
/// <para><b>It proves nothing.</b> Every machine in the network can claim every name. A program that connects has to check who is there, for example with a key or a certificate.</para>
/// <para><b>All of it was written by a stranger.</b> The name and the text can contain any character except control characters in the name. Clean them before you show them, first of all in a terminal.</para>
/// </remarks>
public sealed class MdnsInstance
{
    /// <summary>Gets the name for people, such as <c>lab-pc</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the type, such as <c>_http._tcp</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Gets the full name of the machine, such as <c>melody-4f2a91c0.local</c>. Use <see cref="Addresses"/> to connect: many systems cannot find such a name.</summary>
    public required string HostName { get; init; }

    /// <summary>Gets the port on which the service listens.</summary>
    public required int Port { get; init; }

    /// <summary>
    /// Gets the addresses of the machine, at least one. The first ones are those that work most often: IPv4, then IPv6, and last those that are only valid on one cable (link-local). These have the number of the network card in <see cref="IPAddress.ScopeId"/>.
    /// </summary>
    public required IReadOnlyList<IPAddress> Addresses { get; init; }

    /// <summary>Gets what the service tells about itself. When a key is there several times, only the first one counts.</summary>
    public IReadOnlyList<MdnsTextEntry> Text { get => field ??= FoundText?.Read() ?? []; init; }

    /// <summary>Gets where <see cref="Text"/> comes from, when it was found in the network.</summary>
    internal FoundText? FoundText { get; init; }

    /// <summary>Gets the value of a key.</summary>
    /// <param name="key">The key. Upper and lower case are the same.</param>
    /// <returns>The value, or <see langword="null"/> when the key is not there or has no value. <see cref="Text"/> tells the difference.</returns>
    public string? GetText(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        foreach (var entry in Text)
        {
            if (entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) return entry.Value;
        }
        return null;
    }

    /// <summary>Gets a text for a log, such as <c>lab-pc._http._tcp at 192.168.1.50:8080</c>. Control characters are replaced, and those that begin a new line or change the direction of the text.</summary>
    /// <returns>The name, the type, the first address and the port.</returns>
    public override string ToString()
    {
        var text = $"{Name}.{Type} at {(Addresses.Count > 0 ? new IPEndPoint(Addresses[0], Port).ToString() : $"{HostName}:{Port}")}";
        return string.Create(text.Length, text, static (span, text) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = IsHarmless(text[i]) ? text[i] : '\uFFFD';
        });
    }

    private static bool IsHarmless(char c)
        => !char.IsControl(c) && c is not ('\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'));
}
