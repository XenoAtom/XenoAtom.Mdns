#!/bin/sh
# The checks of run.sh, in namespaces of their own. Two machines are connected with one cable:
#
#   here   192.0.2.1    XenoAtom.Mdns, and later also Avahi
#   there  192.0.2.2    Avahi and python-zeroconf
set -u
WORK=$1
DOTNET=$2
ROOT=$WORK/root
LOGS=$WORK/logs
TYPE=_mdnstest._tcp
FAILED=0
mkdir -p "$LOGS"

for folder in proc dev sys; do mkdir -p "$ROOT/$folder"; done
mount -t proc proc "$ROOT/proc"
mount --bind /dev "$ROOT/dev"
# Each machine has its own /run, for the sockets and the numbers of its services.
for machine in here there; do
  mkdir -p "$WORK/$machine"
  mount --bind "$ROOT" "$WORK/$machine"
  mount --bind "$ROOT/proc" "$WORK/$machine/proc"
  mount --bind "$ROOT/dev" "$WORK/$machine/dev"
  mount -t tmpfs tmpfs "$WORK/$machine/run"
  mkdir -p "$WORK/$machine/run/dbus"
done

# REPLACE is "exec" for a program in the background, so that $! is its number and not the one of a shell.
REPLACE=
net() { chroot "$ROOT" ip "$@"; }
here() { $REPLACE chroot "$WORK/here" "$@"; }
there() { $REPLACE nsenter -t "$THERE" -n chroot "$WORK/there" "$@"; }
peer() { $REPLACE "$DOTNET" "$WORK/peer/Peer.dll" "$@"; }

# ---- The network

unshare -n sleep 100000 &
THERE=$!
until [ "$(readlink /proc/$THERE/ns/net)" != "$(readlink /proc/self/ns/net)" ]; do sleep 0.05; done
connect() {
  net link add eth0 type veth peer name eth1
  net link set eth1 netns "$THERE" name eth0
  net address add 192.0.2.1/24 dev eth0
  net link set eth0 up
  there ip address add 192.0.2.2/24 dev eth0
  there ip link set eth0 up
}
net link set lo up
there ip link set lo up
connect

# ---- Helpers

# Waits until the output of a command matches, up to 40 seconds.
expect() {
  what=$1; pattern=$2; shift 2
  end=$(($(date +%s) + 40))
  while :; do
    output=$("$@" 2>&1)
    if printf '%s\n' "$output" | grep -qE -- "$pattern"; then echo "ok      $what"; return 0; fi
    [ "$(date +%s)" -lt $end ] || break
    sleep 0.2
  done
  echo "FAILED  $what"
  echo "        expected: $pattern"
  printf '%s\n' "$output" | tail -12 | sed 's/^/        /'
  FAILED=$((FAILED + 1))
  return 1
}
expect_log() { expect "$1" "$2" cat "$LOGS/$3"; }
gone() { if "$@" 2>/dev/null | grep -q .; then echo there; else echo gone; fi; }

# start <log> <command>: starts a program in the background. LAST is its number.
start() { log=$LOGS/$1; shift; : >"$log"; (REPLACE=exec; "$@") >"$log" 2>&1 <"${INPUT:-/dev/null}" & LAST=$!; }
stop() { kill -TERM "$1" 2>/dev/null; wait "$1" 2>/dev/null; }

start_avahi() { # <machine> <host name>
  cat >"$WORK/$1/run/avahi.conf" <<END
[server]
host-name=$2
use-ipv4=yes
use-ipv6=yes
[publish]
publish-hinfo=no
publish-workstation=no
END
  "$1" dbus-daemon --system --fork
  "$1" avahi-daemon -D -s -f /run/avahi.conf --no-rlimits
}
browse() { machine=$1; shift; "$machine" avahi-browse -rptk "$@"; }

# Records everything on a cable, for the last checks, and remembers the number of our card
record() { net -o link show eth0 | sed 's/.*ether \([0-9a-f:]*\).*/\1/' >"$LOGS/card-$1"; start "record-$1" there tcpdump -i eth0 -n -U -w "/run/$1.pcap" udp port 5353; expect_log "The $1 cable is recorded" "listening on eth0" "record-$1"; }
record first

# ---- Avahi finds us

start_avahi there avahi-host
mkfifo "$WORK/lines"
INPUT=$WORK/lines
start ours peer announce melody lab-pc $TYPE 7700 key=1f flag subtype=_sub1
OURS=$LAST
INPUT=
exec 3>"$WORK/lines"
expect_log "We announce our service" "^announced 'lab-pc' on 'melody' problem ''" ours
expect "Avahi finds it with IPv4" '^=;eth0;IPv4;lab-pc;_mdnstest._tcp;local;melody.local;[^;]*;7700;("key=1f" "flag"|"flag" "key=1f")$' browse there $TYPE
expect "Avahi finds it with IPv6" '^=;eth0;IPv6;lab-pc;_mdnstest._tcp;local;melody.local;[^;]*;7700;' browse there $TYPE
expect "Avahi finds it with its subtype" '^=;eth0;IPv4;lab-pc;' browse there _sub1._sub.$TYPE
expect "Avahi finds its type in the list of all types" '^\+;eth0;IPv4;lab-pc;_mdnstest._tcp;' there avahi-browse -aptk
expect "Avahi knows our IPv4 address" '^melody.local[[:space:]]192.0.2.1$' there avahi-resolve -4 -n melody.local
expect "Avahi knows our IPv6 address" '^melody.local[[:space:]]fe80::' there avahi-resolve -6 -n melody.local
echo "new text" >&3
expect "Avahi sees a new text" '^=;eth0;IPv4;lab-pc;.*;"text=new text"$' browse there $TYPE
start browse there avahi-browse -pk $TYPE
expect_log "Avahi follows our type" '^\+;eth0;IPv4;lab-pc;' browse
stop $OURS
exec 3>&-
expect_log "Avahi hears our goodbye with IPv4" '^-;eth0;IPv4;lab-pc;' browse
expect_log "Avahi hears our goodbye with IPv6" '^-;eth0;IPv6;lab-pc;' browse

# ---- We find Avahi

start publish there avahi-publish -s "Büro 2.1 打印机" $TYPE 1234 a=1 "b=two words"
PUBLISH=$LAST
expect_log "Avahi announces a service" 'Established' publish
expect "We find it" "^'Büro 2.1 打印机' avahi-host.local 1234 192.0.2.2,fe80::[^ ]* \[(a=1 b=two words|b=two words a=1)\]\$" peer find $TYPE 1
expect "We find it by its name" "^'Büro 2.1 打印机' avahi-host.local 1234 192.0.2.2" peer resolve "Büro 2.1 打印机" $TYPE 3
expect "Another name is not there" '^nothing$' peer resolve "other" $TYPE 1
start watch peer watch $TYPE
WATCH=$LAST
expect_log "We follow its type" '^list: Büro 2.1 打印机\.$' watch
stop $PUBLISH
expect_log "We see that it is gone" '^list: \.$' watch
stop $WATCH
start ours peer announce printer other $TYPE 7700
OURS=$LAST
expect_log "We announce another machine" "^announced 'other' on 'printer'" ours
start publish there avahi-publish -s -H printer.local "on a printer" $TYPE 1235
PUBLISH=$LAST
expect_log "Avahi announces a service on it" 'Established' publish
expect "We find it there" "^'on a printer' printer.local 1235 192.0.2.1," peer find $TYPE 1
stop $PUBLISH
stop $OURS

# ---- Both want the same name

start publish there avahi-publish -s lab-pc $TYPE 1234
PUBLISH=$LAST
expect_log "Avahi has the name" 'Established' publish
start ours peer announce melody lab-pc $TYPE 7700
OURS=$LAST
expect_log "We take the next one" "^announced 'lab-pc \(2\)' on 'melody'" ours
stop $PUBLISH
stop $OURS
start ours peer announce melody lab-pc $TYPE 7700
OURS=$LAST
expect_log "We have the name" "^announced 'lab-pc' on 'melody'" ours
start publish there avahi-publish -s lab-pc $TYPE 1234
PUBLISH=$LAST
expect_log "Avahi takes the next one" "Established under name 'lab-pc #2'" publish
there avahi-set-host-name melody >/dev/null 2>&1
expect "Avahi takes another name of the machine" "^'lab-pc #2' melody-2.local 1234 " peer find $TYPE 1
stop $OURS
start ours peer announce melody-2 lab-pc $TYPE 7700
OURS=$LAST
expect_log "We take another name of the machine" "^announced 'lab-pc' on 'melody-2-2'" ours

# ---- The cable is cut, both take the same name, and then they are connected again

net link set eth0 down
expect_log "We see that the cable is gone" "^waiting 'lab-pc'" ours
stop $PUBLISH
start publish there avahi-publish -s lab-pc $TYPE 4321
PUBLISH=$LAST
expect_log "Avahi has the name on its side" "Established under name 'lab-pc'" publish
: >"$LOGS/ours"
net link set eth0 up
expect_log "We come back" "^announced 'lab-pc" ours
expect "In the end, both have a name of their own" '^2$' sh -c "'$DOTNET' '$WORK/peer/Peer.dll' find $TYPE 1 | cut -d\"'\" -f2 | sort -u | wc -l"
stop $PUBLISH

# ---- Another card, and one version of IP

: >"$LOGS/ours"
net link delete eth0
expect_log "We see that the card is gone" "^waiting" ours
connect
record second
RECORDING=$LAST
expect_log "We use the new one" "^announced" ours
expect "Avahi finds us on it" '^=;eth0;IPv4;lab-pc.*;melody-2-2.local;[^;]*;7700;' browse there $TYPE
start publish there avahi-publish -s "six" $TYPE 6666
PUBLISH=$LAST
expect_log "Avahi announces a service" 'Established' publish
net address del 192.0.2.1/24 dev eth0
there ip address del 192.0.2.2/24 dev eth0
expect "Avahi finds us with IPv6 alone" '^=;eth0;IPv6;lab-pc.*;melody-2-2.local;fe80::[^;]*;7700;' browse there $TYPE
expect "We find Avahi with IPv6 alone" "^'six' melody-2.local 6666 fe80::[^ ,]*%eth0|^'six' melody-2.local 6666 fe80::[^ ,]*%[0-9]+ " peer find $TYPE 1
net address add 192.0.2.1/24 dev eth0
there ip address add 192.0.2.2/24 dev eth0
echo 1 >/proc/sys/net/ipv6/conf/eth0/disable_ipv6
expect "We find Avahi with IPv4 alone" "^'six' melody-2.local 6666 192.0.2.2" peer find $TYPE 1
expect "Avahi finds us with IPv4 alone" '^=;eth0;IPv4;lab-pc.*;melody-2-2.local;192.0.2.1;7700;' browse there $TYPE
echo 0 >/proc/sys/net/ipv6/conf/eth0/disable_ipv6
stop $PUBLISH
stop $OURS

# ---- Avahi and two of ours on one machine

start_avahi here beside
start beside here avahi-publish -s "third" $TYPE 3
BESIDE=$LAST
expect_log "Avahi works on our machine" 'Established' beside
start first peer announce one first $TYPE 1
FIRST=$LAST
start second peer announce one second $TYPE 2 "card=eth0,192.0.2.1/24"
SECOND=$LAST
expect_log "The first one of ours works beside it" "^announced 'first'" first
expect_log "The second one takes another name of the machine" "^announced 'second' on 'one-2'" second
for service in first second third; do expect "The other machine finds the $service of three" "^=;eth0;IPv4;$service;" browse there $TYPE; done
for service in first second third; do expect "Our machine finds the $service of three" "^'$service' " peer find $TYPE 1; done
expect "Avahi on our machine finds ours" '^=;eth0;IPv4;second;.*;one-2.local;192.0.2.1;2;' browse here $TYPE
stop $FIRST
stop $SECOND
stop $BESIDE
killall avahi-daemon

# ---- python-zeroconf, without Avahi

start ours peer announce melody lab-pc $TYPE 7700 key=1f
OURS=$LAST
expect_log "We announce our service" "^announced 'lab-pc' on 'melody'" ours
start zeroconf there python3 /zeroconf_peer.py watch $TYPE
ZEROCONF=$LAST
expect_log "zeroconf finds it" "^added 'lab-pc' melody.local 7700 192.0.2.1,fe80::[^ ]* \[key=1f\]" zeroconf
expect "zeroconf sees that the name is taken" "^taken 'lab-pc'" there timeout 20 python3 /zeroconf_peer.py announce python lab-pc $TYPE 1234 192.0.2.2
stop $OURS
expect_log "zeroconf hears our goodbye" "^removed 'lab-pc'" zeroconf
start python there python3 /zeroconf_peer.py announce python lab-pc $TYPE 1234 192.0.2.2 a=1
PYTHON=$LAST
expect_log "zeroconf announces a service" "^announced 'lab-pc'" python
expect "We find it" "^'lab-pc' python.local 1234 192.0.2.2 \[a=1\]" peer find $TYPE 1
for tables in iptables ip6tables; do
  here $tables -P INPUT DROP
  here $tables -A INPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
done
expect "A strict firewall stops its answers" '^nothing$' peer resolve lab-pc $TYPE 1
for tables in iptables ip6tables; do here $tables -A INPUT -p udp --sport 5353 -j ACCEPT; done
expect "It lets them in with a rule for UDP from port 5353" "^'lab-pc' python.local" peer resolve lab-pc $TYPE 1
for tables in iptables ip6tables; do here $tables -F INPUT; here $tables -P INPUT ACCEPT; done
start ours peer announce melody lab-pc $TYPE 7700
OURS=$LAST
expect_log "We take the next name" "^announced 'lab-pc \(2\)' on 'melody'" ours
stop $OURS
stop $PYTHON
stop $ZEROCONF

# ---- What was on the cables

stop $RECORDING
# Only what our machine has sent: the direct answers of python-zeroconf have 64.
ours() { there tcpdump -n -r "/run/$1.pcap" "ether src $(cat "$LOGS/card-$1")$2" 2>/dev/null | grep -c .; }
for cable in first second; do
  [ -n "${KEEP:-}" ] && cp "$WORK/there/run/$cable.pcap" "$KEEP"
  expect "Our machine has sent messages on the $cable cable" '^[1-9][0-9]' ours $cable ""
  expect "All of them have a TTL or hop limit of 255" '^0$' ours $cable " and ((ip and ip[8] != 255) or (ip6 and ip6[7] != 255))"
done

[ $FAILED -eq 0 ] && echo "Passed" || echo "$FAILED FAILED"
exit $FAILED
