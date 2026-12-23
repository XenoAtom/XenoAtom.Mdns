// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Protocol;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>The start of a responder: it asks whether the names are free, and tells them to the network (RFC 6762, section 8).</summary>
[TestClass]
public class StartTests
{
    [TestMethod]
    public void Start_asks_three_times_and_announces_three_times()
    {
        var network = new TestNetwork();
        var (_, announcement) = network.CreateMachine("192.0.2.1/24", "fe80::1/64").Announce("melody-1", text: new MdnsTextEntry("key", "1f"));
        network.Advance(0.9999); // The first question comes in the first 250 ms.
        Assert.AreEqual("lab-pc", announcement.Name);
        network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);

        // IPv4 and IPv6 do the same, each at its own time.
        foreach (var messages in network.Take().GroupBy(static message => message.Source.IsIPv4).Select(static group => group.ToArray()))
        {
            Assert.HasCount(6, messages);
            var start = messages[0].Time;
            Assert.IsLessThanOrEqualTo(TimeSpan.FromMilliseconds(250), start);
            CollectionAssert.AreEqual((double[])[0, 250, 500, 750, 1750, 3750], messages.Select(message => (message.Time - start).TotalMilliseconds).ToArray());
            string[] wanted =
            [
                "Authority melody-1.local A 120 192.0.2.1",
                "Authority melody-1.local Aaaa 120 fe80::1",
                "Authority lab-pc._melody._tcp.local Txt 4500 |key=1f",
                "Authority lab-pc._melody._tcp.local Srv 120 melody-1.local 7700",
            ];
            foreach (var message in messages[..3]) CollectionAssert.AreEqual(wanted, Records(message.Bytes), Format(message.Bytes));
            string[] announced =
            [
                "Answer melody-1.local A 120 192.0.2.1",
                "Answer melody-1.local Aaaa 120 fe80::1",
                "Answer lab-pc._melody._tcp.local Srv 120 melody-1.local 7700",
                "Answer lab-pc._melody._tcp.local Txt 4500 |key=1f",
                "Answer _melody._tcp.local Ptr 4500 lab-pc._melody._tcp.local",
                "Answer _services._dns-sd._udp.local Ptr 4500 _melody._tcp.local",
            ];
            foreach (var message in messages[3..]) CollectionAssert.AreEqual(announced, Records(message.Bytes), Format(message.Bytes));
        }
    }

    [TestMethod]
    public void First_question_waits_for_a_random_time()
    {
        List<double> times = [];
        for (var seed = 0; seed < 200; seed++)
        {
            var network = new TestNetwork(seed);
            network.CreateMachine("192.0.2.1/24").Announce("melody-1");
            network.Advance(0.3);
            times.Add(network.Take()[0].Time.TotalMilliseconds);
        }
        Assert.IsTrue(times.Min() is >= 0 and < 20 && times.Max() is > 230 and <= 250 && times.Average() is > 100 and < 150, $"{times.Min()} to {times.Max()}, on average {times.Average()}");
    }

    [TestMethod]
    public void Nothing_is_answered_before_the_name_is_ours()
    {
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.1/24").Announce("melody-1");
        for (var i = 0; i < 9; i++)
        {
            network.Send("192.0.2.9", 5353, Ask("lab-pc._melody._tcp", DnsType.Srv));
            network.Send("192.0.2.9", 5353, Ask("melody-1", DnsType.A));
            network.Send("192.0.2.9", 5000, Ask("_melody._tcp", DnsType.Ptr));
            network.Send("192.0.2.9", 5000, Ask("_services._dns-sd._udp", DnsType.Ptr));
            network.Advance(0.08);
        }
        Assert.IsTrue(network.Take().All(static message => message.Socket is null || Records(message.Bytes).All(static record => record.StartsWith("Authority", StringComparison.Ordinal))));
    }

    [TestMethod]
    public void Answer_before_the_first_question_does_not_count()
    {
        // RFC 6762, section 8.1: it can be older than the question.
        var network = new TestNetwork();
        var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody-1");
        network.Send("192.0.2.9", 5353, Answer(A("melody-1", "192.0.2.9"), Srv("lab-pc._melody._tcp", "other", 1)));
        network.Advance(5);
        var undisturbed = new TestNetwork();
        undisturbed.CreateMachine("192.0.2.1/24").Announce("melody-1");
        undisturbed.Advance(5);
        Assert.AreEqual(undisturbed.Take()[0].Time, network.Take()[1].Time, "It does not delay the start either");
        Assert.AreEqual("melody-1", responder.HostName);
        Assert.AreEqual("lab-pc", announcement.Name);
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    public void Service_that_is_added_later_is_asked_for_alone()
    {
        var network = new TestNetwork();
        var (responder, first) = network.CreateMachine("192.0.2.1/24").Announce("melody-1");
        network.Advance(10);
        network.Take();
        var second = responder.Add(new MdnsService("lab-pc", "_http._tcp", 80));
        Assert.IsFalse(second.IsAnnounced);
        network.Advance(10);
        Assert.IsTrue(first.IsAnnounced && second.IsAnnounced);
        var messages = network.Take();
        Assert.HasCount(6, messages);
        string[] wanted = ["Authority lab-pc._http._tcp.local Txt 4500 -", "Authority lab-pc._http._tcp.local Srv 120 melody-1.local 80"];
        CollectionAssert.AreEqual(wanted, Records(messages[0].Bytes));
        // The others hear the address of the machine too, because it was sent long ago.
        CollectionAssert.Contains(Records(messages[3].Bytes), "Additional melody-1.local A 120 192.0.2.1");
        Assert.IsFalse(Records(messages[3].Bytes).Any(static record => record.Contains("_melody", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Many_services_need_several_messages()
    {
        var network = new TestNetwork();
        var responder = network.CreateMachine("192.0.2.1/24").CreateResponder("melody-1");
        var announcements = Enumerable.Range(0, 100).Select(i => responder.Add(new MdnsService($"service {i}", "_melody._tcp", 1000 + i))).ToArray();
        responder.Start();
        network.Advance(10);
        Assert.IsTrue(announcements.All(static announcement => announcement.IsAnnounced));
        // The inspector checks that no message is too long and that each question has its records.
        var messages = network.Take();
        Assert.AreEqual(3 * 100 * 2, messages.Sum(static message => Records(message.Bytes).Count(static record => record.StartsWith("Authority service", StringComparison.Ordinal))));
        Assert.IsLessThan(100, messages.Length);
    }

    [TestMethod]
    public void Text_that_does_not_fit_is_left_out_of_the_question()
    {
        // RFC 6762, section 17: a message that is cut into pieces has only one record.
        var network = new TestNetwork();
        var (_, announcement) = network.CreateMachine("192.0.2.1/24").Announce(new string('h', 63), new string('s', 63), text: [.. Enumerable.Range(0, 5).Select(static i => new MdnsTextEntry($"{i}", new string('x', 253))), new("5", new string('y', 15))]);
        network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        var messages = network.Take();
        Assert.IsFalse(Records(messages[1].Bytes).Any(static record => record.Contains(" Txt ", StringComparison.Ordinal)));
        Assert.AreEqual(3, messages.Count(static message => Records(message.Bytes) is [var record] && record.StartsWith("Answer sss", StringComparison.Ordinal) && record.Contains(" Txt ", StringComparison.Ordinal)), "The text is announced alone, three times");
    }

    [TestMethod]
    public void Nothing_happens_when_nobody_asks()
    {
        // RFC 6762, section 8.3: no regular announcements
        var network = new TestNetwork();
        network.CreateMachine("192.0.2.1/24").Announce("melody-1");
        network.Advance(10);
        network.Take();
        var fired = network.Time.FiredTimers;
        network.Advance(TimeSpan.FromDays(30).TotalSeconds);
        Assert.IsEmpty(network.Take());
        Assert.AreEqual(fired, network.Time.FiredTimers);
        Assert.AreEqual(0, network.Time.ActiveTimers);
    }
}
