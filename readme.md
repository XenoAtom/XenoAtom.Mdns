# XenoAtom.Mdns [![ci](https://github.com/XenoAtom/XenoAtom.Mdns/actions/workflows/ci.yml/badge.svg)](https://github.com/XenoAtom/XenoAtom.Mdns/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/XenoAtom.Mdns.svg)](https://www.nuget.org/packages/XenoAtom.Mdns/)

<img align="right" width="160px" height="160px" src="https://raw.githubusercontent.com/XenoAtom/XenoAtom.Mdns/main/img/XenoAtom.Mdns.png">

XenoAtom.Mdns announces and finds services in the local network, without a server and without a configuration. One program says "I am `lab-pc`, a `_sample._tcp` service on port 7700", and another one finds it.

It uses mDNS ([RFC 6762](https://www.rfc-editor.org/rfc/rfc6762)) and DNS-SD ([RFC 6763](https://www.rfc-editor.org/rfc/rfc6763)), as Bonjour and Avahi do.

## ✨ Features

- **Announces services:** takes the next free name when another machine has it, follows network cards that come and go, and says goodbye at the end
- **Finds services:** all of a type, one by its name, or a list that changes while you watch
- **Works beside others:** checked in both directions with Avahi, python-zeroconf and the mDNS service of Windows, also on the same machine
- **Made for a bad network:** tested with 100 machines, lost, doubled and delayed packets, and strangers who send anything
- **Quiet and cheap:** no timer runs while there is nothing to do, and a question for somebody else needs no memory
- **Works in a sandbox:** a program can name the network cards itself, and needs only UDP sockets
- **Ready for NativeAOT,** without reflection and without dependencies

## 📐 Requirements

XenoAtom.Mdns targets `net11.0`. It is tested on Windows and Linux. Nothing should prevent it from working on macOS, but nobody has tried it.

```sh
dotnet add package XenoAtom.Mdns
```

## 🚀 Quick start

One program announces its service:

```csharp
using XenoAtom.Mdns;

await using var responder = new MdnsResponder();
var announcement = responder.Add(new MdnsService("lab-pc", "_sample._tcp", port: 7700) { Text = [new("version", "1")] });
responder.Start();

await announcement.WaitUntilAnnouncedAsync();
Console.WriteLine($"The others see {announcement.Name}"); // "lab-pc (2)" when another machine already has the name
Console.ReadLine();
```

Another one finds it:

```csharp
using XenoAtom.Mdns;

var browser = new MdnsBrowser();
foreach (var service in await browser.FindAsync("_sample._tcp", TimeSpan.FromSeconds(1)))
{
    Console.WriteLine($"{service} version {service.GetText("version")}");
}
```

> [!WARNING]
> **mDNS proves nothing.** Everybody in the network can claim every name. Check who is there when you connect, for example with a key or a certificate. See [Security](doc/security.md).

The [firewall](doc/network.md#firewalls) has to let UDP packets to port 5353 in for the program that announces. The one that finds needs no rule on Windows, but it does with a strict firewall on Linux.

## 📖 Documentation

- [Announce a service](doc/announce.md)
- [Find services](doc/find.md)
- [Network cards and firewalls](doc/network.md)
- [Security](doc/security.md)
- [A small sample](samples/HelloMdns/Program.cs) that announces and lists services
- [The rules of both standards](src/XenoAtom.Mdns.Tests/readme.md), with the test of each one

## 🏗️ Build

```sh
cd src
dotnet test -c Release
```

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause).

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).
