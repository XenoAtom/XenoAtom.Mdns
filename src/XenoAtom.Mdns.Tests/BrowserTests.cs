// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>What a browser asks, and what it makes of the answers.</summary>
[TestClass]
public class BrowserTests
{
    private const string Type = "_melody._tcp";
    private const string Service = "lab-pc._melody._tcp";

    private readonly TestNetwork _network = new();

    private TestMachine Pc => field ??= _network.CreateMachine("192.0.2.50/24", "fe80::50/64");

    // ---- With our own responder

    [TestMethod]
    public async Task Service_is_found_with_all_that_is_needed()
    {
        _network.CreateMachine("192.0.2.1/24", "fe80::1/64", "2001:db8::1/64").Announce("melody", text: [new("key", "1f"), new("flag")]);
        _network.Advance(10);
        _network.Take();
        var found = await Find(1);
        var pc = found.Single();
        Assert.AreEqual("lab-pc", pc.Name);
        Assert.AreEqual(Type, pc.Type);
        Assert.AreEqual("melody.local", pc.HostName);
        Assert.AreEqual(7700, pc.Port);
        Assert.AreEqual("192.0.2.1, 2001:db8::1, fe80::1%1", string.Join(", ", pc.Addresses), "Both IP versions have the same service, so it is there once");
        Assert.AreEqual("key=1f, flag", string.Join(", ", pc.Text));
        Assert.AreEqual("lab-pc._melody._tcp at 192.0.2.1:7700", pc.ToString());

        // One question and one answer for each IP version
        Assert.HasCount(4, _network.Take());
        Assert.AreEqual(0, _network.Time.ActiveTimers);
        Assert.AreEqual(0, Pc.OpenSockets);
    }

    [TestMethod]
    public async Task Services_are_ordered_by_name()
    {
        foreach (var (i, name) in new[] { "b", "C", "a" }.Index()) _network.CreateMachine($"192.0.2.{i + 1}/24").Announce($"host-{i}", name);
        _network.Advance(10);
        Assert.AreEqual("a, b, C", string.Join(", ", (await Find(1)).Select(static instance => instance.Name)));
    }

    [TestMethod]
    public async Task Service_is_found_by_its_name()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody", text: new MdnsTextEntry("key", "1f"));
        _network.Advance(10);
        // RFC 6762, section 6.3: an answer to more than one question waits for up to 120 ms.
        var pc = await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("LAB-PC", Type, TimeSpan.FromSeconds(3)), 0.12);
        Assert.AreEqual("lab-pc", pc!.Name);
        Assert.AreEqual("1f", pc.GetText("KEY"));
        Assert.AreEqual(0, Pc.OpenSockets);
    }

    [TestMethod]
    public async Task Name_that_nobody_has_is_asked_three_times_in_three_seconds()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        _network.Take();
        Assert.IsNull(await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("other", Type, TimeSpan.FromSeconds(3)), 3));
        var messages = _network.Take();
        Assert.HasCount(6, messages, "With IPv4 and with IPv6");
        CollectionAssert.AreEqual((double[])[0, 1, 2], messages.Select(message => (message.Time - messages[0].Time).TotalSeconds).Distinct().ToArray());
    }

    [TestMethod]
    public async Task Subtype_finds_only_its_services()
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        responder.Add(new MdnsService("one", "_http._tcp", 80) { Subtypes = ["_printer"] });
        responder.Add(new MdnsService("two", "_http._tcp", 81));
        responder.Start();
        _network.Advance(10);
        var found = await Find(1, "_printer._sub._http._tcp");
        Assert.AreEqual("one", found.Single().Name);
        Assert.AreEqual("_http._tcp", found[0].Type);
        Assert.HasCount(2, await Find(1, "_http._tcp"));
    }

    [TestMethod]
    public async Task Many_services_of_one_machine_are_all_found()
    {
        // They do not fit into one answer, so the browser asks for the rest.
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        for (var i = 0; i < 100; i++) responder.Add(new MdnsService($"service {i}", Type, 1000 + i) { Text = [new("number", $"{i}"), new("more", new string('x', 100))] });
        responder.Start();
        _network.Advance(10);
        var found = await Find(3);
        Assert.HasCount(100, found);
        foreach (var instance in found)
        {
            Assert.AreEqual($"service {instance.Port - 1000}", instance.Name);
            Assert.AreEqual($"{instance.Port - 1000}", instance.GetText("number"));
        }
    }

    [TestMethod]
    public async Task Lost_packets_are_asked_for_again()
    {
        _network.Cable.Loss = 0.2;
        for (var i = 1; i <= 20; i++) _network.CreateMachine($"192.0.2.{i}/24").Announce($"host-{i}", $"service {i}");
        _network.Advance(30);
        Assert.HasCount(20, await Find(8));
    }

    [TestMethod]
    public async Task Machine_with_two_cards_is_found_once()
    {
        var other = _network.CreateCable();
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.Plug("eth1", other, "198.51.100.1/24");
        machine.Announce("melody");
        Pc.Plug("eth1", other, "198.51.100.50/24");
        _network.Advance(10);
        var found = await Find(1);
        Assert.AreEqual("192.0.2.1, 198.51.100.1", string.Join(", ", found.Single().Addresses));
    }

    // ---- With answers of others

    [TestMethod]
    public async Task Two_machines_that_claim_the_same_name_are_both_there()
    {
        // A stranger must not be able to hide the right one.
        _network.CreateMachine("192.0.2.1/24").Announce("melody", text: new MdnsTextEntry("key", "right"));
        _network.Advance(10);
        Respond("192.0.2.66", Ptr(Type, Service), Srv(Service, "melody", 7700), Txt(Service, "key=wrong"), A("melody", "192.0.2.66"));
        var found = await Find(1);
        Assert.HasCount(2, found);
        CollectionAssert.AreEquivalent((string[])["192.0.2.1 right", "192.0.2.66 wrong"], found.Select(static instance => $"{instance.Addresses.Single()} {instance.GetText("key")}").ToArray());
    }

    [TestMethod]
    [DataRow("other", 7700, DisplayName = "On another machine")]
    [DataRow("melody", 7701, DisplayName = "On another port")]
    public async Task Services_with_one_difference_are_two(string host, int port)
    {
        Respond("192.0.2.1", Ptr(Type, Service), Srv(Service, "melody", 7700), Txt(Service), A("melody", "192.0.2.1"));
        Respond("192.0.2.66", Ptr(Type, Service), Srv(Service, host, port), Txt(Service), A(host, "192.0.2.66"));
        Assert.HasCount(2, await Find(1));
    }

    [TestMethod]
    [DataRow("192.0.2.9", 5000, 0, DisplayName = "Another port than the one of mDNS")]
    [DataRow("198.51.100.1", 5353, 0, DisplayName = "Another network")]
    [DataRow("192.0.2.9", 5353, 1, DisplayName = "Another number than the one of the question")]
    [DataRow("192.0.2.9", 5353, 0, 0, DisplayName = "It is a question itself")]
    public async Task Other_answers_do_not_count(string source, int port, int idOffset, int flags = 0x84)
    {
        _network.Sent += message =>
        {
            if (message.Socket is not { IsResponder: false } || !message.Source.IsIPv4) return;
            var id = (ushort)(((message.Bytes[0] << 8) | message.Bytes[1]) + idOffset);
            var answer = Answer(id, [(Type, DnsType.Ptr)], Ptr(Type, Service), Srv(Service, "other", 80), Txt(Service), A("other", "192.0.2.9"));
            answer[2] = (byte)flags;
            _network.Cable.Send(new WireMessage(_network.Time.Now, _network.Cable, null, Peer.Create(IPAddress.Parse(source), port), message.Source, answer));
        };
        Assert.IsEmpty(await Find(1));
    }

    [TestMethod]
    [DataRow(4.75, false, true)]
    [DataRow(5.25, false, false)]
    [DataRow(12.75, true, true, DisplayName = "The number 0 belongs to the last question, which was after 8 seconds")]
    [DataRow(13.25, true, false, DisplayName = "The number 0 belongs to no question any more")]
    public async Task Late_answer_does_not_count(double delay, bool isNumber0, bool isFound)
    {
        // RFC 6762, section 6: only an answer to a question that was asked not long ago
        var finding = Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(15));
        _network.Advance(0);
        var question = _network.Take().Single(static message => message.Source.IsIPv4);
        _network.Advance(delay);
        var id = (ushort)(isNumber0 ? 0 : (question.Bytes[0] << 8) | question.Bytes[1]);
        _network.Send("192.0.2.9", 5353, Answer(id, [(Type, DnsType.Ptr)], Ptr(Type, Service), Srv(Service, "other", 80), Txt(Service), A("other", "192.0.2.9")), "192.0.2.50", question.Source.Port);
        Assert.HasCount(isFound ? 1 : 0, await _network.Time.FinishAsync(finding, 15 - delay));
    }

    [TestMethod]
    public async Task Machine_with_the_lowest_priority_counts()
    {
        // RFC 6763, section 5, and RFC 2782. A service of mDNS has one normally.
        Respond("192.0.2.9", Ptr(Type, Service), WeightedSrv(Service, "third", 30, 9), WeightedSrv(Service, "first", 10, 0), WeightedSrv(Service, "second", 20, 9), Txt(Service), A("first", "192.0.2.9"), A("second", "192.0.2.10"), A("third", "192.0.2.11"));
        Assert.AreEqual("first.local", (await Find(1)).Single().HostName);
    }

    [TestMethod]
    [DataRow(1, 3, 150)]
    [DataRow(3, 1, 50)]
    [DataRow(0, 0, 100)]
    [DataRow(0, 1, 200)]
    [DataRow(0, 65535, 200)]
    public async Task Machines_with_the_same_priority_are_chosen_by_their_weight(int weight, int otherWeight, int expected)
    {
        // 200 services that are on both machines
        var names = Enumerable.Range(0, 200).Select(static i => $"service {i}.{Type}").ToArray();
        Respond("192.0.2.9", question => question.Type switch
        {
            DnsType.Ptr => [.. names.Select(static name => Ptr(Type, name)), A("first", "192.0.2.9"), A("other", "192.0.2.10")],
            DnsType.Srv => [WeightedSrv(question.Name[..^6], "first", 10, weight), WeightedSrv(question.Name[..^6], "other", 10, otherWeight), Txt(question.Name[..^6]), A("first", "192.0.2.9"), A("other", "192.0.2.10")],
            _ => [],
        });
        var found = await Find(3);
        Assert.HasCount(200, found);
        // The standard deviation is 7 at most, so this fails once in a billion times.
        Assert.AreEqual(expected, found.Count(static instance => instance.HostName == "other.local"), 45);

        // The same process always chooses the same one.
        CollectionAssert.AreEqual(found.Select(static instance => instance.HostName).ToArray(), (await Find(3)).Select(static instance => instance.HostName).ToArray());
    }

    private static DnsRecord WeightedSrv(string name, string host, int priority, int weight)
    {
        var record = Srv(name, host, 80);
        return new DnsRecord(record.Name, record.Type, record.Ttl, [(byte)(priority >> 8), (byte)priority, (byte)(weight >> 8), (byte)weight, .. record.Data[4..]]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Service_can_be_on_another_machine_than_the_one_that_tells_it(bool isResolved)
    {
        // Such as a sleep proxy, or a program that announces a printer
        Respond("192.0.2.1", question => question.Type switch
        {
            DnsType.Ptr => [Ptr(Type, Service), Srv(Service, "printer", 80), Txt(Service)],
            DnsType.Srv => [Srv(Service, "printer", 80), Txt(Service)],
            _ => [],
        });
        Respond("192.0.2.9", static question => question is { Type: DnsType.A, Name: "printer.local" } ? [A("printer", "192.0.2.9"), A("nobody-asked", "192.0.2.9")] : []);
        var service = isResolved ? await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("lab-pc", Type, TimeSpan.FromSeconds(3)), 0.3) : (await Find(1)).Single();
        Assert.AreEqual("lab-pc._melody._tcp at 192.0.2.9:80", service!.ToString());
        Assert.HasCount(1, service.Addresses);
    }

    [TestMethod]
    public async Task What_a_machine_says_about_itself_counts_before_what_others_say()
    {
        Respond("192.0.2.1", Ptr(Type, Service), Srv(Service, "x", 1), Txt(Service), A("x", "192.0.2.1"));
        Respond("192.0.2.2", Ptr(Type, Service), Srv(Service, "x", 2), Txt(Service));
        Respond("192.0.2.66", static question => question.Type == DnsType.A ? [A("x", "192.0.2.66")] : []);
        Assert.AreEqual("192.0.2.1:1, 192.0.2.66:2", string.Join(", ", (await Find(1)).Select(static instance => $"{instance.Addresses.Single()}:{instance.Port}")));
    }

    [TestMethod]
    public async Task Two_machines_can_tell_services_of_a_third_one()
    {
        Respond("192.0.2.1", Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80), Txt($"a.{Type}"));
        Respond("192.0.2.2", Ptr(Type, $"b.{Type}"), Srv($"b.{Type}", "x", 80), Txt($"b.{Type}"));
        Respond("192.0.2.9", static question => question.Type == DnsType.A ? [A("x", "192.0.2.9")] : []);
        Assert.AreEqual("a 192.0.2.9, b 192.0.2.9", string.Join(", ", (await Find(0.3)).Select(static instance => $"{instance.Name} {instance.Addresses.Single()}")));
    }

    [TestMethod]
    public async Task Another_machine_can_be_slow()
    {
        // Its answer comes after the next question for all.
        Respond("192.0.2.1", Ptr(Type, Service), Srv(Service, "x", 80), Txt(Service));
        _network.Sent += message =>
        {
            if (message.Socket is null || !Format(message.Bytes).Contains("? x.local A ", StringComparison.Ordinal) || !DnsMessage.TryRead(message.Bytes, out var question)) return;
            var bytes = Answer(question.Id, [("x", DnsType.A)], A("x", "192.0.2.9"));
            _network.Time.Plan(TimeSpan.FromSeconds(1), () => _network.Send("192.0.2.9", 5353, bytes, "192.0.2.50", message.Source.Port));
        };
        Assert.HasCount(1, await Find(1.5));
    }

    [TestMethod]
    public async Task What_others_have_said_in_another_network_does_not_count()
    {
        var isThere = true;
        Respond("192.0.2.1", Ptr(Type, Service), Srv(Service, "x", 80), Txt(Service));
        Respond("192.0.2.9", question => isThere && question.Type == DnsType.A ? [A("x", "192.0.2.9")] : []);
        var search = Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(3));
        _network.Advance(0.5);
        isThere = false;
        Pc.Plug("eth0", _network.Cable, "192.0.2.51/24");
        _network.Sent += message =>
        {
            if (message.Source.ToAddress().ToString() == "192.0.2.51" && message.Socket is not null && DnsMessage.TryRead(message.Bytes, out var question)) _network.Send("192.0.2.1", 5353, Answer(question.Id, [(Type, DnsType.Ptr)], Ptr(Type, Service), Srv(Service, "x", 80), Txt(Service)), "192.0.2.51", message.Source.Port);
        };
        Assert.IsEmpty(await _network.Time.FinishAsync(search, 2.5));
    }

    [TestMethod]
    public async Task Address_with_a_goodbye_is_none()
    {
        Respond("192.0.2.1", Ptr(Type, Service), Srv(Service, "x", 80), Txt(Service), A("x", "192.0.2.1", ttl: 0));
        Assert.IsEmpty(await Find(1));
    }

    [TestMethod]
    public async Task What_others_say_counts_when_a_machine_tells_nothing_useful()
    {
        // Our card has no number, so the address for one cable is of no use.
        Pc.Network.Update([new MdnsNetworkCard("eth0", "192.0.2.50/24")]);
        Respond("192.0.2.9", static question => question.Type == DnsType.A ? [A("x", "192.0.2.9")] : []);
        Respond("192.0.2.1", static question => [Ptr(Type, Service), Srv(Service, "x", 80), Txt(Service), A("x", "fe80::1")]);
        Assert.AreEqual("192.0.2.9", (await Find(3)).Single().Addresses.Single().ToString());
    }

    [TestMethod]
    public async Task Nothing_outside_of_local_is_asked_for()
    {
        // RFC 6762, section 3. The inspector checks it too.
        var service = Srv(Service, "x", 80);
        service = new DnsRecord(service.Name, service.Type, service.Ttl, [.. service.Data[..6], 3, .. "www"u8, 7, .. "example"u8, 0]);
        Respond("192.0.2.1", Ptr(Type, Service), service, Txt(Service));
        Assert.IsEmpty(await Find(3));
        Assert.IsFalse(_network.Take().Any(static message => message.Socket is not null && Format(message.Bytes).Contains("example", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Names_keep_every_character()
    {
        // RFC 6762, section 16, and RFC 6763, section 4.1.1
        string[] names = ["\uFEFFa.b\\c", "Büro 2. Stock", "打印机 🖨"];
        Respond("192.0.2.9", [.. names.SelectMany(static name => (DnsRecord[])[DnsRecord.CreatePointer(Name(Type), 10, DnsName.Create(name, Name(Type))), DnsRecord.CreateService(DnsName.Create(name, Name(Type)), 10, 80, Name("other"))]), A("other", "192.0.2.9")]);
        CollectionAssert.AreEquivalent(names, (await Find(1)).Select(static instance => instance.Name).ToArray());
    }

    [TestMethod]
    public async Task Parts_that_are_missing_are_asked_for()
    {
        // The simplest responder that is allowed: only what was asked for
        List<string> asked = [];
        Respond("192.0.2.9", question =>
        {
            asked.Add($"{question.Name} {question.Type}");
            return question.Type switch
            {
                DnsType.Ptr => [Ptr(Type, Service)],
                DnsType.Srv => [Srv(Service, "other", 80)],
                DnsType.Txt => [Txt(Service, "a=1")],
                DnsType.A => [A("other", "192.0.2.9")],
                _ => [],
            };
        });
        var found = await Find(1);
        Assert.AreEqual("lab-pc._melody._tcp at 192.0.2.9:80", found.Single().ToString());
        Assert.AreEqual("1", found[0].GetText("a"));
        CollectionAssert.AreEqual((string[])["_melody._tcp.local Ptr", $"{Service}.local Srv", $"{Service}.local Txt", "other.local A", "other.local Aaaa"], asked);
    }

    [TestMethod]
    public async Task Service_without_a_text_is_found_too()
    {
        // The standard wants one (RFC 6763, section 6.1), but not all have it.
        Respond("192.0.2.9", static question => question.Type switch
        {
            DnsType.Ptr => [Ptr(Type, Service)],
            DnsType.Srv => [Srv(Service, "other", 80), A("other", "192.0.2.9")],
            _ => [],
        });
        var pc = await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("lab-pc", Type, TimeSpan.FromSeconds(3)), 1.3);
        Assert.IsEmpty(pc!.Text);
        Assert.HasCount(1, await Find(0.5), "And at the end of a search");
    }

    [TestMethod]
    public async Task Text_whose_first_answer_is_lost_is_not_missing()
    {
        var questions = 0;
        Respond("192.0.2.9", question => question.Type switch
        {
            DnsType.Ptr or DnsType.Srv => [Srv(Service, "other", 80), A("other", "192.0.2.9")],
            DnsType.Txt when ++questions > 2 => [Txt(Service, "key=1f")], // The first one is in the question for the service.
            _ => [],
        });
        var pc = await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("lab-pc", Type, TimeSpan.FromSeconds(3)), 1.3);
        Assert.AreEqual("1f", pc!.GetText("key"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Text_can_come_with_one_version_of_IP_only(bool isIPv4)
    {
        _network.Sent += message =>
        {
            if (message.Socket is not { IsResponder: false } || !DnsMessage.TryRead(message.Bytes, out var question)) return;
            DnsRecord[] records = [Ptr(Type, Service), Srv(Service, "other", 80), message.Source.IsIPv4 ? A("other", "192.0.2.9") : A("other", "2001:db8::9")];
            if (message.Source.IsIPv4 == isIPv4) records = [.. records, Txt(Service, "key=1f")];
            _network.Send(message.Source.IsIPv4 ? "192.0.2.9" : "fe80::9", 5353, Answer(question.Id, [(Type, DnsType.Ptr)], records), message.Source.ToAddress().ToString(), message.Source.Port);
        };
        var service = (await Find(1)).Single();
        Assert.AreEqual("192.0.2.9, 2001:db8::9", string.Join(", ", service.Addresses));
        Assert.AreEqual("1f", service.GetText("key"));
    }

    [TestMethod]
    public async Task Service_without_an_address_is_not_found()
    {
        Respond("192.0.2.9", Ptr(Type, Service), Srv(Service, "other", 80), Txt(Service));
        Assert.IsEmpty(await Find(3));
    }

    [TestMethod]
    [DataRow("192.0.2.9", true)]
    [DataRow("10.1.2.3", true, DisplayName = "Another network can be reached over a router")]
    [DataRow("127.0.0.1", false, DisplayName = "It would be the own machine")]
    [DataRow("0.0.0.0", false)]
    [DataRow("0.1.2.3", false)]
    [DataRow("224.0.0.251", false)]
    [DataRow("255.255.255.255", false)]
    [DataRow("fe80::9", true)]
    [DataRow("2001:db8::9", true)]
    [DataRow("::1", false)]
    [DataRow("::", false)]
    [DataRow("ff02::fb", false)]
    [DataRow("::ffff:192.0.2.9", false)]
    public async Task Only_useful_addresses_count(string address, bool isUseful)
    {
        Respond("192.0.2.9", Ptr(Type, Service), Srv(Service, "other", 80), Txt(Service), A("other", address));
        Assert.HasCount(isUseful ? 1 : 0, await Find(1));
    }

    [TestMethod]
    public async Task Addresses_have_a_useful_order()
    {
        string[] addresses = ["fe80::9", "2001:db8::9", "10.0.0.9", "169.254.1.9", "192.0.2.9", "2001:db8:1::9"];
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/24", "2001:db8:1::50/64");
        Respond("192.0.2.9", [Ptr(Type, Service), Srv(Service, "other", 80), Txt(Service), .. addresses.Select(static address => A("other", address))]);
        Assert.AreEqual("192.0.2.9, 10.0.0.9, 2001:db8:1::9, 2001:db8::9, 169.254.1.9, fe80::9%1", string.Join(", ", (await Find(1)).Single().Addresses));
    }

    [TestMethod]
    public async Task Names_that_nobody_can_show_are_left_out()
    {
        DnsName[] names = [Name("good._melody._tcp"), DnsName.Create("bad\u001b[31m", Name(Type)), DnsName.Create("bad\u0085", Name(Type)), DnsName.FromBytes([3, 0xFF, 0xFE, 0xFD, .. Name(Type).Bytes]), Name("other._http._tcp"), Name(Type), DnsName.Local, DnsName.Create("a", DnsName.Create("b", Name(Type)))];
        Respond("192.0.2.9", [.. names.Select(static name => DnsRecord.CreatePointer(Name(Type), 10, name)), .. names.Select(static name => DnsRecord.CreateService(name, 10, 80, Name("other"))), A("other", "192.0.2.9")]);
        Assert.AreEqual("good", (await Find(1)).Single().Name);

        // The same for the name of the machine
        _network.Take();
        Respond("192.0.2.10", Ptr(Type, "x._melody._tcp"), DnsRecord.CreateService(Name("x._melody._tcp"), 10, 80, DnsName.Create("bad\u0007", DnsName.Local)), DnsRecord.CreateAddress(DnsName.Create("bad\u0007", DnsName.Local), 10, IPAddress.Parse("192.0.2.10")));
        Assert.AreEqual("good", (await Find(1)).Single().Name);
    }

    [TestMethod]
    public async Task Port_0_is_no_service()
    {
        Respond("192.0.2.9", Ptr(Type, Service), Srv(Service, "other", 0), Txt(Service), A("other", "192.0.2.9"));
        Assert.IsEmpty(await Find(1));
    }

    [TestMethod]
    [DataRow("", "")]
    [DataRow("00", "")]
    [DataRow("03 613D31", "a=1")]
    [DataRow("01 61", "a")]
    [DataRow("02 613D", "a=", DisplayName = "An empty value is not the same as none")]
    [DataRow("03 613D31 03 413D32 01 61", "a=1", DisplayName = "Only the first one counts")]
    [DataRow("03 3D6131 03 623D31", "b=1", DisplayName = "Without a key")]
    [DataRow("04 07613D31 03 623D31", "b=1", DisplayName = "A key that is not valid")]
    [DataRow("05 613D623D63", "a=b=c")]
    [DataRow("03 613D31 09 6162", "a=1", DisplayName = "The end is missing")]
    [DataRow("03 613D", "", DisplayName = "One byte is missing")]
    [DataRow("00 00 03 613D31", "a=1")]
    [DataRow("04 613DFFFE", "a=\uFFFD\uFFFD")]
    public void Text_is_read_as_the_standard_says(string data, string expected)
    {
        // RFC 6763, section 6.4
        Assert.AreEqual(expected, string.Join(", ", new FoundText(Convert.FromHexString(data.Replace(" ", ""))).Read().AsEnumerable()));
    }

    [TestMethod]
    public async Task Memory_has_a_limit()
    {
        // Each machine claims 1,000 services. The limits are 256 for each and 4,096 for all.
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/16");
        _network.CreateMachine("192.0.2.1/16").Announce("melody");
        _network.Advance(10);
        for (var i = 0; i < 40; i++)
        {
            var sender = i;
            Respond($"192.0.77.{sender}", question =>
            {
                if (question.Type != DnsType.Ptr) return [];
                for (var part = 0; part < 10; part++) Enumerable.Range(0, 100).ToList().ForEach(n => _later.Add(($"192.0.77.{sender}", question.Id, part, n)));
                return [];
            });
        }
        var browser = Pc.CreateBrowser();
        var finding = browser.FindAsync(Type, TimeSpan.FromSeconds(1));
        var asker = _network.Take().Last(static message => message.Socket is { IsResponder: false }).Source;
        foreach (var group in _later.GroupBy(static entry => (entry.Source, entry.Id, entry.Part)))
        {
            var names = group.Select(static entry => $"{entry.Source.Split('.')[3]}-{entry.Part}-{entry.Number}").ToArray();
            _network.Send(group.Key.Source, 5353, Answer(group.Key.Id, [(Type, DnsType.Ptr)], [.. names.Select(static name => Ptr(Type, $"{name}.{Type}")), .. names.Select(static name => Srv($"{name}.{Type}", "x", 80)), .. names.Select(static name => Txt($"{name}.{Type}")), A("x", "192.0.77.1")]), asker.ToAddress().ToString(), asker.Port);
        }
        var found = await _network.Time.FinishAsync(finding, 1);
        Assert.HasCount(4096, found);
        Assert.IsTrue(found.Any(static instance => instance.Name == "lab-pc"), "The right one still has its place");
        Assert.IsTrue(found.CountBy(static instance => instance.Name.Split('-')[0]).All(static entry => entry.Value <= 256));
    }

    private readonly List<(string Source, ushort Id, int Part, int Number)> _later = [];

    [TestMethod]
    public async Task One_machine_has_256_services_and_32_addresses_at_most()
    {
        var names = Enumerable.Range(0, 150).Select(static i => $"s{i}.{Type}").ToArray();
        Respond("192.0.2.9", [.. names.Select(static name => Ptr(Type, name)), .. names.Select(static name => Srv(name, "x", 80)), .. Enumerable.Range(1, 40).Select(static i => A("x", $"10.0.0.{i}")), .. Enumerable.Range(1, 40).Select(static i => A("x", $"2001:db8::{i}"))]);
        Respond("192.0.2.9", [.. names.Select(static name => Ptr(Type, "t" + name)), .. names.Select(static name => Srv("t" + name, "x", 80))]);
        var found = await Find(1);
        Assert.HasCount(256, found);
        Assert.HasCount(64, found[0].Addresses);
    }

    [TestMethod]
    public async Task Strangers_with_many_services_do_not_make_us_loud()
    {
        // 4,000 services, and none of them has what is needed.
        for (var i = 1; i <= 20; i++)
        {
            var machine = i;
            Respond($"192.0.2.{i}", [.. Enumerable.Range(0, 200).Select(n => Ptr(Type, $"s{machine}-{n}.{Type}"))]);
        }
        Assert.IsEmpty(await Find(1));
        var questions = _network.Take().Where(static message => message.Socket is not null).ToArray();
        Assert.IsTrue(questions.Length is > 40 and <= 62, $"{questions.Length} questions");
        foreach (var message in questions)
        {
            Assert.IsTrue(DnsMessage.TryRead(message.Bytes, out var question));
            Assert.IsLessThanOrEqualTo(10, question.QuestionCount);
        }
    }

    [TestMethod]
    public async Task Strangers_with_new_services_all_the_time_do_not_make_us_loud()
    {
        // A new one in every millisecond, and each of them could be asked for by itself.
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/24");
        var finding = Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(1));
        var question = _network.Take().Single();
        for (var i = 0; i < 950; i++)
        {
            _network.Send($"192.0.2.{1 + i / 200}", 5353, Answer((ushort)((question.Bytes[0] << 8) | question.Bytes[1]), [(Type, DnsType.Ptr)], Ptr(Type, $"s{i}.{Type}")), "192.0.2.50", question.Source.Port);
            _network.Advance(0.001);
        }
        Assert.IsEmpty(await _network.Time.FinishAsync(finding, 0.05));
        Assert.IsLessThanOrEqualTo(62, _network.Take().Count(static message => message.Socket is not null));
    }

    [TestMethod]
    public async Task Address_for_one_cable_needs_the_number_of_the_card()
    {
        Respond("192.0.2.9", Ptr(Type, Service), Srv(Service, "other", 80), Txt(Service), A("other", "192.0.2.9"), A("other", "fe80::9"));
        Assert.AreEqual("192.0.2.9, fe80::9%1", string.Join(", ", (await Find(1)).Single().Addresses));
        Pc.Network.Update([new MdnsNetworkCard("eth0", "192.0.2.50/24")]);
        Assert.AreEqual("192.0.2.9", string.Join(", ", (await Find(1)).Single().Addresses));
    }

    [TestMethod]
    public async Task Address_that_is_of_no_use_does_not_end_the_search()
    {
        // A stranger, or a machine that has only this one, answers first.
        Pc.Network.Update([new MdnsNetworkCard("eth0", "192.0.2.50/24")]);
        Respond("192.0.2.66", Srv(Service, "evil", 80), Txt(Service), A("evil", "fe80::66"));
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Cable.MaxDelay = TimeSpan.FromMilliseconds(50);
        _network.Advance(10);
        var found = await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("lab-pc", Type, TimeSpan.FromSeconds(3)), 3);
        Assert.AreEqual("192.0.2.1", string.Join(", ", found!.Addresses));
    }

    [TestMethod]
    [DoNotParallelize] // It measures the memory of the process.
    public async Task Long_texts_of_many_machines_need_neither_much_memory_nor_time()
    {
        // 1,000 machines claim the same service, each with 8 KB of short entries. Only the last bytes are different.
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/16");
        _network.IsRecording = false;
        var entries = Enumerable.Range(0, 2000).SelectMany(static i => (byte[])[3, (byte)('a' + i / 676), (byte)('a' + i / 26 % 26), (byte)('a' + i % 26)]).ToArray();
        var asker = (Id: (ushort)0, Port: 0);
        _network.Sent += message =>
        {
            if (message.Socket is { IsResponder: false } && asker.Port == 0) asker = ((ushort)((message.Bytes[0] << 8) | message.Bytes[1]), message.Source.Port);
        };
        using var watch = new BrowserCore(Pc.Network, BrowserQuestion.CreateForType(Type, "type"), null, TimeSpan.FromSeconds(60));
        watch.Start();
        _network.Advance(0.2);
        for (var i = 0; i < 1000; i++)
        {
            byte[] text = [.. entries, 4, (byte)'z', (byte)'=', (byte)(i / 100), (byte)(i % 100)];
            _network.Send($"192.0.{100 + i / 200}.{1 + i % 200}", 5353, Answer(asker.Id, [(Type, DnsType.Ptr)], Ptr(Type, Service), Srv(Service, "x", 80), new DnsRecord(Name(Service), DnsType.Txt, 120, i < 500 ? text : [.. text.AsSpan(text.Length - 5)]), A("x", $"192.0.{100 + i / 200}.{1 + i % 200}")), "192.0.2.50", asker.Port);
        }
        var memory = GC.GetTotalAllocatedBytes(precise: true);
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        _network.Time.Advance(2);
        var time = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        memory = GC.GetTotalAllocatedBytes(precise: true) - memory;
        Assert.IsTrue(watch.Lists.TryRead(out var list));
        // The long ones are cut before the difference, so they are one service with 500 addresses.
        Assert.HasCount(501, list);
        Assert.AreEqual(500, list.Max(static instance => instance.Addresses.Count));
        Assert.HasCount(1024, list.Single(static instance => instance.Addresses.Count > 1).Text);
        Assert.IsLessThan(20_000_000, memory);
        Assert.IsLessThan(TimeSpan.FromSeconds(2), time);
    }

    // ---- Cards

    [TestMethod]
    public async Task Search_without_a_network_finds_nothing()
    {
        var machine = _network.CreateMachine();
        Assert.IsEmpty(await _network.Time.FinishAsync(machine.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(1)), 1));
        Assert.IsNull(await _network.Time.FinishAsync(machine.CreateBrowser().ResolveAsync("a", Type, TimeSpan.FromSeconds(1)), 1));
    }

    [TestMethod]
    public async Task Card_that_does_not_work_is_an_error_only_when_no_other_does()
    {
        var machine = _network.CreateMachine("192.0.2.60/24");
        machine.OpenErrors["eth0"] = SocketError.AccessDenied;
        var exception = await Assert.ThrowsExactlyAsync<SocketException>(() => _network.Time.FinishAsync(machine.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(1)), 1));
        Assert.AreEqual(SocketError.AccessDenied, exception.SocketErrorCode);
        Assert.StartsWith("The network card eth0 cannot be used with IPv4: ", exception.Message);
        await Assert.ThrowsExactlyAsync<SocketException>(() => _network.Time.FinishAsync(machine.CreateBrowser().ResolveAsync("a", Type, TimeSpan.FromSeconds(1)), 1));

        machine.Plug("eth1", _network.Cable, "192.0.2.61/24");
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        Assert.HasCount(1, await _network.Time.FinishAsync(machine.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(1)), 1));
    }

    [TestMethod]
    public async Task Card_that_comes_during_the_search_is_used()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        var machine = _network.CreateMachine();
        var finding = machine.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(3));
        _network.Advance(1);
        machine.Plug("eth0", _network.Cable, "192.0.2.60/24");
        Assert.HasCount(1, await _network.Time.FinishAsync(finding, 2));
    }

    // ---- The end

    [TestMethod]
    public async Task Search_can_be_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var finding = Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(3), cancellation.Token);
        var resolving = Pc.CreateBrowser().ResolveAsync("a", Type, TimeSpan.FromSeconds(3), cancellation.Token);
        Assert.AreEqual(4, Pc.OpenSockets);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => finding);
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => resolving);
        Assert.AreEqual(0, Pc.OpenSockets);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
        Assert.IsFalse(Pc.Network.IsWatched);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(3), cancellation.Token));
    }

    [TestMethod]
    public async Task Error_inside_comes_to_the_caller()
    {
        Pc.OpenFault = new NotSupportedException("From the test");
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(3)));
        Assert.IsInstanceOfType<NotSupportedException>(exception.InnerException);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
    }

    private Task<MdnsInstance[]> Find(double seconds, string type = Type) => _network.Time.FinishAsync(Pc.CreateBrowser().FindAsync(type, TimeSpan.FromSeconds(seconds)), seconds);

    /// <summary>Somebody who always gives the same answer to the question for the type.</summary>
    private void Respond(string source, params DnsRecord[] records) => Respond(source, question => question.Type == DnsType.Ptr ? records : []);

    /// <summary>Somebody who answers questions of simple clients with IPv4.</summary>
    private void Respond(string source, Func<(ushort Id, string Name, DnsType Type), DnsRecord[]> answer)
    {
        _network.Sent += message =>
        {
            if (message.Socket is not { IsResponder: false } || !message.Source.IsIPv4 || !DnsMessage.TryRead(message.Bytes, out var question)) return;
            List<DnsRecord> records = [];
            foreach (var asked in question.Questions)
            {
                if (!asked.WantsUnicast) records.AddRange(answer((question.Id, asked.Name.ToString(), asked.Type))); // Each question is there twice.
            }
            if (records.Count > 0) _network.Send(source, 5353, Answer(question.Id, [(Type, DnsType.Ptr)], [.. records]), message.Source.ToAddress().ToString(), message.Source.Port);
        };
    }
}
