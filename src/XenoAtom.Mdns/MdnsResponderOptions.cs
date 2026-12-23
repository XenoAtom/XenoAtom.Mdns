// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns;

/// <summary>
/// The settings of a <see cref="MdnsResponder"/>. They cannot change once they are made.
/// </summary>
public sealed class MdnsResponderOptions
{
    /// <summary>
    /// Gets the name of the machine in the local network, without <c>.local</c>, such as <c>melody-4f2a91c0</c>. By default it is the name of the computer with a random part, which nobody else has. It is another one at each start.
    /// </summary>
    /// <remarks>
    /// <para>A machine that stays in the network should give a name of its own that is always the same, for example with a random part that it has stored.</para>
    /// <para>Do not use the plain name of the computer when its system may have an mDNS service of its own, such as Avahi, Bonjour or the one of Windows: it already uses this name, and one of both would have to take another one.</para>
    /// </remarks>
    /// <exception cref="ArgumentException">The name is empty, has a dot, a space or a control character, or has more than 63 bytes as UTF-8.</exception>
    public string? HostName
    {
        get;
        init
        {
            if (value is not null)
            {
                ArgumentException.ThrowIfNullOrEmpty(value);
                if (value.Contains('.') || value.Any(char.IsWhiteSpace)) throw new ArgumentException($"'{value}' is not the name of a machine. It is one word without a dot, and '.local' is added by itself.", nameof(value));
                value = MdnsService.CheckLabel(value, nameof(value));
            }
            field = value;
        }
    }

    /// <summary>Gets the network cards. The default is <see cref="MdnsNetwork.Default"/>, those of the system.</summary>
    public MdnsNetwork Network { get; init { ArgumentNullException.ThrowIfNull(value); field = value; } } = MdnsNetwork.Default;
}
