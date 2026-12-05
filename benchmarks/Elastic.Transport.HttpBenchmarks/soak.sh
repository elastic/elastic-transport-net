#!/bin/bash
# A soak run with a server process for each node, so that nodes can be killed and started again, and heap dumps and traces of the
# client and of a server taken at intervals, to be looked at afterwards.
#
#   soak.sh NAME [MINUTES] [NODES]        (build first: dotnet build benchmarks/Elastic.Transport.HttpBenchmarks -c Release -f net10.0)
#
# Everything is in $OUT (default ./soak-NAME): client.log, out/series.csv, out/metrics.csv, ps.log (RSS of every process), events.log
# (what the script did and when), server<i>.log, and dumps/ and traces/.
#
# Settings (environment), besides MINUTES, CONC, CANCEL, POOL, TLS and AUTH of the client (see SoakRunner.cs):
#   BASE          first port, 19200
#   SCENARIO      what the nodes do, "chaos" by default: node 0 never fails, the others are down for stretches and now and then reset a
#                 connection halfway through a body. "healthy" for none of that
#   KILL_EVERY    seconds between the kills of a node, 300. Node i (not 0) is killed (SIGKILL) at i*KILL_EVERY/NODES + k*KILL_EVERY and
#                 started again after i*KILL_DOWN seconds (45 for node 1, 90 for node 2, so a node is down for longer than it stays dead and a
#                 ping to it fails). 0 turns the kills off
#   DUMP_EVERY    minutes between heap dumps of the client and of server 0 (gcdump and a "heap" dump), 10. 0 turns them off
#   TRACE_EVERY   minutes between traces (30 s each) of the client and of server 0, 10, five minutes after the dumps. 0 turns them off
#   DUMP_TOOL     dotnet-dump, if it is not on the PATH (dotnet tool install dotnet-dump --tool-path ...)
# A dump stops the process for a second or two, so each shows as a spike in the latency of the interval it was taken in.

set -u
NAME=${1:?name}
MINUTES=${2:-30}
NODES=${3:-3}
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
DLL="${DLL:-$ROOT/.artifacts/bin/Elastic.Transport.HttpBenchmarks/release_net10.0/Elastic.Transport.HttpBenchmarks.dll}"
OUT="${OUT:-$PWD/soak-$NAME}"
BASE=${BASE:-19200}
SCENARIO=${SCENARIO:-chaos}
KILL_EVERY=${KILL_EVERY:-300}
KILL_DOWN=${KILL_DOWN:-45}
DUMP_EVERY=${DUMP_EVERY:-10}
TRACE_EVERY=${TRACE_EVERY:-10}
DUMP_TOOL=${DUMP_TOOL:-dotnet-dump}

mkdir -p "$OUT/dumps" "$OUT/traces" "$OUT/out"
EVENTS="$OUT/events.log"
event() { echo "$(date +%s) $(date +%H:%M:%S) $*" >> "$EVENTS"; }

# node i: its own process on its own port; the pid is kept in a file, as a node is started again by a subshell
start_server() {
	local i=$1
	env NODES=1 BASEPORT=$((BASE + i)) NODE_OFFSET=$i CLUSTER_NODES=$NODES CLUSTER_BASEPORT=$BASE SCENARIO=$SCENARIO \
		nohup dotnet "$DLL" serve >> "$OUT/server$i.log" 2>&1 &
	echo $! > "$OUT/server$i.pid"
	event "server $i started pid $!"
}

server_pid() { cat "$OUT/server$1.pid" 2>/dev/null; }

cleanup() {
	event "cleaning up"
	kill $(jobs -p) 2>/dev/null
	for i in $(seq 0 $((NODES - 1))); do kill "$(server_pid "$i")" 2>/dev/null; done
	[ -n "${CLIENT_PID:-}" ] && kill "$CLIENT_PID" 2>/dev/null
}
trap cleanup EXIT INT TERM

caffeinate -i -w $$ &

for i in $(seq 0 $((NODES - 1))); do start_server "$i"; done
sleep 4

MINUTES=$MINUTES NODES=$NODES BASEPORT=$BASE OUT="$OUT/out" nohup dotnet "$DLL" soak > "$OUT/client.log" 2>&1 &
CLIENT_PID=$!
event "client started pid $CLIENT_PID, $MINUTES min, $NODES nodes, scenario $SCENARIO"

# the resident memory of every process, twice a minute
(
	while kill -0 "$CLIENT_PID" 2>/dev/null; do
		line="$(date +%s) client:$(ps -o rss= -p "$CLIENT_PID" | tr -d ' ')"
		for i in $(seq 0 $((NODES - 1))); do line="$line s$i:$(ps -o rss= -p "$(server_pid "$i")" 2>/dev/null | tr -d ' ')"; done
		echo "$line" >> "$OUT/ps.log"
		sleep 30
	done
) &

# kills: each node but the first, in turn
if [ "$KILL_EVERY" -gt 0 ] && [ "$NODES" -gt 1 ]; then
	for i in $(seq 1 $((NODES - 1))); do
		(
			sleep $((i * KILL_EVERY / NODES))
			while kill -0 "$CLIENT_PID" 2>/dev/null; do
				kill -9 "$(server_pid "$i")" 2>/dev/null
				event "node $i killed"
				sleep $((KILL_DOWN * i))
				start_server "$i"
				sleep $((KILL_EVERY - KILL_DOWN * i))
			done
		) &
	done
fi

# dumps and traces of the client and of the first server, which is never killed
collect() { # label pid
	local label=$1 pid=$2 stamp
	stamp=$(printf '%03d' "$3")
	event "dump $label"
	dotnet-gcdump collect -p "$pid" -o "$OUT/dumps/$stamp-$label.gcdump" > /dev/null 2>&1
	"$DUMP_TOOL" collect -p "$pid" --type Heap -o "$OUT/dumps/$stamp-$label.dmp" > /dev/null 2>&1
	event "dump $label done"
}
trace() { # label pid
	local label=$1 pid=$2 stamp
	stamp=$(printf '%03d' "$3")
	event "trace $label"
	dotnet-trace collect -p "$pid" --duration 00:00:30 --profile dotnet-common,dotnet-sampled-thread-time -o "$OUT/traces/$stamp-$label.nettrace" > /dev/null 2>&1
	event "trace $label done"
}
if [ "$DUMP_EVERY" -gt 0 ]; then
	(
		n=0
		while kill -0 "$CLIENT_PID" 2>/dev/null; do
			sleep $((DUMP_EVERY * 60))
			kill -0 "$CLIENT_PID" 2>/dev/null || break
			n=$((n + 1))
			collect client "$CLIENT_PID" "$n"
			collect server0 "$(server_pid 0)" "$n"
		done
	) &
fi
if [ "$TRACE_EVERY" -gt 0 ]; then
	(
		sleep $((TRACE_EVERY * 60 / 2))
		n=0
		while kill -0 "$CLIENT_PID" 2>/dev/null; do
			sleep $((TRACE_EVERY * 60))
			kill -0 "$CLIENT_PID" 2>/dev/null || break
			n=$((n + 1))
			trace client "$CLIENT_PID" "$n"
			trace server0 "$(server_pid 0)" "$n"
		done
	) &
fi

wait "$CLIENT_PID"
event "client finished"
