# XenoAtom.Mdns documentation

In a local network, machines can find each other without a server. A machine sends its question to a group address that all others listen to, and the one that knows the answer gives it. This is mDNS (multicast DNS). DNS-SD says how services are described with it: `_http._tcp` is a web server, and `_ipp._tcp` a printer.

| Word | Meaning |
| :--- | :--- |
| Service | What a program offers, with a name for people, a type and a port: `lab-pc`, `_sample._tcp`, 7700 |
| Type | What the service does. Each kind of program has its own, such as `_sample._tcp`. |
| Text | Some short entries that a service tells about itself before somebody connects, such as `version=1` |
| Responder | An `MdnsResponder`. It announces services, and answers who asks for them. |
| Browser | An `MdnsBrowser`. It asks, and gives the services that have answered. |
| Card | A network card of the machine. The library works on all of them at the same time. |

## Pages

Start with the [quick start](../readme.md#-quick-start).

1. [Announce a service](announce.md): names that are taken, changes, and the end.
2. [Find services](find.md): a list, one service by its name, or all that comes and goes.
3. [Network cards and firewalls](network.md): also in a sandbox, and beside other programs that use mDNS.
4. [Security](security.md): what a stranger in the network can do, and what not.

The [sample](../samples/HelloMdns/Program.cs) announces and lists services. `HelloMdns demo` does both by itself, without using the network. For the rules of both standards, with the test of each one, see the [tests](../src/XenoAtom.Mdns.Tests/readme.md).
