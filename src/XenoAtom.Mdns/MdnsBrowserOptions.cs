// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns;

/// <summary>
/// The settings of a <see cref="MdnsBrowser"/>. They cannot change once they are made.
/// </summary>
public sealed class MdnsBrowserOptions
{
    /// <summary>Gets the network cards. The default is <see cref="MdnsNetwork.Default"/>, those of the system.</summary>
    public MdnsNetwork Network { get; init { ArgumentNullException.ThrowIfNull(value); field = value; } } = MdnsNetwork.Default;

    /// <summary>
    /// Gets the longest time between two questions of <see cref="MdnsBrowser.WatchAsync"/>, from 1 second to 1 hour. The default is 10 seconds. A service that comes or changes is seen after this time at the latest.
    /// </summary>
    /// <remarks>
    /// <para>One that goes is removed about 6 seconds after the next question, so after this time and 6 seconds at the latest: it is asked for five times again, because an answer can be lost.</para>
    /// <para>A program that watches for days without a person who looks at it should use some minutes, to keep the network quiet.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The time is shorter or longer.</exception>
    public TimeSpan WatchInterval
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.FromSeconds(1));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromHours(1));
            field = value;
        }
    } = TimeSpan.FromSeconds(10);
}
