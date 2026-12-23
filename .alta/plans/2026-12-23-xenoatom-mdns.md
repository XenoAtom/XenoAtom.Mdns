---
title: "XenoAtom.Mdns: finding services in the local network"
status: in-progress
created: 2026-12-23
summary: "A small library without dependencies that announces and finds services in the local network, with mDNS and DNS-SD. It is tested against hostile packets, bad networks and the other implementations."
---

# XenoAtom.Mdns: finding services in the local network

A program says "I am `lab-pc`, a `_melody._tcp` service on port 7700", and another one finds it without a server or a configuration. That is mDNS ([RFC 6762](https://www.rfc-editor.org/rfc/rfc6762)) with DNS-SD ([RFC 6763](https://www.rfc-editor.org/rfc/rfc6763)).

Its first user is [Melody](https://github.com/XenoAtom/XenoAtom.Melody), which finds a machine in the network by its name with it. The library itself is a general one and knows nothing of Melody. The repository, the CI and the release work as in [XenoAtom.JsonRpc](https://github.com/XenoAtom/XenoAtom.JsonRpc).

```mermaid
flowchart LR
    subgraph lib["XenoAtom.Mdns"]
        R["MdnsResponder"] --> M["DnsMessage"]
        B["MdnsBrowser"] --> M
    end
    D["melody.devlink<br/>says name, port and key"] --> R
    F["the tools of Melody<br/>on the PC"] --> B
```

## What it does

```csharp
// One program announces itself, until it is disposed.
await using var responder = new MdnsResponder(new MdnsResponderOptions { HostName = "melody-4f2a91c0" });
MdnsAnnouncement announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", port: 7700) { Text = [new("key", hash)] });
responder.Changed += (_, _) => log.Info($"The network knows this machine as {announcement.Name}. {responder.Problem}");
responder.Start();

// A program that may not list the cards itself names them, and says when they change.
var network = new MdnsNetwork();
await using var other = new MdnsResponder(new MdnsResponderOptions { Network = network });
network.Update([new MdnsNetworkCard("eth0", "192.168.1.50/24", "fe80::5054:ff:fe12:3456/64")]);

// Another one finds it.
var browser = new MdnsBrowser();
MdnsInstance[] found = await browser.FindAsync("_melody._tcp", TimeSpan.FromSeconds(1), cancellationToken);
MdnsInstance? pc = await browser.ResolveAsync("lab-pc", "_melody._tcp", TimeSpan.FromSeconds(3), cancellationToken);

// Or follows what comes and goes. Each item is the complete list.
await foreach (MdnsInstance[] now in browser.WatchAsync("_melody._tcp", cancellationToken)) Show(now);
```

What is different from the first idea of this API:

- **`Start()` waits for nothing.** A service must not wait for a network that may never come. `MdnsAnnouncement.WaitUntilAnnouncedAsync` waits, for those who want it.
- **`Add` returns the announcement:** the name that the service got, `SetText`, and the goodbye for this service alone.
- **`MdnsNetwork`** says which cards there are, for the responder and the browser.
- **The browser has nothing to dispose.** Each call opens its sockets and closes them.
- **`DnsMessage` is internal,** because only the library needs it.

| Part | What it has to do |
| :--- | :--- |
| `DnsMessage` | Reads and writes a message in spans, with compressed names. `A`, `AAAA`, `PTR`, `SRV`, `TXT`, `NSEC`; an unknown record is kept as bytes or skipped. |
| `MdnsResponder` | Asks first whether a name is free, and takes another one when it is not. Announces, answers, and says goodbye. Knows which name it has in the end. |
| `MdnsBrowser` | Asks from a free port and wants direct answers, so it works beside the mDNS service of Windows and needs no open port in its firewall. Merges the answers of all network cards. |
| The network | Which cards there are comes from the system, or from the program: a service in a sandbox may not look itself. Cards come and go while it runs. |

**The rules of RFC 6762 that are often forgotten:**

- Probing with three questions, the comparison when two machines probe at the same moment, and a conflict that appears later (sections 8 and 9).
- The bit for "forget the older records", only on records that one machine owns (10.2). Goodbye with lifetime 0, which counts as one second (10.1).
- An answer that the asker already knows is not sent (7.1). Long lists of known answers come in several packets (7.2).
- Random pauses of 20 to 120 ms for shared records, and each record at most once per second on a network (6). Announcements at least one second apart (8.3).
- Direct answers for questions that want them (5.4), and for simple DNS clients that ask from another port (6.7).
- The address records of a card contain only the addresses of this card, IPv4 and IPv6.

## Everything that arrives is hostile

- **Reading a message:** no recursion, pointers in names only go back, at most 255 bytes for a name and 9,000 for a message. The numbers in the header never decide how much memory is taken. A broken message is ignored, and the reader has no exception for it.
- **Who may speak:** only addresses of the same network (section 11). Answers count only from port 5353.
- **No amplifier:** nothing is sent to an address outside of the network, and a flood of questions does not lead to a flood of answers.
- **Limits** for the services of a sender, for the senders and in total. When there are too many, the sender with the most loses one, so a stranger cannot push out the others.
- **Names are text of strangers:** they can contain any character, also those that control a terminal. The library says so in its documentation, and who shows them has to clean them.
- **mDNS proves nothing.** Everybody in the network can claim every name. The documentation says it, and tells the reader to check a key or a certificate. Melody believes only the key.

## Steps

- [x] 1. **The repository:** projects `src/XenoAtom.Mdns` and `src/XenoAtom.Mdns.Tests` for .NET 11, the solution, `AGENTS.md`, `CLAUDE.md`, the license, the readme, the CI and `dotnet-releaser.toml`, as in `XenoAtom.JsonRpc`. With the public API, its documentation comments and empty bodies: Melody builds against it from here on.
- [x] 2. **`DnsMessage`,** with its tests and the fuzzer.
- [x] 3. **A network in memory** for the tests: many machines and cards, with loss, doubled packets, wrong order and delay, and with a clock of the test.
- [x] 4. **The responder and the browser** on it, rule by rule.
- [x] 5. **The real network:** sockets on Windows and Linux, cards that come and go, both IP versions.
- [x] 6. **Tests with the others,** in the table below.
- [x] 7. **Documents:** `readme.md`, `doc/`, and a small sample in `samples/` that lists and announces.
- [x] 8. **The logo:** `img/XenoAtom.Mdns.svg`, drawn by hand, and the PNG that is exported from it, for the package and the readme. One idea: something calls out in a network and its neighbours find it, without a center. It is looked at with 512, 128, 64, 32 and 16 pixels, on white and on dark, after two or three different ideas.
- [ ] 9. **Used by Melody** from the folder beside it, in its VMs. What this shows is corrected here.
- [ ] 10. **The release** 1.0.0 on NuGet, with trusted publishing, after the steps before it are green. A project outside of the repository then uses the package.

## How it is verified

- [ ] **Each rule of the RFC** that uses MUST or SHOULD is in a table in `src/XenoAtom.Mdns.Tests/readme.md`, with its test, or with the reason why it is not done.
- [ ] **Fuzzing:** a short run with fixed seeds in each test run, and one of at least 30 minutes before the report. Reading never throws, never hangs, and takes no more memory than its limits allow. Reading what was written gives the same.
- [ ] **Bad networks:** 100 machines, 20 % loss, doubled packets and wrong order. In the end, all machines see the same, and no two have the same name.
- [ ] **A long time:** 30 days on the clock of the test, with machines that come and go. The memory does not grow, and the traffic stays within the RFC.
- [x] **The other implementations,** in both directions, meaning they find us and we find them:

| Other side | Where |
| :--- | :--- |
| Avahi 0.8 | Linux, in a network namespace of its own: `eng/interop/run.sh` |
| `python-zeroconf` 0.74.0 | The same |
| The mDNS service of Windows 10.0.26300 (`DnsServiceBrowse`, `Resolve-DnsName`) | Windows, by hand: `eng/interop/Windows.cs` |
| Two of our own on one machine, beside one of the others | Both |

- [ ] Works with NativeAOT and trimming, without warnings. The CI publishes the sample with NativeAOT and runs it.
- [ ] After the start, a question that does not concern the program allocates nothing.
- [ ] All tests pass on Windows and Linux, also on busy processors and without runtime async. The CI is green.

No automatic test sends anything into the network of the PC. The check with Windows is done by hand: we announce only on a virtual card, such as the one of WSL. Windows itself asks on all cards, so the test uses a made-up name.

## Out of scope

- A general DNS client: caches, DNSSEC, DNS over HTTPS. .NET and other packages have it.
- Service discovery over normal DNS servers, sleep proxies, and dynamic updates.
- macOS: nothing should prevent it, but nobody has tested it, and the readme says so.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| Where | A repository of its own | It is of use without Melody, and Melody publishes only its own packages. |
| .NET | `net11.0` | As Melody. An older version can be added later without breaking anybody. |
| Name | `XenoAtom.Mdns`, not `XenoAtom.Dns` | It says what it does. A general DNS library is another task. |
| An existing package | None | It reads what strangers send, in the service that controls the machine. That has to be small, without reflection, and tested by us. |
