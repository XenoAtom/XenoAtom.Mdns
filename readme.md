# XenoAtom.Mdns [![ci](https://github.com/XenoAtom/XenoAtom.Mdns/actions/workflows/ci.yml/badge.svg)](https://github.com/XenoAtom/XenoAtom.Mdns/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/XenoAtom.Mdns.svg)](https://www.nuget.org/packages/XenoAtom.Mdns/)

<img align="right" width="160px" height="160px" src="https://raw.githubusercontent.com/XenoAtom/XenoAtom.Mdns/main/img/XenoAtom.Mdns.png">

XenoAtom.Mdns announces and finds services in the local network, without a server and without a configuration. One program says "I am `lab-pc`, a `_sample._tcp` service on port 7700", and another one finds it.

It uses mDNS ([RFC 6762](https://www.rfc-editor.org/rfc/rfc6762)) and DNS-SD ([RFC 6763](https://www.rfc-editor.org/rfc/rfc6763)), as Bonjour and Avahi do.

> [!IMPORTANT]
> The library is being written. The API is there, but it does nothing yet.

## 📐 Requirements

XenoAtom.Mdns targets `net11.0`, and has no dependency.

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
> **mDNS proves nothing.** Everybody in the network can claim every name. Check who is there when you connect, for example with a key or a certificate.

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause).

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).
