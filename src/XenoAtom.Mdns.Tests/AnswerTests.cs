// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Protocol;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>What a responder answers, to whom and when (RFC 6762, sections 5 to 7, and RFC 6763, section 12).</summary>
[TestClass]
public class AnswerTests
{
    private const string Asker = "192.0.2.9";
    private const string Service = "lab-pc._melody._tcp";
    private const string Type = "_melody._tcp";

    private static readonly DnsRecord s_pointer = Ptr(Type, Service);

    private readonly TestNetwork _network = new();

    // ---- What

    [TestMethod]
    public void Question_for_a_type_gets_the_service_and_all_that_is_needed_to_connect()
    {
        Start("192.0.2.1/24", "fe80::1/64");
        var (delay, records) = Ask1(Ask(Type, DnsType.Ptr));
        string[] expected =
        [
            "Answer _melody._tcp.local Ptr 4500 lab-pc._melody._tcp.local",
            "Additional lab-pc._melody._tcp.local Srv 120 melody.local 7700",
            "Additional lab-pc._melody._tcp.local Txt 4500 |key=1f",
            "Additional melody.local A 120 192.0.2.1",
            "Additional melody.local Aaaa 120 fe80::1",
        ];
        CollectionAssert.AreEqual(expected, records);
        Assert.IsTrue(delay is >= 20 and <= 120, $"Many machines can have this type, so each one waits for another time, here {delay} ms");
    }

    [TestMethod]
    [DataRow(Service, (int)DnsType.Srv, "Answer lab-pc._melody._tcp.local Srv 120 melody.local 7700")]
    [DataRow(Service, (int)DnsType.Txt, "Answer lab-pc._melody._tcp.local Txt 4500 |key=1f")]
    [DataRow("melody", (int)DnsType.A, "Answer melody.local A 120 192.0.2.1")]
    [DataRow("MELODY", (int)DnsType.A, "Answer melody.local A 120 192.0.2.1", DisplayName = "Upper and lower case are the same (RFC 6762, section 16)")]
    [DataRow("melody", (int)DnsType.Aaaa, "Answer melody.local Nsec 120 A", DisplayName = "There is no such address (RFC 6762, section 6.1)")]
    [DataRow("melody", 13, "Answer melody.local Nsec 120 A", DisplayName = "There is no HINFO")]
    [DataRow(Service, (int)DnsType.A, "Answer lab-pc._melody._tcp.local Nsec 120 Txt+Srv")]
    public void Question_that_only_we_can_answer_is_answered_at_once(string name, int type, string expected)
    {
        Start("192.0.2.1/24");
        var (delay, records) = Ask1(Ask(name, (DnsType)type));
        Assert.AreEqual(expected, records[0]);
        Assert.IsTrue(records.Skip(1).All(static record => record.StartsWith("Additional", StringComparison.Ordinal)));
        Assert.AreEqual(0, delay);
    }

    [TestMethod]
    public void Addresses_of_the_other_kind_are_added()
    {
        // RFC 6762, section 6.2
        Start("192.0.2.1/24", "192.0.2.77/24", "2001:db8::1/64", "fe80::1/64");
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.1", "Answer melody.local A 120 192.0.2.77", "Additional melody.local Aaaa 120 2001:db8::1", "Additional melody.local Aaaa 120 fe80::1"], Ask1(Ask("melody", DnsType.A)).Records);
        CollectionAssert.AreEqual((string[])["Answer melody.local Aaaa 120 2001:db8::1", "Answer melody.local Aaaa 120 fe80::1", "Additional melody.local A 120 192.0.2.1", "Additional melody.local A 120 192.0.2.77"], Ask1(Ask("melody", DnsType.Aaaa)).Records);
    }

    [TestMethod]
    public void Missing_kind_of_address_is_told()
    {
        // RFC 6762, section 6.2
        Start("192.0.2.1/24");
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.1", "Additional melody.local Nsec 120 A"], Ask1(Ask("melody", DnsType.A)).Records);
    }

    [TestMethod]
    public void Question_for_all_types_gets_all_records()
    {
        // RFC 6762, section 6.5
        Start("192.0.2.1/24", "fe80::1/64");
        CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 120 melody.local 7700", "Answer lab-pc._melody._tcp.local Txt 4500 |key=1f"], Ask1(Ask(Service, DnsType.Any)).Records[..2]);
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.1", "Answer melody.local Aaaa 120 fe80::1"], Ask1(Ask("melody", DnsType.Any)).Records);
        Assert.AreEqual("Answer _melody._tcp.local Ptr 4500 lab-pc._melody._tcp.local", Ask1(Ask(Type, DnsType.Any)).Records[0]);
    }

    [TestMethod]
    [DataRow(255, true, DisplayName = "All classes (RFC 6762, section 6.5)")]
    [DataRow(3, false, DisplayName = "Another class")]
    public void Class_has_to_be_ours(int @class, bool isAnswered)
    {
        Start("192.0.2.1/24");
        var writer = new DnsMessageWriter(new byte[500], 0);
        Assert.IsTrue(writer.TryWriteQuestion(Name("melody").Bytes, DnsType.A, (ushort)@class));
        _network.Send(Asker, 5353, writer.Written);
        _network.Advance(1);
        Assert.HasCount(isAnswered ? 2 : 1, _network.Take());
    }

    [TestMethod]
    public void Subtypes_and_all_types_are_found()
    {
        // RFC 6763, sections 7.1 and 9
        var machine = _network.CreateMachine("192.0.2.1/24");
        var responder = machine.CreateResponder("melody");
        responder.Add(new MdnsService("one", "_http._tcp", 80) { Subtypes = ["_printer", "Büro"] });
        responder.Add(new MdnsService("two", "_http._tcp", 81));
        responder.Add(new MdnsService("three", "_ipp._tcp", 82));
        responder.Start();
        _network.Advance(10);
        _network.Take();
        Assert.AreEqual("one._http._tcp.local", GetPointers("_printer._sub._http._tcp"));
        Assert.AreEqual("one._http._tcp.local", GetPointers("Büro._sub._http._tcp"));
        Assert.AreEqual("one._http._tcp.local, two._http._tcp.local", GetPointers("_http._tcp"));
        Assert.AreEqual("_http._tcp.local, _ipp._tcp.local", GetPointers("_services._dns-sd._udp"));

        string GetPointers(string name) => string.Join(", ", Ask1(Ask([(name, DnsType.Ptr)])).Records.Where(static record => record.StartsWith("Answer", StringComparison.Ordinal)).Select(static record => record.Split(' ')[^1]));
    }

    [TestMethod]
    [DataRow("other", (int)DnsType.A)]
    [DataRow("_http._tcp", (int)DnsType.Ptr)]
    [DataRow("other._melody._tcp", (int)DnsType.Srv)]
    [DataRow("_tcp", (int)DnsType.Any)]
    [DataRow(Type, (int)DnsType.Srv, DisplayName = "Others can have the name, so nobody can say what does not exist (RFC 6762, section 6)")]
    [DataRow("_services._dns-sd._udp", (int)DnsType.A)]
    public void What_we_do_not_know_is_not_answered(string name, int type)
    {
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Ask(name, (DnsType)type));
        _network.Send(Asker, 5000, Ask(name, (DnsType)type));
        _network.Advance(1);
        Assert.HasCount(2, _network.Take());
    }

    [TestMethod]
    [DataRow(0x2800, 5353, DisplayName = "Another kind of message (RFC 6762, section 18.3)")]
    [DataRow(0x0003, 5353, DisplayName = "An error (RFC 6762, section 18.11)")]
    [DataRow(0x8400, 5353, DisplayName = "An answer that contains a question (RFC 6762, section 6)")]
    public void Other_messages_are_ignored(int flags, int port)
    {
        Start("192.0.2.1/24");
        var message = Ask("melody", DnsType.A);
        message[2] = (byte)(flags >> 8);
        message[3] = (byte)flags;
        _network.Send(Asker, port, message);
        _network.Advance(1);
        Assert.HasCount(1, _network.Take());
    }

    [TestMethod]
    [DataRow(0x0400)]
    [DataRow(0x01F0)]
    public void Flags_that_have_no_meaning_are_ignored(int flags)
    {
        // RFC 6762, sections 18.4 and 18.6 to 18.10
        Start("192.0.2.1/24");
        var message = Ask("melody", DnsType.A, id: 1234);
        message[2] = (byte)(flags >> 8);
        message[3] = (byte)flags;
        Assert.AreEqual("Answer melody.local A 120 192.0.2.1", Ask1(message).Records[0]);
    }

    // ---- When

    [TestMethod]
    public void Message_with_two_questions_gets_one_answer_later()
    {
        // RFC 6762, section 6.3
        Start("192.0.2.1/24");
        var (delay, records) = Ask1(Ask([(Service, DnsType.Srv), ("melody", DnsType.A), ("other", DnsType.A)]));
        Assert.IsTrue(delay is >= 20 and <= 120);
        CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 120 melody.local 7700", "Answer melody.local A 120 192.0.2.1"], records[..2]);
        _network.Advance(1);
        (delay, _) = Ask1(Ask([(Service, DnsType.Srv), ("melody", DnsType.A)]));
        Assert.IsTrue(delay is >= 20 and <= 120, "Also when all of it is ours");
    }

    [TestMethod]
    public void Answer_that_others_have_too_does_not_go_early_with_another_one()
    {
        // RFC 6762, section 6: the pause is there so that not all answer at the same moment.
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Ask(Type, DnsType.Ptr));
        _network.Send(Asker, 5353, Ask(Service, DnsType.Srv));
        _network.Advance(1);
        var messages = _network.Take()[1..];
        Assert.HasCount(3, messages);
        Assert.AreEqual(messages[0].Time, messages[1].Time);
        Assert.StartsWith("Answer lab-pc._melody._tcp.local Srv ", Records(messages[1].Bytes)[0]);
        Assert.IsFalse(Records(messages[1].Bytes).Any(static record => record.Contains(" Ptr ", StringComparison.Ordinal)));
        Assert.StartsWith("Answer _melody._tcp.local Ptr ", Records(messages[2].Bytes)[0]);
        Assert.IsTrue((messages[2].Time - messages[0].Time).TotalMilliseconds is >= 20 and <= 120);
    }

    [TestMethod]
    public void Number_of_answers_that_wait_has_a_limit()
    {
        // Strangers decide how many askers there are. Who finds no place gets its answer without the pause.
        Start("192.0.2.1/24");
        var question = Ask([(Type, DnsType.Ptr)], isTruncated: true);
        AskMany(question);
        AskMany(Ask([], known: [s_pointer])); // Their answers are not needed any more, so the places are free again.
        _network.Take();
        var (delay, _) = Ask1(question);
        Assert.IsTrue(delay is >= 400 and <= 500, $"It has a place, and waits for more: {delay} ms");

        _network.Advance(2);
        AskMany(question);
        _network.Take();
        (delay, _) = Ask1(question);
        Assert.IsTrue(delay is >= 20 and <= 120, $"It has no place: {delay} ms");

        _network.Advance(2);
        _network.Take();
        question = Ask(Type, DnsType.Ptr, wantsUnicast: true);
        AskMany(question);
        Assert.HasCount(ResponderLink.MaxPendingAnswers, _network.Take());
        _network.Send(Asker, 5353, question);
        _network.Advance(0.001);
        Assert.HasCount(2, _network.Take(), "It has no place, so its answer comes at once");

        void AskMany(byte[] message)
        {
            for (var i = 0; i < ResponderLink.MaxPendingAnswers; i++) _network.Send($"192.0.2.{10 + i}", 5353, message);
        }
    }

    [TestMethod]
    public void Record_is_sent_once_in_a_second()
    {
        // RFC 6762, section 6. The inspector checks it for all records in all tests.
        Start("192.0.2.1/24");
        for (var i = 0; i < 100; i++)
        {
            _network.Send(Asker, 5353, Ask("melody", DnsType.A));
            _network.Advance(0.1);
        }
        _network.Advance(2);
        var answers = _network.Take().Where(static message => message.Socket is not null).Select(static message => message.Time.TotalMilliseconds).ToArray();
        // The question in the pause is answered when the pause is over: the one who asks could have missed the last answer.
        Assert.HasCount(11, answers);
        for (var i = 1; i < answers.Length; i++) Assert.AreEqual(1000, answers[i] - answers[i - 1]);
    }

    [TestMethod]
    public void Answers_for_several_go_together()
    {
        // RFC 6762, section 6.4
        var machine = _network.CreateMachine("192.0.2.1/24");
        var responder = machine.CreateResponder("melody");
        for (var i = 0; i < 5; i++) responder.Add(new MdnsService("lab-pc", $"_type{i}._tcp", 80));
        responder.Start();
        _network.Advance(10);
        var count = 0;
        for (var round = 0; round < 50; round++)
        {
            _network.Take();
            for (var i = 0; i < 5; i++) _network.Send(Asker, 5353, Ask($"_type{i}._tcp", DnsType.Ptr));
            _network.Advance(2);
            count += _network.Take().Count(static message => message.Socket is not null);
        }
        Assert.IsLessThan(80, count, "Five answers need less than two messages on average");
    }

    [TestMethod]
    public void Question_with_other_wishes_is_no_question_for_our_name()
    {
        // Only one who wants our name is told at once, and more often than once in a second. The inspector checks the second.
        Start("192.0.2.1/24");
        for (var i = 0; i < 4; i++)
        {
            _network.Send(Asker, 5353, Ask([("melody", DnsType.A)], known: [A("melody", Asker)], wanted: [A("other", Asker)]));
            _network.Advance(0.3);
        }
        Assert.AreEqual(2, _network.Take().Count(static message => message.Socket is not null));
        _network.Advance(10);

        foreach (var wantsUnicast in (bool[])[false, true])
        {
            var (delay, _) = Ask1(Ask([(Type, DnsType.Ptr)], wantsUnicast, wanted: [A("other", Asker)]));
            Assert.IsTrue(delay is >= 20 and <= 120, $"Other machines can have this type too, and the answer came after {delay} ms");
        }
    }

    [TestMethod]
    public void One_who_wants_several_names_hears_at_once_that_one_is_ours()
    {
        // The group and the asker get it, because each of them can be lost.
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Ask([("other", DnsType.Any), ("melody", DnsType.Any)], wantsUnicast: true, wanted: [A("other", Asker), A("melody", Asker)]));
        _network.Advance(0.001);
        var answers = _network.Take()[1..];
        CollectionAssert.AreEquivalent((bool[])[true, false], answers.Select(static message => message.Target is null).ToArray());
        foreach (var answer in answers) Assert.AreEqual("Answer melody.local A 120 192.0.2.1", Records(answer.Bytes)[0]);
    }

    [TestMethod]
    public void Name_is_defended_after_a_quarter_of_a_second()
    {
        // RFC 6762, section 6: not the pause of a second. And section 8.1: as quickly as possible.
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Ask(Service, DnsType.Srv));
        _network.Advance(0.1);
        _network.Take();
        _network.Send("192.0.2.8", 5353, Ask([(Service, DnsType.Any)], wantsUnicast: true, wanted: [Srv(Service, "other", 1)]));
        _network.Advance(1);
        var messages = _network.Take();
        Assert.HasCount(3, messages);
        // The direct one comes at once, and it can be lost or taken by another program. So all others hear it too.
        Assert.AreEqual((messages[0].Time, true), (messages[1].Time, messages[1].Target is { Port: 5353 }));
        Assert.AreEqual((messages[0].Time + TimeSpan.FromMilliseconds(150), true), (messages[2].Time, messages[2].Target is null));
        CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 120 melody.local 7700", "Answer lab-pc._melody._tcp.local Txt 4500 |key=1f"], Records(messages[1].Bytes)[..2]);
    }

    // ---- Who knows it already

    [TestMethod]
    [DataRow(4500, false)]
    [DataRow(2250, false)]
    [DataRow(2249, true, DisplayName = "It will forget it soon")]
    public void Record_that_the_asker_knows_is_left_out(int ttl, bool isAnswered)
    {
        // RFC 6762, section 7.1
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Ask([(Type, DnsType.Ptr)], known: [Ptr(Type, "LAB-PC._melody._tcp", (uint)ttl)]));
        _network.Advance(1);
        Assert.HasCount(isAnswered ? 2 : 1, _network.Take());
    }

    [TestMethod]
    public void Other_records_do_not_suppress_the_answer()
    {
        Start("192.0.2.1/24");
        Assert.IsNotEmpty(Ask1(Ask([(Type, DnsType.Ptr)], known: [Ptr(Type, "other._melody._tcp"), Ptr("_http._tcp", Service), Srv(Service, "melody", 7700)])).Records);
        _network.Advance(1);
        Assert.IsNotEmpty(Ask1(Ask([(Service, DnsType.Srv)], known: [Srv(Service, "melody", 7701), Srv(Service, "other", 7700)])).Records);
    }

    [TestMethod]
    public void All_addresses_are_sent_when_one_is_missing()
    {
        // RFC 6762, section 10.2: all of a name and a type go together.
        Start("192.0.2.1/24", "192.0.2.77/24");
        Assert.AreEqual(2, Ask1(Ask([("melody", DnsType.A)], known: [A("melody", "192.0.2.1")])).Records.Count(static record => record.StartsWith("Answer", StringComparison.Ordinal)));
        _network.Advance(1);
        _network.Take();
        _network.Send(Asker, 5353, Ask([("melody", DnsType.A)], known: [A("melody", "192.0.2.77"), A("melody", "192.0.2.1")]));
        _network.Advance(1);
        Assert.HasCount(1, _network.Take());
    }

    [TestMethod]
    public void Known_records_can_come_in_several_messages()
    {
        // RFC 6762, section 7.2
        Start("192.0.2.1/24");
        var question = Ask([(Type, DnsType.Ptr)], known: [Ptr(Type, "a._melody._tcp")], isTruncated: true);
        var more = Ask([], known: [Ptr(Type, "b._melody._tcp")], isTruncated: true);
        var last = Ask([], known: [s_pointer]);

        // Nothing more comes.
        var (delay, records) = Ask1(question);
        Assert.IsTrue(delay is >= 400 and <= 500, $"{delay} ms");
        Assert.AreEqual("Answer _melody._tcp.local Ptr 4500 lab-pc._melody._tcp.local", records[0]);

        // Each message begins the pause again.
        _network.Advance(1);
        _network.Take();
        _network.Send(Asker, 5353, question);
        _network.Advance(0.35);
        _network.Send(Asker, 5353, more);
        _network.Advance(0.35);
        _network.Send(Asker, 5353, more);
        var time = _network.Time.Now;
        _network.Advance(1);
        Assert.IsTrue((_network.Take()[^1].Time - time).TotalMilliseconds is >= 400 and <= 500);

        // The last one has our record.
        _network.Advance(1);
        _network.Take();
        _network.Send(Asker, 5353, question);
        _network.Advance(0.3);
        _network.Send(Asker, 5353, last);
        _network.Advance(2);
        Assert.HasCount(2, _network.Take());

        // But somebody else has asked too, and does not know it.
        _network.Send(Asker, 5353, question);
        _network.Advance(0.2);
        _network.Send("192.0.2.8", 5353, question);
        _network.Send(Asker, 5353, last);
        _network.Advance(2);
        Assert.HasCount(4, _network.Take());

        // Or the one who knows it is not the one who has asked.
        _network.Send(Asker, 5353, question);
        _network.Send("192.0.2.8", 5353, last);
        _network.Advance(2);
        Assert.HasCount(3, _network.Take());

        // What one knows says nothing about the next one, who only knows others.
        _network.Send(Asker, 5353, question);
        _network.Advance(0.1);
        _network.Send("192.0.2.8", 5353, Ask([(Type, DnsType.Ptr)], known: [s_pointer]));
        _network.Send(Asker, 5353, Ask([], known: [Ptr(Type, "b._melody._tcp")]));
        _network.Advance(2);
        Assert.HasCount(4, _network.Take());
    }

    [TestMethod]
    public void Asker_that_never_ends_gets_its_answer()
    {
        Start("192.0.2.1/24");
        var time = _network.Time.Now;
        _network.Send(Asker, 5353, Ask([(Type, DnsType.Ptr)], isTruncated: true));
        for (var i = 0; i < 100; i++)
        {
            _network.Advance(0.1);
            _network.Send(Asker, 5353, Ask([], known: [Ptr(Type, "b._melody._tcp")], isTruncated: true));
        }
        // Five seconds after the first pause
        Assert.IsLessThanOrEqualTo(5.5, (_network.Take().First(static message => message.Socket is not null).Time - time).TotalSeconds);
    }

    [TestMethod]
    public void Answer_that_another_one_gives_is_not_given_again()
    {
        // RFC 6762, section 7.4. All machines with such a service have the same answer here.
        for (var seed = 0; seed < 20; seed++)
        {
            var network = new TestNetwork(seed);
            for (var i = 1; i <= 20; i++) network.CreateMachine($"192.0.2.{i}/24").Announce($"melody-{i}", $"pc {i}");
            network.Advance(20);
            network.Take();
            network.Send("192.0.2.99", 5353, Ask("_services._dns-sd._udp", DnsType.Ptr));
            network.Advance(1);
            // Two can choose the same moment. Nobody answers after it.
            Assert.HasCount(1, network.Take()[1..].Select(static message => message.Time).ToHashSet());
        }
    }

    [TestMethod]
    [DataRow("_services._dns-sd._udp", Type, 4500, false)]
    [DataRow("_services._dns-sd._udp", Type, 4499, true, DisplayName = "The others would forget it earlier")]
    [DataRow(Type, Service, 4500, true, DisplayName = "Nobody else can say this about our service")]
    public void Answer_of_another_one_counts_when_it_is_as_good_as_ours(string name, string target, int ttl, bool isAnswered)
    {
        // RFC 6762, section 7.4
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Ask(name, DnsType.Ptr));
        _network.Send("192.0.2.8", 5353, Answer(Ptr(name, target, (uint)ttl)));
        _network.Advance(1);
        Assert.HasCount(isAnswered ? 3 : 2, _network.Take());
    }

    [TestMethod]
    public void Announcement_is_repeated_when_another_one_says_the_same()
    {
        // RFC 6762, section 8.3: at least two times
        const string types = "_services._dns-sd._udp";
        var (_, announcement) = _network.CreateMachine("192.0.2.1/24").Announce("melody");
        while (!announcement.IsAnnounced) _network.Advance(0.01);
        for (var i = 0; i < 50; i++)
        {
            _network.Send("192.0.2.8", 5353, Answer(Ptr(types, Type)));
            _network.Advance(0.1);
        }
        // The third one is not needed: the network got it from the other machine.
        Assert.AreEqual(2, _network.Take().Count(static message => message.Socket is not null && Records(message.Bytes).Contains($"Answer {types}.local Ptr 4500 {Type}.local")));
    }

    [TestMethod]
    [DataRow(4500, 4500, 0, DisplayName = "The same lifetime")]
    [DataRow(2249, 4500, 1, DisplayName = "The others would forget it too early")]
    [DataRow(0, 4500, 1, DisplayName = "Another one says goodbye for it")]
    public void Record_with_a_short_life_is_announced_again(int ttl, int expectedTtl, int count)
    {
        // RFC 6762, section 6.6
        Start("192.0.2.1/24");
        _network.Send(Asker, 5353, Answer(Ptr(Type, Service, (uint)ttl)));
        _network.Advance(2);
        var messages = _network.Take()[1..];
        Assert.HasCount(count, messages);
        var time = _network.Time.Now - TimeSpan.FromSeconds(2);
        if (count > 0)
        {
            Assert.AreEqual($"Answer _melody._tcp.local Ptr {expectedTtl} lab-pc._melody._tcp.local", Records(messages[0].Bytes)[0]);
            Assert.IsTrue((messages[0].Time - time).TotalMilliseconds is >= 20 and <= 120, "Other machines can have the record too");
        }

        _network.Send(Asker, 5353, Answer(Srv(Service, "melody", 7700, ttl == 0 ? 0 : (uint)ttl / 40)));
        _network.Advance(2);
        messages = _network.Take();
        Assert.HasCount(1 + count, messages);
        Assert.AreEqual(messages[0].Time, messages[^1].Time, "Only we have it, so there is no reason to wait");
    }

    // ---- Direct answers

    [TestMethod]
    public void Direct_answer_is_given_when_all_know_the_record()
    {
        // RFC 6762, section 5.4: within a quarter of its life, here 30 seconds
        Start("192.0.2.1/24");
        Assert.IsNotNull(AskDirect());
        _network.Advance(18);
        Assert.IsNotNull(AskDirect());
        _network.Advance(5);
        Assert.IsNull(AskDirect(), "It was sent long ago, so all get it");
        _network.Advance(5);
        Assert.IsNotNull(AskDirect());

        Sockets.Peer? AskDirect()
        {
            _network.Send(Asker, 5353, Ask("melody", DnsType.A, wantsUnicast: true, id: 77));
            _network.Advance(1);
            var messages = _network.Take();
            Assert.HasCount(2, messages);
            Assert.IsTrue(DnsMessage.TryRead(messages[1].Bytes, out var message));
            Assert.AreEqual(0, message.Id);
            Assert.AreEqual("Answer melody.local A 120 192.0.2.1", Records(messages[1].Bytes)[0]);
            return messages[1].Target;
        }
    }

    [TestMethod]
    public void Direct_answer_for_a_type_waits_too()
    {
        Start("192.0.2.1/24");
        var (delay, records) = Ask1(Ask(Type, DnsType.Ptr, wantsUnicast: true));
        Assert.IsTrue(delay is >= 20 and <= 120);
        Assert.HasCount(5, records);
    }

    [TestMethod]
    public void Direct_answer_after_a_long_question_is_given_when_all_know_the_record()
    {
        // RFC 6762, sections 5.4 and 7.2
        Start("192.0.2.1/24");
        var question = Ask([(Type, DnsType.Ptr)], wantsUnicast: true, isTruncated: true);
        Assert.IsNotNull(AskDirect());
        _network.Advance(1200);
        Assert.IsNull(AskDirect(), "It was sent longer ago than a quarter of its life");

        Sockets.Peer? AskDirect()
        {
            _network.Send(Asker, 5353, question);
            _network.Advance(1);
            var messages = _network.Take();
            Assert.HasCount(2, messages);
            return messages[1].Target;
        }
    }

    [TestMethod]
    public void Record_that_is_wanted_in_both_ways_goes_to_the_group()
    {
        Start("192.0.2.1/24");
        var question = new DnsMessageWriter(new byte[DnsMessage.MaxLength], 0);
        Assert.IsTrue(question.TryWriteQuestion(Name(Service).Bytes, DnsType.Srv, wantsUnicast: true));
        Assert.IsTrue(question.TryWriteQuestion(Name(Service).Bytes, DnsType.Any));
        _network.Send(Asker, 5353, question.Written);
        _network.Advance(1);
        Assert.IsNull(_network.Take()[1..].Single().Target);
    }

    [TestMethod]
    public void Asker_from_another_network_gets_no_direct_answer()
    {
        // RFC 6762, section 11
        Start("192.0.2.1/24");
        _network.Send("198.51.100.1", 5353, Ask("melody", DnsType.A, wantsUnicast: true));
        _network.Advance(1);
        var messages = _network.Take();
        Assert.HasCount(2, messages);
        Assert.IsNull(messages[1].Target);
        _network.Send("198.51.100.1", 5000, Ask("melody", DnsType.A));
        _network.Send("198.51.100.1", 5000, Ask(Type, DnsType.Ptr));
        _network.Advance(1);
        Assert.HasCount(2, _network.Take());
        _network.Advance(3600);
        _network.Send("198.51.100.1", 5000, Ask("melody", DnsType.A));
        _network.Advance(1);
        Assert.HasCount(1, _network.Take(), "It is no reason to tell the group again either");
    }

    [TestMethod]
    [DataRow("192.0.2.1/24", "192.0.2.255", true)]
    [DataRow("192.0.2.1/24", "192.0.3.0", false)]
    [DataRow("192.0.2.1/32", "192.0.2.2", false)]
    [DataRow("192.0.2.1/0", "203.0.113.1", true)]
    [DataRow("2001:db8::1/64", "2001:db8::ffff:1", true)]
    [DataRow("2001:db8::1/64", "2001:db8:0:1::1", false)]
    [DataRow("2001:db8::1/64", "fe80::9", true, DisplayName = "An address for one cable is always in it")]
    [DataRow("2001:db8::1/0", "2001:db9::1", true)]
    public void Network_of_a_card_is_known(string card, string source, bool isAnswered)
    {
        Start(card);
        _network.Send(source, 5000, Ask("melody", DnsType.Any));
        _network.Advance(1);
        Assert.HasCount(isAnswered ? 2 : 1, _network.Take());
    }

    // ---- Simple clients (RFC 6762, section 6.7)

    [TestMethod]
    public void Simple_client_gets_a_conventional_answer()
    {
        // The inspector checks: to the asker, with its number and question, without the cache-flush bit, and with a life of 10 seconds.
        Start("192.0.2.1/24", "fe80::1/64");
        _network.Send(Asker, 5000, Ask(Service, DnsType.Srv, id: 4711));
        _network.Advance(1);
        var messages = _network.Take();
        Assert.HasCount(2, messages);
        Assert.AreEqual(messages[0].Time, messages[1].Time);
        Assert.AreEqual("192.0.2.9 port 5000", messages[1].Target.ToString());
        Assert.IsTrue(DnsMessage.TryRead(messages[1].Bytes, out var message));
        Assert.AreEqual((4711, 0x8400), (message.Id, message.Flags));
        CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 10 melody.local 7700", "Additional lab-pc._melody._tcp.local Txt 10 |key=1f", "Additional melody.local A 10 192.0.2.1", "Additional melody.local Aaaa 10 fe80::1"], Records(messages[1].Bytes));
    }

    [TestMethod]
    public void Simple_client_waits_for_a_type_like_the_others()
    {
        Start("192.0.2.1/24");
        var (delay, records) = Ask1(Ask(Type, DnsType.Ptr), port: 5000);
        Assert.IsTrue(delay is >= 20 and <= 120);
        Assert.HasCount(5, records);
        Assert.IsTrue(records.All(static record => record.Contains(" 10 ", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Simple_client_hears_that_there_is_no_such_record()
    {
        // As a conventional server: no answer, and the reason behind it
        Start("192.0.2.1/24");
        CollectionAssert.AreEqual((string[])["Authority melody.local Nsec 10 A"], Ask1(Ask("melody", DnsType.Aaaa), port: 5000).Records);
    }

    [TestMethod]
    public void Simple_client_gets_no_more_than_it_can_read()
    {
        var network = _network;
        var (_, _) = network.CreateMachine("192.0.2.1/24").Announce("melody", text: [.. Enumerable.Range(0, 4).Select(static i => new MdnsTextEntry($"{i}", new string('x', 100)))]);
        network.Advance(10);
        network.Take();
        network.Send(Asker, 5000, Ask(Type, DnsType.Ptr));
        network.Advance(1);
        var answer = network.Take()[1].Bytes;
        Assert.IsLessThanOrEqualTo(512, answer.Length);
        Assert.IsFalse(Records(answer).Any(static record => record.Contains(" Txt ", StringComparison.Ordinal)));
        Assert.IsTrue(Records(answer).Any(static record => record.Contains(" A ", StringComparison.Ordinal)), "What comes after the long text still fits");
        // It gets the text when it asks for it.
        network.Send(Asker, 5000, Ask(Service, DnsType.Txt));
        network.Advance(1);
        Assert.HasCount(1, Records(network.Take()[1].Bytes));
    }

    [TestMethod]
    public void Simple_client_gets_many_services_in_several_messages()
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        for (var i = 0; i < 100; i++) responder.Add(new MdnsService($"service {i}", Type, 1000 + i));
        responder.Start();
        _network.Advance(10);
        _network.Take();
        _network.Send(Asker, 5000, Ask(Type, DnsType.Ptr, id: 5));
        _network.Advance(1);
        var answers = _network.Take()[1..];
        Assert.IsTrue(answers.Length is > 1 and < 6);
        Assert.HasCount(100, answers.SelectMany(static message => Records(message.Bytes)).Where(static record => record.StartsWith("Answer", StringComparison.Ordinal)).ToHashSet());
    }

    [TestMethod]
    public void Many_questions_of_a_simple_client_are_not_all_answered()
    {
        Start("192.0.2.1/24");
        var (_, records) = Ask1(Ask([.. Enumerable.Range(0, 10).Select(static i => ($"other-{i}", DnsType.A)), ("melody", DnsType.A)]), port: 5000, isAnswered: false);
        Assert.IsEmpty(records);
        (_, records) = Ask1(Ask([.. Enumerable.Range(0, 9).Select(static i => ($"other-{i}", DnsType.A)), ("melody", DnsType.A), (Service, DnsType.Srv)]), port: 5000);
        Assert.AreEqual(1, records.Count(static record => record.StartsWith("Answer", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Long_questions_of_a_simple_client_leave_room_for_the_answer()
    {
        // The answer repeats the questions, and still has to fit into one packet. The inspector checks it.
        MdnsTextEntry[] text = [.. Enumerable.Range(0, 5).Select(static i => new MdnsTextEntry($"{i}", new string('x', 245)))];
        _network.CreateMachine("192.0.2.1/24").Announce("melody", text: text);
        _network.Advance(10);
        var others = Enumerable.Range(0, 6).Select(static i => (string.Join('.', Enumerable.Repeat(new string((char)('a' + i), 54), 4)), DnsType.A)).ToArray();

        // Two of the long names fit, so what comes behind them is not answered.
        Assert.IsEmpty(Ask1(Ask([.. others[..3], ("melody", DnsType.A)]), port: 5000, isAnswered: false).Records);
        var (_, records) = Ask1(Ask([others[0], ("melody", DnsType.A), .. others[1..]]), port: 5000);
        Assert.AreEqual("Answer melody.local A 10 192.0.2.1", records[0]);

        // The text is too long to be sent with other questions. Alone, it fits.
        Assert.IsEmpty(Ask1(Ask([others[0], (Service, DnsType.Txt)]), port: 5000, isAnswered: false).Records);
        (_, records) = Ask1(Ask([others[0], (Service, DnsType.Txt), ("melody", DnsType.A)]), port: 5000);
        CollectionAssert.AreEqual((string[])["Answer melody.local A 10 192.0.2.1", "Additional melody.local Nsec 10 A"], records);
        Assert.HasCount(1, Ask1(Ask(Service, DnsType.Txt), port: 5000).Records);
    }

    [TestMethod]
    [DataRow(5000, "10.0.0.1/24", false, DisplayName = "The network of a simple client is gone")]
    [DataRow(5000, "10.0.0.1/24", true, DisplayName = "The same for the question for all types, which belongs to no service")]
    [DataRow(5353, "10.0.0.1/24", false, DisplayName = "The network of another machine is gone")]
    [DataRow(5000, "198.51.100.1/24", false, DisplayName = "The card is in another network")]
    [DataRow(5000, "198.51.100.1/24", true, DisplayName = "The card is in another network, and the question is for all types")]
    [DataRow(5000, "192.0.2.77/24", true, DisplayName = "The other network has the same numbers")]
    public void Answer_that_waits_does_not_leave_the_network(int port, string addresses, bool isForAllTypes)
    {
        // RFC 6762, section 11
        var machine = _network.CreateMachine("192.0.2.1/24", "10.0.0.1/24");
        machine.Announce("melody");
        _network.Advance(10);
        _network.Send(Asker, port, Ask(isForAllTypes ? "_services._dns-sd._udp" : Type, DnsType.Ptr, wantsUnicast: true));
        _network.Advance(0.005);
        _network.Take();
        machine.Plug("eth0", _network.Cable, addresses);
        _network.Advance(10);
        Assert.IsFalse(_network.Take().Any(static message => message.Target is not null));
    }

    [TestMethod]
    public void Addresses_of_a_name_go_together()
    {
        // Who gets a part of them could take it for all (RFC 6762, sections 6.2 and 10.2). The inspector checks it.
        MdnsTextEntry[] text = [.. Enumerable.Range(0, 5).Select(static i => new MdnsTextEntry($"{i}", new string('x', i < 4 ? 250 : 140)))];
        _network.CreateMachine("192.0.2.1/24", "192.0.2.2/24").Announce("melody", text: text);
        _network.Advance(10);
        _network.Take();
        _network.Send(Asker, 5353, Ask([(Service, DnsType.Txt), ("melody", DnsType.A)]));
        _network.Advance(1);
        var answers = _network.Take()[1..];
        Assert.HasCount(2, answers);
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.1", "Answer melody.local A 120 192.0.2.2"], Records(answers[1].Bytes)[..2]);
    }

    // ---- Windows, where direct messages arrive too

    [TestMethod]
    public void Question_that_comes_directly_is_answered()
    {
        // RFC 6762, section 5.5
        var machine = _network.CreateMachine(isWindows: true);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24");
        machine.Announce("melody");
        _network.Advance(10);
        _network.Take();
        _network.Send(Asker, 5353, Ask("melody", DnsType.A, wantsUnicast: true), target: "192.0.2.1");
        _network.Send(Asker, 5000, Ask("melody", DnsType.A), target: "192.0.2.1");
        _network.Advance(1);
        Assert.HasCount(4, _network.Take());
        // It could come from the other side of the world.
        _network.Send("198.51.100.1", 5353, Ask("melody", DnsType.A), target: "192.0.2.1");
        _network.Send("198.51.100.1", 5000, Ask("melody", DnsType.A), target: "192.0.2.1");
        _network.Send("198.51.100.1", 5353, Answer(A("melody", "198.51.100.1")), target: "192.0.2.1");
        _network.Advance(10);
        Assert.HasCount(3, _network.Take());
    }

    private void Start(params string[] addresses)
    {
        _network.CreateMachine(addresses).Announce("melody", text: new MdnsTextEntry("key", "1f"));
        _network.Advance(10);
        _network.Take();
    }

    /// <summary>Asks, and gets the only answer with its delay in milliseconds.</summary>
    private (double Delay, string[] Records) Ask1(byte[] question, int port = 5353, bool isAnswered = true)
    {
        _network.Take();
        _network.Send(Asker, port, question);
        _network.Advance(1);
        var messages = _network.Take();
        Assert.HasCount(isAnswered ? 2 : 1, messages);
        if (!isAnswered) return (0, []);
        Assert.AreEqual(port != 5353, messages[1].Target is not null && messages[1].Target!.Value.Port != 5353);
        return ((messages[1].Time - messages[0].Time).TotalMilliseconds, Records(messages[1].Bytes));
    }
}
