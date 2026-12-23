#!/bin/sh
# Checks XenoAtom.Mdns with Avahi and python-zeroconf, in both directions.
#
# It needs Linux with apk (such as Alpine in WSL), root, and an SDK of .NET 11:
#
#   DOTNET=/path/to/dotnet eng/interop/run.sh
#
# Everything happens in network namespaces of its own, which are connected only with each other: nothing goes into the
# network of the computer. The other implementations are installed into a temporary folder, which is deleted at the end.
# KEEP=<folder> keeps what was on the cables, as first.pcap and second.pcap.
set -u
HERE=$(cd "$(dirname "$0")" && pwd)
DOTNET=${DOTNET:-dotnet}
WORK=$(mktemp -d /tmp/mdns-interop.XXXXXX)
APK=
# apk mounts /proc in its folder while it runs: wait for it, and never delete anything in another file system.
trap '[ -z "$APK" ] || wait "$APK"; find "$WORK" -xdev -depth -delete' EXIT
trap 'exit 130' INT TERM
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_HOME="$WORK/home" HOME="$WORK/home"
# In WSL it is the folder of the ordinary user, which .NET refuses for root.
unset XDG_RUNTIME_DIR

mkdir -p "$WORK/root/etc/apk" "$WORK/home"
cp -r /etc/apk/keys "$WORK/root/etc/apk/"
grep '^http' /etc/apk/repositories >"$WORK/root/etc/apk/repositories"
# At the same time, because both take a while.
apk --root "$WORK/root" --initdb --no-cache --quiet add alpine-baselayout busybox dbus avahi avahi-tools iproute2 python3 py3-zeroconf tcpdump iptables ip6tables >"$WORK/apk.log" 2>&1 &
APK=$!
"$DOTNET" publish "$HERE/Peer.cs" -c Release -o "$WORK/peer" >"$WORK/build.log" 2>&1 || { tail -20 "$WORK/build.log"; exit 1; }
wait $APK || { tail -20 "$WORK/apk.log"; exit 1; }
cp "$HERE/zeroconf_peer.py" "$WORK/root/"

echo "Linux $(uname -r), .NET $("$DOTNET" --version)"
apk --root "$WORK/root" info -v 2>/dev/null | grep -E '^(avahi-0|py3-zeroconf-)'

# Everything that is still running ends together with the first process of this namespace.
unshare -n -m -p -f --mount-proc sh "$HERE/checks.sh" "$WORK" "$DOTNET"
