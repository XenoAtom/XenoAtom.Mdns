// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.Mdns.Protocol;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>Many machines, bad networks and long times. <see cref="WireInspector"/> checks each message that is sent.</summary>
[TestClass]
public class SimulationTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void Hundred_machines_in_a_bad_network_get_names_of_their_own(int seed)
    {
        // Each of the ten names is wanted by ten machines, and all of them start within three seconds.
        const int Count = 100;
        var network = new TestNetwork(seed) { IsRecording = false };
        network.Cable.Loss = 0.2;
        network.Cable.Copies = 0.1;
        network.Cable.MaxDelay = TimeSpan.FromMilliseconds(50);
        List<(MdnsResponder Responder, MdnsAnnouncement Announcement)> all = [];
        for (var i = 0; i < Count; i++)
        {
            all.Add(network.CreateMachine($"192.0.2.{i + 1}/24", $"fe80::{i + 1:x}/64").Announce($"host-{i % 10}", $"service {i % 10}", port: 1000 + i));
            network.Advance(network.Random.NextDouble() * 0.06);
        }

        // Somebody looks for the services from time to time. A conflict that was lost is seen then.
        for (var i = 0; i < 20; i++)
        {
            network.Advance(30);
            network.Send("192.0.2.200", 5353, Ask([("_melody._tcp", DnsType.Ptr), .. all.Select(static entry => (entry.Responder.HostName, DnsType.A)).Distinct().Take(20)]));
        }
        network.Advance(60);
        Assert.IsTrue(all.TrueForAll(static entry => entry.Announcement.IsAnnounced));
        Assert.HasCount(Count, all.Select(static entry => entry.Responder.HostName).ToHashSet());
        Assert.HasCount(Count, all.Select(static entry => entry.Announcement.Name).ToHashSet());

        // It is quiet now, also with the loss.
        var messages = network.MessageCount;
        network.Advance(3600);
        Assert.AreEqual(messages, network.MessageCount);
        Assert.AreEqual(0, network.Time.ActiveTimers);
    }

    [TestMethod]
    public void Same_events_have_the_same_result()
    {
        Assert.AreEqual(Run(5), Run(5));
        Assert.AreNotEqual(Run(5), Run(6));

        static string Run(int seed)
        {
            var network = new TestNetwork(seed);
            network.Cable.Loss = 0.1;
            network.Cable.MaxDelay = TimeSpan.FromMilliseconds(20);
            for (var i = 0; i < 10; i++) network.CreateMachine($"192.0.2.{i + 1}/24").Announce("host", "service");
            network.Advance(60);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var message in network.Take())
            {
                hash.AppendData(BitConverter.GetBytes(message.Time.Ticks));
                hash.AppendData(message.Bytes);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    [TestMethod]
    [DoNotParallelize] // It measures the memory of the process.
    public void Thirty_days_need_no_more_memory_and_little_traffic()
    {
        // Three machines run all the time. Two others come and go, somebody looks for the services every ten minutes, and a third program talks about other things.
        var network = new TestNetwork(7) { IsRecording = false };
        network.Cable.Loss = 0.02;
        var random = network.Random;
        var all = Enumerable.Range(1, 3).Select(i => network.CreateMachine($"192.0.2.{i}/24", $"fe80::{i}/64").Announce($"host-{i}", $"service {i}")).ToArray();
        var guests = Enumerable.Range(4, 2).Select(i => (Machine: network.CreateMachine(), Index: i)).ToArray();
        foreach (var (machine, i) in guests) machine.Announce($"host-{i}", "service 1");

        long memory = 0;
        var hours = 0;
        for (var day = 0; day < 30; day++)
        {
            for (var hour = 0; hour < 24; hour++, hours++)
            {
                foreach (var (machine, i) in guests)
                {
                    if (random.Next(4) == 0) machine.Plug("wlan0", network.Cable, $"192.0.2.{i + 10 * random.Next(3)}/24");
                    else if (random.Next(4) == 0) machine.Unplug("wlan0");
                }
                all[random.Next(3)].Announcement.SetText([new("state", $"{random.Next(3)}")]);
                for (var i = 0; i < 6; i++)
                {
                    network.Send("192.0.2.200", random.Next(2) == 0 ? 5353 : 5000, Ask("_melody._tcp", DnsType.Ptr));
                    network.Send("192.0.2.201", 5353, Answer(Ptr("_http._tcp", $"printer {random.Next(100)}._http._tcp")));
                    network.Advance(600);
                }
            }
            // The inspector itself has to remember some things in the beginning.
            if (day == 4) memory = GC.GetTotalMemory(forceFullCollection: true);
        }
        Assert.IsLessThan(300_000, GC.GetTotalMemory(forceFullCollection: true) - memory);
        Assert.IsTrue(all.All(static entry => entry.Announcement.IsAnnounced));
        Assert.IsLessThan(80, network.MessageCount / hours, "12 of them are from the test itself");
        Assert.AreEqual(0, network.Time.ActiveTimers);
    }
}
