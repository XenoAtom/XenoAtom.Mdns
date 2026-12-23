// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Runtime.CompilerServices;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Tests;

/// <summary>
/// Listens to a <see cref="TestNetwork"/> and checks each message of the library against the rules that hold always, whatever happens and whoever disturbs. So every test also is a test of these rules.
/// </summary>
internal sealed class WireInspector
{
    private static readonly TimeSpan s_probeDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_second = TimeSpan.FromSeconds(1);

    // A card can get another socket when its addresses change, so what was sent belongs to the one who uses the socket. It is forgotten together with that one.
    private readonly ConditionalWeakTable<object, Sender> _senders = [];
    private readonly Dictionary<string, List<(object? User, TimeSpan Time)>> _allProbes = [];
    private readonly Dictionary<Peer, List<(TimeSpan Time, WireMessage Message)>> _questions = [];

    /// <summary>Gets what was wrong.</summary>
    internal List<string> Errors { get; } = [];

    internal void Check(WireMessage wire)
    {
        try
        {
            if (!DnsMessage.TryRead(wire.Bytes, out var message))
            {
                Verify(wire.Socket is null, "The message can be read");
                return;
            }
            if (message.IsResponse) CheckResponse(wire, message);
            else CheckQuestion(wire, message);
        }
        catch (AssertFailedException exception)
        {
            // The library would catch it.
            if (Errors.Count < 10) Errors.Add($"{wire.Time} {wire.Source}: {exception.Message}\n{MessageText.Format(wire.Bytes)}");
        }
    }

    private void CheckQuestion(WireMessage wire, DnsMessage message)
    {
        if (!_questions.TryGetValue(wire.Source, out var questions)) _questions[wire.Source] = questions = [];
        questions.RemoveAll(question => wire.Time - question.Time > TimeSpan.FromSeconds(10));
        questions.Add((wire.Time, wire));
        var isProbe = message.AuthorityCount > 0;
        if (isProbe)
        {
            // On any cable: the card of the one who defends the name can move to another one meanwhile.
            foreach (var question in message.Questions)
            {
                var name = GetKey(question.Name);
                if (!_allProbes.TryGetValue(name, out var probes)) _allProbes[name] = probes = [];
                probes.RemoveAll(probe => probe.User == wire.Socket?.User || wire.Time - probe.Time > s_second);
                probes.Add((wire.Socket?.User, wire.Time));
            }
        }
        if (wire.Socket is not { } socket) return;

        Verify(message.Flags == 0, "RFC 6762, section 18: all flags of a question are 0");
        Verify(wire.Target is null, "Questions go to the group");
        foreach (var question in message.Questions) Verify(question.Name.ToName().IsLocal, "RFC 6762, section 3: only names in .local are asked for");
        foreach (var record in message.Records) Verify(!record.FlushesCache, "RFC 6762, section 10.2: no cache-flush bit in a question");
        if (!socket.IsResponder)
        {
            Verify(!isProbe, "Only a responder asks whether a name is free");
            Verify(wire.Source.Port != Peer.MdnsPort, "RFC 6762, section 5.1: a simple client does not use the port of mDNS");
            Verify(wire.Bytes.Length <= DnsMessageWriter.NormalLength, "RFC 6762, section 17: the length");
            return;
        }

        Verify(message.Id == 0, "RFC 6762, section 18.1: the number is 0");
        Verify(isProbe && message.AnswerCount + message.AdditionalCount == 0, "A responder only asks whether a name is free");
        Verify(wire.Bytes.Length <= DnsMessageWriter.EthernetLength, "RFC 6762, section 17: a message with several records fits into one packet");
        foreach (var question in message.Questions)
        {
            Verify(question.Type == DnsType.Any && question.Class == DnsClass.Internet, "RFC 6762, section 8.1: asks for all types");
            var probes = _senders.GetOrCreateValue(socket.User).Probes;
            var key = GetKey(question.Name);
            if (!probes.TryGetValue(key, out var times)) probes[key] = times = [];
            if (times.Count > 0 && wire.Time - times[^1] < s_probeDelay) times.Clear(); // It begins again. The answers show whether the pauses were right.
            times.Add(wire.Time);
            if (times.Count > 3) times.RemoveAt(0);
            var hasRecord = false;
            foreach (var record in message.Records) hasRecord |= GetKey(record.Name) == GetKey(question.Name);
            Verify(hasRecord, "RFC 6762, section 8.2: the question has the records that are wanted");
        }
    }

    private void CheckResponse(WireMessage wire, DnsMessage message)
    {
        if (wire.Socket is not { } socket) return;
        Verify(socket.IsResponder && wire.Source.Port == Peer.MdnsPort, "RFC 6762, section 6: answers come from port 5353");
        Verify(message.Flags == 0x8400, "RFC 6762, section 18: the flags of an answer");
        Verify(message.AnswerCount + message.AuthorityCount > 0, "RFC 6762, section 6: no empty answer");
        var isLegacy = wire.Target is { } target && target.Port != Peer.MdnsPort;
        if (wire.Target is { } asker) CheckTarget(wire, message, asker);
        else Verify(message.Id == 0, "RFC 6762, section 18.1: the number is 0");
        Verify(isLegacy || message.QuestionCount == 0, "RFC 6762, section 6: no question in an answer");
        Verify(isLegacy || message.AuthorityCount == 0, "Only simple clients expect something there");
        var count = message.AnswerCount + message.AuthorityCount + message.AdditionalCount;
        Verify(wire.Bytes.Length <= DnsMessageWriter.NormalLength || (count == 1 && wire.Bytes.Length <= DnsMessageWriter.EthernetLength), "RFC 6762, section 17: only one record can be longer than a normal packet");

        var card = socket.Machine.Network.Cards.FirstOrDefault(card => card.Name == socket.CardName);
        var sender = _senders.GetOrCreateValue(socket.User);
        HashSet<string> seen = [];
        Dictionary<(string, DnsType), int> addresses = [];
        foreach (var record in message.Records)
        {
            var name = GetKey(record.Name);
            var text = $"{name} {record.Type} {MessageText.FormatData(record).ToLowerInvariant()}";
            Verify(record.Class == DnsClass.Internet, "The class is Internet");
            Verify(seen.Add(text), $"No record is there twice: {text}");
            var isUnique = record.Type != DnsType.Ptr;
            Verify(record.FlushesCache == (isUnique && !isLegacy), "RFC 6762, section 10.2: only unique records have the cache-flush bit, and never for simple clients");
            var ttl = record.Type is DnsType.Ptr or DnsType.Txt ? 4500u : 120u;
            Verify(isLegacy ? record.Ttl == 10 : record.Ttl == ttl || record.Ttl == 0, "RFC 6762, sections 6.7 and 10: the lifetime");
            if (record.Type is DnsType.A or DnsType.Aaaa)
            {
                var address = Peer.Create(record.Address, 0);
                Verify(record.Ttl == 0 || (card is not null && card.CardAddresses.ToArray().Any(other => other.IsSame(address))), "RFC 6762, section 6.2: only addresses of this card");
                addresses[(name, record.Type)] = addresses.GetValueOrDefault((name, record.Type)) + 1;
            }
            if (record.Type == DnsType.Nsec)
            {
                Verify(record.DataName.Equals(record.Name.ToName()), "RFC 6762, section 6.1: the next name is the name");
                Verify(!MessageText.FormatData(record).Contains("Nsec", StringComparison.Ordinal), "RFC 6762, section 6.1: NSEC is not in the list");
            }
            if (isUnique && record.Ttl > 0)
            {
                Verify(sender.Probes.TryGetValue(name, out var times) && times.Count == 3 && IsProbeDelay(times[2] - times[1]) && IsProbeDelay(times[1] - times[0]) && wire.Time - times[2] >= s_probeDelay,
                    "RFC 6762, section 8.1: three questions came before the first answer");
            }
            if (wire.Target is not null) continue;

            // RFC 6762, section 6: each record once in a second, and after 250 ms to defend it. Its own questions do not count
            var isDefence = isUnique && _allProbes.TryGetValue(name, out var probes) && probes.Exists(probe => probe.User != socket.User && wire.Time - probe.Time <= s_second);
            if (sender.Multicasts.TryGetValue(text, out var last)) Verify(wire.Time - last >= (isDefence ? s_probeDelay : s_second), $"RFC 6762, section 6: once in a second, but it was {(wire.Time - last).TotalMilliseconds} ms: {text}");
            sender.Multicasts[text] = wire.Time;
        }
        if (card is null || count == 1) return;
        foreach (var ((name, type), number) in addresses)
        {
            var expected = card.CardAddresses.ToArray().Count(address => address.IsIPv4 == (type == DnsType.A));
            foreach (var record in message.Records)
            {
                if (GetKey(record.Name) == name && record.Type == type && record.Ttl == 0) expected = number; // The old ones say goodbye.
            }
            Verify(number == expected || expected > 30, $"RFC 6762, section 6.2: all addresses of the card are there, {number} of {expected}");
        }
    }

    /// <summary>A timer has whole milliseconds, so it can be a little later.</summary>
    private static bool IsProbeDelay(TimeSpan time) => time >= s_probeDelay && time < s_probeDelay + TimeSpan.FromMilliseconds(2);

    /// <summary>A direct answer has a question, and stays in the network.</summary>
    private void CheckTarget(WireMessage wire, DnsMessage message, Peer target)
    {
        var card = wire.Socket!.Machine.Network.Cards.FirstOrDefault(card => card.Name == wire.Socket.CardName);
        Verify(card is null || (target is { IsIPv4: false, IsLinkLocal: true }) || card.CardAddresses.ToArray().Any(address => address.Contains(target)), "RFC 6762, section 11: nothing goes to another network");
        var id = message.Id;
        var isLegacy = target.Port != Peer.MdnsPort;
        var found = _questions.TryGetValue(target, out var questions) && questions.Exists(question => IsQuestionOf(question.Message, id, isLegacy));
        Verify(found, "RFC 6762, section 6: a direct answer needs a question that wants it");
        if (!isLegacy) return;
        // An asker can use the same number for several questions.
        var actual = GetQuestions(wire.Bytes);
        Verify(actual.Length > 0 && questions!.Exists(question => IsQuestionOf(question.Message, id, isLegacy) && GetQuestions(question.Message.Bytes).SequenceEqual(actual)), "RFC 6762, section 6.7: the question is repeated, or as many as fit into 512 bytes, at most ten");

        static string[] GetQuestions(byte[] bytes)
        {
            Verify(DnsMessage.TryRead(bytes, out var message), "The question can be read");
            var writer = new DnsMessageWriter(new byte[512], 0);
            List<string> texts = [];
            foreach (var question in message.Questions)
            {
                if (texts.Count == 10 || !writer.TryWriteQuestion(question.Name.ToName().Bytes, question.Type, question.Class)) break;
                texts.Add($"{question.Name.ToString()} {question.Type} {question.Class}");
            }
            return [.. texts];
        }

        static bool IsQuestionOf(WireMessage wire, ushort id, bool isLegacy)
        {
            if (!DnsMessage.TryRead(wire.Bytes, out var message)) return false;
            if (isLegacy) return message.Id == id;
            foreach (var question in message.Questions)
            {
                if (question.WantsUnicast) return true;
            }
            return false;
        }
    }

    private sealed class Sender
    {
        /// <summary>When a name was asked for the last three times.</summary>
        internal Dictionary<string, List<TimeSpan>> Probes { get; } = [];

        /// <summary>When the group got a record the last time.</summary>
        internal Dictionary<string, TimeSpan> Multicasts { get; } = [];
    }

    private static string GetKey(DnsNameRef name) => name.ToString().ToLowerInvariant();

    private static void Verify(bool condition, string rule)
    {
        if (!condition) throw new AssertFailedException(rule);
    }
}
