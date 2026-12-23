// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using System.Runtime.CompilerServices;
using XenoAtom.Mdns.Protocol;

namespace XenoAtom.Mdns;

/// <summary>
/// Finds services in the local network (mDNS, RFC 6762, and DNS-SD, RFC 6763).
/// </summary>
/// <remarks>
/// <para>It asks from a free port on each network card and gets direct answers, so it works beside the mDNS service of the system.</para>
/// <para>The firewall of Windows lets these answers in without a rule. A strict firewall on Linux stops them, and nothing is found, until it lets UDP packets in that come <i>from</i> port 5353.</para>
/// <para><b>What it finds proves nothing</b>, and was written by strangers: see <see cref="MdnsInstance"/>.</para>
/// <para>It holds nothing between two calls, so there is nothing to dispose. All members can be used by several threads at the same time.</para>
/// </remarks>
public sealed class MdnsBrowser
{
    private readonly MdnsBrowserOptions _options;

    /// <summary>Creates a browser with the cards of the system.</summary>
    public MdnsBrowser() : this(new MdnsBrowserOptions())
    {
    }

    /// <summary>Creates a browser.</summary>
    /// <param name="options">Its settings.</param>
    public MdnsBrowser(MdnsBrowserOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>Asks for all services of a type, and gives those that have answered after a time.</summary>
    /// <param name="type">The type, such as <c>_http._tcp</c>, or a subtype of it, such as <c>_printer._sub._http._tcp</c>.</param>
    /// <param name="duration">How long it waits. A second is enough in a good network. With 3 seconds it asks again, and finds also those whose packets were lost.</param>
    /// <param name="cancellationToken">Ends the search.</param>
    /// <returns>The services, ordered by their name. Two machines that claim the same name are both in the list.</returns>
    /// <exception cref="ArgumentException">The type is not valid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The duration is not positive.</exception>
    /// <exception cref="SocketException">None of the network cards could be used, or the system does not say which ones there are. It is no error when there is no card.</exception>
    /// <exception cref="OperationCanceledException">The search was cancelled.</exception>
    public async Task<MdnsInstance[]> FindAsync(string type, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var question = BrowserQuestion.CreateForType(type, nameof(type));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        return await RunAsync(question, duration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks for one service by its name, and gives it as soon as it has answered.</summary>
    /// <param name="name">The name, such as <c>lab-pc</c>. ASCII letters in upper and lower case are the same.</param>
    /// <param name="type">The type, such as <c>_http._tcp</c>.</param>
    /// <param name="timeout">How long it waits for an answer. With 3 seconds it asks three times.</param>
    /// <param name="cancellationToken">Ends the search.</param>
    /// <returns>The service that has answered first, or <see langword="null"/> when nobody has.</returns>
    /// <remarks>
    /// Every machine can claim the name and be faster. A program that knows a key of the right one should use <see cref="WatchAsync"/>, and take the service whose text has this key.
    /// </remarks>
    /// <exception cref="ArgumentException">The name or the type is not valid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is not positive.</exception>
    /// <exception cref="SocketException">None of the network cards could be used, or the system does not say which ones there are. It is no error when there is no card.</exception>
    /// <exception cref="OperationCanceledException">The search was cancelled.</exception>
    public async Task<MdnsInstance?> ResolveAsync(string name, string type, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var question = BrowserQuestion.CreateForInstance(name, nameof(name), type, nameof(type));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        return (await RunAsync(question, timeout, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>
    /// Follows the services of a type. Each item is the complete list, ordered by name. The first one comes with the first answers, or after a second when nobody has answered, and the next ones when something has changed. A slow reader misses some lists, but never the last one.
    /// </summary>
    /// <param name="type">The type, such as <c>_http._tcp</c>, or a subtype of it, such as <c>_printer._sub._http._tcp</c>.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The complete list each time.</returns>
    /// <remarks>It never ends by itself. Network cards can come and go meanwhile.</remarks>
    /// <exception cref="ArgumentException">The type is not valid.</exception>
    /// <exception cref="OperationCanceledException">The stream was cancelled.</exception>
    public IAsyncEnumerable<MdnsInstance[]> WatchAsync(string type, CancellationToken cancellationToken = default)
    {
        return WatchCoreAsync(BrowserQuestion.CreateForType(type, nameof(type)), cancellationToken);
    }

    private async Task<MdnsInstance[]> RunAsync(BrowserQuestion question, TimeSpan duration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var core = new BrowserCore(_options.Network, question, duration, _options.WatchInterval);
        core.Start();
        return await core.Result.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async IAsyncEnumerable<MdnsInstance[]> WatchCoreAsync(BrowserQuestion question, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var core = new BrowserCore(_options.Network, question, null, _options.WatchInterval);
        core.Start();
        await foreach (var list in core.Lists.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return list;
    }
}
