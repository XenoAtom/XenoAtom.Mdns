// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// What a <see cref="MdnsResponder"/> does: its names, its cards, and the only timer. Everything happens under one lock and nothing waits, so the same events at the same times always have the same result.
/// </summary>
internal sealed class ResponderCore
{
    /// <summary>The lifetime of records with the name of a machine (RFC 6762, section 10).</summary>
    internal const uint HostTtl = 120;

    /// <summary>The lifetime of all other records: 75 minutes.</summary>
    internal const uint OtherTtl = 4500;

    /// <summary>The largest message in one packet of an Ethernet with IPv6.</summary>
    internal const int EthernetLength = 1452;

    /// <summary>How many conflicts in 10 seconds are too many (RFC 6762, section 8.1).</summary>
    private const int MaxConflicts = 15;

    /// <summary>The name under which the types of all services are found (RFC 6763, section 9).</summary>
    internal static readonly DnsName TypesName = DnsName.CreateType("_services._dns-sd._udp");

    private readonly Lock _gate = new();
    private readonly MdnsNetwork _network;
    private readonly IMdnsSystem _system;
    private readonly Action _raiseChanged;
    private readonly long _startTimestamp;
    private readonly ITimer _timer;
    private readonly Claim _machine;
    private readonly List<Claim> _services = [];
    private readonly List<ResponderLink> _links = [];
    private readonly SentMessages _sent = new();
    private readonly Queue<long> _conflicts = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _stamp;
    private long _timerTime = RecordSet.Never;
    private long _clockOffset;
    private bool _isStarted;
    private bool _isClosing;
    private bool _isClosed;
    private bool _isSlow;
    private bool _areCardsChanged;
    private long _pauseEnd;
    private bool _isStatusChanged;
    private bool _isRaising;
    private bool _mustRaise;
    private string? _internalError;
    private string? _cardsProblem;
    private volatile string? _problem;

    /// <param name="hostName">The name of the machine that the program wants.</param>
    /// <param name="network">The cards.</param>
    /// <param name="raiseChanged">Tells the program that something has changed. It is called on a thread of the pool.</param>
    internal ResponderCore(string hostName, MdnsNetwork network, Action raiseChanged)
    {
        _network = network;
        _system = network.System;
        _raiseChanged = raiseChanged;
        _startTimestamp = _system.Time.GetTimestamp();
        _timer = _system.Time.CreateTimer(static state => ((ResponderCore)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _machine = new Claim(hostName, DnsName.Local, null);
        Random = _system.CreateRandom();
    }

    internal Random Random { get; }

    /// <summary>Gets where messages are written. They are sent before the next one is written.</summary>
    internal byte[] Buffer { get; } = new byte[DnsMessage.MaxLength];

    internal string HostName => _machine.Label;

    internal string? Problem => _problem;

    private long Now => _system.Time.GetElapsedTime(_startTimestamp).Ticks;

    // ---- What the program calls

    internal void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isClosing, typeof(MdnsResponder));
            if (_isStarted) return;
            _isStarted = true;
            var now = Now;
            _clockOffset = GetClockOffset(now);
            _network.Changed += OnCardsChanged;
            _areCardsChanged = true;
            Update(now);
        }
    }

    internal Claim Add(MdnsService service)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isClosing, typeof(MdnsResponder));
            var claim = new Claim(service.Name, DnsName.CreateType(service.Type), service);
            if (_services.Exists(other => other.Name.Equals(claim.Name) || other.WantedName.Equals(claim.Name))) throw new ArgumentException($"This responder already announces '{service.Name}' with the type '{service.Type}'.", nameof(service));
            _services.Add(claim);
            var now = Now;
            foreach (var link in _links)
            {
                if (!link.IsClosing) link.Add(claim, now);
            }
            Update(now);
            return claim;
        }
    }

    internal void SetText(Claim claim, IReadOnlyList<MdnsTextEntry> text)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_services.Contains(claim), typeof(MdnsAnnouncement));
            claim.NextText = text;
            Update(Now);
        }
    }

    internal Task WaitUntilAnnouncedAsync(Claim claim, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(!_services.Contains(claim), typeof(MdnsAnnouncement));
            if (!_isStarted) throw new InvalidOperationException($"The responder is not started. Call {nameof(MdnsResponder)}.{nameof(MdnsResponder.Start)} first.");
            if (claim.IsAnnounced) return Task.CompletedTask;
            claim.AnnouncedSource ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return claim.AnnouncedSource.Task.WaitAsync(cancellationToken);
        }
    }

    internal Task RemoveAsync(Claim claim)
    {
        lock (_gate)
        {
            if (!_services.Remove(claim)) return claim.Removed.Task;
            var now = Now;
            foreach (var link in _links) link.Remove(claim, now, saysGoodbye: true);
            End(claim);
            Update(now);
            return claim.Removed.Task;
        }
    }

    internal Task CloseAsync()
    {
        lock (_gate)
        {
            if (_isClosing) return _closed.Task;
            _isClosing = true;
            var now = Now;
            _network.Changed -= OnCardsChanged;
            foreach (var link in _links) link.Close(now);
            foreach (var claim in _services) End(claim);
            _services.Clear();
            Update(now);
            return _closed.Task;
        }
    }

    // ---- What happens

    internal void Receive(ResponderLink link, ReadOnlySpan<byte> message, Peer source)
    {
        lock (_gate)
        {
            if (_isClosed || !link.IsOpen) return; // It was closed while the message was on its way.
            var now = Now;
            try
            {
                var hasSlept = CheckClock(now);
                if (!link.Receive(message, source, now) && !hasSlept) return;
            }
            catch (Exception exception)
            {
                Fail(exception, now);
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
            if (_isClosing) return;
            _areCardsChanged = true;
            Update(Now);
        }
    }

    /// <summary>
    /// Something happened that must not happen. A stranger must not be able to end the program, and nobody knows what is wrong inside now. So all cards begin again after a pause, and <see cref="Problem"/> tells it.
    /// </summary>
    private void Fail(Exception exception, long now)
    {
        _internalError = $"An error in XenoAtom.Mdns. Please report it at https://github.com/XenoAtom/XenoAtom.Mdns/issues: {exception}";
        foreach (var link in _links) link.Finish();
        _links.Clear();
        _isStatusChanged = true;
        _areCardsChanged = true;
        _pauseEnd = now + 10 * TimeSpan.TicksPerSecond;
    }

    /// <summary>Does everything that is due, and sets the timer for the rest.</summary>
    private void Update(long now)
    {
        if (!_isStarted && !_isClosing) return;
        long next;
        try
        {
            next = Run(now);
        }
        catch (Exception exception)
        {
            Fail(exception, now);
            next = _pauseEnd;
        }
        UpdateStatus(now);
        if (_isClosing && _links.Count == 0)
        {
            _isClosed = true;
            _timer.Dispose();
            _closed.TrySetResult();
            return;
        }
        if (next == _timerTime) return;
        _timerTime = next;
        // At least a millisecond: the clock of a timer is not exactly the one that we read.
        _timer.Change(next == RecordSet.Never ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((next - now) / (double)TimeSpan.TicksPerMillisecond))), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Does everything that is due.</summary>
    /// <returns>When there is more to do.</returns>
    private long Run(long now)
    {
        if (_areCardsChanged && !_isClosing)
        {
            if (now < _pauseEnd) return _pauseEnd;
            _areCardsChanged = false;
            UpdateCards(now);
        }
        var next = UpdateTexts(now);
        for (var i = 0; i < _links.Count; i++)
        {
            var link = _links[i];
            link.Run(now);
            if (link.IsFinished)
            {
                link.Finish();
                _links.RemoveAt(i--);
                continue;
            }
            next = Math.Min(next, link.NextTime);
        }
        return next;
    }

    /// <summary>Gives new texts to the network, at most ten in a minute for each service (RFC 6762, section 8.4).</summary>
    private long UpdateTexts(long now)
    {
        var next = RecordSet.Never;
        foreach (var claim in _services)
        {
            if (claim.NextText is null) continue;
            var due = claim.LastTextChange + 6 * TimeSpan.TicksPerSecond;
            if (due > now && _links.Count > 0)
            {
                next = Math.Min(next, due);
                continue;
            }
            claim.Text = claim.NextText;
            claim.NextText = null;
            claim.LastTextChange = now;
            foreach (var link in _links) link.ChangeText(claim, now);
        }
        return next;
    }

    private void UpdateStatus(long now)
    {
        var isChanged = false;
        if (_isStatusChanged)
        {
            _isStatusChanged = false;
            UpdateClaim(_machine);
            foreach (var claim in _services) UpdateClaim(claim);
            if (_machine.IsAnnounced && _services.TrueForAll(static claim => claim.IsAnnounced)) _isSlow = false;
        }

        var problem = _internalError ?? _cardsProblem;
        foreach (var link in _links) problem ??= link.Problem;
        problem ??= GetNameProblem(_machine);
        foreach (var claim in _services) problem ??= GetNameProblem(claim);
        if (problem != _problem)
        {
            _problem = problem;
            isChanged = true;
        }
        if (isChanged) RaiseChanged();

        void UpdateClaim(Claim claim)
        {
            var isAnnounced = _links.Exists(link => link.IsAnnounced(claim));
            isChanged |= isAnnounced != claim.IsAnnounced || claim.IsRenamed;
            claim.IsRenamed = false;
            claim.IsAnnounced = isAnnounced;
            if (!isAnnounced) return;
            claim.ConflictTime = null;
            claim.AnnouncedSource?.TrySetResult();
            claim.AnnouncedSource = null;
        }

        string? GetNameProblem(Claim claim) => claim.ConflictTime is { } time && now - time >= TimeSpan.TicksPerMinute ? $"Other machines have the name '{claim.WantedLabel}' and all others that were tried. The last one is '{claim.Label}'." : null;
    }

    private void RaiseChanged()
    {
        if (_isClosing) return;
        _mustRaise = true;
        if (_isRaising) return;
        _isRaising = true;
        ThreadPool.UnsafeQueueUserWorkItem(static core => core.RunRaiseChanged(), this, preferLocal: false);
    }

    private void RunRaiseChanged()
    {
        while (true)
        {
            lock (_gate)
            {
                if (!_mustRaise || _isClosing)
                {
                    _isRaising = false;
                    return;
                }
                _mustRaise = false;
            }
            _raiseChanged();
        }
    }

    /// <summary>A service is not announced any more. Its task ends when all cards have said goodbye.</summary>
    private static void End(Claim claim)
    {
        claim.IsRemoved = true;
        claim.IsAnnounced = false;
        if (claim.OpenGoodbyes == 0) claim.Removed.TrySetResult();
        if (claim.AnnouncedSource is not { } source) return;
        source.TrySetException(new ObjectDisposedException(nameof(MdnsAnnouncement)));
        _ = source.Task.Exception; // The one who waited can have given up.
    }

    // ---- Cards

    private void UpdateCards(long now)
    {
        _isStatusChanged = true;
        if (!_network.TryGetCards(out var cards, out _cardsProblem)) return; // Those that are known stay.
        foreach (var link in _links)
        {
            if (link.IsClosing) continue;
            var card = cards.FirstOrDefault(card => card.Name == link.Card.Name);
            if (card is null || !card.HasAddress(link.IsIPv4))
            {
                link.Close(now);
                continue;
            }
            var old = link.Card.CardAddresses.ToArray();
            var @new = card.CardAddresses.ToArray();
            if (card.Index == link.Card.Index && old.ToHashSet().SetEquals(@new)) continue;
            var isSameSocket = card.Index == link.Card.Index && old.Where(address => address.IsIPv4 == link.IsIPv4).SequenceEqual(@new.Where(address => address.IsIPv4 == link.IsIPv4));
            link.ChangeAddresses(card, now, isSameSocket, isSameNetwork: old.Intersect(@new).Any());
        }
        foreach (var card in cards)
        {
            foreach (var isIPv4 in (ReadOnlySpan<bool>)[true, false])
            {
                if (!card.HasAddress(isIPv4)) continue;
                var link = _links.Find(link => link.IsIPv4 == isIPv4 && link.Card.Name == card.Name);
                if (link is { IsClosing: false }) continue;
                if (link is null) _links.Add(link = new ResponderLink(this, _system, card, isIPv4));
                else link.Reopen(card);
                link.Add(_machine, now);
                foreach (var claim in _services) link.Add(claim, now);
            }
        }
    }

    /// <summary>Gets whether a record has an address of this machine, of any card.</summary>
    internal bool HasAddress(DnsRecordRef record)
    {
        if (record.Class != DnsClass.Internet || record.Type is not (DnsType.A or DnsType.Aaaa)) return false;
        var other = Peer.Create(record.Data, 0);
        foreach (var link in _links)
        {
            foreach (var address in link.Card.CardAddresses)
            {
                if (address.IsSame(other)) return true;
            }
        }
        return false;
    }

    // ---- What the cards call

    internal long NextStamp() => ++_stamp;

    internal void OnStatusChanged() => _isStatusChanged = true;

    internal void AddSent(ReadOnlySpan<byte> message, ResponderLink link) => _sent.Add(message, link);

    internal ResponderLink? FindSender(ReadOnlySpan<byte> message) => _sent.Find(message);

    /// <summary>Another machine has a name that we wanted to have.</summary>
    internal void OnConflict(ResponderLink link, CardClaim cardClaim, long now)
    {
        var claim = cardClaim.Claim;
        CountConflict(now);
        claim.ConflictTime ??= now;
        claim.Rename(Random, name => _services.Exists(other => other != claim && (other.Name.Equals(name) || other.WantedName.Equals(name))));
        claim.IsRenamed = true;
        _isStatusChanged = true;
        // The name is the same on all cards.
        var delay = GetProbeDelay(0);
        foreach (var other in _links) other.Rename(claim, now, saysGoodbye: other != link, delay);
    }

    internal void CountConflict(long now)
    {
        _conflicts.Enqueue(now);
        if (_conflicts.Count > MaxConflicts) _conflicts.Dequeue();
        if (_conflicts.Count == MaxConflicts && now - _conflicts.Peek() <= 10 * TimeSpan.TicksPerSecond) _isSlow = true;
    }

    /// <summary>Gets when the first question is sent. After too many conflicts it is at least 5 seconds later (RFC 6762, section 8.1).</summary>
    internal long GetProbeDelay(long delay) => _isSlow ? delay + 5 * TimeSpan.TicksPerSecond : delay;

    internal void OnGoodbyePlanned(Claim claim) => claim.OpenGoodbyes++;

    internal void OnGoodbye(Goodbye goodbye)
    {
        if (goodbye.IsReported) return;
        goodbye.IsReported = true;
        if (--goodbye.Claim.OpenGoodbyes == 0 && goodbye.Claim.IsRemoved) goodbye.Claim.Removed.TrySetResult();
    }

    // ---- Sleep

    /// <summary>
    /// Finds out whether the computer has slept. Its own clock then stood still, and others can have taken our names. A clock that was set to the right time looks the same, and asking again does no harm.
    /// </summary>
    private bool CheckClock(long now)
    {
        var offset = GetClockOffset(now);
        var hasSlept = offset - _clockOffset > TimeSpan.TicksPerMinute;
        _clockOffset = offset; // Always, because a clock that is corrected again and again would look like a sleep in the end.
        if (!hasSlept || _isClosing) return false;
        foreach (var link in _links) link.Restart(now);
        return true;
    }

    private long GetClockOffset(long now) => _system.Time.GetUtcNow().Ticks - now;
}
