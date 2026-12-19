#!/bin/busybox sh
# Kernel routing, conntrack and SNAT reference; no host interfaces or routes.
set -eu
while read -r mod; do
    insmod "/oracle/$mod"
done </oracle/modules
ip=/oracle/ip
mkdir /run
for role in guest0 guest1 service; do
    "$ip" netns add "$role"
    "$ip" link add "$role" type veth peer name eth0 netns "$role"
    "$ip" link set "$role" up
done
"$ip" addr add 10.0.100.1/24 dev guest0
"$ip" addr add 10.0.101.1/24 dev guest1
"$ip" addr add 10.0.200.2/24 dev service
"$ip" route add 10.0.201.0/24 via 10.0.200.1
"$ip" -n guest0 link set eth0 address 52:54:00:12:34:56
"$ip" -n guest1 link set eth0 address 52:54:00:12:34:57
# Linux does not answer ARP on a guest interface for another link's address.
echo 1 >/proc/sys/net/ipv4/conf/all/arp_ignore
echo 1 >/proc/sys/net/ipv4/ip_forward
/oracle/nft -f - <<'RULES'
table inet isolation {
    chain local {
        type filter hook input priority filter; policy drop;
        iifname "guest0" ether saddr 52:54:00:12:34:56 ip saddr 10.0.100.2 ip daddr 10.0.100.1 icmp type echo-request accept
        iifname "guest1" ether saddr 52:54:00:12:34:57 ip saddr 10.0.101.2 ip daddr 10.0.101.1 icmp type echo-request accept
    }
    chain routing {
        type filter hook forward priority filter; policy drop;
        iifname "guest0" oifname "service" ether saddr 52:54:00:12:34:56 ip saddr 10.0.100.2 ip daddr 10.0.201.2 tcp dport 1977 accept
        iifname "service" oifname "guest0" ct state established accept
    }
}
table ip translation {
    chain egress {
        type nat hook postrouting priority srcnat; policy accept;
        oifname "service" ip saddr 10.0.100.2 snat to 10.0.200.2
    }
}
RULES
"$ip" netns exec service /init service
"$ip" netns exec guest0 /init client 0 &
left=$!
"$ip" netns exec guest1 /init client 1 &
right=$!
wait "$left"
wait "$right"
[ "$(sed -n '2,$p' /tmp/listen-10.0.201.2-1977)" = 'HVISO-ACCEPT 10.0.201.2:1977 from=10.0.200.2' ]
[ "$(wc -l </tmp/listen-10.0.201.2-1978)" -eq 1 ]
[ "$(wc -l </tmp/listen-10.0.201.3-1977)" -eq 1 ]
[ "$(wc -l </tmp/listen-10.0.100.2-1977)" -eq 1 ]
[ "$(wc -l </tmp/listen-10.0.101.2-1977)" -eq 1 ]
printf '<6>HVISO-ORACLE-PASS\n' >/dev/kmsg
