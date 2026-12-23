// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>Real sockets and the real clock, on the loopback address only: nothing leaves the computer, and no firewall asks.</summary>
[TestClass]
public class SocketTests
{
    private static readonly MdnsNetworkCard s_card = new("loopback", "127.0.0.1/8") { Index = 1 };

    // Other programs of the computer, and other tests at the same time, can use the same address.
    private readonly string _type = $"_x{Random.Shared.Next():x}._udp";
    private readonly MdnsNetwork _network = new(s_card);

    [TestMethod]
    public async Task Service_is_found_over_real_sockets()
    {
        await using var responder = CreateResponder();
        var announcement = responder.Add(new MdnsService("lab-pc", _type, 7700) { Text = [new("key", "1f")] });
        responder.Start();
        await announcement.WaitUntilAnnouncedAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = _network });
        var pc = await browser.ResolveAsync("lab-pc", _type, TimeSpan.FromSeconds(30));
        Assert.AreEqual($"lab-pc.{_type} at 127.0.0.1:7700", pc!.ToString());
        Assert.AreEqual("1f", pc.GetText("key"));
        Assert.HasCount(1, await browser.FindAsync(_type, TimeSpan.FromSeconds(1)));
        Assert.IsNull(responder.Problem);
    }

    [TestMethod]
    public async Task Two_responders_share_the_port()
    {
        // They hear each other, so the second one takes another name.
        await using var first = CreateResponder();
        await using var second = CreateResponder();
        var one = first.Add(new MdnsService("lab-pc", _type, 1));
        first.Start();
        await one.WaitUntilAnnouncedAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var two = second.Add(new MdnsService("lab-pc", _type, 2));
        second.Start();
        await two.WaitUntilAnnouncedAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual("lab-pc", one.Name);
        Assert.AreEqual("lab-pc (2)", two.Name);

        await foreach (var list in new MdnsBrowser(new MdnsBrowserOptions { Network = _network }).WatchAsync(_type).WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token))
        {
            if (list.Length == 2) break;
        }
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public void Messages_have_the_largest_lifetime(bool isResponder, bool isIPv4)
    {
        // RFC 6762, section 11
        using var udp = new UdpSocket(isIPv4 ? s_card : new MdnsNetworkCard("loopback", "::1/128") { Index = 1 }, isIPv4, isResponder, static (_, _) => { });
        var socket = (Socket)typeof(UdpSocket).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(udp)!;
        Assert.AreEqual(255, socket.Ttl);
        Assert.AreEqual(255, socket.GetSocketOption(isIPv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive));
    }

    [TestMethod]
    public async Task Message_that_is_too_long_does_not_disturb()
    {
        List<int> lengths = [];
        using var receiver = new UdpSocket(s_card, isIPv4: true, isResponder: false, (message, _) =>
        {
            lock (lengths) lengths.Add(message.Length);
        });
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { SendBufferSize = 100_000 };
        int[] sent = [0, 1, 9000, 9001, 20_000, 60_000, 5];
        for (var i = 0; i < sent.Length; i++)
        {
            sender.SendTo(new byte[sent[i]], GetAddress(receiver));
            // One after the other, because a full buffer loses the rest.
            await ManualTime.WaitUntilAsync(() =>
            {
                lock (lengths) return lengths.Count > i;
            });
        }
        Assert.IsTrue(sent.Zip(lengths).All(static pair => pair.First == pair.Second || (pair.First > 9000 && pair.Second > 9000)), "The reader refuses those that are too long");
    }

    [TestMethod]
    public async Task Answer_to_one_who_has_gone_does_not_disturb()
    {
        var count = 0;
        using var receiver = new UdpSocket(s_card, isIPv4: true, isResponder: false, (_, _) => Interlocked.Increment(ref count));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using (var gone = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            gone.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var target = Peer.Create(IPAddress.Loopback, ((IPEndPoint)gone.LocalEndPoint!).Port);
            gone.Dispose();
            for (var i = 0; i < 100; i++) receiver.Send([1, 2, 3], target);
        }
        sender.SendTo([1], GetAddress(receiver));
        await ManualTime.WaitUntilAsync(() => Volatile.Read(ref count) > 0);
    }

    [TestMethod]
    [DoNotParallelize] // The other tests would lose their messages.
    public async Task Flood_does_not_hold_the_one_who_opens_a_socket()
    {
        // While there is a next message, a receive ends at once. The one who opens the socket must not become the one who receives.
        var group = new IPEndPoint(Peer.GroupIPv4, Peer.MdnsPort);
        using var end = new CancellationTokenSource();
        var flood = Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
        {
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, BitConverter.ToInt32(IPAddress.Loopback.GetAddressBytes()));
            while (!end.IsCancellationRequested) sender.SendTo([1], group);
        }, TaskCreationOptions.LongRunning)));
        var received = 0;
        var receivedByOpener = 0;
        var opener = new Thread(() =>
        {
            var self = Thread.CurrentThread;
            for (var i = 0; i < 50; i++)
            {
                var count = Volatile.Read(ref received);
                using var udp = new UdpSocket(s_card, isIPv4: true, isResponder: true, (_, _) =>
                {
                    if (Thread.CurrentThread == self) Interlocked.Increment(ref receivedByOpener);
                    Interlocked.Increment(ref received);
                });
                SpinWait.SpinUntil(() => Volatile.Read(ref received) > count, TimeSpan.FromSeconds(30));
            }
        }) { IsBackground = true };
        opener.Start();
        await Task.Run(opener.Join).WaitAsync(TimeSpan.FromSeconds(60));
        await end.CancelAsync();
        await flood;
        Assert.IsGreaterThanOrEqualTo(50, received);
        Assert.AreEqual(0, receivedByOpener);
    }

    [TestMethod]
    [DoNotParallelize] // It measures the memory of the process.
    public async Task What_arrives_allocates_nothing()
    {
        // The responder does not answer, because nobody asks for something that it has.
        var time = new ManualTime();
        var responder = new MdnsResponder(new MdnsResponderOptions { HostName = $"host-{Random.Shared.Next()}", Network = new MdnsNetwork(new CountingSystem(time), [s_card]) });
        await using var _ = responder;
        responder.Add(new MdnsService("lab-pc", _type, 7700));
        responder.Start();
        time.Advance(10);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sender.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, BitConverter.ToInt32(IPAddress.Loopback.GetAddressBytes()));
        var group = new IPEndPoint(Peer.GroupIPv4, Peer.MdnsPort).Serialize();
        var question = Ask([("_other._tcp", DnsType.Ptr), ("other", DnsType.A)]);
        await SendAsync();

        // Another thread of the test host can allocate at the same moment.
        var least = long.MaxValue;
        for (var i = 0; i < 5; i++) least = Math.Min(least, await SendAsync());
        Assert.IsLessThan(1000 * 10, least, "Less than ten bytes for each message");

        async Task<long> SendAsync()
        {
            var first = CountingSystem.Count;
            var before = GC.GetTotalAllocatedBytes(precise: true);
            for (var i = 0; i < 1000; i++) sender.SendTo(question, SocketFlags.None, group);
            // A full buffer loses some of them.
            await ManualTime.WaitUntilAsync(() => CountingSystem.Count >= first + 100);
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }
    }

    [TestMethod]
    public async Task Program_can_do_everything_at_the_same_time()
    {
        // Several threads add, change and remove, while cards come and go and somebody asks.
        await using var responder = CreateResponder();
        responder.Start();
        var end = Environment.TickCount64 + 1500;
        var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = _network, WatchInterval = TimeSpan.FromSeconds(1) });
        Task[] tasks =
        [
            .. Enumerable.Range(0, 4).Select(i => Repeat(async () =>
            {
                await using var announcement = responder.Add(new MdnsService($"service {i}", _type, 1 + i));
                for (var j = 0; j < 20; j++) announcement.SetText([new("n", $"{j}")]);
                _ = (announcement.Name, announcement.IsAnnounced, responder.HostName, responder.Problem);
            })),
            Repeat(async () =>
            {
                _network.Update([]);
                await Task.Yield();
                _network.Update([s_card]);
            }),
            Repeat(async () => await browser.FindAsync(_type, TimeSpan.FromMilliseconds(20))),
            Repeat(async () =>
            {
                using var cancellation = new CancellationTokenSource(10);
                try
                {
                    await foreach (var list in browser.WatchAsync(_type, cancellation.Token)) Assert.IsNotNull(list);
                }
                catch (OperationCanceledException)
                {
                }
            }),
        ];
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.IsNull(responder.Problem);

        // And it still works.
        _network.Update([s_card]);
        var last = responder.Add(new MdnsService("last", _type, 99));
        await last.WaitUntilAnnouncedAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsNotNull(await browser.ResolveAsync("last", _type, TimeSpan.FromSeconds(30)));

        Task Repeat(Func<Task> action) => Task.Run(async () =>
        {
            while (Environment.TickCount64 < end) await action();
        });
    }

    [TestMethod]
    public void Cards_of_the_system_can_be_used()
    {
        // Only a look at them: nothing is sent.
        foreach (var card in MdnsNetwork.Default.Cards)
        {
            Assert.IsNotEmpty(card.Addresses);
            Assert.IsGreaterThan(0, card.Index, card.Name);
            Assert.AreEqual(card.Index, UdpSystem.GetIndex(new MdnsNetworkCard(card.Name, card.Addresses)), "The number is found by the name");
            Assert.IsFalse(card.Addresses.Any(static address => address.StartsWith("127.", StringComparison.Ordinal)));
        }
        Assert.AreEqual(0, UdpSystem.GetIndex(new MdnsNetworkCard("there is no such card", "127.0.0.1/8")));
    }

    [TestMethod]
    public void Clock_stands_still_while_the_computer_sleeps()
    {
        // This is how a responder finds out that it has slept. No test can put the computer to sleep, so it only compares the clock with the one of .NET that is known to do so.
        var time = UdpSystem.Instance.Time;
        var before = Environment.TickCount64;
        var now = time.GetTimestamp() * 1000 / time.TimestampFrequency;
        Assert.IsInRange(before, Environment.TickCount64, now);
        Assert.IsInRange(-10, 10, (time.GetUtcNow() - DateTimeOffset.UtcNow).TotalSeconds);
    }

    private MdnsResponder CreateResponder() => new(new MdnsResponderOptions { HostName = $"host-{Guid.NewGuid():N}", Network = _network });

    private static EndPoint GetAddress(UdpSocket udp) => ((Socket)typeof(UdpSocket).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(udp)!).LocalEndPoint!;

    /// <summary>The real sockets with the clock of the test. It counts what arrives.</summary>
    private sealed class CountingSystem(TimeProvider time) : IMdnsSystem
    {
        private static int s_count;

        internal static int Count => Volatile.Read(ref s_count);

        public TimeProvider Time => time;

        public Random CreateRandom() => new(1);

        public MdnsSocket Open(MdnsNetworkCard card, bool isIPv4, bool isResponder, MessageHandler handler) => new UdpSocket(card, isIPv4, isResponder, (message, source) =>
        {
            handler(message, source);
            Interlocked.Increment(ref s_count);
        });
    }
}
