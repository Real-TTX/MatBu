#!/bin/bash
# Without PBS_FINGERPRINT the certificate has to be a valid one.
# Runs in the container with the QEMU of Proxmox VE (started by run.sh): backups as vzdump makes them, through the QMP command "backup".
FINGERPRINT=${PBS_FINGERPRINT:+"\"fingerprint\":\"$PBS_FINGERPRINT\","}
qmp(){ { echo '{"execute":"qmp_capabilities"}'; echo "$1"; sleep "${2:-0.4}"; } | socat -t1 - UNIX-CONNECT:/tmp/qmp.sock | tail -n +3 | grep -v '"event"'; }
io(){ qmp "{\"execute\":\"human-monitor-command\",\"arguments\":{\"command-line\":\"qemu-io drive-scsi0 \\\"$1\\\"\"}}" "${2:-1}"; }
start(){ T=$(date +%s); echo "$T" > /tmp/time; qmp "{\"execute\":\"backup\",\"arguments\":{\"backup-file\":\"$PBS_REPOSITORY\",\"password\":\"$PBS_PASSWORD\",$FINGERPRINT\"backup-id\":\"100\",\"backup-time\":$T,\"format\":\"pbs\",\"use-dirty-bitmap\":true,\"config-file\":\"/tmp/100.conf\",\"devlist\":\"drive-scsi0\",\"speed\":${1:-0}}}" 1.5; }
state(){ qmp '{"execute":"query-backup"}' 0.2; }
wait_for_end(){ for i in $(seq "${1:-200}"); do S=$(state); echo "$S" | grep -q '"active"' || break; sleep 0.3; done; echo "$S" | grep -oE '"(status|errmsg|transferred|reused|total|zero-bytes)": ?("[^"]*"|[0-9]+)' | tr '\n' ' '; echo; }
save(){ echo; echo "=== $1"; start | cut -c1-300; wait_for_end; qmp '{"execute":"query-pbs-bitmap-info"}' 0.2 | cut -c1-300; }

qemu-img create -q -f raw /tmp/vm.raw 1G; qemu-io -f raw -c "write -P 0x5a 0 100M" -c "write -P 0x11 512M 60M" /tmp/vm.raw >/dev/null
dd if=/dev/urandom of=/tmp/vm.raw bs=1M count=120 seek=700 conv=notrunc 2>/dev/null
# QEMU keeps the blocks of all open streams (64) in its own memory and goes on meanwhile; only when these are taken does a guest have to wait.
[ "$1" = hang ] && dd if=/dev/urandom of=/tmp/vm.raw bs=1M count=560 seek=420 conv=notrunc 2>/dev/null
echo "name: test-vm" > /tmp/100.conf
qemu-system-x86_64 -accel tcg -m 128 -nographic -nodefaults -S -device virtio-scsi-pci,id=scsihw0 -drive file=/tmp/vm.raw,if=none,id=drive-scsi0,format=raw,cache=none,aio=threads -device scsi-hd,bus=scsihw0.0,drive=drive-scsi0 -qmp unix:/tmp/qmp.sock,server,nowait >/tmp/qemu.log 2>&1 &
for i in $(seq 40); do [ -S /tmp/qmp.sock ] && break; sleep 0.3; done

if [ "$1" = hang ]; then
  echo "=== the target takes nothing from now on"; touch /data/hang; start 100000000 | cut -c1-300; date +%T; sleep 12; state | cut -c1-300
  # The guest writes into a block that is not safe yet: it has to wait until the backup has it, or until the backup is given up.
  date "+write begins %T"
  { echo '{"execute":"qmp_capabilities"}'; echo '{"execute":"human-monitor-command","arguments":{"command-line":"qemu-io drive-scsi0 \"write -P 0x33 975M 64k\""}}'; sleep 200; } | socat -t1 - UNIX-CONNECT:/tmp/qmp.sock > /tmp/write & W=$!
  while [ "$(grep -c '"return"' /tmp/write)" -lt 2 ]; do sleep 0.5; [ $((N += 1)) -gt 240 ] && { echo "the guest still waits"; break; }; done
  date "+write answered %T"; kill $W 2>/dev/null; wait_for_end; rm -f /data/hang; sleep 3; save "the next backup"; exit
fi
save "full"
io "write -P 0x77 300M 6M"; save "6 MiB changed"
sleep 1; save "nothing changed"
io flush 0.5 >/dev/null; kill %1; wait
echo; echo "=== live restore: the disk read directly out of the backup"
qemu-img compare -p -f raw /tmp/vm.raw "json:{\"driver\":\"raw\",\"file\":{\"driver\":\"pbs\",\"repository\":\"$PBS_REPOSITORY\",\"password\":\"$PBS_PASSWORD\",$FINGERPRINT\"snapshot\":\"vm/100/$(date -u -d @"$(cat /tmp/time)" +%Y-%m-%dT%H:%M:%SZ)\",\"archive\":\"drive-scsi0.img.fidx\"}}" 2>&1 | tr '\r' '\n' | tail -2
sha256sum /tmp/vm.raw | cut -c1-64 > /data/vm.sha; tail -3 /tmp/qemu.log
