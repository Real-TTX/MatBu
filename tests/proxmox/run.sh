#!/bin/bash
# Tries the receiver with the real clients of Proxmox. Runs on a computer with Docker, in this folder of a checkout; needs the images mbspike-client and
# mbspike-qemu (client.Dockerfile, qemu.Dockerfile), 2 GB of memory and 2 GB of disk. Everything it starts is removed at the end.
#   bash run.sh [client|vm|proxy|hang|dead ...]     without a name: client, vm and proxy
#   SERVER_MEMORY=256m bash run.sh client     with less memory for the receiver
cd "$(dirname "$0")" || exit 1
export MATBU_TEST_SECRET=11111111-2222-3333-4444-555555555555
NET=mbpve; DATA=$PWD/data
LIMITS="--memory 1g --cpus 2"
SDK=mcr.microsoft.com/dotnet/sdk:10.0; ASPNET=mcr.microsoft.com/dotnet/aspnet:10.0
cleanup(){ docker rm -f mbpve-server mbpve-client mbpve-qemu mbpve-proxy >/dev/null 2>&1; docker network rm $NET >/dev/null 2>&1; docker run --rm -v "$PWD:/w" $ASPNET rm -rf /w/data /w/out; }
trap cleanup EXIT
cleanup

# Into folders of its own, so that nothing of root is left between the sources.
docker run --rm --memory 2g --cpus 2 -v "$PWD/../..:/src:ro" -v "$PWD:/w" -w /tmp $SDK sh -c 'mkdir b && tar -C /src --exclude=.git --exclude=bin --exclude=obj --exclude=./tests/proxmox/data --exclude=./tests/proxmox/out -c . | tar -C b -x && rm -rf /w/out && dotnet publish b/tests/proxmox/ReceiverHost -c Release -o /w/out -v q --nologo -m:1' || exit 1
docker network create --subnet 10.213.78.0/28 $NET >/dev/null; mkdir -p "$DATA"
docker run -d --name mbpve-server --network $NET --memory "${SERVER_MEMORY:-600m}" --cpus 2 -e MATBU_TEST_SECRET -v "$PWD/out:/app:ro" -v "$DATA:/data" $ASPNET dotnet /app/ReceiverHost.dll /data >/dev/null
for i in $(seq 50); do [ -s "$DATA/fingerprint" ] && break; sleep 0.2; done
ACCESS="-e PBS_REPOSITORY=matbu@pbs!pve1@mbpve-server:8007:store1 -e PBS_PASSWORD=$MATBU_TEST_SECRET -e PBS_FINGERPRINT=$(cat "$DATA/fingerprint")"
SEEN=0
server(){ sleep 1; echo "--- receiver"; docker logs mbpve-server 2>&1 | tail -n +$((SEEN + 1)) | cut -c1-330; SEEN=$(docker logs mbpve-server 2>&1 | wc -l); }
client(){ docker run --rm --name mbpve-client --network $NET $LIMITS $ACCESS -v "$PWD:/t:ro" mbspike-client bash /t/client.sh "$@"; server; }
qemu(){ docker run --rm --name mbpve-qemu --network $NET $LIMITS $ACCESS -v "$PWD:/t:ro" -v "$DATA:/data" mbspike-qemu bash /t/vm.sh "$@"; server; }

for part in "${@:-client vm proxy}"; do for name in $part; do
  echo; echo "########## $name"
  case $name in
    client) client all;;
    vm) qemu all; client vm "$(cat "$DATA/vm.sha")";;
    # The way most people have it: Caddy with HTTPS in front of MatBu's own web server. No fingerprint, the clients check the certificate like a browser.
    # In the middle of a slow backup Caddy gets a new configuration.
    proxy)
      printf '{\n  admin 0.0.0.0:2019\n  local_certs\n}\nmbpve-proxy {\n  reverse_proxy mbpve-server:9293 {\n    stream_close_delay %s\n  }\n}\n' "${CLOSE_DELAY:-1h}" > "$DATA/Caddyfile"
      docker run -d --name mbpve-proxy --network $NET --memory 200m -v "$DATA/Caddyfile:/etc/caddy/Caddyfile:ro" caddy:2 >/dev/null
      for i in $(seq 100); do docker cp mbpve-proxy:/data/caddy/pki/authorities/local/root.crt "$DATA/root.crt" >/dev/null 2>&1 && break; sleep 0.2; done; sleep 1
      ACCESS="-e PBS_REPOSITORY=matbu@pbs!pve1@mbpve-proxy:443:store1 -e PBS_PASSWORD=$MATBU_TEST_SECRET -e SSL_CERT_FILE=/data/root.crt -v $DATA:/data"
      client all; qemu all; client vm "$(cat "$DATA/vm.sha")"
      docker run --rm --name mbpve-client --network $NET $LIMITS $ACCESS -v "$PWD:/t:ro" mbspike-client bash /t/client.sh slow > "$PWD/slow.log" 2>&1 & W=$!
      sleep 30; { cat "$DATA/Caddyfile"; printf 'http://mbpve-proxy {\n  respond /new "new"\n}\n'; } | docker exec -i mbpve-proxy caddy reload --force --adapter caddyfile --config - 2>&1 | grep -i error
      # The answer of the new configuration proves that it is in force.
      echo "=== Caddy has a new configuration in the middle of a backup: $(docker exec mbpve-proxy wget -qO- http://mbpve-proxy/new), running: $(docker ps -q -f name=mbpve-client | wc -l)"; wait $W; tail -5 "$PWD/slow.log"; rm -f "$PWD/slow.log"; server; docker rm -f mbpve-proxy >/dev/null;;
    # The target stops taking anything in the middle of a backup: the guest must be able to write again after a minute.
    hang) qemu hang; rm -f "$DATA/hang";;
    # A Proxmox host that lost its power: the connection is open, but nobody is there any more. A slow backup shows that the living are not cut off.
    dead)
      docker run -d --name mbpve-client --network $NET $LIMITS $ACCESS -v "$PWD:/t:ro" mbspike-client bash /t/client.sh slow >/dev/null
      sleep 110; docker logs mbpve-client 2>&1 | tail -3; docker pause mbpve-client >/dev/null; echo "paused $(date -u +%T)"; sleep 100; server
      docker unpause mbpve-client >/dev/null; sleep 3; docker logs mbpve-client 2>&1 | tail -4; docker rm -f mbpve-client >/dev/null;;
  esac
done; done

echo; echo "########## memory, and every block read again"
docker stats --no-stream --format '{{.Name}} {{.MemUsage}}' mbpve-server
docker stop -t 20 mbpve-server >/dev/null; server
docker run --rm $LIMITS -v "$PWD/out:/app:ro" -v "$DATA:/data" $ASPNET dotnet /app/ReceiverHost.dll /data check
docker run --rm -v "$DATA:/data:ro" $ASPNET du -sm /data/target
