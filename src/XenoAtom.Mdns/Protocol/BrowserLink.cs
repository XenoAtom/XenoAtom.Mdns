// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// The browser on one network card, with IPv4 or with IPv6. It asks the group from a free port, and gets direct answers. All of it happens under the lock of <see cref="BrowserCore"/>, and nothing here waits.
/// </summary>
internal sealed class BrowserLink(BrowserCore core, IMdnsSystem system, MdnsNetworkCard card, bool isIPv4) : CardLink(system, card, isIPv4, isResponder: false)
{
    private const long Millisecond = TimeSpan.TicksPerMillisecond;
    private const long Second = TimeSpan.TicksPerSecond;

    /// <summary>What is missing in the first answers can come in the next message, so it is asked for a moment later.</summary>
    private const long PartsDelay = 40 * Millisecond;

    /// <summary>How often a missing part is asked for in each round.</summary>
    private const int MaxPartQuestions = 4;

    /// <summary>How often a service is asked for that does not answer any more, one second apart. With a loss of 20 %, one that is still there disappears once in 450 rounds.</summary>
    private const int MaxMisses = 5;

    /// <summary>When more services than this one are missing, one question for all of them is less.</summary>
    private const int MaxSingleQuestions = 8;

    /// <summary>The largest number of questions in one message. Each of them is there twice, see <see cref="Ask"/>, and our own responder answers 10 of a simple client.</summary>
    private const int MaxQuestions = 5;

    /// <summary>The largest number of messages with questions for services at the same moment. The rest follows after <see cref="CheckPause"/>, so that strangers with many services do not make this one flood the network.</summary>
    private const int MaxMessages = 5;

    private const long CheckPause = 100 * Millisecond;

    /// <summary>How long an answer to a question is accepted. A responder can take half a second.</summary>
    private const long AnswerTime = 5 * Second;

    /// <summary>How often addresses of one kind are asked for before they are left out, when the machine still tells the other kind.</summary>
    private const int MaxAddressQuestions = 3;

    private readonly Dictionary<UInt128, FoundSender> _senders = [];
    private readonly (ushort Id, long Time)[] _questions = new (ushort, long)[64];
    private int _nextQuestion;
    private long _lastRound = long.MinValue;
    private long _nextRound = RecordSet.Never;
    private int _roundCount;
    private long _pauseEnd;

    internal Dictionary<UInt128, FoundSender>.ValueCollection Senders => _senders.Values;

    /// <summary>Takes a card that has changed.</summary>
    internal void ChangeCard(MdnsNetworkCard card)
    {
        Change(card);
        Lose();
    }

    /// <summary>The card is gone.</summary>
    internal void Leave()
    {
        Close();
        Lose();
    }

    // ---- Time

    internal long NextTime
    {
        get
        {
            if (!IsOpen) return RetryTime;
            var check = RecordSet.Never;
            foreach (var sender in _senders.Values)
            {
                foreach (var service in sender.Services) check = Math.Min(check, service.NextCheck);
            }
            return Math.Min(_nextRound, Math.Max(check, _pauseEnd));
        }
    }

    internal void Run(long now)
    {
        if (!IsOpen && RetryTime <= now && TryOpen(now))
        {
            _nextRound = now + core.FirstDelay;
            _roundCount = 0;
        }
        if (!IsOpen) return;
        if (_pauseEnd <= now) CheckServices(now);
        if (_nextRound <= now && IsOpen) BeginRound(now);
        if (!IsOpen) Lose();
    }

    private void Lose()
    {
        _nextRound = RecordSet.Never;
        if (_senders.Count == 0) return;
        core.ReturnPlaces(_senders.Values.Sum(static sender => sender.Services.Count));
        _senders.Clear();
        core.OnChanged();
    }

    private void BeginRound(long now)
    {
        AskAll(now);
        _lastRound = now;
        _nextRound = now + core.GetRoundDelay(_roundCount++);
        foreach (var sender in _senders.Values)
        {
            foreach (var service in sender.Services)
            {
                service.Questions = 0;
                if (core.IsWatching) service.NextCheck = Math.Min(service.NextCheck, now + Second);
            }
        }
    }

    // ---- Questions

    /// <summary>Asks for all that is wanted.</summary>
    private void AskAll(long now)
    {
        if (core.Question.Instance is { } instance)
        {
            Ask([(instance, DnsType.Srv), (instance, DnsType.Txt)], now);
        }
        else
        {
            Ask([(core.Question.Name, DnsType.Ptr)], now);
        }
    }

    /// <summary>
    /// Sends questions. Each one is in the message twice, first without and then with the bit that wants a direct answer (RFC 6762, section 5.4):
    /// a simple client gets one in any case (section 6.7), but Windows gives it only for the bit, which a very simple device may not know.
    /// </summary>
    private void Ask(ReadOnlySpan<(DnsName Name, DnsType Type)> questions, long now)
    {
        while (questions.Length > 0 && IsOpen)
        {
            var id = (ushort)core.Random.Next(1, 65536);
            var writer = new DnsMessageWriter(core.Buffer, 0, id);
            var count = 0;
            while (count < Math.Min(questions.Length, MaxQuestions))
            {
                var (name, type) = questions[count];
                if (!writer.TryWriteQuestion(name.Bytes, type) || !writer.TryWriteQuestion(name.Bytes, type, wantsUnicast: true)) break;
                count++;
            }
            _questions[_nextQuestion] = (id, now);
            _nextQuestion = (_nextQuestion + 1) % _questions.Length;
            TrySend(writer.Written, now);
            questions = questions[count..];
        }
    }

    /// <summary>Asks for services that have not answered, and for the parts that are missing.</summary>
    private void CheckServices(long now)
    {
        List<(DnsName Name, DnsType Type)>? questions = null;
        List<(FoundSender Sender, FoundService Service)>? removed = null;
        List<DnsName>? missing = null;
        foreach (var sender in _senders.Values)
        {
            foreach (var service in sender.Services)
            {
                if (service.NextCheck > now) continue;
                if (core.IsWatching && service.LastSeen < _lastRound)
                {
                    if (service.Misses == MaxMisses)
                    {
                        (removed ??= []).Add((sender, service));
                        continue;
                    }
                    service.Misses++;
                    service.NextCheck = now + Second;
                    (missing ??= []).Add(service.Name);
                    continue;
                }
                if (!(questions?.Count >= MaxMessages * MaxQuestions)) AskForParts(service, questions ??= [], now);
            }
        }

        if (removed is not null)
        {
            foreach (var (sender, service) in removed) Remove(sender, service);
        }
        if (missing?.Count > MaxSingleQuestions || (missing is not null && core.Question.IsSubtype)) AskAll(now);
        else if (missing is not null) (questions ??= []).AddRange(missing.Distinct().Select(static name => (name, DnsType.Srv)));
        if (questions is not null) Ask([.. questions.Distinct()], now);
        if (questions?.Exists(static question => question.Type == DnsType.Txt) == true) core.OnTextsAsked(now);
        _pauseEnd = now + CheckPause;
    }

    private void AskForParts(FoundService service, List<(DnsName Name, DnsType Type)> questions, long now)
    {
        service.NextCheck = RecordSet.Never;
        if (service.Host is { } known)
        {
            RemoveLost(known.IPv4, known.IPv6, now);
            RemoveLost(known.IPv6, known.IPv4, now);
        }
        if (service.Questions == MaxPartQuestions || !NeedsParts(service)) return;
        if (NeedsHost(service)) questions.Add((service.Name, DnsType.Srv));
        if (NeedsText(service))
        {
            questions.Add((service.Name, DnsType.Txt));
            service.OnTextAsked(now + BrowserCore.TextTime);
        }
        if (NeedsAddresses(service))
        {
            questions.Add((service.Host!.Name, DnsType.A));
            questions.Add((service.Host.Name, DnsType.Aaaa));
            foreach (var addresses in (ReadOnlySpan<FoundAddresses>)[service.Host.IPv4, service.Host.IPv6])
            {
                if (now - addresses.LastQuestion < Second) continue; // Another service of the machine has asked for them.
                addresses.Questions++;
                addresses.LastQuestion = now;
            }
        }
        service.NextCheck = now + (Second << service.Questions++);
    }

    /// <summary>Leaves out the addresses of a kind that a machine does not have any more. Nobody says so to a simple client.</summary>
    private void RemoveLost(FoundAddresses addresses, FoundAddresses other, long now)
    {
        if (!IsOld(addresses) || addresses.Questions < MaxAddressQuestions || now - addresses.LastQuestion < Second || other.List.Count == 0 || IsOld(other)) return;
        addresses.List.Clear();
        core.OnChanged();
    }

    // Who watches also has to see changes, so each part has to come once in each round. Most machines send all of them with the first answer.
    private bool IsOld(long time) => core.IsWatching && time < _lastRound;

    private bool IsOld(FoundAddresses addresses) => addresses.List.Count > 0 && IsOld(addresses.Time);

    private bool NeedsHost(FoundService service) => service.Host is null || IsOld(service.HostTime);

    private bool NeedsText(FoundService service) => service.Text is null ? service.TextQuestions < MaxPartQuestions : IsOld(service.TextTime);

    private bool NeedsAddresses(FoundService service) => service.Host is { } host && (!host.HasAddress || IsOld(host.IPv4) || IsOld(host.IPv6));

    private bool NeedsParts(FoundService service) => NeedsHost(service) || NeedsText(service) || NeedsAddresses(service);

    // ---- Answers

    protected override void OnMessage(ReadOnlySpan<byte> message, Peer source) => core.Receive(this, message, source);

    /// <summary>Handles a message.</summary>
    /// <returns>Whether it was an answer to one of our questions.</returns>
    internal bool Receive(ReadOnlySpan<byte> bytes, Peer source, long now)
    {
        // RFC 6762, sections 6 and 11: answers come from the port of mDNS and from this network.
        if (source.Port != Peer.MdnsPort || !IsOnLink(source) || !DnsMessage.TryRead(bytes, out var message) || !message.IsResponse || !message.IsNormal || !IsOurQuestion(message.Id, now)) return false;
        if (!_senders.TryGetValue(source.Address, out var sender)) sender = new FoundSender(source);

        foreach (var record in message.Records)
        {
            if (record.Class != DnsClass.Internet) continue;
            if (core.Question.Instance is null ? record.Type == DnsType.Ptr && record.Name.Equals(core.Question.Name) : record.Type is DnsType.Srv or DnsType.Txt && record.Name.Equals(core.Question.Instance))
            {
                if (!OnService(sender, record.Type == DnsType.Ptr ? record.DataName : record.Name, record.Ttl, now)) break;
            }
        }
        if (sender.Services.Count == 0) return true;

        // The records can come in any order. An address is only of interest when the machine is known.
        sender.BeginMessage();
        foreach (var record in message.Records)
        {
            if (record.Class != DnsClass.Internet || record.Type is not (DnsType.Srv or DnsType.Txt) || !sender.TryFind(record.Name, out var service)) continue;
            if (record.Type == DnsType.Srv) OnHost(sender, service, record, now);
            else OnText(service, record, now);
        }
        var isIndexKnown = Index != 0;
        foreach (var record in message.Records)
        {
            if (record.Class == DnsClass.Internet && record.Type is DnsType.A or DnsType.Aaaa && record.Ttl > 0) sender.AddAddress(record.Name, Peer.Create(record.Data, 0), isIndexKnown, now);
        }
        foreach (var service in sender.Services)
        {
            if (service.Questions == 0 && NeedsParts(service)) service.NextCheck = Math.Min(service.NextCheck, now + PartsDelay);
        }
        return true;
    }

    // Windows gives its direct answers the number 0, as those to the group have it. They count while any question is open.
    private bool IsOurQuestion(ushort id, long now)
    {
        foreach (var (other, time) in _questions)
        {
            if (other != 0 && (other == id || id == 0) && now - time <= AnswerTime) return true;
        }
        return false;
    }

    /// <summary>Handles that a machine has a service, or has it no more.</summary>
    /// <returns><see langword="false"/> when there is no place for more services of this machine.</returns>
    private bool OnService(FoundSender sender, DnsNameRef name, uint ttl, long now)
    {
        if (sender.TryFind(name, out var service))
        {
            if (ttl == 0) Remove(sender, service);
            else See(service, now);
            return true;
        }
        if (ttl == 0 || !name.Parent.Equals(core.Question.TypeName) || !BrowserQuestion.TryGetText(name.FirstLabel, out var label)) return true;
        if (!core.TryTakePlace(sender)) return false;
        service = new FoundService(name.ToName(), label);
        sender.Add(service);
        _senders.TryAdd(sender.Source.Address, sender);
        See(service, now);
        return true;
    }

    private static void See(FoundService service, long now)
    {
        service.LastSeen = now;
        service.Misses = 0;
    }

    private void OnHost(FoundSender sender, FoundService service, DnsRecordRef record, long now)
    {
        if (record.Ttl == 0)
        {
            Remove(sender, service);
            return;
        }
        // The port 0 says that there is no such service.
        if (record.Port == 0 || !IsValidHost(record.DataName)) return;
        if (service.Host is null) service.Questions = 0; // Now its addresses can be asked for, without waiting for the next time.
        sender.SetHost(service, record.DataName, record.Port, record.Priority, now);
        if (!core.Question.IsSubtype) See(service, now); // It is there, but it can have left the subtype.
    }

    private static bool IsValidHost(DnsNameRef name)
    {
        if (name.FirstLabel.Length == 0) return false;
        for (; name.FirstLabel.Length > 0; name = name.Parent)
        {
            if (!BrowserQuestion.TryGetText(name.FirstLabel, out _)) return false;
        }
        return true;
    }

    private static void OnText(FoundService service, DnsRecordRef record, long now)
    {
        if (record.Ttl == 0) return;
        if (service.Text?.IsSame(record.Data) != true) service.Text = new FoundText(record.Data);
        service.TextTime = now;
    }

    private void Remove(FoundSender sender, FoundService service)
    {
        sender.Remove(service);
        core.ReturnPlaces(1);
        core.OnChanged();
        if (sender.Services.Count == 0) _senders.Remove(sender.Source.Address);
    }
}
