// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns;

/// <summary>
/// Tells the local network which services this program offers, and answers who asks for them (mDNS, RFC 6762, and DNS-SD, RFC 6763).
/// </summary>
/// <remarks>
/// <para>One responder can announce many services. It shares the UDP port 5353 with the other programs of the machine. A firewall has to let UDP packets to this port in.</para>
/// <para>It needs no network to start, and never fails later: cards can come and go, and what does not work is tried again. <see cref="Problem"/> says what is wrong.</para>
/// <para>All members can be used by several threads at the same time.</para>
/// </remarks>
public sealed class MdnsResponder : IAsyncDisposable
{
    private readonly ResponderCore _core;

    /// <summary>Creates a responder with the cards of the system and a name that nobody else has.</summary>
    public MdnsResponder() : this(new MdnsResponderOptions())
    {
    }

    /// <summary>Creates a responder. It says nothing before <see cref="Start"/>.</summary>
    /// <param name="options">Its settings.</param>
    public MdnsResponder(MdnsResponderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _core = new ResponderCore(options.HostName ?? CreateHostName(Environment.MachineName), options.Network, () => Changed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>
    /// Occurs when <see cref="HostName"/>, <see cref="Problem"/>, or <see cref="MdnsAnnouncement.Name"/> or <see cref="MdnsAnnouncement.IsAnnounced"/> of a service has changed. It comes on a thread of the pool, never twice at the same time.
    /// </summary>
    /// <remarks>Nobody can catch an exception of a handler, so it ends the program.</remarks>
    public event EventHandler? Changed;

    /// <summary>
    /// Gets the name of this machine in the local network now, without <c>.local</c>. When another machine has the name, this one takes the next free one, such as <c>melody-2</c>.
    /// </summary>
    public string HostName => _core.HostName;

    /// <summary>Gets what is wrong, for a person, or <see langword="null"/>. An example is a port that another program does not share.</summary>
    public string? Problem => _core.Problem;

    /// <summary>Adds a service. It can be before or after <see cref="Start"/>.</summary>
    /// <param name="service">The service.</param>
    /// <returns>The announcement of the service. It shows the name that the service got, and ends the announcement when it is disposed.</returns>
    /// <exception cref="ArgumentException">This responder already announces a service with the same name and type.</exception>
    /// <exception cref="ObjectDisposedException">The responder was disposed.</exception>
    public MdnsAnnouncement Add(MdnsService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return new MdnsAnnouncement(_core, service);
    }

    /// <summary>
    /// Begins: asks the network whether the names are free, which takes about a second, announces the services, and answers from then on. A second call does nothing.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The responder was disposed.</exception>
    public void Start() => _core.Start();

    /// <summary>
    /// Says goodbye, so that the services disappear at once from the lists of the others, and closes everything. This takes up to a second when something was announced just before.
    /// </summary>
    /// <returns>A task that ends when everything is closed.</returns>
    public ValueTask DisposeAsync() => new(_core.CloseAsync());

    /// <summary>Creates a name that nobody else has: the plain name of the computer can already belong to an mDNS service of its system.</summary>
    internal static string CreateHostName(string machineName)
    {
        var dot = machineName.IndexOf('.');
        var letters = string.Concat((dot < 0 ? machineName : machineName[..dot]).Where(static c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(40)).Trim('-');
        return $"{(letters.Length == 0 ? "machine" : letters)}-{RandomNumberGenerator.GetHexString(6, lowercase: true)}";
    }
}
