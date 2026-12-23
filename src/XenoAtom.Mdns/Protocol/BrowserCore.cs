// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// One call of a <see cref="MdnsBrowser"/>: its cards, what they have found, and the only timer. Everything happens under one lock and nothing waits, as in <see cref="ResponderCore"/>.
/// </summary>
internal sealed class BrowserCore : IDisposable
{
    private const long Millisecond = TimeSpan.TicksPerMillisecond;
    private const long Second = TimeSpan.TicksPerSecond;

    /// <summary>The answers of several machines and cards come within this time, so that they become one list.</summary>
    private const long PublishDelay = 200 * Millisecond;

    /// <summary>How long the text can come after the second question for it.</summary>
    internal const long TextTime = 200 * Millisecond;

    /// <summary>How many services are remembered in total.</summary>
    private const int MaxServices = 4096;

    private readonly Lock _gate = new();
    private readonly MdnsNetwork _network;
    private readonly IMdnsSystem _system;
    private readonly long _startTimestamp;
    private readonly ITimer _timer;
    private readonly long _end;
    private readonly long _watchInterval;
    private readonly List<BrowserLink> _links = [];
    private readonly TaskCompletionSource<MdnsInstance[]> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<MdnsInstance[]> _lists = Channel.CreateBounded<MdnsInstance[]>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private long _timerTime = RecordSet.Never;
    private readonly Queue<long> _textEnds = [];
    private long _publishTime;
    private long _publishPauseEnd;
    private bool _areCardsChanged = true;
    private bool _isClosed;
    private bool _wasOpen;
    private string? _cardsProblem;
    private int _serviceCount;
    private MdnsInstance[]? _published;

    /// <param name="network">The cards.</param>
    /// <param name="question">What is wanted.</param>
    /// <param name="duration">When it ends, or <see langword="null"/> to watch without an end.</param>
    /// <param name="watchInterval">The longest time between two rounds of questions of one that watches.</param>
    internal BrowserCore(MdnsNetwork network, BrowserQuestion question, TimeSpan? duration, TimeSpan watchInterval)
    {
        _network = network;
        _system = network.System;
        _startTimestamp = _system.Time.GetTimestamp();
        _end = duration?.Ticks ?? RecordSet.Never;
        _watchInterval = watchInterval.Ticks;
        IsWatching = duration is null;
        // One who watches asks by himself, and many machines can start at the same moment. All others do what a person wants now (RFC 6762, section 5.2).
        Random = _system.CreateRandom();
        FirstDelay = IsWatching ? Random.Next(20, 121) * Millisecond : 0;
        _publishTime = IsWatching ? Second : RecordSet.Never;
        Question = question;
        _timer = _system.Time.CreateTimer(static state => ((BrowserCore)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal BrowserQuestion Question { get; }

    /// <summary>Gets whether it follows the services, and does not only find them once.</summary>
    internal bool IsWatching { get; }

    internal Random Random { get; }

    internal long FirstDelay { get; }

    internal byte[] Buffer { get; } = new byte[DnsMessageWriter.NormalLength];

    /// <summary>Gets what was found when it does not watch.</summary>
    internal Task<MdnsInstance[]> Result => _result.Task;

    /// <summary>Gets the lists when it watches.</summary>
    internal ChannelReader<MdnsInstance[]> Lists => _lists.Reader;

    private long Now => _system.Time.GetElapsedTime(_startTimestamp).Ticks;

    internal void Start()
    {
        lock (_gate)
        {
            _network.Changed += OnCardsChanged;
            Update(Now);
        }
    }

    public void Dispose()
    {
        lock (_gate) Close();
    }

    /// <summary>Gets the time from one round to the next one, which begins with 0.</summary>
    internal long GetRoundDelay(int round)
    {
        // One who watches follows RFC 6762, section 5.2: each pause is twice as long as the one before. A single search asks after 0, 1, 2 and 4 seconds, as a DNS client does.
        var delay = Second << Math.Min(IsWatching ? round : Math.Max(0, round - 1), 12);
        return Math.Min(delay, IsWatching ? _watchInterval : 60 * Second);
    }

    /// <summary>Plans that the program gets a new list.</summary>
    internal void OnChanged() => _publishTime = Math.Min(_publishTime, Now + PublishDelay);

    /// <summary>Texts were asked for. A service whose text does not come is shown without it a little later.</summary>
    internal void OnTextsAsked(long now) => _textEnds.Enqueue(now + TextTime);

    /// <summary>Gets whether one more service of a machine can be remembered. When there are too many, those who have the most lose one: a stranger must not push out all others.</summary>
    internal bool TryTakePlace(BrowserLink link, FoundSender sender)
    {
        if (sender.Services.Count >= FoundSender.MaxServices || !link.HasPlaceFor(sender)) return false;
        if (_serviceCount < MaxServices)
        {
            _serviceCount++;
            return true;
        }
        var largest = _links.SelectMany(static other => other.Senders).MaxBy(static other => other.Services.Count)!;
        if (largest.Services.Count <= sender.Services.Count + 1) return false;
        largest.Remove(largest.Services.First());
        return true;
    }

    /// <summary>Gives back the places of services that are gone.</summary>
    internal void ReturnPlaces(int count) => _serviceCount -= count;

    internal void Receive(BrowserLink link, ReadOnlySpan<byte> message, Peer source)
    {
        lock (_gate)
        {
            if (_isClosed || !link.IsOpen) return; // It was closed while the message was on its way.
            var now = Now;
            try
            {
                if (!link.Receive(message, source, now)) return;
                OnChanged();
            }
            catch (Exception exception)
            {
                Fail(exception);
                return;
            }
            Update(now);
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_isClosed) return;
            _timerTime = RecordSet.Never;
            Update(Now);
        }
    }

    private void OnCardsChanged()
    {
        lock (_gate)
        {
            if (_isClosed) return;
            _areCardsChanged = true;
            Update(Now);
        }
    }

    /// <summary>Does everything that is due, and sets the timer for the rest.</summary>
    private void Update(long now)
    {
        try
        {
            if (_areCardsChanged)
            {
                _areCardsChanged = false;
                UpdateCards();
            }
            if (now >= _end)
            {
                End(now);
                return;
            }
            var next = _end;
            foreach (var link in _links)
            {
                link.Run(now);
                _wasOpen |= link.IsOpen;
                next = Math.Min(next, link.NextTime);
            }
            while (_textEnds.TryPeek(out var textEnd) && textEnd <= now)
            {
                _textEnds.Dequeue();
                _publishTime = now;
            }
            if (Question.Instance is not null && HasComplete(now))
            {
                End(now);
                return;
            }
            if (_publishTime <= now && _publishPauseEnd <= now)
            {
                _publishTime = RecordSet.Never;
                if (IsWatching) Publish(now);
            }
            next = Math.Min(next, Math.Min(Math.Max(_publishTime, _publishPauseEnd), _textEnds.TryPeek(out var nextTextEnd) ? nextTextEnd : RecordSet.Never));
            if (next == _timerTime) return;
            _timerTime = next;
            _timer.Change(next == RecordSet.Never ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling((next - now) / (double)Millisecond), 1, int.MaxValue)), Timeout.InfiniteTimeSpan);
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    private void UpdateCards()
    {
        if (!_network.TryGetCards(out var cards, out _cardsProblem)) return; // Those that are known stay.
        for (var i = _links.Count - 1; i >= 0; i--)
        {
            var link = _links[i];
            var card = cards.FirstOrDefault(card => card.Name == link.Card.Name);
            if (card is null || !card.HasAddress(link.IsIPv4))
            {
                link.Leave();
                _links.RemoveAt(i);
            }
            else if (card.Index != link.Card.Index || !card.CardAddresses.ToArray().ToHashSet().SetEquals(link.Card.CardAddresses.ToArray()))
            {
                link.ChangeCard(card);
            }
        }
        foreach (var card in cards)
        {
            foreach (var isIPv4 in (ReadOnlySpan<bool>)[true, false])
            {
                if (card.HasAddress(isIPv4) && !_links.Exists(link => link.IsIPv4 == isIPv4 && link.Card.Name == card.Name)) _links.Add(new BrowserLink(this, _system, card, isIPv4));
            }
        }
    }

    // ---- What the program gets

    private bool IsComplete(FoundService service, long now)
        => service.HasAddress && (service.Text is not null || now >= service.TextEnd);

    private bool HasComplete(long now) => _links.Exists(link => link.Senders.Any(sender => sender.Services.Any(service => IsComplete(service, now))));

    /// <summary>Gives the result of a search that has an end. A text that did not come is empty.</summary>
    private void End(long now)
    {
        var instances = Create(service => service.HasAddress && (now >= _end || IsComplete(service, now)));
        var failed = _wasOpen ? null : _links.Find(static link => link.Problem is not null);
        Close();
        if (failed is not null) _result.TrySetException(new SocketException((int)failed.Error, failed.Problem));
        else if (!_wasOpen && _cardsProblem is not null) _result.TrySetException(new SocketException((int)SocketError.AccessDenied, _cardsProblem));
        else _result.TrySetResult(instances);
    }

    private void Publish(long now)
    {
        var instances = Create(service => IsComplete(service, now));
        // A long list is expensive. When strangers have made it long and change it all the time, it comes less often, at most every 4 seconds.
        _publishPauseEnd = now + instances.Length * Millisecond;
        if (_published is not null && _published.Length == instances.Length && _published.Zip(instances).All(static pair => AreSame(pair.First, pair.Second))) return;
        // The first answers come before the list has to be there. When they are not complete yet, it waits for it.
        if (_published is null && instances.Length == 0 && now < Second)
        {
            _publishTime = Second;
            return;
        }
        _published = instances;
        _lists.Writer.TryWrite([.. instances]);
    }

    private static bool AreSame(MdnsInstance left, MdnsInstance right)
        => left.Name == right.Name && left.HostName == right.HostName && left.Port == right.Port && left.Addresses.SequenceEqual(right.Addresses)
            && left.Text.Count == right.Text.Count && left.Text.Zip(right.Text).All(static pair => pair.First.IsSame(pair.Second));

    /// <summary>Makes one service of what the cards have found, with IPv4 and with IPv6. Two machines that claim the same name stay two.</summary>
    private MdnsInstance[] Create(Func<FoundService, bool> isWanted)
    {
        var all = new Dictionary<DnsName, List<(FoundService Service, List<(int Rank, IPAddress Address)> Addresses)>>(DnsNameComparer.Instance);
        foreach (var link in _links)
        {
            foreach (var service in link.Senders.SelectMany(static sender => sender.Services).Where(isWanted))
            {
                if (!all.TryGetValue(service.Name, out var merged)) all.Add(service.Name, merged = []);
                var index = merged.FindIndex(other => IsSameService(other.Service, service));
                if (index < 0)
                {
                    index = merged.Count;
                    merged.Add((service, []));
                }
                else if (merged[index].Service.Text is null)
                {
                    merged[index] = (service, merged[index].Addresses);
                }
                foreach (var address in service.Host!.Addresses)
                {
                    // An address for one cable is of no use without the number of the card.
                    if (!address.IsIPv4 && address.IsLinkLocal && link.Index == 0) continue;
                    merged[index].Addresses.Add((GetRank(link, address), address.ToAddress(link.Index)));
                }
            }
        }
        // The order is always the same, so that a list only changes when something in it does.
        return
        [
            .. all.Values.SelectMany(static merged => merged).Where(static entry => entry.Addresses.Count > 0).Select(entry => new MdnsInstance
            {
                Name = entry.Service.Label,
                Type = Question.Type,
                HostName = entry.Service.Host!.Name.ToString(),
                Port = entry.Service.Port,
                Addresses = [.. entry.Addresses.OrderBy(static address => address.Rank).ThenBy(static address => address.Address.ToString(), StringComparer.Ordinal).Select(static address => address.Address).Distinct()],
                Text = FoundService.ReadText(entry.Service.Text),
            }).OrderBy(static instance => instance.Name, StringComparer.OrdinalIgnoreCase).ThenBy(static instance => instance.HostName, StringComparer.OrdinalIgnoreCase).ThenBy(static instance => instance.Port)
                .ThenBy(static instance => $"{string.Join(' ', instance.Addresses)} {string.Join(' ', instance.Text)}", StringComparer.Ordinal),
        ];
    }

    /// <summary>Gets whether two services with the same name are one, which two cards have found.</summary>
    private static bool IsSameService(FoundService left, FoundService right)
        => left.Port == right.Port && left.Host!.Name.Equals(right.Host!.Name) && (left.Text is null || right.Text is null || left.Text.AsSpan().SequenceEqual(right.Text));

    /// <summary>Gets the order of the addresses: first those that work most often.</summary>
    private static int GetRank(BrowserLink link, Peer address)
    {
        if (address.IsLinkLocal) return address.IsIPv4 ? 4 : 5;
        var isOnLink = false;
        foreach (var own in link.Card.CardAddresses) isOnLink |= own.Contains(address);
        return (address.IsIPv4 ? 0 : 2) + (isOnLink ? 0 : 1);
    }

    // ---- The end

    /// <summary>Something happened that must not happen. The one who has called gets it.</summary>
    private void Fail(Exception exception)
    {
        Close();
        exception = new InvalidOperationException("An error in XenoAtom.Mdns. Please report it at https://github.com/XenoAtom/XenoAtom.Mdns/issues.", exception);
        _result.TrySetException(exception);
        _lists.Writer.TryComplete(exception);
    }

    private void Close()
    {
        if (_isClosed) return;
        _isClosed = true;
        _network.Changed -= OnCardsChanged;
        _timer.Dispose();
        foreach (var link in _links) link.Close();
        _links.Clear();
    }
}
