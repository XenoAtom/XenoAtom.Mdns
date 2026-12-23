# Copyright (c) Alexandre Mutel. All rights reserved.
# Licensed under the BSD-Clause 2 license.
# See license.txt file in the project root for full license information.

"""python-zeroconf as the other side of the checks: see run.sh.

zeroconf_peer.py announce <host> <name> <type> <port> <address> [<key>=<value> ...]
zeroconf_peer.py watch <type>
"""
import signal
import socket
import sys
import threading

from zeroconf import IPVersion, NonUniqueNameException, ServiceBrowser, ServiceInfo, ServiceListener, Zeroconf

stop = threading.Event()
signal.signal(signal.SIGTERM, lambda *_: stop.set())


def say(text):
    print(text, flush=True)


class Listener(ServiceListener):
    def add_service(self, zc, type_, name):
        self.show(zc, type_, name, "added")

    def update_service(self, zc, type_, name):
        self.show(zc, type_, name, "changed")

    def remove_service(self, zc, type_, name):
        say(f"removed '{name.split('.')[0]}'")

    def show(self, zc, type_, name, what):
        info = zc.get_service_info(type_, name, 3000)
        if info is None:
            say(f"no answer for '{name}'")
            return
        text = " ".join(k.decode() + ("" if v is None else "=" + v.decode()) for k, v in info.properties.items())
        say(f"{what} '{name[: -len(type_) - 1]}' {info.server.rstrip('.')} {info.port} {','.join(info.parsed_scoped_addresses())} [{text}]")


zeroconf = Zeroconf(ip_version=IPVersion.All)
if sys.argv[1] == "announce":
    host, name, type_, port, address = sys.argv[2:7]
    properties = dict(entry.split("=", 1) for entry in sys.argv[7:])
    info = ServiceInfo(f"{type_}.local.", f"{name}.{type_}.local.", addresses=[socket.inet_aton(address)], port=int(port), properties=properties, server=f"{host}.local.")
    try:
        zeroconf.register_service(info)
        say(f"announced '{name}'")
        stop.wait()
    except NonUniqueNameException:
        say(f"taken '{name}'")
else:
    browser = ServiceBrowser(zeroconf, f"{sys.argv[2]}.local.", Listener())
    stop.wait()
zeroconf.close()
