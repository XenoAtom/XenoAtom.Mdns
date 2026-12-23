// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Protocol;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>What strangers in the network try with a responder: they flood it, use it against others, or take all names.</summary>
[TestClass]
public class HostileTests
{
    private const string Service = "lab-pc._melody._tcp";

    private readonly TestNetwork _network = new();

    [TestMethod]
    public void Flood_of_one_asker_gets_few_answers()
    {
        Start(1);
        var received = 0L;
        for (var i = 0; i < 20_000; i++)
        {
            var question = Ask(Service, DnsType.Srv, id: (ushort)i);
            received += question.Length;
            _network.Send("192.0.2.9", 5000, question);
            if (i % 10 == 9) _network.Advance(0.001);
        }
        var answers = _network.Take().Where(static message => message.Socket is not null).ToArray();
        // 50 at once, and then 20 in each of the 2 seconds
        Assert.IsTrue(answers.Length is > 80 and <= 91, $"{answers.Length} answers");
        Assert.IsLessThan(received / 50, answers.Sum(static message => message.Bytes.Length));

        // The others still get theirs.
        for (var i = 10; i < 20; i++) _network.Send($"192.0.2.{i}", 5000, Ask(Service, DnsType.Srv));
        _network.Advance(0.01);
        Assert.HasCount(10, _network.Take().Where(static message => message.Socket is not null).Select(static message => message.Target).ToHashSet());
    }

    [TestMethod]
    public void Flood_with_invented_askers_has_a_limit()
    {
        // Who invents the source sends the answers to somebody else. All sources together get 200 at once, and 100 in each second.
        Start(100);
        long received = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var question = i % 2 == 0 ? Ask("_melody._tcp", DnsType.Ptr, id: (ushort)i) : Ask("melody", DnsType.A, wantsUnicast: true);
            received += question.Length;
            _network.Send($"192.0.{2 + i % 100}.{1 + i % 199}", i % 2 == 0 ? 1024 + i % 60000 : 5353, question);
            if (i % 10 == 9) _network.Advance(0.001);
        }
        _network.Advance(1);
        var answers = _network.Take().Where(static message => message.Socket is not null).ToArray();
        Assert.IsLessThanOrEqualTo(200 + 100 * 3, answers.Count(static message => message.Target is not null));
        Assert.IsLessThan(received, answers.Sum(static message => message.Bytes.Length), "It is no amplifier, even with 100 services");
        Assert.IsLessThan(40, answers.Count(static message => message.Target is null), "The inspector checks that the group gets each record once in a second");
    }

    [TestMethod]
    [DoNotParallelize] // It measures the memory of the process.
    public void Flood_leaves_nothing_behind()
    {
        // Each of these messages promises more to come, so the answer would wait.
        var socket = Start(1);
        var question = Ask([("_melody._tcp", DnsType.Ptr)], known: [Ptr("_melody._tcp", "other._melody._tcp")], isTruncated: true);
        Flood();
        _network.Take();
        var before = GC.GetTotalMemory(forceFullCollection: true);
        for (var i = 0; i < 20; i++) Flood();
        _network.Advance(10);
        _network.Take();
        Assert.IsLessThan(200_000, GC.GetTotalMemory(forceFullCollection: true) - before);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
        Assert.AreEqual(1, _network.Cable.Sockets.Count);

        void Flood()
        {
            for (var i = 0; i < 5000; i++)
            {
                socket.Receive(new WireMessage(default, _network.Cable, null, Sockets.Peer.Create(new System.Net.IPAddress([192, 0, (byte)(2 + i % 200), (byte)i]), 5353), null, question));
            }
            _network.Advance(1);
        }
    }

    [TestMethod]
    public void What_does_not_concern_us_needs_no_memory()
    {
        var socket = Start(3);
        var source = Sockets.Peer.Create(System.Net.IPAddress.Parse("192.0.2.9"), 5353);
        var client = source with { Port = 5000 };
        byte[][] messages =
        [
            Ask("_http._tcp", DnsType.Ptr),
            Ask([("_ipp._tcp", DnsType.Ptr), ("other", DnsType.A)], known: [Ptr("_ipp._tcp", "printer._ipp._tcp")]),
            Ask([("other._http._tcp", DnsType.Any)], wanted: [Srv("other._http._tcp", "other", 80)]),
            Answer(Ptr("_http._tcp", "other._http._tcp"), Srv("other._http._tcp", "other", 80), Txt("other._http._tcp", "a=1"), A("other", "192.0.2.9")),
            // Ours, but there is nothing to do.
            Answer(Ptr("_melody._tcp", Service), Srv(Service, "melody", 7000)),
            Answer(Ptr("_melody._tcp", "other._melody._tcp")),
            Ask([("_melody._tcp", DnsType.Ptr)], known: [.. Enumerable.Range(0, 3).Select(static i => Ptr("_melody._tcp", $"service {i}._melody._tcp"))]),
            [1, 2, 3],
        ];
        foreach (var message in messages) Receive(message);
        for (var i = 0; i < 1000; i++)
        {
            foreach (var message in messages) Assert.AreEqual(0, Allocations.Measure(message, Receive), Format(message));
        }
        Assert.AreEqual(0, _network.Time.ActiveTimers);
        Assert.IsEmpty(_network.Take());

        void Receive(ReadOnlySpan<byte> message)
        {
            socket.Handler(message, source);
            if (message.Length > 3 && (message[2] & 0x80) == 0 && message[7] == 0) socket.Handler(message, client);
        }
    }

    [TestMethod]
    public void Long_list_of_what_an_asker_knows_does_not_cost_much_time()
    {
        // Each name goes over 120 pointers, and is compared with 50 services in 64 answers that wait for more.
        var socket = Start(50);
        var source = Sockets.Peer.Create(System.Net.IPAddress.Parse("192.0.2.9"), 5353);
        for (var i = 0; i < 64; i++) socket.Handler(Ask([("_melody._tcp", DnsType.Ptr)], isTruncated: true), source);
        var known = CreateKnown();
        Assert.IsTrue(DnsMessage.TryRead(known, out var message));
        Assert.AreEqual(500, message.AnswerCount);
        var times = new List<TimeSpan>();
        for (var i = 0; i < 10; i++)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            socket.Handler(known, source);
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start));
        }
        // It was 2 seconds, and is less than 2 ms now. The fastest one counts, because other programs use the processors too.
        Assert.IsLessThan(TimeSpan.FromMilliseconds(100), times.Min());

        static byte[] CreateKnown()
        {
            // The type, and 120 pointers from one to the next in the data of an unknown record
            var bytes = new List<byte>(new byte[DnsMessage.HeaderLength]);
            (bytes[2], bytes[6], bytes[7]) = (2, 500 >> 8, 500 & 0xFF);
            var type = bytes.Count;
            bytes.AddRange(Name("_melody._tcp").Bytes);
            bytes.AddRange([0, 13, 0, 1, 0, 0, 0, 0, 0, 240]);
            var last = type;
            for (var i = 0; i < 120; i++)
            {
                bytes.AddRange([(byte)(0xC0 | (last >> 8)), (byte)last]);
                last = bytes.Count - 2;
            }
            for (var i = 1; i < 500; i++)
            {
                bytes.AddRange([0xC0, (byte)type, 0, 12, 0, 1, 0, 0, 0x11, 0x94, 0, 4, 1, (byte)'x', (byte)(0xC0 | (last >> 8)), (byte)last]);
            }
            return [.. bytes];
        }
    }

    [TestMethod]
    public void One_who_claims_every_name_does_not_stop_us()
    {
        // A denial of service that nobody can prevent in mDNS (RFC 6762, section 21). It must not do more harm than that: no error, and no flood of our questions.
        var (responder, announcement) = _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Sent += Claim;
        _network.Advance(3600);
        Assert.IsFalse(announcement.IsAnnounced);
        Assert.StartsWith("Other machines have the name ", responder.Problem);
        var questions = _network.Take().Count(static message => message.Socket is not null);
        Assert.IsTrue(questions is > 500 and < 1500, $"{questions} questions in an hour");

        // It works again when the stranger has gone.
        _network.Sent -= Claim;
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsNull(responder.Problem);
        Assert.IsLessThan(25, responder.HostName.Length + announcement.Name.Length, $"{responder.HostName} and {announcement.Name}");

        void Claim(WireMessage message)
        {
            if (message.Socket is null || !DnsMessage.TryRead(message.Bytes, out var question) || question.IsResponse) return;
            foreach (var asked in question.Questions)
            {
                if (asked.Name.ToString().Contains("_melody", StringComparison.Ordinal)) _network.Send("192.0.2.66", 5353, Answer(DnsRecord.CreateText(asked.Name.ToName(), 4500, [])));
                else _network.Send("192.0.2.66", 5353, Answer(DnsRecord.CreateAddress(asked.Name.ToName(), 120, System.Net.IPAddress.Parse("192.0.2.66"))));
            }
        }
    }

    [TestMethod]
    public void One_who_disputes_our_records_does_not_make_us_loud()
    {
        // Each of these answers makes the responder ask for its name again.
        var (_, announcement) = _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        _network.Take();
        for (var i = 0; i < 60_000; i++)
        {
            _network.Send("192.0.2.66", 5353, Answer(Srv("lab-pc._melody._tcp", "other", 1), A("melody", "192.0.2.66")));
            _network.Advance(0.001);
        }
        var count = _network.Take().Count(static message => message.Socket is not null);
        Assert.IsLessThan(60, count, "Not more than one message in a second, on average");
        _network.Advance(20);
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    [DataRow("192.0.2.9", 4)]
    [DataRow("fe80::9", 16)]
    public void Address_of_another_class_can_have_any_length(string address, int length)
    {
        // Only the data of the class for the internet is checked when a message is read.
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        responder.Start();
        var question = Ask([("melody", DnsType.Any)], wanted: [A("melody", address)]);
        question[^(length + 7)] = 3;
        question[^(length + 1)] = 1;
        question = question[..^(length - 1)];
        Assert.IsTrue(DnsMessage.TryRead(question, out _));
        for (var i = 0; i < 20; i++)
        {
            _network.Send("192.0.2.9", 5353, question);
            _network.Advance(0.1);
        }
        _network.Advance(60);
        Assert.IsNull(responder.Problem);
    }

    [TestMethod]
    public void Error_inside_ends_neither_the_program_nor_the_responder()
    {
        // No such error is known. If there is one, the program must not end because of a message of a stranger.
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.OpenFault = new NotSupportedException("From the test");
        var (responder, announcement) = machine.Announce("melody");
        Assert.StartsWith("An error in XenoAtom.Mdns. Please report it at https://github.com/XenoAtom/XenoAtom.Mdns/issues: System.NotSupportedException: From the test", responder.Problem);
        machine.Plug("eth0", _network.Cable, "192.0.2.2/24");
        Assert.AreEqual(1, machine.OpenedSockets, "The pause is for everything");
        _network.Time.Advance(100);
        Assert.IsTrue(machine.OpenedSockets is > 5 and < 20, $"{machine.OpenedSockets} attempts: it must not try for ever without a pause");
        machine.OpenFault = null;
        _network.Time.Advance(20);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual(1, machine.OpenSockets);

        // The same for a message
        machine.SendFault = new NotSupportedException("From the test");
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
        _network.Time.Advance(0.1);
        Assert.IsFalse(announcement.IsAnnounced);
        Assert.AreEqual(0, machine.OpenSockets);
        machine.SendFault = null;
        _network.Time.Advance(20);
        Assert.IsTrue(announcement.IsAnnounced);

        // And in the end
        machine.SendFault = new NotSupportedException("From the test");
        Assert.IsTrue(responder.DisposeAsync().AsTask().IsCompletedSuccessfully);
        Assert.AreEqual(0, machine.OpenSockets);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
    }

    /// <summary>Starts a responder in a large network, with some services.</summary>
    private TestSocket Start(int services)
    {
        var responder = _network.CreateMachine("192.0.2.1/16").CreateResponder("melody");
        for (var i = 0; i < services; i++) responder.Add(new MdnsService(services == 1 ? "lab-pc" : $"service {i}", "_melody._tcp", 7000 + i));
        responder.Start();
        _network.Advance(10);
        _network.Take();
        return _network.Cable.Sockets.Single();
    }
}
