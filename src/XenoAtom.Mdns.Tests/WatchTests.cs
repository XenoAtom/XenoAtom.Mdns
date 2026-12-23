// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>A browser that follows the services for a long time.</summary>
[TestClass]
public class WatchTests
{
    private const string Type = "_melody._tcp";

    private readonly TestNetwork _network = new();

    private TestMachine Pc => field ??= _network.CreateMachine("192.0.2.50/24");

    [TestMethod]
    public void First_list_comes_with_the_first_answers()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        using var watch = Watch();
        var (time, list) = Follow(watch, 5).Single();
        Assert.AreEqual("lab-pc", list);
        Assert.IsLessThanOrEqualTo(0.4, time);
    }

    [TestMethod]
    public void First_list_is_empty_after_a_second_when_nobody_answers()
    {
        using var watch = Watch();
        var (time, list) = Follow(watch, 60).Single();
        Assert.AreEqual("", list);
        Assert.AreEqual(1, time, 0.11);
    }

    [TestMethod]
    public void Questions_become_rare()
    {
        // RFC 6762, section 5.2: the first one after 20 to 120 ms, then each pause is twice as long, up to the time that the program wants.
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        _network.Take();
        var start = _network.Time.Now;
        using var watch = Watch(20);
        _network.Advance(100);
        var times = _network.Take().Where(static message => message.Socket is { IsResponder: false }).Select(static message => message.Time).ToArray();
        Assert.IsTrue((times[0] - start).TotalMilliseconds is >= 20 and <= 120);
        CollectionAssert.AreEqual((double[])[1, 2, 4, 8, 16, 20, 20, 20], times.Zip(times[1..]).Select(static pair => Math.Round((pair.Second - pair.First).TotalSeconds, 2)).ToArray(), "One question is enough for everything, and nobody is asked twice who has answered");
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(10)]
    [DataRow(60)]
    public void Changes_are_seen_in_time(int interval)
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (responder, announcement) = machine.Announce("melody");
        using var watch = Watch(interval);
        Assert.AreEqual("lab-pc", Follow(watch, 200)[^1].List);

        // A new one
        _network.CreateMachine("192.0.2.2/24").Announce("other", "second", port: 80);
        Expect("lab-pc, second", interval + 1);

        // Another text and other addresses
        announcement.SetText([new("key", "1f")]);
        Expect("lab-pc key=1f, second", interval + 1);
        announcement.SetText([new("key", "2e")]);
        Expect("lab-pc key=2e, second", interval + 1);
        announcement.SetText([new("key", "1f")]);
        Expect("lab-pc key=1f, second", interval + 1);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24", "192.0.2.99/24");
        Expect("lab-pc key=1f 192.0.2.99, second", interval + 1);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24");
        Expect("lab-pc key=1f, second", interval + 1);

        // One that goes with a goodbye, which the browser cannot hear, and one that loses its power
        _ = responder.DisposeAsync();
        Expect("second", interval + 6.5);
        _network.Cable.Sockets.RemoveAll(static socket => socket.CardName == "eth0" && socket.Address.ToAddress().ToString() == "192.0.2.2");
        Expect("", interval + 6.5);

        void Expect(string expected, double longest)
        {
            var lists = Follow(watch, 3 * interval + 20);
            Assert.AreEqual(expected, string.Join(" | ", lists.Select(static entry => entry.List)));
            Assert.IsLessThanOrEqualTo(longest, lists[0].Time);
        }
    }

    [TestMethod]
    public void Firewall_of_Windows_lets_all_answers_in()
    {
        // The answers come soon after a question, also with long pauses between the questions and when packets are lost.
        Pc.HasFirewall = true;
        var (_, announcement) = _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        _network.Cable.Loss = 0.1;
        _network.Cable.MaxDelay = TimeSpan.FromMilliseconds(200);
        using var watch = Watch(60);
        Assert.AreEqual("lab-pc", string.Join(" | ", Follow(watch, 3600).Select(static entry => entry.List)));
        announcement.SetText([new("key", "1f")]);
        Assert.AreEqual("lab-pc key=1f", string.Join(" | ", Follow(watch, 200).Select(static entry => entry.List)));
    }

    [TestMethod]
    public void Changes_of_a_simple_responder_are_seen_too()
    {
        // It only sends what was asked for, and needs some time for it.
        var (port, text, address) = (80, "a=1", "192.0.2.9");
        Respond(question => question.Type switch
        {
            DnsType.Ptr => [Ptr(Type, $"lab-pc.{Type}")],
            DnsType.Srv => [Srv($"lab-pc.{Type}", "x", port)],
            DnsType.Txt => [Txt($"lab-pc.{Type}", text)],
            DnsType.A => [A("x", address)],
            _ => [],
        }, 0.25);
        using var watch = Watch();
        var (time, list) = Follow(watch, 40).Single();
        Assert.AreEqual("lab-pc a=1", list, "No list before all is known");
        Assert.IsLessThan(1.5, time);
        text = "a=2";
        Assert.AreEqual("lab-pc a=2", Follow(watch, 30).Single().List);
        address = "192.0.2.10";
        Assert.HasCount(1, Follow(watch, 30));
        port = 81;
        Assert.HasCount(1, Follow(watch, 30));
        Assert.IsEmpty(Follow(watch, 30));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Windows 11 answers directly only when the question wants it, and then with the number 0")]
    [DataRow(false, DisplayName = "A very simple device does not know the bit that wants it")]
    public async Task Machine_that_knows_only_one_kind_of_question_is_found(bool isWindows)
    {
        _network.Sent += message =>
        {
            if (message.Socket is not { IsResponder: false } || !DnsMessage.TryRead(message.Bytes, out var question)) return;
            List<DnsRecord> records = [];
            foreach (var asked in question.Questions)
            {
                if (asked.WantsUnicast != isWindows) continue;
                if (asked.Type == DnsType.Ptr) records.Add(Ptr(Type, $"lab-pc.{Type}"));
                if (asked.Type is DnsType.Ptr or DnsType.Srv) records.AddRange(Srv($"lab-pc.{Type}", "x", 80), Txt($"lab-pc.{Type}"));
                if (asked.Type == DnsType.A) records.Add(A("x", "192.0.2.9"));
            }
            if (records.Count > 0) _network.Send("192.0.2.9", 5353, isWindows ? Answer([.. records]) : Answer(question.Id, [(Type, DnsType.Ptr)], [.. records]), "192.0.2.50", message.Source.Port);
        };
        var seconds = isWindows ? 1 : 3;
        Assert.HasCount(1, await _network.Time.FinishAsync(Pc.CreateBrowser().FindAsync(Type, TimeSpan.FromSeconds(seconds)), seconds));
        Assert.IsNotNull(await _network.Time.FinishAsync(Pc.CreateBrowser().ResolveAsync("lab-pc", Type, TimeSpan.FromSeconds(seconds)), seconds));
        using var watch = Watch();
        Assert.AreEqual("lab-pc", string.Join(" | ", Follow(watch, 600).Select(static entry => entry.List)));
    }

    [TestMethod]
    public void Part_that_never_comes_is_asked_for_four_times_in_a_round()
    {
        Respond(static question => question.Type switch { DnsType.Ptr => [Ptr(Type, $"lab-pc.{Type}")], DnsType.Srv => [Srv($"lab-pc.{Type}", "x", 80)], DnsType.Txt => [Txt($"lab-pc.{Type}")], _ => [] });
        using var watch = Watch(60);
        Assert.AreEqual("", Follow(watch, 300).Single().List);
        _network.Take();
        Follow(watch, 600);
        var questions = _network.Take().Where(static message => message.Socket is not null).ToArray();
        Assert.IsTrue(questions.Length is > 20 and <= 50, $"{questions.Length} questions in ten rounds");
    }

    [TestMethod]
    public void Strangers_who_come_and_go_leave_places_for_others()
    {
        // The limit is 4,096 services.
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/16");
        using var watch = Watch();
        var (id, port) = TakeQuestion();
        string[] names = [.. Enumerable.Range(0, 5).Select(static i => $"s{i}.{Type}")];
        for (var i = 0; i < 1100; i++)
        {
            foreach (var ttl in (ReadOnlySpan<uint>)[10, 0]) _network.Send($"192.0.{100 + i / 200}.{1 + i % 200}", 5353, Answer(id, [(Type, DnsType.Ptr)], [.. names.Select(name => Ptr(Type, name, ttl))]), "192.0.2.50", port);
            _network.Advance(0);
        }
        _network.CreateMachine("192.0.2.1/16").Announce("melody");
        Assert.AreEqual("lab-pc", Follow(watch, 20)[^1].List);

        // All at the same time
        (id, port) = TakeQuestion();
        for (var i = 0; i < 1100; i++) _network.Send($"192.0.{100 + i / 200}.{1 + i % 200}", 5353, Answer(id, [(Type, DnsType.Ptr)], Ptr(Type, names[0]), Srv(names[0], $"host-{i}", 80), Txt(names[0]), A($"host-{i}", "192.0.2.9")), "192.0.2.50", port);
        _network.Advance(0.5);
        Assert.IsTrue(watch.Lists.TryRead(out var list));
        Assert.HasCount(1101, list);
        Assert.AreEqual("lab-pc", list[0].Name);

        (ushort, int) TakeQuestion()
        {
            _network.Take();
            while (true)
            {
                if (_network.Take().LastOrDefault(static message => message.Socket is { IsResponder: false }) is { } question) return ((ushort)((question.Bytes[0] << 8) | question.Bytes[1]), question.Source.Port);
                _network.Advance(0.1);
            }
        }
    }

    [TestMethod]
    [DataRow(1, 5, true)]
    [DataRow(1, 5, false)]
    [DataRow(10, 7, true)]
    [DataRow(60, 8, true)]
    [DataRow(60, 8, false)]
    public void Addresses_of_a_kind_that_is_gone_are_left_out(int interval, int extra, bool isIPv4Lost)
    {
        // Nobody says it to a simple client. A machine that has lost IPv4 would be shown with its old address for ever, and as the first one.
        var machine = _network.CreateMachine("192.0.2.1/24", "fe80::1/64");
        machine.Announce("melody");
        Pc.Plug("eth0", _network.Cable, isIPv4Lost ? "fe80::50/64" : "192.0.2.50/24");
        using var watch = Watch(interval);
        Assert.AreEqual("lab-pc 192.0.2.1 fe80::1%1", Last(FollowAddresses()));
        foreach (var (addresses, rest) in (ReadOnlySpan<(string, string)>)[isIPv4Lost ? ("fe80::1/64", "fe80::1%1") : ("192.0.2.1/24", "192.0.2.1"), ("192.0.2.1/24 fe80::1/64", "192.0.2.1 fe80::1%1")])
        {
            machine.Plug("eth0", _network.Cable, addresses.Split(' '));
            var lists = FollowAddresses();
            Assert.AreEqual($"lab-pc {rest}", Last(lists));
            Assert.HasCount(1, lists);
            Assert.IsLessThanOrEqualTo(interval + extra, lists[0].Time);
        }

        List<(double Time, string List)> FollowAddresses() => Follow(watch, (2 * interval) + 30, static instance => $"{instance.Name} {string.Join(' ', instance.Addresses)}");

        static string Last(List<(double Time, string List)> lists) => lists[^1].List;
    }

    [TestMethod]
    [DataRow(1, 10)]
    [DataRow(10, 31)]
    [DataRow(60, 136)]
    public void What_nobody_tells_any_more_is_left_out(int interval, int seconds)
    {
        // The machine goes on to tell its service, but not the text, and then not the address.
        var hasText = true;
        var hasAddress = true;
        Respond(question => question.Type switch
        {
            DnsType.Ptr => [Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80)],
            DnsType.Txt when hasText => [Txt($"a.{Type}", "n=1")],
            DnsType.A when hasAddress => [A("x", "192.0.2.9")],
            _ => [],
        });
        using var watch = Watch(interval);
        Assert.AreEqual("a n=1", Follow(watch, 200).Single().List);
        hasText = false;
        Expect("a", seconds);
        hasText = true;
        Expect("a n=1", interval + 1);
        hasAddress = false;
        Expect("", seconds);
        hasAddress = true;
        Expect("a n=1", interval + 1);

        void Expect(string expected, double seconds)
        {
            var lists = Follow(watch, 200);
            Assert.AreEqual(expected, string.Join(" | ", lists.Select(static entry => entry.List)));
            Assert.IsLessThanOrEqualTo(seconds, lists[0].Time);
        }
    }

    [TestMethod]
    public void Text_that_comes_late_is_seen()
    {
        // The first ten answers are lost.
        var questions = 0;
        Respond(question => question.Type switch
        {
            DnsType.Ptr => [Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80), A("x", "192.0.2.9")],
            DnsType.Txt when ++questions > 10 => [Txt($"a.{Type}", "n=1")],
            _ => [],
        });
        using var watch = Watch();
        Assert.AreEqual(" | a | a n=1", string.Join(" | ", Follow(watch, 120).Select(static entry => entry.List)));
    }

    [TestMethod]
    public void Address_that_another_machine_tells_is_followed()
    {
        // Two others tell the address of the machine with the service, and each time another one is faster.
        string? first = "192.0.2.9";
        string? second = "192.0.2.10";
        var count = 0;
        Respond(static question => question.Type == DnsType.Ptr ? [Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80), Txt($"a.{Type}")] : []);
        _network.Sent += message =>
        {
            if (message.Socket is null || !DnsMessage.TryRead(message.Bytes, out var question) || !Format(message.Bytes).Contains("? x.local A ", StringComparison.Ordinal)) return;
            foreach (var (source, address) in ++count % 2 == 0 ? [("192.0.2.1", first), ("192.0.2.2", second)] : (ReadOnlySpan<(string, string?)>)[("192.0.2.2", second), ("192.0.2.1", first)])
            {
                if (address is not null) _network.Send(source, 5353, Answer(question.Id, [("x", DnsType.A)], A("x", address)), "192.0.2.50", message.Source.Port);
            }
        };
        using var watch = Watch();
        var expected = Follow(watch, 200, Show).Single().List;
        Assert.IsGreaterThan(20, count);

        // The one that counts has another address, then it ends, then both end, and then it comes back.
        ref var counting = ref expected == "a 192.0.2.9" ? ref first : ref second;
        counting = "192.0.2.77";
        Expect("a 192.0.2.77", 11);
        counting = null;
        Expect($"a {first ?? second}", 15);
        first = second = null;
        Expect("", 28);
        counting = "192.0.2.78";
        Expect("a 192.0.2.78", 11);

        void Expect(string expected, double seconds)
        {
            var (time, list) = Follow(watch, 100, Show).Single();
            Assert.AreEqual(expected, list);
            Assert.IsLessThanOrEqualTo(seconds, time);
        }

        static string Show(MdnsInstance instance) => $"{instance.Name} {string.Join(' ', instance.Addresses)}";
    }

    [TestMethod]
    public void Addresses_stay_when_two_of_three_answers_are_lost()
    {
        // Two services of one machine, which tells its IPv4 address in its first answer, and then only when it is asked for the third time. The one for IPv6 always comes.
        string[] names = [$"a.{Type}", $"b.{Type}"];
        var rounds = 0;
        var questions = 0;
        Respond(question => question.Type switch
        {
            DnsType.Ptr => [.. names.SelectMany(static name => (DnsRecord[])[Ptr(Type, name), Srv(name, "x", 80), Txt(name)]), A("x", rounds++ == 0 ? "192.0.2.9" : "2001:db8::1")],
            DnsType.Aaaa => [A("x", "2001:db8::1")],
            DnsType.A when ++questions % 3 == 0 => [A("x", "192.0.2.9")],
            _ => [],
        }, delay: 0.5);
        using var watch = Watch();
        Follow(watch, 30);
        Assert.IsEmpty(Follow(watch, 300));
        Assert.IsGreaterThan(90, questions);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Text_and_addresses_stay_when_they_are_lost_for_a_whole_round(bool hasIPv6)
    {
        var (addresses, texts) = (0, 0);
        Respond(question => question.Type switch
        {
            DnsType.Ptr => [Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80)],
            DnsType.Txt when texts++ % 5 == 0 => [Txt($"a.{Type}", "n=1")],
            DnsType.A when addresses++ % 5 == 0 => hasIPv6 ? [A("x", "192.0.2.9"), A("x", "2001:db8::9")] : [A("x", "192.0.2.9")],
            _ => [],
        });
        using var watch = Watch();
        Assert.AreEqual(hasIPv6 ? "a n=1 2001:db8::9" : "a n=1", Follow(watch, 300).Single().List);
        Assert.IsTrue(addresses > 70 && texts > 70);
    }

    [TestMethod]
    public void Text_that_is_never_there_is_asked_for_once_in_a_round()
    {
        var questions = 0;
        Respond(question =>
        {
            if (question.Type == DnsType.Txt) questions++;
            return question.Type == DnsType.Ptr ? [Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80), A("x", "192.0.2.9")] : [];
        });
        using var watch = Watch();
        _network.Advance(60);
        questions = 0;
        _network.Advance(100);
        Assert.AreEqual(10, questions);
    }

    [TestMethod]
    public void Long_list_that_changes_all_the_time_comes_less_often()
    {
        // It is as expensive as it is long. Strangers must not keep us busy with it.
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/16");
        var (id, port) = ((ushort)0, 0);
        _network.Sent += message =>
        {
            if (message.Socket is { IsResponder: false }) (id, port) = ((ushort)((message.Bytes[0] << 8) | message.Bytes[1]), message.Source.Port);
        };
        using var watch = Watch();
        _network.Advance(0.2);
        TellAll(80);
        _network.Advance(1);
        Assert.IsTrue(watch.Lists.TryRead(out _));
        var count = 0;
        var timers = _network.Time.FiredTimers;
        for (var i = 0; i < 75; i++)
        {
            if (i % 5 == 0) TellAll(81 + i); // They are only remembered when they answer again.
            else Tell(1, 0, 81 + i);
            _network.Advance(0.2);
            if (!watch.Lists.TryRead(out var list)) continue;
            Assert.HasCount(4096, list);
            count++;
        }
        Assert.IsInRange(3, 5, count, "In 15 seconds");
        Assert.IsLessThan(1000, _network.Time.FiredTimers - timers, "It must not look all the time whether it can come");
        _network.Advance(5);
        Assert.IsTrue(watch.Lists.TryRead(out var last));
        Assert.AreEqual(155, last.Max(static instance => instance.Port), "The last change is there too");

        void TellAll(int servicePort)
        {
            for (var i = 0; i < 16 * 8; i++) Tell(1 + i / 8, i % 8, servicePort);
        }

        void Tell(int sender, int part, int servicePort)
        {
            var names = Enumerable.Range(0, 32).Select(n => $"{sender}-{part}-{n}.{Type}").ToArray();
            _network.Send($"192.0.77.{sender}", 5353, Answer(id, [(Type, DnsType.Ptr)], [.. names.Select(static name => Ptr(Type, name)), .. names.Select(name => Srv(name, "x", servicePort)), .. names.Select(static name => Txt(name)), A("x", "192.0.77.1")]), "192.0.2.50", port);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(100)]
    public void Service_whose_text_never_comes_stays_in_the_list(int count)
    {
        // Its text is asked for again and again. The service must not disappear meanwhile.
        var names = Enumerable.Range(0, count).Select(static i => $"service {i}.{Type}").ToArray();
        Respond(question => question.Type == DnsType.Ptr ? [.. names.Select(static name => Ptr(Type, name)), .. names.Select(static name => Srv(name, "x", 80)), A("x", "192.0.2.9")] : []);
        using var watch = Watch();
        var length = -1; // The first list can be empty.
        for (var i = 0; i < 600; i++)
        {
            _network.Advance(0.1);
            if (!watch.Lists.TryRead(out var list)) continue;
            Assert.IsGreaterThan(length, list.Length, $"After {i / 10.0} s");
            length = list.Length;
        }
        Assert.AreEqual(count, length);
    }

    [TestMethod]
    public void Services_of_a_card_that_goes_give_their_places_back()
    {
        for (var i = 0; i < 2; i++)
        {
            var names = Enumerable.Range(100 * i, 100).Select(static i => $"service {i}.{Type}").ToArray();
            Respond(question => question.Type == DnsType.Ptr ? [.. names.Select(static name => Ptr(Type, name)), .. names.Select(static name => Srv(name, "x", 80)), A("x", "192.0.2.9")] : []);
        }
        using var watch = Watch();
        for (var i = 0; i < 25; i++)
        {
            Pc.Unplug("eth0");
            Pc.Plug("eth0", _network.Cable, "192.0.2.50/24");
            _network.Advance(3); // The texts do not come.
        }
        _network.Advance(1);
        Assert.IsTrue(watch.Lists.TryRead(out var list));
        Assert.HasCount(200, list);
    }

    [TestMethod]
    [DataRow(true, false, false, DisplayName = "They are on different machines")]
    [DataRow(false, true, false, DisplayName = "They have different ports")]
    [DataRow(false, false, true, DisplayName = "They have different texts")]
    public void Order_of_the_list_does_not_depend_on_who_is_faster(bool hasOtherHost, bool hasOtherPort, bool hasOtherText)
    {
        var isFirst = true;
        _network.Sent += message =>
        {
            if (message.Socket is null || !DnsMessage.TryRead(message.Bytes, out var question)) return;
            foreach (var number in isFirst ? (ReadOnlySpan<int>)[1, 2, 3] : [3, 1, 2])
            {
                var host = hasOtherHost ? $"x{number % 2}{number}" : "x";
                _network.Send($"192.0.2.{number}", 5353, Answer(question.Id, [(Type, DnsType.Ptr)], Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", host, hasOtherPort ? number : 80), Txt($"a.{Type}", hasOtherText ? $"n={number % 2}{number}" : "n"), A(host, "192.0.2.9")), "192.0.2.50", message.Source.Port);
            }
        };
        using var first = Watch();
        var expected = Follow(first, 5, Show).Single().List;
        Assert.HasCount(3, expected.Split(", "));
        isFirst = false;
        using var second = Watch();
        Assert.AreEqual(expected, Follow(second, 5, Show).Single().List);

        static string Show(MdnsInstance instance) => $"{instance.HostName}:{instance.Port} {instance.Text.Single()}";
    }

    [TestMethod]
    [DoNotParallelize] // It measures the memory of the process.
    public void Hosts_that_are_asked_for_need_no_memory()
    {
        // A stranger tells the same service again and again, each time on another host. No round begins meanwhile.
        _network.IsRecording = false;
        Peer target = default;
        ushort id = 0;
        _network.Sent += message =>
        {
            if (message.Socket is not null) (target, id) = (message.Source, (ushort)((message.Bytes[0] << 8) | message.Bytes[1]));
        };
        using var watch = Watch(3600);
        _network.Advance(1024);
        Change(1100);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        Change(8000);
        Assert.IsLessThan(500_000, GC.GetTotalMemory(forceFullCollection: true) - before);

        void Change(int count)
        {
            for (var i = 0; i < count; i++)
            {
                _network.Send("192.0.2.9", 5353, Answer(id, [(Type, DnsType.Ptr)], Ptr(Type, $"a.{Type}", ttl: 0)), "192.0.2.50", target.Port);
                _network.Send("192.0.2.9", 5353, Answer(id, [(Type, DnsType.Ptr)], Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", $"host-{count}-{i}", 80), Txt($"a.{Type}")), "192.0.2.50", target.Port);
                _network.Advance(0.05);
            }
        }
    }

    [TestMethod]
    [DoNotParallelize] // It measures the memory of the process.
    public void Names_that_change_all_the_time_need_no_memory()
    {
        _network.IsRecording = false;
        Peer target = default;
        ushort id = 0;
        _network.Sent += message =>
        {
            if (message.Socket is not null) (target, id) = (message.Source, (ushort)((message.Bytes[0] << 8) | message.Bytes[1]));
        };
        using var watch = Watch();
        _network.Advance(1);
        Change(100);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        Change(20_000);
        Assert.IsLessThan(300_000, GC.GetTotalMemory(forceFullCollection: true) - before);

        void Change(int count)
        {
            for (var i = 0; i < count; i++)
            {
                _network.Send("192.0.2.9", 5353, Answer(id, [(Type, DnsType.Ptr)], Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", $"host-{i}", 80), Txt($"a.{Type}", $"n={i}")), "192.0.2.50", target.Port);
                _network.Advance(0.001);
            }
        }
    }

    [TestMethod]
    public void Lost_answers_do_not_remove_a_service()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        using var watch = Watch();
        Assert.HasCount(1, Follow(watch, 60));

        // For five seconds nothing arrives, at any point of the round.
        for (var i = 0; i < 40; i++)
        {
            _network.Cable.Loss = 1;
            Assert.IsEmpty(Follow(watch, 5));
            _network.Cable.Loss = 0;
            Assert.IsEmpty(Follow(watch, 10.3));
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void Services_stay_in_the_list_of_a_bad_network(int seed)
    {
        // Each message is lost with 10 %, so nearly every fifth question has no answer.
        var network = new TestNetwork(seed) { IsRecording = false };
        network.Cable.MaxDelay = TimeSpan.FromMilliseconds(50);
        network.Cable.Copies = 0.1;
        for (var i = 1; i <= 10; i++) network.CreateMachine($"192.0.2.{i}/24", $"fe80::{i}/64").Announce($"host-{i}", $"service {i}");
        network.Advance(10);
        network.Cable.Loss = 0.1;
        using var watch = new BrowserCore(network.CreateMachine("192.0.2.50/24", "fe80::50/64").Network, BrowserQuestion.CreateForType(Type, "type"), null, TimeSpan.FromSeconds(10));
        watch.Start();
        network.Advance(30);
        Assert.IsTrue(watch.Lists.TryRead(out var list));
        Assert.HasCount(10, list);
        for (var i = 0; i < 3600; i++)
        {
            network.Advance(1);
            if (watch.Lists.TryRead(out list)) Assert.HasCount(10, list, $"After {i} s");
        }
    }

    [TestMethod]
    public void Many_services_that_are_gone_are_asked_for_with_one_question()
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        for (var i = 0; i < 100; i++) responder.Add(new MdnsService($"service {i}", Type, 1000 + i));
        responder.Start();
        _network.Advance(10);
        using var watch = Watch();
        Assert.HasCount(100, Follow(watch, 60)[^1].List.Split(','));
        _network.Take();
        _network.Cable.Loss = 1;
        Assert.AreEqual("", Follow(watch, 20).Single().List);
        Assert.IsLessThanOrEqualTo(8, _network.Take().Length);
    }

    [TestMethod]
    public void Goodbye_that_arrives_counts_at_once()
    {
        // Our browser cannot hear the ones for the group. Some send it as an answer.
        var records = new[] { Ptr(Type, $"a.{Type}"), Srv($"a.{Type}", "x", 80), Txt($"a.{Type}"), A("x", "192.0.2.9") };
        Respond(question => question.Type is DnsType.Ptr or DnsType.Srv ? records : []);
        using var watch = Watch();
        Assert.AreEqual("a", Follow(watch, 25).Single().List);
        records = [Ptr(Type, $"a.{Type}", 0)];
        var (time, list) = Follow(watch, 30).Single();
        Assert.AreEqual("", list);
        Assert.IsLessThanOrEqualTo(10.5, time);
        records = [Srv($"a.{Type}", "x", 80, 0)];
        Assert.IsEmpty(Follow(watch, 30));
    }

    [TestMethod]
    public void Cards_come_and_go()
    {
        var other = _network.CreateCable();
        _network.CreateMachine("192.0.2.1/24").Announce("first", "one");
        var second = _network.CreateMachine();
        second.Plug("eth0", other, "198.51.100.1/24");
        second.Announce("second", "two");
        _network.Advance(10);

        using var watch = Watch();
        Assert.AreEqual("one", Follow(watch, 30).Single().List);
        Pc.Plug("eth1", other, "198.51.100.50/24");
        var (time, list) = Follow(watch, 30).Single();
        Assert.AreEqual("one, two", list);
        Assert.IsLessThanOrEqualTo(0.5, time, "A new card is asked at once");
        Pc.Unplug("eth0");
        (time, list) = Follow(watch, 30).Single();
        Assert.AreEqual("two", list);
        Assert.IsLessThanOrEqualTo(0.3, time);
        Pc.Unplug("eth1");
        Assert.AreEqual("", Follow(watch, 30).Single().List);
        Assert.AreEqual(0, Pc.OpenSockets);
        Assert.AreEqual(0, _network.Time.ActiveTimers, "Nothing to do without a card");
        Pc.Plug("eth0", _network.Cable, "192.0.2.50/24");
        Assert.AreEqual("one", Follow(watch, 30).Single().List);
    }

    [TestMethod]
    public void Card_that_changes_its_address_is_asked_again()
    {
        _network.CreateMachine("192.0.2.1/24", "10.0.0.1/8").Announce("melody");
        _network.Advance(10);
        using var watch = Watch();
        Follow(watch, 30);
        Pc.Plug("eth0", _network.Cable, "10.0.0.50/8");
        Assert.AreEqual("lab-pc 192.0.2.1", Follow(watch, 30)[^1].List);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(10)]
    [DataRow(60)]
    public void Service_that_leaves_a_subtype_is_removed(int interval)
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("host");
        var announcement = responder.Add(new MdnsService("printer", Type, 80) { Subtypes = ["_printer"] });
        responder.Start();
        _network.Advance(10);
        using var watch = new BrowserCore(Pc.Network, BrowserQuestion.CreateForType($"_printer._sub.{Type}", "type"), null, TimeSpan.FromSeconds(interval));
        watch.Start();
        _network.Advance(10);
        Assert.IsTrue(watch.Lists.TryRead(out var before));
        Assert.HasCount(1, before);

        // The service stays, but does not belong to the subtype any more. A simple client does not hear the goodbye.
        _ = announcement.DisposeAsync();
        var replacement = responder.Add(new MdnsService("printer", Type, 80));
        _network.Advance(interval + 10);

        Assert.IsTrue(replacement.IsAnnounced);
        Assert.IsTrue(watch.Lists.TryRead(out var after), "There is a new list without it");
        Assert.IsEmpty(after);
    }

    [TestMethod]
    public void Subtype_stays_when_answers_are_lost()
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("host");
        responder.Add(new MdnsService("printer", Type, 80) { Subtypes = ["_printer"] });
        responder.Start();
        _network.Advance(10);
        using var watch = new BrowserCore(Pc.Network, BrowserQuestion.CreateForType($"_printer._sub.{Type}", "type"), null, TimeSpan.FromSeconds(1));
        watch.Start();
        _network.Advance(60);
        Assert.IsTrue(watch.Lists.TryRead(out var before));
        Assert.HasCount(1, before);

        _network.Cable.Loss = 1;
        _network.Advance(5);
        _network.Cable.Loss = 0;
        _network.Advance(30);

        Assert.IsFalse(watch.Lists.TryRead(out _), "It has not changed");
    }

    [TestMethod]
    public void Card_that_does_not_work_is_tried_again()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        Pc.OpenErrors["eth0"] = SocketError.NetworkDown;
        using var watch = Watch();
        Assert.AreEqual("", Follow(watch, 300).Single().List);
        Assert.IsLessThan(20, Pc.OpenedSockets);
        Pc.OpenErrors.Clear();
        Assert.AreEqual("lab-pc", Follow(watch, 61).Single().List);

        // It fails while it is in use.
        Pc.SendErrors["eth0"] = SocketError.NetworkUnreachable;
        Assert.AreEqual("", Follow(watch, 60).Single().List);
        Pc.SendErrors.Clear();
        _network.Take();
        Assert.AreEqual("lab-pc", Follow(watch, 61).Single().List);
        var times = _network.Take().Where(static message => message.Socket is { IsResponder: false }).Select(static message => message.Time).ToArray();
        CollectionAssert.AreEqual((double[])[1, 2, 4], times.Zip(times[1..]).Take(3).Select(static pair => Math.Round((pair.Second - pair.First).TotalSeconds, 2)).ToArray(), "It begins again with short pauses");
    }

    [TestMethod]
    public void Days_need_no_more_memory_and_little_traffic()
    {
        _network.IsRecording = false;
        var questions = 0;
        _network.Sent += message => questions += message.Socket is { IsResponder: false } ? 1 : 0;
        for (var i = 1; i <= 3; i++) _network.CreateMachine($"192.0.2.{i}/24").Announce($"host-{i}", $"service {i}");
        using var watch = Watch(300);
        Follow(watch, 600);
        questions = 0;
        var count = _network.MessageCount;
        for (var i = 0; i < 24; i++) _network.Advance(3600);
        Assert.IsFalse(watch.Lists.TryRead(out _), "Nothing has changed");
        Assert.AreEqual(24 * 12, questions, "One every five minutes");
        Assert.IsLessThanOrEqualTo(24 * 12 * 7, _network.MessageCount - count, "Each responder answers, and says to all from time to time what it has");
    }

    // ---- What the program sees

    [TestMethod]
    public async Task Slow_reader_gets_the_last_list()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        await using var lists = Pc.CreateBrowser().WatchAsync(Type).GetAsyncEnumerator();
        var next = lists.MoveNextAsync();
        _network.Advance(1);
        Assert.IsTrue(await next);
        Assert.AreEqual("lab-pc", lists.Current.Single().Name);

        for (var i = 2; i <= 9; i++)
        {
            _network.CreateMachine($"192.0.2.{i}/24").Announce($"host-{i}", $"service {i}");
            _network.Advance(30);
        }
        Assert.IsTrue(await lists.MoveNextAsync());
        Assert.HasCount(9, lists.Current);
        lists.Current.AsSpan().Clear(); // The program can do with it what it wants.
        next = lists.MoveNextAsync();
        _network.Advance(60);
        _network.CreateMachine("192.0.2.10/24").Announce("host-10", "service 10");
        _network.Advance(30);
        Assert.IsTrue(await next);
        Assert.HasCount(10, lists.Current);
    }

    [TestMethod]
    public async Task End_of_the_loop_closes_everything()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        var reading = Read();
        await _network.Time.AdvanceUntilAsync(reading, TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, Pc.OpenSockets);
        Assert.AreEqual(0, _network.Time.ActiveTimers);

        async Task Read()
        {
            await foreach (var list in Pc.CreateBrowser().WatchAsync(Type))
            {
                if (list.Length == 1) break;
            }
        }
    }

    [TestMethod]
    public async Task Cancellation_ends_the_loop()
    {
        using var cancellation = new CancellationTokenSource();
        await using var lists = Pc.CreateBrowser().WatchAsync(Type, cancellation.Token).GetAsyncEnumerator(CancellationToken.None);
        var next = lists.MoveNextAsync();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await next);
        Assert.AreEqual(0, Pc.OpenSockets);
        Assert.AreEqual(0, _network.Time.ActiveTimers);

        // The same with the token of the loop
        await using var others = Pc.CreateBrowser().WatchAsync(Type).WithCancellation(cancellation.Token).GetAsyncEnumerator();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await others.MoveNextAsync());
    }

    [TestMethod]
    public async Task Error_inside_comes_to_the_program()
    {
        await using var lists = Pc.CreateBrowser().WatchAsync(Type).GetAsyncEnumerator();
        var next = lists.MoveNextAsync();
        Pc.SendFault = new NotSupportedException("From the test");
        _network.Advance(1);
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await next);
        Assert.IsInstanceOfType<NotSupportedException>(exception.InnerException);
        Assert.AreEqual(0, Pc.OpenSockets);
    }

    private BrowserCore Watch(double interval = 10)
    {
        var watch = new BrowserCore(Pc.Network, BrowserQuestion.CreateForType(Type, "type"), null, TimeSpan.FromSeconds(interval));
        watch.Start();
        return watch;
    }

    /// <summary>Somebody who answers questions of simple clients with IPv4.</summary>
    private void Respond(Func<(string Name, DnsType Type), DnsRecord[]> answer, double delay = 0)
    {
        _network.Sent += message =>
        {
            if (message.Socket is not { IsResponder: false } || !DnsMessage.TryRead(message.Bytes, out var question)) return;
            List<DnsRecord> records = [];
            foreach (var asked in question.Questions)
            {
                if (!asked.WantsUnicast) records.AddRange(answer((asked.Name.ToString(), asked.Type))); // Each question is there twice.
            }
            if (records.Count == 0) return;
            var bytes = Answer(question.Id, [(Type, DnsType.Ptr)], [.. records]);
            _network.Time.Plan(TimeSpan.FromSeconds(delay), () => _network.Send("192.0.2.9", 5353, bytes, "192.0.2.50", message.Source.Port));
        };
    }

    /// <summary>Moves the clock, and gets all lists with the time when they came. A service is its name, its text, and its addresses besides the first one.</summary>
    private List<(double Time, string List)> Follow(BrowserCore watch, double seconds) => Follow(watch, seconds, static instance => string.Join(' ', [instance.Name, .. instance.Text, .. instance.Addresses.Skip(1)]));

    private List<(double Time, string List)> Follow(BrowserCore watch, double seconds, Func<MdnsInstance, string> show)
    {
        List<(double, string)> lists = [];
        for (var i = 1; i <= Math.Round(seconds * 10); i++)
        {
            _network.Advance(0.1);
            if (watch.Lists.TryRead(out var list)) lists.Add((i / 10.0, string.Join(", ", list.Select(show))));
        }
        return lists;
    }
}
