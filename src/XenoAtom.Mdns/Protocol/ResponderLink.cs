// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// The responder on one network card, with IPv4 or with IPv6: asks whether the names are free, announces them, answers, and says goodbye. All of it happens under the lock of <see cref="ResponderCore"/>, and nothing here waits.
/// </summary>
internal sealed class ResponderLink(ResponderCore core, IMdnsSystem system, MdnsNetworkCard card, bool isIPv4) : CardLink(system, card, isIPv4, isResponder: true)
{
    // All times are in units of 100 ns.
    private const long Millisecond = TimeSpan.TicksPerMillisecond;
    private const long Second = TimeSpan.TicksPerSecond;

    /// <summary>RFC 6762, section 8.1.</summary>
    private const int ProbeCount = 3;

    /// <summary>How often another one may win when both ask at the same moment, before we take another name. It should have the name long before, but a stranger could do this for ever.</summary>
    private const int MaxLostProbes = 5;

    /// <summary>Each record is sent at once, after 1 second, and 2 seconds later (RFC 6762, section 8.3).</summary>
    private const int AnnouncementRepeats = 2;

    /// <summary>After this time, an answer to a simple client also goes to the group, so that a second machine with the same name is noticed.</summary>
    private const long RefreshInterval = 5 * TimeSpan.TicksPerMinute;

    /// <summary>The largest lifetime for a simple client, which does not hear when something changes (RFC 6762, section 6.7).</summary>
    private const uint LegacyTtl = 10;

    /// <summary>The records that a simple client did not ask for are only added up to the length that every DNS client can read.</summary>
    private const int LegacyLength = 512;

    /// <summary>The questions of a simple client are repeated in the answer, so there must not be more than these, and they have to fit into <see cref="LegacyLength"/>. The others are not answered. It normally has one.</summary>
    private const int MaxLegacyQuestions = 10;

    /// <summary>How many answers wait at the same time. When there are more, they do not wait.</summary>
    private const int MaxPendingAnswers = 64;

    /// <summary>How long an asker can send what it knows already.</summary>
    private const long LongestWait = 5 * Second;

    private readonly List<CardClaim> _claims = []; // The first one is the machine.
    private readonly Dictionary<DnsName, NameEntry> _names = new(DnsNameComparer.Instance);
    private readonly List<RecordSet> _typePointers = [];
    private readonly List<RecordSet> _scheduled = [];
    private readonly List<PendingAnswer> _pending = [];
    private readonly List<Goodbye> _goodbyes = [];
    private readonly List<RecordSet> _withdrawn = []; // Only those that the group got in the last second
    private readonly UnicastLimiter _limiter = new();
    private bool _namesChanged;
    private bool _keepsNames;

    // Lists that are used again for each message
    private readonly List<RecordSet> _found = [];
    private readonly List<RecordSet> _sending = [];
    private readonly List<CardClaim> _conflicts = [];

    private CardClaim? Machine => _claims.Count > 0 ? _claims[0] : null;

    private bool IsMachineOwned => Machine is { IsOwned: true };

    /// <summary>Gets whether the card is not used any more, and only says goodbye.</summary>
    internal bool IsClosing { get; private set; }

    /// <summary>Gets whether nothing is left to do.</summary>
    internal bool IsFinished => IsClosing && (_goodbyes.Count == 0 || !IsOpen);

    /// <summary>Gets whether the network of this card knows a name.</summary>
    internal bool IsAnnounced(Claim claim) => Machine is { IsAnnounced: true } && _claims.Exists(other => other.Claim == claim && other.IsAnnounced);

    // ---- Names that come and go

    /// <summary>Adds a name. It is asked for when the card is open.</summary>
    internal void Add(Claim claim, long now)
    {
        var cardClaim = new CardClaim(claim);
        CreateRecords(cardClaim);
        _claims.Add(cardClaim);
        _namesChanged = true;
        if (IsOpen) SetWaiting(cardClaim, GetFirstProbeTime(now));
    }

    /// <summary>Removes a name.</summary>
    /// <param name="claim">What has the name.</param>
    /// <param name="now">The time.</param>
    /// <param name="saysGoodbye">Whether the others are told. When another machine has the name, a goodbye would remove the records of that one.</param>
    internal void Remove(Claim claim, long now, bool saysGoodbye)
    {
        var index = _claims.FindIndex(other => other.Claim == claim);
        if (index < 0) return;
        Withdraw(_claims[index], now, saysGoodbye);
        _claims.RemoveAt(index);
        _namesChanged = true;
        RemoveUnusedTypePointers(now);
    }

    /// <summary>Another machine has the name, so this one takes the new one of the claim.</summary>
    internal void Rename(Claim claim, long now, bool saysGoodbye, long probeDelay)
    {
        var index = _claims.FindIndex(other => other.Claim == claim);
        if (index < 0) return;
        Withdraw(_claims[index], now, saysGoodbye);
        var cardClaim = new CardClaim(claim);
        _claims[index] = cardClaim;
        CreateRecords(cardClaim);
        _namesChanged = true;
        if (IsOpen) cardClaim.Next = now + probeDelay;
        if (!cardClaim.IsMachine) return;

        // The services point to the machine. They are announced again when its new name is ours.
        foreach (var other in _claims)
        {
            if (!other.IsMachine) Replace(other, other.Find(DnsType.Srv)!, CreateService(other), now, isAnnounced: false);
        }
    }

    /// <summary>Tells the network the new text of a service.</summary>
    internal void ChangeText(Claim claim, long now)
    {
        if (_claims.Find(other => other.Claim == claim) is not { } cardClaim) return;
        var old = cardClaim.Find(DnsType.Txt)!;
        var @new = CreateText(cardClaim);
        if (!@new.Records[0].Data.SequenceEqual(old.Records[0].Data)) Replace(cardClaim, old, @new, now, isAnnounced: true);
    }

    /// <summary>The card has other addresses.</summary>
    /// <param name="card">The card as it is now.</param>
    /// <param name="now">The time.</param>
    /// <param name="isSameSocket">Whether the socket can stay.</param>
    /// <param name="isSameNetwork">Whether an old address is still there. Otherwise the card can be in another network, where others can have our names.</param>
    internal void ChangeAddresses(MdnsNetworkCard card, long now, bool isSameSocket, bool isSameNetwork)
    {
        _keepsNames = isSameNetwork && (IsOpen || _keepsNames); // A card that did not work yet has no names.
        if (!isSameSocket) Change(card);
        else SetCard(card);
        if (Machine is not { } machine) return;
        var old = machine.Unique;
        foreach (var set in machine.All) Withdraw(set, now);
        CreateRecords(machine);
        _namesChanged = true;
        EndGoodbyes(goodbye => goodbye.Name.Equals(machine.Name) && goodbye.Sets.Any(set => machine.Find(set.Type) is not null)); // They are back.
        if (!isSameNetwork)
        {
            Restart(now);
            return;
        }
        // New addresses replace the old ones of their kind. When there is none of this kind any more, the others have to forget the old ones.
        foreach (var set in old)
        {
            if (machine.Find(set.Type) is null) SayGoodbye(machine, [set], now);
        }
        if (machine.IsOwned) AnnounceMachine(machine, now);
    }

    /// <summary>Begins again with all names: the card was away, or was connected to another network.</summary>
    internal void Restart(long now)
    {
        _pending.Clear();
        // One time for all names, so that one message asks for them.
        var time = GetFirstProbeTime(now);
        foreach (var claim in _claims) SetWaiting(claim, time);
    }

    /// <summary>Says goodbye. The card is not used after it.</summary>
    /// <param name="now">The time.</param>
    /// <param name="isLastLink">Whether the names are given back. Otherwise the card still has the other version of IP, and only the addresses of this one are gone: many machines keep one list for both.</param>
    internal void Close(long now, bool isLastLink = true)
    {
        if (IsClosing) return;
        IsClosing = true;
        foreach (var claim in _claims) Withdraw(claim, now, saysGoodbye: isLastLink);
        if (!isLastLink && Machine is { } machine && machine.Find(IsIPv4 ? DnsType.A : DnsType.Aaaa) is { } addresses) SayGoodbye(machine, [addresses], now);
        _claims.Clear();
        _names.Clear();
        _pending.Clear();
        _scheduled.Clear();
    }

    /// <summary>The card is there again before all goodbyes were sent. It gets its names after this. The same link goes on, so that no old goodbye comes after a new announcement.</summary>
    internal void Reopen(MdnsNetworkCard card)
    {
        IsClosing = false;
        _keepsNames = false;
        Change(card); // The system can have forgotten that the old socket listens to the group.
    }

    /// <summary>Gives up what is still open, because the card is closed.</summary>
    internal void Finish()
    {
        Close();
        EndGoodbyes(static _ => true);
    }

    // ---- Time

    /// <summary>Gets when <see cref="Run"/> has something to do.</summary>
    internal long NextTime
    {
        get
        {
            if (!IsOpen) return IsClosing ? RecordSet.Never : RetryTime;
            var next = RecordSet.Never;
            foreach (var claim in _claims) next = Math.Min(next, claim.Next);
            foreach (var set in _scheduled) next = Math.Min(next, set.Due);
            foreach (var pending in _pending) next = Math.Min(next, pending.Due);
            foreach (var goodbye in _goodbyes) next = Math.Min(next, goodbye.Due);
            return next;
        }
    }

    /// <summary>Does everything that is due.</summary>
    internal void Run(long now)
    {
        if (!IsOpen && !IsClosing && RetryTime <= now)
        {
            var isOpen = TryOpen(now);
            if (!isOpen) Lose();
            else if (!_keepsNames) Restart(now);
            _keepsNames = false;
        }
        if (!IsOpen) return;
        RunProbes(now);
        RunPending(now);
        RunScheduled(now);
        RunGoodbyes(now);
        if (!IsOpen) Lose();
    }

    /// <summary>The card cannot be used now. Nobody knows what happens in its network, so all names have to be asked for again later.</summary>
    private void Lose()
    {
        foreach (var claim in _claims) SetWaiting(claim, RecordSet.Never);
        _pending.Clear();
        EndGoodbyes(static _ => true);
        _keepsNames = false;
    }

    /// <summary>Gets when the first question is sent. Many machines can start at the same moment, for example when the power comes back.</summary>
    private long GetFirstProbeTime(long now) => now + core.GetProbeDelay(core.Random.Next(251) * Millisecond);

    private void SetWaiting(CardClaim claim, long time)
    {
        if (claim.IsOwned) core.OnStatusChanged();
        claim.State = ClaimState.Waiting;
        claim.IsAnnounced = false;
        claim.Next = time;
        foreach (var set in claim.All) Cancel(set);
        if (claim.IsMachine)
        {
            // What points to it is announced again when the name is ours.
            foreach (var other in _claims)
            {
                if (!other.IsMachine) Cancel(other.Find(DnsType.Srv)!);
            }
        }
        _namesChanged = true;
    }

    private void RunProbes(long now)
    {
        List<CardClaim>? due = null;
        for (var i = 0; i < _claims.Count; i++)
        {
            var claim = _claims[i];
            if (claim.Next > now) continue;
            if (claim.State == ClaimState.Waiting)
            {
                claim.State = ClaimState.Probing;
                claim.ProbeCount = 0;
            }
            if (claim.ProbeCount == ProbeCount)
            {
                Own(claim, now);
                continue;
            }
            claim.ProbeCount++;
            claim.Next = now + 250 * Millisecond;
            (due ??= []).Add(claim);
        }
        if (due is not null) SendProbes(due, now);
    }

    /// <summary>The name is ours on this card.</summary>
    private void Own(CardClaim claim, long now)
    {
        claim.State = ClaimState.Owned;
        claim.LostProbes = 0;
        claim.Next = RecordSet.Never;
        _namesChanged = true;
        EndGoodbyes(goodbye => goodbye.Name.Equals(claim.Name)); // The program has added the same service again.
        if (claim.IsMachine)
        {
            AnnounceMachine(claim, now);
            // Those that were ready before had no machine to point to, or an older name of it.
            foreach (var other in _claims)
            {
                if (!other.IsMachine && other.IsOwned) AnnounceService(other, now);
            }
        }
        else if (IsMachineOwned)
        {
            AnnounceService(claim, now);
        }
    }

    private void AnnounceMachine(CardClaim claim, long now)
    {
        foreach (var set in claim.Unique) Announce(set, now);
        SetLastMulticast(claim.Types!, now);
        claim.IsAnnounced = true;
        core.OnStatusChanged();
    }

    private void AnnounceService(CardClaim claim, long now)
    {
        foreach (var set in claim.Unique) Announce(set, now);
        foreach (var set in claim.Pointers) Announce(set, now);
        if (claim.TypePointer is { } pointer) Announce(pointer, now);
        SetLastMulticast(claim.Types!, now);
        claim.IsAnnounced = true;
        core.OnStatusChanged();
    }

    // ---- Our records

    private void CreateRecords(CardClaim claim)
    {
        if (claim.IsMachine)
        {
            List<DnsRecord> v4 = [], v6 = [];
            foreach (var address in Card.CardAddresses) (address.IsIPv4 ? v4 : v6).Add(DnsRecord.CreateAddress(claim.Name, ResponderCore.HostTtl, address.Address));
            claim.Unique = [.. new[] { v4, v6 }.Where(static records => records.Count > 0).Select(records => new RecordSet(claim, [.. records]))];
        }
        else
        {
            claim.Unique = [CreateService(claim), CreateText(claim)];
            var type = claim.Claim.Service!.Type;
            var typeName = DnsName.CreateType(type);
            claim.Pointers = [CreatePointer(claim, typeName), .. claim.Claim.Service.Subtypes.Select(subtype => CreatePointer(claim, DnsName.Create(subtype, DnsName.CreateType($"_sub.{type}"))))];
            claim.TypePointer = _typePointers.Find(set => set.Records[0].Data.SequenceEqual(typeName.Bytes));
            if (claim.TypePointer is null)
            {
                claim.TypePointer = new RecordSet(null, DnsRecord.CreatePointer(ResponderCore.TypesName, ResponderCore.OtherTtl, typeName));
                _typePointers.Add(claim.TypePointer);
            }
        }
        claim.Types = new RecordSet(claim, DnsRecord.CreateTypes(claim.Name, ResponderCore.HostTtl, [.. claim.Unique.Select(static set => set.Type)]));
    }

    private static RecordSet CreatePointer(CardClaim claim, DnsName name) => new(claim, DnsRecord.CreatePointer(name, ResponderCore.OtherTtl, claim.Name));

    private RecordSet CreateService(CardClaim claim) => new(claim, DnsRecord.CreateService(claim.Name, ResponderCore.HostTtl, claim.Claim.Service!.Port, Machine!.Name)) { Target = Machine };

    private static RecordSet CreateText(CardClaim claim) => new(claim, DnsRecord.CreateText(claim.Name, ResponderCore.OtherTtl, claim.Claim.Text));

    /// <summary>Replaces records by those with new data.</summary>
    private void Replace(CardClaim claim, RecordSet old, RecordSet @new, long now, bool isAnnounced)
    {
        Withdraw(old, now);
        claim.Unique[Array.IndexOf(claim.Unique, old)] = @new;
        if (isAnnounced && claim.IsAnnounced) Announce(@new, now);
    }

    private void RemoveUnusedTypePointers(long now)
    {
        for (var i = _typePointers.Count - 1; i >= 0; i--)
        {
            var pointer = _typePointers[i];
            if (_claims.Exists(claim => claim.TypePointer == pointer)) continue;
            // No goodbye: another machine can have the same record.
            Withdraw(pointer, now);
            _typePointers.RemoveAt(i);
        }
    }

    /// <summary>Takes back all records of a name.</summary>
    private void Withdraw(CardClaim claim, long now, bool saysGoodbye)
    {
        foreach (var set in claim.All) Withdraw(set, now);
        if (claim.IsAnnounced) core.OnStatusChanged();
        if (saysGoodbye && IsOpen) SayGoodbye(claim, [.. claim.All], now);
        else EndGoodbyes(goodbye => goodbye.Name.Equals(claim.Name));
    }

    /// <summary>Plans that the others forget records.</summary>
    private void SayGoodbye(CardClaim claim, RecordSet[] sets, long now)
    {
        if (!claim.IsAnnounced) return;
        core.OnGoodbyePlanned(claim.Claim);
        var goodbye = new Goodbye(claim, sets) { Count = IsClosing ? 1 : 2 };
        // Each record goes to the group only once per second, and the goodbye must not be faster than what was sent before.
        goodbye.Due = Math.Max(now, goodbye.LastMulticast + Second);
        _goodbyes.Add(goodbye);
    }

    private void Withdraw(RecordSet set, long now)
    {
        Cancel(set);
        set.IsWithdrawn = true;
        RememberWithdrawn(set, now);
    }

    private void RememberWithdrawn(RecordSet set, long now)
    {
        _withdrawn.RemoveAll(other => other == set || now - other.LastMulticast >= Second);
        if (now - set.LastMulticast < Second) _withdrawn.Add(set);
    }

    /// <summary>The same records can come back at once, for example when the program adds a service again. The group still gets them only once per second.</summary>
    private void SetLastMulticast(RecordSet set, long now)
    {
        foreach (var other in _withdrawn)
        {
            if (now - other.LastMulticast < Second && set.HasRecordOf(other)) set.LastMulticast = Math.Max(set.LastMulticast, other.LastMulticast);
        }
    }

    private void RunGoodbyes(long now)
    {
        _sending.Clear();
        for (var i = 0; i < _goodbyes.Count; i++)
        {
            var goodbye = _goodbyes[i];
            if (goodbye.Due > now) continue;
            goodbye.Count--;
            goodbye.IsSent = true;
            _sending.AddRange(goodbye.Sets.Where(static set => !set.IsNegative));
            foreach (var other in _goodbyes)
            {
                if (other.Name.Equals(goodbye.Name)) other.Due = Math.Max(other.Due, now + Second);
            }
        }
        if (_sending.Count == 0) return;
        SendResponse(_sending, null, now, isGoodbye: true);
        foreach (var goodbye in _goodbyes)
        {
            if (goodbye.IsSent) core.OnGoodbye(goodbye);
        }
        _goodbyes.RemoveAll(static goodbye => goodbye.Count == 0);
    }

    /// <summary>Gives up goodbyes that are not sent yet.</summary>
    private void EndGoodbyes(Predicate<Goodbye> condition)
    {
        for (var i = _goodbyes.Count - 1; i >= 0; i--)
        {
            var goodbye = _goodbyes[i];
            if (!condition(goodbye)) continue;
            _goodbyes.RemoveAt(i);
            core.OnGoodbye(goodbye);
        }
    }

    // ---- What the group gets

    /// <summary>Tells the group of records that are new or have changed: now, and again, because a packet can be lost.</summary>
    private void Announce(RecordSet set, long now)
    {
        SetLastMulticast(set, now);
        set.Repeats = AnnouncementRepeats;
        set.RepeatDelay = Second;
        Schedule(set, now, now, Second);
    }

    /// <summary>Plans that the group gets records.</summary>
    /// <param name="set">The records.</param>
    /// <param name="due">When they are sent at the latest.</param>
    /// <param name="earliest">From when on they can go together with others.</param>
    /// <param name="pause">The time since they were sent the last time: a second, except to defend a name (RFC 6762, section 6).</param>
    private void Schedule(RecordSet set, long due, long earliest, long pause = Second)
    {
        if (!set.CanBeSent) return;
        earliest = Math.Max(earliest, set.LastMulticast + pause);
        due = Math.Max(due, earliest);
        if (set.Due == RecordSet.Never) _scheduled.Add(set);
        set.Due = Math.Min(set.Due, due);
        set.Earliest = Math.Min(set.Earliest, earliest);
    }

    private void Cancel(RecordSet set)
    {
        if (set.Due != RecordSet.Never) _scheduled.Remove(set);
        set.Due = set.Earliest = RecordSet.Never;
        set.Repeats = 0;
    }

    private void RunScheduled(long now)
    {
        if (!_scheduled.Exists(set => set.Due <= now)) return;
        _sending.Clear();
        foreach (var set in _scheduled)
        {
            if (set.Earliest <= now) _sending.Add(set);
        }
        SendResponse(_sending, null, now);
    }

    private void OnMulticast(RecordSet set, long now)
    {
        set.LastMulticast = now;
        if (set.IsWithdrawn) RememberWithdrawn(set, now);
        if (set.Repeats > 0)
        {
            if (set.Due == RecordSet.Never) _scheduled.Add(set);
            set.Repeats--;
            set.Due = set.Earliest = now + set.RepeatDelay;
            set.RepeatDelay *= 2;
        }
        else
        {
            Cancel(set);
        }
    }

    // ---- Messages that arrive

    protected override void OnMessage(ReadOnlySpan<byte> message, Peer source) => core.Receive(this, message, source);

    /// <summary>Handles a message.</summary>
    /// <returns>Whether something is planned now that was not before.</returns>
    internal bool Receive(ReadOnlySpan<byte> bytes, Peer source, long now)
    {
        // Without the address of the target, the source has to say that it comes from this network.
        var isOnLink = IsOnLink(source);
        if (IsClosing || (!isOnLink && !IsGroupOnly) || !DnsMessage.TryRead(bytes, out var message) || !message.IsNormal) return false;
        if (_namesChanged) UpdateNames();
        if (core.FindSender(bytes) is { } sender) return sender.Card.Name != Card.Name && message.IsResponse && ReceiveFromOwnCard(message, now);
        return message.IsResponse ? source.Port == Peer.MdnsPort && ReceiveResponse(message, now) : ReceiveQuery(message, source, isOnLink, now);
    }

    /// <summary>
    /// Two cards are in the same network. The others replace the addresses of this one by those of the other one, and forget what the other one takes back, so they are told again what is still there (RFC 6762, sections 10.1, 10.2 and 14).
    /// </summary>
    private bool ReceiveFromOwnCard(DnsMessage message, long now)
    {
        var isPlanned = false;
        foreach (var record in message.Records)
        {
            if (!TryFindName(record.Name, out var entry)) continue;
            if (record.Type is DnsType.A or DnsType.Aaaa && entry.Claim is { IsMachine: true } machine)
            {
                foreach (var set in machine.Unique)
                {
                    if (now - set.LastMulticast < Second) continue;
                    Schedule(set, now, now);
                    isPlanned = true;
                }
            }
            else if (record.Ttl == 0 && FindSame(entry, record, out _) is { CanBeSent: true } same)
            {
                Announce(same, now);
                isPlanned = true;
            }
        }
        return isPlanned;
    }

    private bool ReceiveQuery(DnsMessage message, Peer source, bool isOnLink, long now)
    {
        var isLegacy = source.Port != Peer.MdnsPort;
        if (isLegacy && !isOnLink) return false; // The answer would leave the network.
        var stamp = core.NextStamp();
        // Only a responder can have a name, and that one uses the port of mDNS.
        var isChanged = !isLegacy && message.AuthorityCount > 0 && CompareProbes(message, stamp, now);

        // What is asked for
        _found.Clear();
        var isOnlyOurs = message.QuestionCount == 1;
        var left = isLegacy ? CountLegacyQuestions(message) : int.MaxValue;
        foreach (var question in message.Questions)
        {
            if (left-- == 0) break;
            if (question.Class is DnsClass.Internet or DnsClass.Any && TryFindName(question.Name, out var entry)) isOnlyOurs &= Find(entry, question, stamp);
            else isOnlyOurs = false;
        }

        // What the asker knows
        if (message.AnswerCount > 0) isChanged |= RemoveKnown(message, source, stamp, now);
        if (_found.Count == 0) return isChanged;

        if (message.IsTruncated && _pending.Count < MaxPendingAnswers)
        {
            // More of what it knows comes in the next message (RFC 6762, section 7.2).
            AddPending(message, source, now + core.Random.Next(400, 501) * Millisecond, isWaiting: true);
            return true;
        }

        // When nobody else can answer, nobody can answer at the same moment. Otherwise each one waits for another random time.
        var due = isOnlyOurs ? now : now + core.Random.Next(20, 121) * Millisecond;
        var earliest = isOnlyOurs ? now : now + 20 * Millisecond;
        var isWanted = false;
        foreach (var set in _found)
        {
            set.WantsUnicast = isLegacy || (set.WantsUnicast && isOnLink);
            if (set.IsUnique && set.Owner!.ProbeStamp == stamp)
            {
                // Another machine wants our name and decides soon. It is told in both ways, because each of them can be lost.
                Schedule(set, now, now, 250 * Millisecond);
                isWanted = isChanged = true;
            }
            else if (!set.WantsUnicast || (!isLegacy && !IsRecent(set, now)))
            {
                Schedule(set, due, earliest);
                isChanged = true;
                set.WantsUnicast = false;
            }
        }
        _found.RemoveAll(static set => !set.WantsUnicast);
        if (_found.Count == 0) return isChanged;
        if (isWanted || isOnlyOurs || _pending.Count >= MaxPendingAnswers) return SendAnswer(CreatePending(message, source, now), now) || isChanged;
        AddPending(message, source, due, isWaiting: false);
        return true;
    }

    /// <summary>Gets how many questions of a simple client are answered.</summary>
    private int CountLegacyQuestions(DnsMessage message)
    {
        Span<byte> name = stackalloc byte[DnsName.MaxLength];
        var writer = new DnsMessageWriter(core.Buffer, 0, limit: LegacyLength);
        var count = 0;
        foreach (var question in message.Questions)
        {
            if (count == MaxLegacyQuestions || !writer.TryWriteQuestion(name[..question.Name.CopyTo(name)], question.Type, question.Class)) break;
            count++;
        }
        return count;
    }

    /// <summary>Gets whether the group got the records not long ago. Otherwise a direct answer goes to all instead (RFC 6762, section 5.4).</summary>
    private static bool IsRecent(RecordSet set, long now) => now - set.LastMulticast < set.Ttl * Second / 4;

    /// <summary>Finds the records for a question.</summary>
    /// <returns>Whether only this machine can answer.</returns>
    private bool Find(NameEntry entry, DnsQuestion question, long stamp)
    {
        if (entry.Claim is { IsOwned: false }) return false;
        var isFound = false;
        foreach (var set in entry.Claim is { } claim ? claim.Unique : CollectionsMarshal.AsSpan(entry.Pointers))
        {
            if (question.Type == set.Type || question.Type == DnsType.Any)
            {
                AddFound(set, question.WantsUnicast, stamp);
                isFound = true;
            }
        }
        if (entry.Claim is null) return false;
        if (!isFound) AddFound(entry.Claim.Types!, question.WantsUnicast, stamp);
        return true;
    }

    private void AddFound(RecordSet set, bool wantsUnicast, long stamp)
    {
        if (set.Stamp == stamp)
        {
            set.WantsUnicast &= wantsUnicast;
            return;
        }
        set.Stamp = stamp;
        set.Known = 0;
        set.WantsUnicast = wantsUnicast;
        _found.Add(set);
    }

    /// <summary>Leaves out what the asker knows, and will know for some time (RFC 6762, section 7.1): of what it asks for now, and of what it asked for before when it said that more follows.</summary>
    /// <returns>Whether an answer that waits has changed.</returns>
    private bool RemoveKnown(DnsMessage message, Peer source, long stamp, long now)
    {
        // Each record is looked for once, and not for each answer. A stranger decides how many there are of both.
        foreach (var record in message.Records)
        {
            if (record.Section != DnsSection.Answer) break;
            if (record.Class != DnsClass.Internet || !TryFindName(record.Name, out var entry) || FindSame(entry, record, out var index) is not { } set || record.Ttl < set.Ttl / 2) continue;
            if (set.Stamp != stamp)
            {
                set.Stamp = stamp;
                set.Known = 0;
            }
            set.Known |= 1ul << index;
        }
        _found.RemoveAll(static set => set.IsKnown(set.Known));

        var isChanged = false;
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var pending = _pending[i];
            if (!pending.IsWaiting || pending.Source != source) continue;
            foreach (ref var answer in CollectionsMarshal.AsSpan(pending.Answers))
            {
                if (answer.Set.Stamp == stamp) answer.Known |= answer.Set.Known;
            }
            pending.Answers.RemoveAll(static answer => answer.Set.IsKnown(answer.Known));
            isChanged = true;
            if (pending.Answers.Count == 0) _pending.RemoveAt(i);
            else if (message.IsTruncated) pending.Due = Math.Min(now + core.Random.Next(400, 501) * Millisecond, pending.Limit);
        }
        return isChanged;
    }

    /// <summary>Another machine asks whether names are free. When we ask for one of them too, one of both wins.</summary>
    private bool CompareProbes(DnsMessage message, long stamp, long now)
    {
        _conflicts.Clear();
        foreach (var record in message.Records)
        {
            if (record.Section != DnsSection.Authority || !TryFindName(record.Name, out var entry) || entry.Claim is not { } claim) continue;
            claim.ProbeStamp = stamp;
            if (claim.State != ClaimState.Probing) continue;
            if (!_conflicts.Contains(claim))
            {
                _conflicts.Add(claim);
                entry.OtherRecords.Clear();
                entry.IsOtherMachine = false;
            }
            entry.OtherRecords.Add((record.Class, record.ToRecord()));
            // When all addresses are ours, it is another card of this machine in the same network.
            entry.IsOtherMachine |= !claim.IsMachine || !core.HasAddress(record);
        }
        var isChanged = false;
        foreach (var claim in _conflicts)
        {
            var entry = _names[claim.Name];
            var hasLost = entry.IsOtherMachine && ProbeOrder.CompareAll(claim.ProbeRecords, entry.OtherRecords) < 0;
            entry.OtherRecords.Clear();
            if (!hasLost) continue;
            isChanged = true;
            if (++claim.LostProbes > MaxLostProbes) core.OnConflict(this, claim, now);
            else SetWaiting(claim, now + Second);
        }
        return isChanged;
    }

    private bool ReceiveResponse(DnsMessage message, long now)
    {
        _conflicts.Clear();
        var isChanged = false;
        foreach (var record in message.Records)
        {
            if (record.Class != DnsClass.Internet || !TryFindName(record.Name, out var entry)) continue;
            // What we got in the state Waiting can be older than our question (RFC 6762, section 8.1).
            if (entry.Claim is { State: ClaimState.Waiting }) continue;
            if (FindSame(entry, record, out _) is { } set)
            {
                isChanged |= OnSameRecord(set, record, now);
            }
            else if (entry.Claim is { } claim && record.Ttl > 0 && (!claim.IsOwned || IsTypeOfClaim(claim, record.Type)) && !(claim.IsMachine && core.HasAddress(record)) && !_conflicts.Contains(claim))
            {
                _conflicts.Add(claim);
            }
        }
        if (_conflicts.Count == 0) return isChanged;

        // All of them count before the next question is planned, because it has to wait when there are too many.
        foreach (var claim in _conflicts)
        {
            if (claim.IsOwned) core.CountConflict(now);
        }
        var time = GetFirstProbeTime(now);
        foreach (var claim in _conflicts)
        {
            // Both had the name, for example because two networks were connected. We ask again, and see who keeps it (RFC 6762, section 9).
            if (claim.IsOwned) SetWaiting(claim, time);
            else core.OnConflict(this, claim, now);
        }
        return true;
    }

    private static bool IsTypeOfClaim(CardClaim claim, DnsType type) => claim.IsMachine ? type is DnsType.A or DnsType.Aaaa : type is DnsType.Srv or DnsType.Txt;

    /// <summary>Another machine has sent one of our records.</summary>
    private bool OnSameRecord(RecordSet set, DnsRecordRef record, long now)
    {
        if (record.Ttl < set.Ttl / 2)
        {
            // The others would forget it too early (RFC 6762, section 6.6).
            var delay = set.IsUnique ? 0 : core.Random.Next(20, 121) * Millisecond;
            Schedule(set, now + delay, now);
            return true;
        }
        // The answer was given. This counts only for what several machines have: nobody else can give the answer about this machine (RFC 6762, section 7.4).
        if (set.Owner is not null || record.Ttl < set.Ttl || set.Repeats > 0 || set.Due == RecordSet.Never) return false;
        Cancel(set);
        return true;
    }

    // ---- Names

    private bool TryFindName(DnsNameRef name, [NotNullWhen(true)] out NameEntry? entry) => _names.GetAlternateLookup<DnsNameRef>().TryGetValue(name, out entry);

    /// <summary>Finds our records with the same data as the one of another machine, which has the name of the entry.</summary>
    private static RecordSet? FindSame(NameEntry entry, DnsRecordRef record, out int index)
    {
        var data = record.GetData(stackalloc byte[DnsRecordData.MaxLength]);
        foreach (var set in entry.Claim is { } claim ? claim.Unique : CollectionsMarshal.AsSpan(entry.Pointers))
        {
            if (set.Type != record.Type) continue;
            index = set.IndexOf(data);
            if (index >= 0) return set;
        }
        index = 0;
        return entry.Claim?.Types is { } types && types.Type == record.Type && types.IndexOf(data) == 0 ? types : null;
    }

    private void UpdateNames()
    {
        _namesChanged = false;
        _names.Clear();
        foreach (var claim in _claims)
        {
            _names[claim.Name] = new NameEntry { Claim = claim };
            if (!claim.IsAnnounced || claim.IsMachine) continue;
            foreach (var set in claim.Pointers) AddPointer(set);
            if (claim.TypePointer is { } pointer) AddPointer(pointer);
        }

        void AddPointer(RecordSet set)
        {
            if (!_names.TryGetValue(set.Name, out var entry)) _names[set.Name] = entry = new NameEntry();
            if (!entry.Pointers.Contains(set)) entry.Pointers.Add(set);
        }
    }

    // ---- Direct answers

    private PendingAnswer CreatePending(DnsMessage message, Peer source, long now)
    {
        var pending = new PendingAnswer { Source = source, IsLegacy = source.Port != Peer.MdnsPort, Limit = now + LongestWait };
        foreach (var set in _found) pending.Answers.Add(new Answer { Set = set, Known = set.Known, WantsUnicast = set.WantsUnicast });
        if (!pending.IsLegacy) return pending;
        pending.Id = message.Id;
        var left = CountLegacyQuestions(message);
        foreach (var question in message.Questions)
        {
            if (left-- == 0) break;
            pending.Questions.Add((question.Name.ToName(), question.Type, question.Class));
        }
        return pending;
    }

    private void AddPending(DnsMessage message, Peer source, long due, bool isWaiting)
    {
        var pending = CreatePending(message, source, due);
        pending.Due = due;
        pending.IsWaiting = isWaiting;
        _pending.Add(pending);
    }

    private void RunPending(long now)
    {
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            var pending = _pending[i];
            if (pending.Due > now) continue;
            _pending.RemoveAt(i);
            if (!pending.IsLegacy)
            {
                for (var j = pending.Answers.Count - 1; j >= 0; j--)
                {
                    var answer = pending.Answers[j];
                    if (answer.WantsUnicast && IsOnLink(pending.Source) && IsRecent(answer.Set, now)) continue;
                    Schedule(answer.Set, now, now);
                    pending.Answers.RemoveAt(j);
                }
            }
            SendAnswer(pending, now);
        }
    }

    /// <summary>Sends a direct answer.</summary>
    /// <returns>Whether the group gets something later.</returns>
    private bool SendAnswer(PendingAnswer pending, long now)
    {
        _sending.Clear();
        foreach (var answer in pending.Answers)
        {
            if (answer.Set.CanBeSent) _sending.Add(answer.Set);
        }
        if (_sending.Count == 0) return false;
        SendResponse(_sending, pending, now);
        if (!pending.IsLegacy) return false;
        var isPlanned = false;
        foreach (var claim in _claims)
        {
            if (!claim.IsAnnounced || !(claim.IsMachine || _sending.Exists(set => set.Owner == claim))) continue;
            foreach (var set in claim.Unique)
            {
                if (now - set.LastMulticast < RefreshInterval) continue;
                Schedule(set, now + core.Random.Next(20, 121) * Millisecond, now + 20 * Millisecond);
                isPlanned = true;
            }
        }
        return isPlanned;
    }

    // ---- Messages that are sent

    private void SendProbes(List<CardClaim> claims, long now)
    {
        var next = 0;
        while (next < claims.Count && IsOpen)
        {
            // The questions come before all records, so it has to be known before how many names fit. The names get shorter in the message, and this length does not count it.
            var first = next;
            var length = DnsMessage.HeaderLength;
            do
            {
                claims[next].ProbeRecords = CreateProbeRecords(claims[next]);
                length += GetProbeLength(claims[next], claims[next].ProbeRecords);
                if (length > DnsMessageWriter.NormalLength && next > first) break;
                next++;
            }
            while (next < claims.Count);

            var writer = new DnsMessageWriter(core.Buffer, 0, limit: DnsMessageWriter.EthernetLength);
            for (var i = first; i < next; i++) writer.TryWriteQuestion(claims[i].Name.Bytes, DnsType.Any);
            for (var i = first; i < next; i++)
            {
                foreach (var record in claims[i].ProbeRecords) writer.TryWriteRecord(DnsSection.Authority, record, record.Ttl);
            }
            Send(writer.Written, null, now);
        }
        // Without a question, nobody could say that the name is not free. The link begins again when it is open.
    }

    private static int GetProbeLength(CardClaim claim, DnsRecord[] records)
    {
        var length = claim.Name.Bytes.Length + 4;
        foreach (var record in records) length += claim.Name.Bytes.Length + 10 + record.Data.Length;
        return length;
    }

    /// <summary>
    /// Gets the records that we want to have, as many as fit into a packet: more than one record must not go into a message that is cut into pieces (RFC 6762, section 17).
    /// The other side compares only what it gets, so what does not fit does not count here either.
    /// </summary>
    private static DnsRecord[] CreateProbeRecords(CardClaim claim)
    {
        DnsRecord[] records = [.. claim.Unique.SelectMany(static set => set.Records.ToArray())];
        Array.Sort(records, static (left, right) => ProbeOrder.Compare((DnsClass.Internet, left), (DnsClass.Internet, right)));
        if (!Fits(records)) records = [.. records.Where(static record => record.Type != DnsType.Txt)];
        while (!Fits(records)) records = records[..^1];
        return records;

        bool Fits(DnsRecord[] records) => DnsMessage.HeaderLength + GetProbeLength(claim, records) <= DnsMessageWriter.EthernetLength;
    }

    /// <summary>Sends records, in as many messages as they need.</summary>
    /// <param name="sets">The records.</param>
    /// <param name="answer">Who gets them, or <see langword="null"/> for the group.</param>
    /// <param name="now">The time.</param>
    /// <param name="isGoodbye">Whether the others forget the records.</param>
    private void SendResponse(List<RecordSet> sets, PendingAnswer? answer, long now, bool isGoodbye = false)
    {
        var isLegacy = answer is { IsLegacy: true };
        var ttl = isGoodbye ? 0 : isLegacy ? LegacyTtl : uint.MaxValue;
        var stamp = core.NextStamp();
        foreach (var set in sets) set.Stamp = stamp;

        var writer = CreateWriter(answer);
        for (var isNegative = false; ; isNegative = true)
        {
            foreach (var set in sets)
            {
                if (set.IsNegative != isNegative) continue;
                // A simple client expects no answer when there is no such record. What says so goes behind.
                var section = isNegative && isLegacy ? DnsSection.Authority : DnsSection.Answer;
                var flushesCache = set.IsUnique && !isLegacy;
                if (writer.TryWriteRecords(section, set.Records, ttl, flushesCache, isLegacy)) continue;
                if (!writer.IsAlone)
                {
                    Send(writer.Written, answer, now);
                    writer = CreateWriter(answer);
                    if (writer.TryWriteRecords(section, set.Records, ttl, flushesCache, isLegacy)) continue;
                }
                // Too many for one message
                foreach (var record in set.Records)
                {
                    if (writer.TryWriteRecord(section, record, Math.Min(record.Ttl, ttl), flushesCache, isLegacy) || writer.IsAlone) continue;
                    Send(writer.Written, answer, now);
                    writer = CreateWriter(answer);
                    writer.TryWriteRecord(section, record, Math.Min(record.Ttl, ttl), flushesCache, isLegacy);
                }
            }
            if (isNegative) break;
        }

        if (!isGoodbye)
        {
            if (isLegacy) writer.SetLimit(LegacyLength);
            for (var i = 0; i < sets.Count; i++) AddMore(ref writer, sets[i], answer is null, isLegacy, stamp, now);
        }
        // A long text does not fit behind several questions of a simple client. It has to ask for it alone.
        if (!writer.IsAlone) Send(writer.Written, answer, now);
        if (answer is not null) return;
        for (var i = sets.Count - 1; i >= 0; i--) OnMulticast(sets[i], now);
    }

    private DnsMessageWriter CreateWriter(PendingAnswer? answer)
    {
        var writer = new DnsMessageWriter(core.Buffer, DnsMessage.ResponseFlag | DnsMessage.AuthoritativeFlag, answer?.Id ?? 0);
        if (answer is not null)
        {
            foreach (var (name, type, @class) in answer.Questions) writer.TryWriteQuestion(name.Bytes, type, @class);
        }
        return writer;
    }

    /// <summary>Adds what the others will ask next (RFC 6763, section 12, and RFC 6762, section 6.2).</summary>
    private void AddMore(ref DnsMessageWriter writer, RecordSet set, bool isMulticast, bool isLegacy, long stamp, long now)
    {
        var claim = set.Owner;
        if (claim is null || set.IsNegative) return;
        if (set.Type == DnsType.Ptr || set.Type == DnsType.Srv)
        {
            foreach (var other in claim.Unique) TryAdd(ref writer, other, isMulticast, isLegacy, stamp, now);
        }
        if (set.Type == DnsType.Txt || Machine is not { IsOwned: true } machine) return;
        foreach (var other in machine.Unique) TryAdd(ref writer, other, isMulticast, isLegacy, stamp, now);
        if (machine.Unique.Length == 1) TryAdd(ref writer, machine.Types!, isMulticast, isLegacy, stamp, now);
    }

    private void TryAdd(ref DnsMessageWriter writer, RecordSet set, bool isMulticast, bool isLegacy, long stamp, long now)
    {
        if (set.Stamp == stamp || !set.CanBeSent || (isMulticast && now - set.LastMulticast < Second)) return;
        if (!writer.TryWriteRecords(DnsSection.Additional, set.Records, isLegacy ? LegacyTtl : uint.MaxValue, flushesCache: !isLegacy, isLegacy)) return;
        set.Stamp = stamp;
        if (isMulticast) OnMulticast(set, now);
    }

    private void Send(ReadOnlySpan<byte> message, PendingAnswer? answer, long now)
    {
        if (answer is null)
        {
            core.AddSent(message, this);
            TrySend(message, now);
        }
        else if (IsOnLink(answer.Source) && _limiter.TryTake(answer.Source, now))
        {
            // The card can have other addresses than when the question came. Nothing leaves its network (RFC 6762, section 11).
            SendTo(message, answer.Source);
        }
    }

    /// <summary>What has a name.</summary>
    private sealed class NameEntry
    {
        /// <summary>The claim, when the name is only ours.</summary>
        internal CardClaim? Claim { get; init; }

        /// <summary>The pointers, when others can have the name too.</summary>
        internal List<RecordSet> Pointers { get; } = [];

        /// <summary>What another machine wants to have under this name.</summary>
        internal List<(ushort Class, DnsRecord Record)> OtherRecords { get; } = [];

        /// <summary>Whether <see cref="OtherRecords"/> are really those of another machine.</summary>
        internal bool IsOtherMachine { get; set; }
    }

    private struct Answer
    {
        internal required RecordSet Set;
        internal required ulong Known;
        internal required bool WantsUnicast;
    }

    /// <summary>An answer that waits: for a random time, or for more of what the asker knows.</summary>
    private sealed class PendingAnswer
    {
        internal required Peer Source { get; init; }

        internal required bool IsLegacy { get; init; }

        internal required long Limit { get; init; }

        internal ushort Id { get; set; }

        internal List<(DnsName Name, DnsType Type, ushort Class)> Questions { get; } = [];

        internal List<Answer> Answers { get; } = [];

        internal long Due { get; set; }

        internal bool IsWaiting { get; set; }
    }
}

/// <summary>Records that the others have to forget.</summary>
internal sealed class Goodbye(CardClaim claim, RecordSet[] sets)
{
    internal Claim Claim => claim.Claim;

    /// <summary>Gets the name that is given back. The claim can have another one now.</summary>
    internal DnsName Name => claim.Name;

    internal RecordSet[] Sets => sets;

    internal long LastMulticast => Sets.Max(static set => set.LastMulticast);

    internal long Due { get; set; }

    /// <summary>How often it still has to be sent.</summary>
    internal required int Count { get; set; }

    internal bool IsSent { get; set; }

    /// <summary>Whether the one who waits for it knows that it was sent, or cannot be sent any more.</summary>
    internal bool IsReported { get; set; }
}
