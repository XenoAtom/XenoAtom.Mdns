# Security

**mDNS proves nothing.** Every machine in the network can claim every name, answer faster than the right one, and change the text or the address that you see. A list of services is a help for people, not a proof. Check who is there when you connect, with a certificate, or with a key that you know from somewhere else. A key in the text of a service helps to choose the right one from the list, and counts only when the other side then proves that it has it.

**What you find was written by strangers.** Names and texts can contain anything: characters that control a terminal, text that looks like a path or like HTML, or a name that is nearly the one of another machine. `MdnsInstance.ToString()` can be written into a log. Clean everything else before you show it. Do not use a name as the name of a file.

**What you announce is public.** Everybody in the network can read the name, the type, the port and the text. Do not put a secret into them.

## What a stranger cannot do

- **Stop the program.** A broken message is ignored, without an exception and without a loop.
- **Fill the memory.** The numbers in a message never decide how much memory is taken, and there are limits:

  | On a browser | Limit |
  | :--- | :--- |
  | Services of one machine | 256 |
  | Addresses of one host, IPv4 and IPv6 each | 32 |
  | Hosts on one card whose addresses other machines tell | 1,024 at the same time |
  | Text of one service | 4,096 bytes. What follows is left out. |
  | Services together | 4,096. When all places are taken, the machine with the most services loses one. |

  A responder remembers nothing about other machines, except at most 64 answers that it gives within the next 5 seconds.
- **Use it to flood somebody.** A responder sends nothing to an address outside of the network of its card. On each card, for IPv4 and IPv6 each, one asker gets 20 direct answers per second, and all together get 100. After a pause, up to 50 and 200 can come at once. The group gets the same record at most once per second, and four times when somebody else wants to take its name.

## What a stranger can do

- **Take the names.** A stranger who claims each name you try can force the responder to take another one each time. After some tries it slows down, as the standard asks for, and does not flood the network.
- **Fill the lists** of a browser with services that are not there, up to the limits above. Whoever invents 4,096 machines takes all places, and real ones that come later are not found. A longer list comes less often: one with 4,096 services at most every 4 seconds.
- **Use up the direct answers.** One who asks from many forged addresses takes all of the 100 direct answers per second. One forged address is enough to take those of a neighbour, and of the few that are counted together with it. Then these others get none until it stops, except to questions whose answer goes to the group.
- **Hide a service.** Whoever forges the address of a machine can say goodbye for it. The browser believes a goodbye only when it comes from the address that has the service, but in a local network this is no protection.
