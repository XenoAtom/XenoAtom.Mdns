# Network cards and firewalls

By default, a responder and a browser use all cards of the system that are switched on and can send to a group of machines, without the loopback and without tunnels. They follow when a card comes or goes and when its addresses change. On each card they tell only the addresses of this card.

## Name the cards yourself

A program that must not look at the cards itself, or wants to use only some of them, says which ones there are:

```csharp
var network = new MdnsNetwork(new MdnsNetworkCard("eth0", "192.168.1.50/24", "fe80::5054:ff:fe12:3456/64"));
await using var responder = new MdnsResponder(new MdnsResponderOptions { Network = network });
var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = network });

// Later, when something has changed: always all cards
network.Update([new MdnsNetworkCard("eth0", "192.168.1.51/24"), new MdnsNetworkCard("wlan0", "192.168.7.20/24")]);
```

An address has the length of its network, because the library talks only to machines of the same network. Leave out a card without a cable.

**In a sandbox,** the library needs UDP sockets and nothing else: no raw sockets and no rights of an administrator.

- The system can refuse to list its cards. On Linux this needs a netlink socket. `MdnsResponder.Problem` then says so, a search has a `SocketException`, and the library tries it again every minute. Name the cards as above.
- For IPv6 the library needs the number of the card (the interface index), and looks it up with the name. On Linux the system opens a socket for this, which a sandbox can refuse too. `MdnsResponder.Problem` then has the name of the card, and the program gives the number with `Index`.

## Beside other programs that use mDNS

- **A responder** shares the port 5353 with the other programs of the machine: the service of Windows, Avahi, Bonjour, a browser. When a program uses the port alone, `MdnsResponder.Problem` says it.
- **A browser** asks from a free port, so nobody disturbs it.

## Firewalls

| | Responder | Browser |
| :--- | :--- | :--- |
| Has to let in | UDP **to** port 5353 | UDP **from** port 5353, to any port |
| Windows | Needs a rule. Windows asks the user when the program begins to listen. | Needs no rule: Windows lets the answers to a question in for some seconds, unless a policy forbids it. |
| Linux, with a strict firewall | Needs a rule | Needs a rule: the firewall knows that the question went to the group, and does not see that an answer from a machine belongs to it. |

When a browser finds nothing on Linux but other machines do, look at the firewall first. With `nftables`, the rule for the browser is `udp sport 5353 accept` in the chain for incoming packets, best together with the addresses of the local network.

## What it does not do

It finds only what is in the same network: mDNS does not go through a router. Domains other than `.local` are not supported. It is tested on Windows and Linux. Nothing should prevent it from working on macOS, but nobody has tried it.
