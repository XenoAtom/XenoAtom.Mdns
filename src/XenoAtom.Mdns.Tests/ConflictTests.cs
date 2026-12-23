// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Protocol;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>Two machines want the same name (RFC 6762, sections 8.1, 8.2 and 9).</summary>
[TestClass]
public class ConflictTests
{
    [TestMethod]
    public void Name_that_is_taken_becomes_the_next_one()
    {
        var network = new TestNetwork();
        var (firstResponder, first) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(10);
        var (secondResponder, second) = network.CreateMachine("192.0.2.2/24").Announce("melody");
        network.Advance(10);
        var (thirdResponder, third) = network.CreateMachine("192.0.2.3/24").Announce("melody");
        network.Advance(10);
        Assert.AreEqual(("melody", "lab-pc"), (firstResponder.HostName, first.Name));
        Assert.AreEqual(("melody-2", "lab-pc (2)"), (secondResponder.HostName, second.Name));
        Assert.AreEqual(("melody-3", "lab-pc (3)"), (thirdResponder.HostName, third.Name));
        Assert.IsTrue(first.IsAnnounced && second.IsAnnounced && third.IsAnnounced);
        // The service points to the name that the machine has now.
        network.Take();
        network.Send("192.0.2.9", 5353, Ask("lab-pc (3)._melody._tcp", DnsType.Srv));
        network.Advance(1);
        CollectionAssert.AreEqual((string[])["Answer lab-pc (3)._melody._tcp.local Srv 120 melody-3.local 7700", "Additional lab-pc (3)._melody._tcp.local Txt 4500 -", "Additional melody-3.local A 120 192.0.2.3", "Additional melody-3.local Nsec 120 A"], Records(network.Take()[1].Bytes));
    }

    [TestMethod]
    public void Machine_that_starts_with_the_same_name_hears_it_before_its_second_question()
    {
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(10);
        network.Take();
        network.CreateMachine("192.0.2.2/24").Announce("melody-b");
        network.Advance(0.25);
        var messages = network.Take();
        Assert.HasCount(3, messages);
        Assert.AreEqual(messages[0].Time, messages[1].Time, "The name is defended at once");
        CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 120 melody.local 7700", "Answer lab-pc._melody._tcp.local Txt 4500 -"], Records(messages[1].Bytes)[..2]);
        Assert.AreEqual(messages[0].Time, messages[2].Time, "The next name is asked for at once");
        CollectionAssert.AreEqual((string[])["Authority lab-pc (2)._melody._tcp.local Txt 4500 -", "Authority lab-pc (2)._melody._tcp.local Srv 120 melody-b.local 7700"], Records(messages[2].Bytes));
    }

    [TestMethod]
    [DataRow((int)DnsSection.Answer)]
    [DataRow((int)DnsSection.Authority)]
    [DataRow((int)DnsSection.Additional)]
    public void Any_record_with_the_name_is_a_conflict(int section)
    {
        // RFC 6762, section 8.1: of any type, here HINFO. And section 9: in any section.
        var network = new TestNetwork();
        var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(0.3);
        var writer = new DnsMessageWriter(new byte[500], Response);
        Assert.IsTrue(writer.TryWriteRecord((DnsSection)section, new DnsRecord(Name("MELODY"), (DnsType)13, 120, [0, 0]), 120));
        network.Send("192.0.2.9", 5353, writer.Written);
        network.Advance(5);
        Assert.AreEqual("melody-2", responder.HostName);
        Assert.AreEqual("lab-pc", announcement.Name);
    }

    [TestMethod]
    public void Goodbye_is_no_conflict()
    {
        var network = new TestNetwork();
        var (responder, _) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(0.3);
        network.Send("192.0.2.9", 5353, Answer(A("melody", "192.0.2.9", ttl: 0)));
        network.Advance(5);
        network.Send("192.0.2.9", 5353, Answer(A("melody", "192.0.2.9", ttl: 0)));
        network.Advance(5);
        Assert.AreEqual("melody", responder.HostName);
    }

    [TestMethod]
    public void Answer_from_another_port_is_no_conflict()
    {
        // RFC 6762, section 6
        var network = new TestNetwork();
        var (responder, _) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(0.3);
        network.Send("192.0.2.9", 5354, Answer(A("melody", "192.0.2.9")));
        network.Advance(5);
        Assert.AreEqual("melody", responder.HostName);
    }

    [TestMethod]
    public void Two_machines_that_start_at_the_same_moment_get_two_names()
    {
        for (var seed = 0; seed < 100; seed++)
        {
            var network = new TestNetwork(seed) { IsRecording = false };
            var (firstResponder, first) = network.CreateMachine("192.0.2.1/24", "fe80::1/64").Announce("melody", port: 1);
            var (secondResponder, second) = network.CreateMachine("192.0.2.2/24", "fe80::2/64").Announce("melody", port: 2);
            network.Advance(10);
            CollectionAssert.AreEquivalent((string[])["melody", "melody-2"], (string[])[firstResponder.HostName, secondResponder.HostName], $"Seed {seed}");
            CollectionAssert.AreEquivalent((string[])["lab-pc", "lab-pc (2)"], (string[])[first.Name, second.Name], $"Seed {seed}");
            Assert.IsTrue(first.IsAnnounced && second.IsAnnounced, $"Seed {seed}");
        }
    }

    // ---- RFC 6762, section 8.2

    [TestMethod]
    public void Question_from_another_port_does_not_take_the_name()
    {
        // Only a responder can have a name, and it uses the port 5353 (RFC 6762, section 6).
        var network = new TestNetwork();
        var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(0.3);
        for (var i = 0; i < 20; i++)
        {
            network.Send("192.0.2.9", 5000, Ask([("melody", DnsType.Any)], wanted: [A("melody", "192.0.2.200")]));
            network.Advance(0.1);
        }
        Assert.AreEqual("melody", responder.HostName);
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    [DataRow(10, false, DisplayName = "It asks for the same name again")]
    [DataRow(10, true, DisplayName = "It takes another name")]
    [DataRow(1.5, false, DisplayName = "It asks for the same name again, while it is announced")]
    [DataRow(1.5, true, DisplayName = "It takes another name, while it is announced")]
    public void Service_does_not_point_to_a_machine_whose_name_is_not_ours(double time, bool isRenamed)
    {
        // RFC 6762, section 8.1
        const string service = "lab-pc._melody._tcp";
        var network = new TestNetwork();
        var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(time);
        network.Send("192.0.2.9", 5353, Answer(A("melody", "192.0.2.9")));
        network.Advance(0.01);
        if (isRenamed)
        {
            network.Advance(0.3);
            network.Send("192.0.2.9", 5353, Answer(A("melody", "192.0.2.9")));
            network.Advance(0.01);
        }
        Assert.IsFalse(announcement.IsAnnounced);
        network.Take();
        for (var i = 0; !announcement.IsAnnounced; i++)
        {
            Assert.IsLessThan(100, i);
            if (time == 10) network.Send("192.0.2.9", i % 2 == 0 ? 5353 : 5000, i % 4 < 2 ? Ask(service, DnsType.Srv) : Ask("_melody._tcp", DnsType.Ptr));
            network.Advance(0.02);
            if (announcement.IsAnnounced) break;
            var records = network.Take().Where(static message => message.Socket is not null).SelectMany(static message => Records(message.Bytes));
            Assert.IsFalse(records.Any(static record => !record.StartsWith("Authority", StringComparison.Ordinal) && record.Contains(" Srv ", StringComparison.Ordinal)));
        }
        Assert.AreEqual(isRenamed ? "melody-2" : "melody", responder.HostName);
        network.Send("192.0.2.9", 5000, Ask(service, DnsType.Srv));
        network.Advance(0.01);
        Assert.StartsWith($"Answer lab-pc._melody._tcp.local Srv 10 {responder.HostName}.local 7700", Records(network.Take()[^1].Bytes)[0]);
    }

    [TestMethod]
    [DataRow("192.0.2.2", 1, DisplayName = "The other address is greater, so the other one wins")]
    [DataRow("192.0.2.0", 0, DisplayName = "Ours is greater")]
    [DataRow("192.0.2.200", 1, DisplayName = "Bytes have no sign")]
    public void One_of_two_questions_wins(string other, int waits)
    {
        var network = new TestNetwork();
        var (responder, _) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(0.3);
        network.Send("192.0.2.9", 5353, Ask([("melody", DnsType.Any)], wanted: [A("melody", other)]));
        network.Advance(10);
        // The other one never comes back, as with an old message that an access point has kept. So the name is ours in the end.
        Assert.AreEqual("melody", responder.HostName);
        var questions = network.Take().Where(static message => message.Socket is not null && Records(message.Bytes)[0].StartsWith("Authority melody", StringComparison.Ordinal)).Select(static message => message.Time).ToArray();
        if (waits == 0)
        {
            Assert.HasCount(3, questions);
            return;
        }
        // "waiting one second, and then begins probing for this record again"
        var pause = Array.FindIndex(questions, time => time > TimeSpan.FromSeconds(0.3));
        Assert.HasCount(pause + 3, questions);
        Assert.AreEqual(TimeSpan.FromSeconds(1.3), questions[pause]);
    }

    [TestMethod]
    [DataRow("192.0.2.5 192.0.2.6", false)]
    [DataRow("192.0.2.5 192.0.2.8", true)]
    [DataRow("192.0.2.5 192.0.2.7 192.0.2.8", true)]
    [DataRow("192.0.2.5 192.0.2.7", false, DisplayName = "It is another card of this machine")]
    [DataRow("192.0.2.7", false, DisplayName = "The same with a part of the addresses")]
    public void Address_of_ours_in_the_question_of_another_machine_counts_too(string other, bool waits)
    {
        // Both sides compare the same records, or both of them could win.
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.5/24", "192.0.2.7/24").Announce("melody");
        network.Advance(0.3);
        network.Take();
        network.Send("192.0.2.5", 5353, Ask([("melody", DnsType.Any)], wanted: [.. other.Split(' ').Select(static address => A("melody", address))]));
        network.Advance(0.9);
        // One that has lost says nothing about the name for a second.
        Assert.AreEqual(waits, !network.Take().Any(static message => message.Socket is not null && Records(message.Bytes).Any(static record => record.Contains(" melody.local A ", StringComparison.Ordinal))));
    }

    [TestMethod]
    public void Records_are_compared_as_in_the_standard()
    {
        // The example of the standard
        AssertOrder(-1, [A("MyPrinter", "169.254.99.200")], [A("MyPrinter", "169.254.200.50")]);
        AssertOrder(1, [A("MyPrinter", "169.254.200.50")], [A("MyPrinter", "169.254.99.200")]);
        // The type is more important than the data: TXT (16) comes before SRV (33).
        AssertOrder(0, [Txt("x", "a"), Srv("x", "h", 1)], [Srv("x", "h", 1), Txt("x", "a")]);
        AssertOrder(-1, [Txt("x", "a"), Srv("x", "h", 9)], [Srv("x", "h", 1), Txt("x", "b")]);
        AssertOrder(-1, [Txt("x", "a"), Srv("x", "h", 1)], [Srv("x", "h", 2), Txt("x", "a")]);
        // The one with more records wins, and the one with more data.
        AssertOrder(-1, [Txt("x", "a")], [Srv("x", "h", 1), Txt("x", "a")]);
        AssertOrder(1, [Txt("x", "a"), Srv("x", "h", 1)], [Txt("x", "a")]);
        AssertOrder(1, [new DnsRecord(Name("x"), DnsType.Txt, 1, [1, 2])], [new DnsRecord(Name("x"), DnsType.Txt, 1, [1])]);
        // Bytes have no sign.
        AssertOrder(-1, [new DnsRecord(Name("x"), DnsType.Txt, 1, [127])], [new DnsRecord(Name("x"), DnsType.Txt, 1, [128])]);
        // The class is the most important.
        Assert.IsLessThan(0, ProbeOrder.CompareAll([Srv("x", "h", 1)], [((ushort)3, A("x", "0.0.0.1"))]));
        Assert.IsGreaterThan(0, ProbeOrder.CompareAll([A("x", "0.0.0.1")], [((ushort)0, Srv("x", "h", 1))]));

        static void AssertOrder(int expected, DnsRecord[] own, DnsRecord[] other)
            => Assert.AreEqual(expected, Math.Sign(ProbeOrder.CompareAll(own, [.. other.Select(static record => (DnsClass.Internet, record))])));
    }

    [TestMethod]
    public void Same_records_are_no_conflict()
    {
        // RFC 6762, section 8.2.1: two that say the same can both do it, for example two programs of one machine.
        var network = new TestNetwork();
        var machine = network.CreateMachine("192.0.2.1/24", "fe80::1/64");
        var (first, _) = machine.Announce("melody", "first");
        var (second, _) = machine.Announce("melody", "second");
        network.Advance(10);
        var (third, _) = machine.Announce("melody", "third");
        network.Advance(10);
        Assert.AreEqual(("melody", "melody", "melody"), (first.HostName, second.HostName, third.HostName));
    }

    [TestMethod]
    public void One_who_always_wins_and_never_takes_the_name_does_not_stop_us()
    {
        var network = new TestNetwork();
        var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Sent += message =>
        {
            if (message.Socket is not null && DnsMessage.TryRead(message.Bytes, out var read) && !read.IsResponse) network.Send("192.0.2.9", 5353, Ask([("lab-pc._melody._tcp", DnsType.Any)], wanted: [Srv("lab-pc._melody._tcp", "zzz", 65535), Srv("lab-pc._melody._tcp", "zzz", 65534)]));
        };
        network.Advance(20);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual("melody", responder.HostName);
        Assert.AreEqual("lab-pc (2)", announcement.Name);
    }

    // ---- RFC 6762, section 9

    [TestMethod]
    public void Two_networks_are_connected_and_both_have_the_name()
    {
        for (var seed = 0; seed < 30; seed++)
        {
            var network = new TestNetwork(seed);
            var other = network.CreateCable();
            var (firstResponder, first) = network.CreateMachine("192.0.2.1/24").Announce("melody", port: 1);
            var secondMachine = network.CreateMachine();
            secondMachine.Plug("eth0", other, "192.0.2.2/24");
            var (secondResponder, second) = secondMachine.Announce("melody", port: 2);
            network.Advance(10);
            Assert.AreEqual(("lab-pc", "lab-pc", "melody", "melody"), (first.Name, second.Name, firstResponder.HostName, secondResponder.HostName));

            network.Cable.Bridges.Add(other);
            other.Bridges.Add(network.Cable);
            network.Send("192.0.2.9", 5353, Ask("_melody._tcp", DnsType.Ptr));
            network.Advance(10);
            CollectionAssert.AreEquivalent((string[])["lab-pc", "lab-pc (2)"], (string[])[first.Name, second.Name]);
            CollectionAssert.AreEquivalent((string[])["melody", "melody-2"], (string[])[firstResponder.HostName, secondResponder.HostName]);
            Assert.IsTrue(first.IsAnnounced && second.IsAnnounced);
        }
    }

    [TestMethod]
    public void Two_networks_are_connected_and_only_simple_clients_ask()
    {
        // The browser of this library is one. The answers to it are direct, and nobody else hears them.
        var network = new TestNetwork();
        var other = network.CreateCable();
        var (_, first) = network.CreateMachine("192.0.2.1/24").Announce("melody-1");
        var secondMachine = network.CreateMachine();
        secondMachine.Plug("eth0", other, "192.0.2.2/24");
        var (_, second) = secondMachine.Announce("melody-2");
        network.Advance(10);
        network.Cable.Bridges.Add(other);
        other.Bridges.Add(network.Cable);
        for (var i = 0; i < 32; i++)
        {
            network.Send("192.0.2.9", 5000, Ask("_melody._tcp", DnsType.Ptr));
            network.Advance(10);
        }
        CollectionAssert.AreEquivalent((string[])["lab-pc", "lab-pc (2)"], (string[])[first.Name, second.Name]);
    }

    [TestMethod]
    public void Name_that_nobody_else_wants_is_kept_after_a_conflict()
    {
        var network = new TestNetwork();
        var (_, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(10);
        network.Take();
        network.Send("192.0.2.9", 5353, Answer(Srv("lab-pc._melody._tcp", "other", 1)));
        Assert.IsTrue(announcement.IsAnnounced);
        network.Advance(0.5);
        Assert.IsFalse(announcement.IsAnnounced);
        network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual("lab-pc", announcement.Name);
        Assert.HasCount(1 + 3 + 3, network.Take(), "The question of the test, three questions and three announcements");
    }

    [TestMethod]
    [DataRow("lab-pc._melody._tcp", (int)DnsType.Txt)]
    [DataRow("melody", (int)DnsType.A)]
    [DataRow("melody", (int)DnsType.Aaaa, DisplayName = "We have no such record, and have said so")]
    public void Other_data_for_our_name_is_a_conflict(string name, int type)
    {
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(10);
        network.Take();
        network.Send("192.0.2.9", 5353, Answer(new DnsRecord(Name(name), (DnsType)type, 120, new byte[(DnsType)type == DnsType.Aaaa ? 16 : 4])));
        network.Advance(10);
        Assert.HasCount(1 + 3 + 3, network.Take());
    }

    [TestMethod]
    public void Our_records_from_another_one_are_no_conflict()
    {
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.1/24").Announce("melody");
        network.Advance(10);
        network.Take();
        network.Send("192.0.2.9", 5353, Answer(Srv("LAB-PC._melody._tcp", "Melody", 7700), A("melody", "192.0.2.1"), new DnsRecord(Name("melody"), (DnsType)13, 120, [0, 0])));
        network.Advance(10);
        Assert.HasCount(1, network.Take());
    }

    [TestMethod]
    public void Own_message_that_comes_back_late_is_no_conflict()
    {
        // RFC 6762, section 8.2: "stale probe packets sent moments ago by this host itself, before some configuration change, which may be echoed back"
        var network = new TestNetwork();
        var (_, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody", text: new MdnsTextEntry("a", "z"));
        network.Advance(10);
        var old = network.Take();
        announcement.SetText([new("a", "b")]);
        network.Advance(10);
        network.Take();
        foreach (var message in old) network.Cable.Send(message with { Socket = null });
        network.Advance(10);
        Assert.HasCount(old.Length, network.Take());
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual("lab-pc", announcement.Name);
    }

    [TestMethod]
    public void After_many_conflicts_the_questions_become_rare()
    {
        // RFC 6762, section 8.1: "If fifteen conflicts occur within any ten-second period, then the host MUST wait at least five seconds before each successive additional probe attempt."
        var network = new TestNetwork();
        var machine = network.CreateMachine("192.0.2.1/24");
        var (responder, announcement) = machine.Announce("melody");
        var enabled = true;
        List<TimeSpan> questions = [];
        network.Sent += message =>
        {
            // Somebody claims every name.
            if (!enabled || message.Socket is null || !DnsMessage.TryRead(message.Bytes, out var read) || read.IsResponse) return;
            foreach (var question in read.Questions)
            {
                if (!question.Name.ToString().Contains("_melody", StringComparison.Ordinal)) continue;
                questions.Add(network.Time.Now);
                network.Cable.Send(new WireMessage(network.Time.Now, network.Cable, null, Sockets.Peer.Create(System.Net.IPAddress.Parse("192.0.2.9"), 5353), null, Answer(DnsRecord.CreateService(question.Name.ToName(), 120, 1, Name("other")))));
            }
        };
        network.Advance(59);
        Assert.IsNull(responder.Problem);
        network.Advance(20);
        Assert.IsFalse(announcement.IsAnnounced);
        Assert.IsNotNull(responder.Problem);
        Assert.Contains("'lab-pc'", responder.Problem);
        Assert.Contains($"'{announcement.Name}'", responder.Problem);
        Assert.IsLessThan(35, questions.Count);
        for (var i = 15; i < questions.Count; i++) Assert.IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(5), questions[i] - questions[i - 1]);

        // The first free name is taken, and all is well.
        enabled = false;
        network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsNull(responder.Problem);
        Assert.Contains("lab-pc (", announcement.Name);
        var other = responder.Add(new MdnsService("other", "_melody._tcp", 1));
        network.Advance(1.1);
        Assert.IsTrue(other.IsAnnounced, "There is no reason to be slow any more");
    }

    [TestMethod]
    public void Names_that_are_disputed_again_and_again_are_asked_for_rarely()
    {
        // The same for names that were ours already
        var network = new TestNetwork();
        var responder = network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        for (var i = 0; i < 5; i++) responder.Add(new MdnsService($"service {i}", "_melody._tcp", 7700 + i));
        responder.Start();
        List<TimeSpan> questions = [];
        network.Sent += message =>
        {
            if (message.Socket is null || !DnsMessage.TryRead(message.Bytes, out var read)) return;
            if (!read.IsResponse && (questions.Count == 0 || network.Time.Now - questions[^1] > TimeSpan.FromSeconds(0.6))) questions.Add(network.Time.Now);
            if (!read.IsResponse) return;
            DnsRecord[] others = [.. Records(message.Bytes).Where(static record => record.StartsWith("Answer", StringComparison.Ordinal) && record.Contains(" Srv ", StringComparison.Ordinal)).Select(static record => Srv(record[7..record.IndexOf(".local", StringComparison.Ordinal)], "other", 1))];
            if (others.Length > 0) network.Time.Plan(TimeSpan.FromMilliseconds(100), () => network.Send("192.0.2.66", 5353, Answer(others)));
        };
        network.Advance(60);
        var pauses = questions.Zip(questions[1..]).Select(static pair => (pair.Second - pair.First).TotalSeconds).ToArray();
        Assert.IsGreaterThan(3, pauses.Count(static pause => pause >= 5), string.Join(' ', pauses));
        Assert.IsLessThan(30, questions.Count, string.Join(' ', pauses));
    }

    [TestMethod]
    public void Conflict_on_one_card_changes_the_name_on_all()
    {
        var network = new TestNetwork();
        var office = network.CreateCable();
        var officeMachine = network.CreateMachine();
        officeMachine.Plug("eth0", office, "198.51.100.9/24");
        var machine = network.CreateMachine("192.0.2.1/24");
        var (_, announcement) = machine.Announce("melody");
        network.Advance(10);
        officeMachine.Announce("other");
        network.Advance(10);
        network.Take();

        machine.Plug("eth1", office, "198.51.100.1/24");
        network.Advance(10);
        Assert.AreEqual("lab-pc (2)", announcement.Name);
        var messages = network.Take();
        var goodbyes = messages.Where(static message => Records(message.Bytes).Any(static record => record.Contains(" 0 ", StringComparison.Ordinal))).ToArray();
        // The old name was only ours where we had it. On the other card it belongs to the other machine.
        Assert.HasCount(2, goodbyes);
        Assert.IsTrue(goodbyes.All(message => message.Cable == network.Cable));
        CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 0 melody.local 7700", "Answer lab-pc._melody._tcp.local Txt 0 -", "Answer _melody._tcp.local Ptr 0 lab-pc._melody._tcp.local"], Records(goodbyes[0].Bytes));
    }

    [TestMethod]
    [DataRow("lab-pc", 2, false, "lab-pc (2)")]
    [DataRow("lab-pc", 12, false, "lab-pc (12)")]
    [DataRow("lab-pc (2)", 2, false, "lab-pc (3)", DisplayName = "The program has kept the name")]
    [DataRow("lab-pc (2)", 3, false, "lab-pc (4)")]
    [DataRow("lab-pc (x)", 2, false, "lab-pc (x) (2)")]
    [DataRow("lab-pc (-1)", 2, false, "lab-pc (-1) (2)")]
    [DataRow("lab-pc (99999999999)", 2, false, "lab-pc (99999999999) (2)")]
    [DataRow("lab-pc (2147483647)", 2, false, "lab-pc (2147483647) (2)")]
    [DataRow(" (2)", 2, false, " (2) (2)")]
    [DataRow("melody", 2, true, "melody-2")]
    [DataRow("node-7", 2, true, "node-7-2")]
    [DataRow("123456789012345678901234567890123456789012345678901234567890123", 2, false, "12345678901234567890123456789012345678901234567890123456789 (2)")]
    [DataRow("ééééééééééééééééééééééééééééééé", 2, false, "ééééééééééééééééééééééééééééé (2)", DisplayName = "No half character")]
    [DataRow("a😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀", 2, false, "a😀😀😀😀😀😀😀😀😀😀😀😀😀😀 (2)")]
    public void Number_is_added(string label, int number, bool isMachine, string expected) => Assert.AreEqual(expected, Claim.AddNumber(label, number, isMachine));

    [TestMethod]
    public void Free_name_is_found_soon_when_very_many_are_taken()
    {
        // With steps of one, the last machine of a large network would ask for 10,000 names, and wait for 5 seconds before each of them.
        var claim = new Claim("melody", DnsName.Local, null);
        HashSet<DnsName> taken = [.. Enumerable.Range(2, 10_000).Select(static number => DnsName.Create($"melody-{number}", DnsName.Local))];
        var attempts = 0;
        claim.Rename(new Random(1), name => ++attempts < 10_000 && taken.Contains(name));
        Assert.IsLessThan(40, attempts);
        Assert.DoesNotContain(claim.Name, taken);
    }

    [TestMethod]
    public void Next_name_is_not_the_one_of_another_service()
    {
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.1/24").Announce("melody-1");
        network.Advance(10);
        var responder = network.CreateMachine("192.0.2.2/24").CreateResponder("melody-2");
        var second = responder.Add(new MdnsService("lab-pc (2)", "_melody._tcp", 2));
        var first = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 1));
        responder.Start();
        network.Advance(10);
        Assert.AreEqual(("lab-pc (3)", "lab-pc (2)"), (first.Name, second.Name));
    }
}
