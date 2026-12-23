// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns;

/// <summary>
/// The network cards that <see cref="MdnsResponder"/> and <see cref="MdnsBrowser"/> use.
/// </summary>
/// <remarks>
/// <para>Most programs use <see cref="Default"/> and need nothing of this class. A program that must not or cannot look at the cards itself, such as a service in a sandbox, creates its own network and says which cards there are.</para>
/// <para>Several responders and browsers can use the same network. All members can be used by several threads at the same time.</para>
/// </remarks>
public sealed class MdnsNetwork
{
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly ISystemCards? _system;
    private MdnsNetworkCard[] _cards = [];
    private Action? _changed;
    private bool _isSystemWatched;
    private ITimer? _retry;

    /// <summary>Creates a network with the cards that the program names.</summary>
    /// <param name="cards">The cards. There can be none until <see cref="Update"/>.</param>
    /// <exception cref="ArgumentException">A card is <see langword="null"/>, or two cards have the same name.</exception>
    public MdnsNetwork(params IEnumerable<MdnsNetworkCard> cards) : this(UdpSystem.Instance, cards)
    {
    }

    /// <summary>Creates a network of a test.</summary>
    internal MdnsNetwork(IMdnsSystem system, IEnumerable<MdnsNetworkCard> cards)
    {
        System = system;
        _cards = Check(cards);
    }

    /// <summary>Creates a network that follows a system.</summary>
    internal MdnsNetwork(IMdnsSystem system, ISystemCards cards)
    {
        System = system;
        _system = cards;
    }

    /// <summary>
    /// Gets the network with the cards of the system: all that are switched on and can send to a group of machines, without the loopback and without tunnels. It follows by itself when cards come and go and when their addresses change.
    /// </summary>
    /// <remarks>
    /// In a sandbox, the system can refuse to say which cards there are. <see cref="MdnsResponder.Problem"/> then says so, a search has an exception, and the program has to create its own network and name the cards.
    /// </remarks>
    public static MdnsNetwork Default { get; } = new(UdpSystem.Instance, new SystemCards());

    /// <summary>Gets the cards now. With <see cref="Default"/>, the system is asked each time, and there are none when it refuses to answer.</summary>
    public IReadOnlyList<MdnsNetworkCard> Cards => TryGetCards(out var cards, out _) ? cards : [];

    /// <summary>Gets what opens the sockets.</summary>
    internal IMdnsSystem System { get; }

    /// <summary>Gets whether somebody listens to <see cref="Changed"/>.</summary>
    internal bool IsWatched => Volatile.Read(ref _changed) is not null;

    /// <summary>Occurs when <see cref="Cards"/> may have changed, on any thread. While nobody listens, the system is not watched.</summary>
    internal event Action Changed
    {
        add
        {
            lock (_gate)
            {
                if (_changed is null) WatchSystem();
                _changed += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                _changed -= value;
                if (_changed is not null) return;
                if (_isSystemWatched) _system!.Stop();
                _isSystemWatched = false;
                _retry?.Dispose();
                _retry = null;
            }
        }
    }

    /// <summary>Gets the cards now, or why the system does not say which ones there are. Somebody who listens to <see cref="Changed"/> is told when to try it again.</summary>
    internal bool TryGetCards(out IReadOnlyList<MdnsNetworkCard> cards, [NotNullWhen(false)] out string? problem)
    {
        problem = null;
        cards = Volatile.Read(ref _cards);
        if (_system is null) return true;
        try
        {
            cards = _system.Get();
            return true;
        }
        catch (Exception exception) when (SystemCards.IsRefusal(exception))
        {
            problem = $"The system does not say which network cards there are ({exception.Message}). Name them with {nameof(MdnsNetwork)}.";
            lock (_gate)
            {
                if (_changed is not null) RetryLater();
            }
            return false;
        }
    }

    /// <summary>
    /// Says which cards there are now. Those that are missing are not used any more, and new ones are used at once. A card with the same name whose addresses have changed is told to the network again.
    /// </summary>
    /// <param name="cards">All cards, not only those that have changed. Leave out those without a cable.</param>
    /// <exception cref="ArgumentException">A card is <see langword="null"/>, or two cards have the same name.</exception>
    /// <exception cref="InvalidOperationException">This is <see cref="Default"/>, which follows the system.</exception>
    public void Update(IEnumerable<MdnsNetworkCard> cards)
    {
        if (_system is not null) throw new InvalidOperationException("MdnsNetwork.Default has the cards of the system. Create a network to name the cards yourself.");
        Volatile.Write(ref _cards, Check(cards));
        OnChanged();
    }

    private void OnChanged() => Volatile.Read(ref _changed)?.Invoke();

    private void WatchSystem()
    {
        if (_system is null || _isSystemWatched) return;
        try
        {
            _system.Start(OnChanged);
            _isSystemWatched = true;
        }
        catch (Exception exception) when (SystemCards.IsRefusal(exception))
        {
            RetryLater(); // Without the events, the cards are looked at again and again.
        }
    }

    private void RetryLater()
    {
        _retry ??= System.Time.CreateTimer(static state => ((MdnsNetwork)state!).OnRetry(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _retry.Change(s_retryDelay, Timeout.InfiniteTimeSpan);
    }

    private void OnRetry()
    {
        lock (_gate)
        {
            if (_changed is null) return;
            WatchSystem();
        }
        OnChanged();
    }

    private static MdnsNetworkCard[] Check(IEnumerable<MdnsNetworkCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        MdnsNetworkCard[] all = [.. cards];
        if (all.Contains(null!)) throw new ArgumentException("A card is null.", nameof(cards));
        if (all.DistinctBy(static card => card.Name).Count() != all.Length) throw new ArgumentException("Two cards have the same name.", nameof(cards));
        return all;
    }
}
