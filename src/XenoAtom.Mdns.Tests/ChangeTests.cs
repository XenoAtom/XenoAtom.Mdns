// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Protocol;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>What changes while a responder runs: texts and services that end (RFC 6762, sections 8.4 and 10.1).</summary>
[TestClass]
public class ChangeTests
{
    private const string Service = "lab-pc._melody._tcp";

    private readonly TestNetwork _network = new();

    // ---- Texts

    [TestMethod]
    public void New_text_is_announced_without_a_question()
    {
        var (_, announcement) = Start();
        announcement.SetText([new MdnsTextEntry("state", "ready")]);
        _network.Advance(10);
        var messages = _network.Take();
        CollectionAssert.AreEqual((double[])[0, 1, 3], messages.Select(message => (message.Time - messages[0].Time).TotalSeconds).ToArray());
        foreach (var message in messages) CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Txt 4500 |state=ready"], Records(message.Bytes));
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    public void Same_text_is_not_announced()
    {
        var (_, announcement) = Start(new MdnsTextEntry("a", "1"), new MdnsTextEntry("b"));
        announcement.SetText([new("a", "1"), new("b")]);
        _network.Advance(10);
        Assert.IsEmpty(_network.Take());
        announcement.SetText([new("a", "1")]);
        announcement.SetText([new("a", "1"), new("b")]);
        _network.Advance(10);
        Assert.AreEqual("Answer lab-pc._melody._tcp.local Txt 4500 |a=1|b", Records(_network.Take()[^1].Bytes)[0]);
    }

    [TestMethod]
    public void Text_that_changes_often_is_announced_ten_times_in_a_minute()
    {
        // RFC 6762, section 8.4
        var (_, announcement) = Start();
        for (var i = 0; i <= 600; i++)
        {
            announcement.SetText([new MdnsTextEntry("n", $"{i}")]);
            _network.Advance(0.1);
        }
        _network.Advance(20);
        var texts = _network.Take().SelectMany(static message => Records(message.Bytes)).ToArray();
        Assert.IsTrue(texts.Distinct().Count() is >= 10 and <= 12, $"{texts.Distinct().Count()} texts");
        Assert.IsTrue(texts[^1].EndsWith("n=600", StringComparison.Ordinal), $"The last text always arrives, and not {texts[^1]}");
    }

    [TestMethod]
    public void Text_before_the_start_is_the_first_one()
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        var announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700) { Text = [new("a", "1")] });
        announcement.SetText([new("a", "2")]);
        announcement.SetText([new("a", "3")]);
        responder.Start();
        _network.Advance(0.4);
        announcement.SetText([new("a", "4")]);
        _network.Advance(20);
        var texts = _network.Take().SelectMany(static message => Records(message.Bytes)).Where(static record => record.Contains(" Txt ", StringComparison.Ordinal)).Distinct().ToArray();
        CollectionAssert.AreEqual((string[])["Authority lab-pc._melody._tcp.local Txt 4500 |a=3", "Answer lab-pc._melody._tcp.local Txt 4500 |a=3", "Answer lab-pc._melody._tcp.local Txt 4500 |a=4"], texts);
    }

    [TestMethod]
    public void Old_text_is_not_sent_any_more()
    {
        var (_, announcement) = Start(new MdnsTextEntry("a", "1"));
        _network.Send("192.0.2.9", 5353, Ask("_melody._tcp", DnsType.Ptr, wantsUnicast: true));
        _network.Send("192.0.2.9", 5000, Ask("_melody._tcp", DnsType.Ptr));
        announcement.SetText([new("a", "2")]);
        _network.Advance(10);
        Assert.IsFalse(_network.Take().SelectMany(static message => Records(message.Bytes)).Any(static record => record.Contains("a=1", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Text_that_is_not_valid_changes_nothing()
    {
        var (_, announcement) = Start(new MdnsTextEntry("a", "1"));
        Assert.ThrowsExactly<ArgumentException>(() => announcement.SetText([new("a", "2"), new("A", "3")]));
        Assert.ThrowsExactly<ArgumentNullException>(() => announcement.SetText(null!));
        _network.Advance(10);
        Assert.IsEmpty(_network.Take());
    }

    // ---- Goodbyes

    [TestMethod]
    public async Task Responder_says_goodbye()
    {
        var (responder, announcement) = Start(new MdnsTextEntry("a", "1"));
        var closing = responder.DisposeAsync().AsTask();
        Assert.IsFalse(announcement.IsAnnounced);
        await closing;
        var messages = _network.Take();
        Assert.HasCount(1, messages);
        string[] expected =
        [
            "Answer melody.local A 0 192.0.2.1",
            "Answer lab-pc._melody._tcp.local Srv 0 melody.local 7700",
            "Answer lab-pc._melody._tcp.local Txt 0 |a=1",
            "Answer _melody._tcp.local Ptr 0 lab-pc._melody._tcp.local",
        ];
        CollectionAssert.AreEqual(expected, messages.SelectMany(static message => Records(message.Bytes)).ToArray(), "Nobody but us has these records, and another machine can have services of the same type");
        AssertNothingIsLeft();
    }

    [TestMethod]
    public async Task Goodbye_waits_for_a_second_after_the_last_answer()
    {
        // RFC 6762, section 6: a record goes to the group once in a second. A goodbye that is faster than the answer before it could be ignored, too.
        var (responder, _) = Start();
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
        var time = _network.Time.Now;
        _network.Advance(0.3);
        _network.Take();
        var closing = responder.DisposeAsync().AsTask();
        Assert.IsFalse(closing.IsCompleted);
        await _network.Time.AdvanceUntilAsync(closing, TimeSpan.FromSeconds(1));
        Assert.AreEqual(TimeSpan.FromSeconds(1), _network.Take()[^1].Time - time);
        AssertNothingIsLeft();
    }

    [TestMethod]
    public async Task Removed_service_says_goodbye_twice()
    {
        var (responder, announcement) = Start();
        var other = responder.Add(new MdnsService("other", "_melody._tcp", 7701));
        _network.Advance(10);
        _network.Take();
        await announcement.DisposeAsync();
        await announcement.DisposeAsync();
        Assert.IsFalse(announcement.IsAnnounced);
        Assert.IsTrue(other.IsAnnounced);
        _network.Advance(10);
        var messages = _network.Take();
        Assert.HasCount(2, messages);
        Assert.AreEqual(TimeSpan.FromSeconds(1), messages[1].Time - messages[0].Time);
        foreach (var message in messages)
        {
            CollectionAssert.AreEqual((string[])["Answer lab-pc._melody._tcp.local Srv 0 melody.local 7700", "Answer lab-pc._melody._tcp.local Txt 0 -", "Answer _melody._tcp.local Ptr 0 lab-pc._melody._tcp.local"], Records(message.Bytes));
        }
        // It is not known any more, and the other one is.
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
        _network.Send("192.0.2.9", 5353, Ask("_melody._tcp", DnsType.Ptr));
        _network.Advance(1);
        Assert.EndsWith(" other._melody._tcp.local", Records(_network.Take()[^1].Bytes)[0]);
        _network.Send("192.0.2.9", 5353, Ask("_services._dns-sd._udp", DnsType.Ptr));
        _network.Advance(1);
        Assert.EndsWith(" _melody._tcp.local", Records(_network.Take()[^1].Bytes)[0]);
        Assert.ThrowsExactly<ObjectDisposedException>(() => announcement.SetText([]));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => announcement.WaitUntilAnnouncedAsync());
    }

    [TestMethod]
    public async Task Service_can_be_added_again_at_once()
    {
        var (responder, announcement) = Start();
        await announcement.DisposeAsync();
        var again = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7702));
        _network.Advance(10);
        Assert.IsTrue(again.IsAnnounced);
        Assert.AreEqual("lab-pc", again.Name);
        var records = _network.Take().SelectMany(static message => Records(message.Bytes).Select(record => (message.Time, record))).ToArray();
        var lastGoodbye = records.Last(static entry => entry.record.Contains(" Srv 0 ", StringComparison.Ordinal)).Time;
        var firstAnswer = records.First(static entry => entry.record.StartsWith("Answer", StringComparison.Ordinal) && entry.record.Contains(" Srv 120 ", StringComparison.Ordinal)).Time;
        Assert.IsLessThan(firstAnswer, lastGoodbye, "A goodbye after it would remove the new service from the lists of the others");
    }

    [TestMethod]
    public async Task Old_goodbye_ends_when_another_machine_has_the_name_now()
    {
        var (responder, announcement) = Start();
        await announcement.DisposeAsync();
        var again = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7702));
        _network.Advance(0.5);
        _network.Send("192.0.2.9", 5353, Answer(Srv(Service, "other", 1)));
        _network.Advance(10);
        Assert.AreEqual("lab-pc (2)", again.Name);
        Assert.AreEqual(1, _network.Take().Count(static message => Records(message.Bytes).Any(static record => record.Contains(" Srv 0 ", StringComparison.Ordinal))), "The second goodbye would come after the answer of the other machine");
    }

    [TestMethod]
    public void Old_goodbye_ends_when_the_name_is_ours_again()
    {
        // The new service is announced, and then somebody disputes it, before the second goodbye of the old one is due.
        for (var seed = 0; seed < 20; seed++)
        {
            var network = new TestNetwork(seed);
            var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
            network.Advance(10);
            _ = announcement.DisposeAsync();
            var again = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7701));
            for (var i = 0; i < 1000 && !again.IsAnnounced; i++) network.Advance(0.001);
            network.Take();
            network.Send("192.0.2.9", 5353, Answer(Srv(Service, "other", 1)));
            network.Advance(5);
            Assert.IsFalse(network.Take().SelectMany(static message => Records(message.Bytes)).Any(static record => record.Contains(" Srv 0 ", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    [DataRow("Txt", DisplayName = "One of its records")]
    [DataRow("A", DisplayName = "That it has no other records")]
    public void Service_that_is_back_at_once_is_not_told_too_early(string type)
    {
        // The name of the machine is asked for again when the service gets its name. So nothing is announced yet, but questions are answered. The inspector checks the second between two answers, and a goodbye counts too.
        for (var seed = 0; seed < 20; seed++)
        {
            var network = new TestNetwork(seed);
            var (responder, announcement) = network.CreateMachine("192.0.2.1/24").Announce("melody");
            network.Advance(10);
            network.Send("192.0.2.9", 5353, Ask(Service, Enum.Parse<DnsType>(type)));
            network.Advance(0.01);
            _ = announcement.DisposeAsync();
            announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
            for (var i = 0; i < 150; i++)
            {
                if (i is 60 or 90) network.Send("192.0.2.66", 5353, Answer(A("melody", "192.0.2.66")));
                network.Send("192.0.2.9", 5353, Ask(Service, Enum.Parse<DnsType>(type)));
                network.Advance(0.01);
            }
            network.Advance(10);
            Assert.IsTrue(announcement.IsAnnounced);
        }
    }

    [TestMethod]
    public void Record_that_all_have_forgotten_goes_to_the_group()
    {
        var (responder, announcement) = Start();
        _ = announcement.DisposeAsync();
        _network.Advance(3); // Both goodbyes
        responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
        _network.Advance(0.6);
        _network.Send("192.0.2.66", 5353, Answer(A("melody", "192.0.2.66"))); // The machine asks for its name again, so the service is not announced yet.
        _network.Advance(0.5);
        _network.Take();
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Txt, wantsUnicast: true));
        _network.Advance(0.01);
        Assert.IsTrue(_network.Take().Any(static message => message.Socket is not null && message.Target is null && Records(message.Bytes)[0] == "Answer lab-pc._melody._tcp.local Txt 4500 -"));
    }

    [TestMethod]
    public void What_is_new_does_not_wait_for_what_was_told_before()
    {
        var (responder, announcement) = Start();
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Txt));
        _network.Advance(0.1);
        _network.Take();
        announcement.SetText([new("a", "1")]);
        _network.Advance(0.01);
        CollectionAssert.Contains(Records(_network.Take().Single().Bytes), "Answer lab-pc._melody._tcp.local Txt 4500 |a=1", "It has other data");

        // The old service and the new one both have no text, but not the same name.
        _network.Advance(10);
        announcement.SetText([]);
        _network.Advance(10);
        _ = announcement.DisposeAsync();
        var other = responder.Add(new MdnsService("other", "_melody._tcp", 7700));
        _network.Take();
        for (var i = 0; i < 2000 && !other.IsAnnounced; i++) _network.Advance(0.001);
        CollectionAssert.Contains(Records(_network.Take()[^1].Bytes), "Answer other._melody._tcp.local Txt 4500 -");
    }

    [TestMethod]
    public void Service_that_comes_and_goes_follows_the_rules()
    {
        // The inspector checks them. The network is quiet in the end, and nobody waits for ever.
        var random = _network.Random;
        var (responder, announcement) = Start();
        List<Task> removed = [];
        for (var i = 0; i < 200; i++)
        {
            removed.Add(announcement.DisposeAsync().AsTask());
            _network.Advance(random.NextDouble() * 1.5);
            announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700 + random.Next(2)));
            _network.Advance(random.NextDouble() * 1.5);
        }
        _network.Advance(10);
        Assert.IsTrue(removed.TrueForAll(static task => task.IsCompletedSuccessfully));
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
    }

    [TestMethod]
    public void Removing_does_not_wait_for_a_card_that_does_not_work()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(3);
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
        machine.SendErrors["eth0"] = System.Net.Sockets.SocketError.NetworkDown;
        var removing = announcement.DisposeAsync().AsTask();
        _network.Advance(2);
        Assert.IsTrue(removing.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task Nothing_is_said_about_what_nobody_knows()
    {
        // Not started
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        var announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
        await responder.DisposeAsync();
        await announcement.DisposeAsync();
        Assert.IsEmpty(_network.Take());

        // Still asking whether the names are free
        (responder, _) = _network.CreateMachine("192.0.2.2/24").Announce("melody");
        _network.Advance(0.6);
        _network.Take();
        await responder.DisposeAsync();
        _network.Advance(10);
        Assert.IsEmpty(_network.Take());

        // Without a card
        (responder, _) = _network.CreateMachine().Announce("melody");
        _network.Advance(10);
        await responder.DisposeAsync();
        Assert.IsEmpty(_network.Take());
        AssertNothingIsLeft();
    }

    [TestMethod]
    public async Task Responder_can_be_closed_several_times()
    {
        var (responder, announcement) = Start();
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
        _network.Advance(0.1);
        var removing = announcement.DisposeAsync().AsTask();
        var first = responder.DisposeAsync().AsTask();
        var second = responder.DisposeAsync().AsTask();
        Assert.IsFalse(removing.IsCompleted || first.IsCompleted || second.IsCompleted);
        await _network.Time.AdvanceUntilAsync(Task.WhenAll(first, second, removing), TimeSpan.FromSeconds(3));
        await responder.DisposeAsync();
        Assert.ThrowsExactly<ObjectDisposedException>(responder.Start);
        Assert.ThrowsExactly<ObjectDisposedException>(() => responder.Add(new MdnsService("a", "_melody._tcp", 1)));
        AssertNothingIsLeft();
    }

    [TestMethod]
    public async Task Card_that_does_not_work_does_not_delay_the_end()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (responder, _) = machine.Announce("melody");
        _network.Advance(10);
        machine.SendErrors["eth0"] = System.Net.Sockets.SocketError.NetworkDown;
        await responder.DisposeAsync();
        AssertNothingIsLeft();
    }

    // ---- What the program sees

    [TestMethod]
    public async Task Program_can_wait_for_the_announcement()
    {
        var responder = _network.CreateMachine("192.0.2.1/24").CreateResponder("melody");
        var announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => announcement.WaitUntilAnnouncedAsync());
        responder.Start();
        responder.Start();
        var waiting = announcement.WaitUntilAnnouncedAsync();
        using var cancellation = new CancellationTokenSource();
        var cancelled = announcement.WaitUntilAnnouncedAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => cancelled);
        await _network.Time.AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(1));
        Assert.IsTrue(announcement.IsAnnounced);
        await announcement.WaitUntilAnnouncedAsync();

        var never = responder.Add(new MdnsService("other", "_melody._tcp", 7700)).WaitUntilAnnouncedAsync();
        await Close(responder);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => never);
    }

    [TestMethod]
    public async Task Program_hears_of_each_change()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        var responder = machine.CreateResponder("melody");
        var announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
        var gate = new Lock();
        List<string> states = [];
        var isInside = 0;
        responder.Changed += (sender, _) =>
        {
            Assert.AreSame(responder, sender);
            if (Interlocked.Exchange(ref isInside, 1) != 0) lock (gate) states.Add("Twice at the same time");
            lock (gate) states.Add(State());
            Volatile.Write(ref isInside, 0);
        };
        responder.Start();
        await Expect("melody lab-pc True ");
        _network.Advance(10);

        // Another machine has always had the name.
        _network.Send("192.0.2.9", 5353, Answer(Srv("lab-pc._melody._tcp", "other", 1)));
        await Expect("melody lab-pc False ");
        _network.Sent += Defend;
        await Expect("melody lab-pc (2) True ");
        _network.Sent -= Defend;

        machine.OpenErrors["eth0"] = System.Net.Sockets.SocketError.NetworkDown;
        machine.SendErrors["eth0"] = System.Net.Sockets.SocketError.NetworkDown;
        _network.Send("192.0.2.9", 5353, Ask("lab-pc (2)._melody._tcp", DnsType.Srv));
        await Expect($"melody lab-pc (2) False The network card eth0 cannot be used with IPv4: {new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.NetworkDown).Message}");
        machine.OpenErrors.Clear();
        machine.SendErrors.Clear();
        await Expect("melody lab-pc (2) True ");
        lock (gate) Assert.DoesNotContain("Twice at the same time", states);

        string State() => $"{responder.HostName} {announcement.Name} {announcement.IsAnnounced} {responder.Problem}";

        string Last()
        {
            lock (gate) return states.Count == 0 ? "" : states[^1];
        }

        // The clock stands still while the event comes, so no state is missed.
        async Task Expect(string state)
        {
            await _network.Time.AdvanceUntilAsync(() => State() == state, TimeSpan.FromMinutes(2));
            await ManualTime.WaitUntilAsync(() => Last() == state);
        }

        void Defend(WireMessage message)
        {
            if (message.Socket is not null && Records(message.Bytes).Any(static record => record.StartsWith("Authority lab-pc._melody", StringComparison.Ordinal))) _network.Send("192.0.2.9", 5353, Answer(Srv("lab-pc._melody._tcp", "other", 1)));
        }
    }

    [TestMethod]
    public async Task Program_can_use_the_responder_in_the_event()
    {
        // The event comes without a lock, so nothing of this waits for ever.
        var (responder, announcement) = _network.CreateMachine("192.0.2.1/24").Announce("melody");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        responder.Changed += (_, _) =>
        {
            announcement.SetText([new("a", "1")]);
            Task.Run(() => announcement.SetText([new("a", "2")])).Wait();
            responder.DisposeAsync().AsTask().ContinueWith(_ => done.TrySetResult(), TaskScheduler.Default);
        };
        // The clock goes on while the event runs on its own thread: between any two of its lines, everything that is planned can happen.
        await _network.Time.AdvanceUntilAsync(done.Task, TimeSpan.FromMinutes(1));
        AssertNothingIsLeft();
    }

    private (MdnsResponder Responder, MdnsAnnouncement Announcement) Start(params MdnsTextEntry[] text)
    {
        var result = _network.CreateMachine("192.0.2.1/24").Announce("melody", text: text);
        _network.Advance(10);
        _network.Take();
        return result;
    }

    private Task Close(MdnsResponder responder) => _network.Time.AdvanceUntilAsync(responder.DisposeAsync().AsTask(), TimeSpan.FromSeconds(1));

    private void AssertNothingIsLeft()
    {
        _network.Check();
        Assert.IsEmpty(_network.Cable.Sockets);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
    }
}
