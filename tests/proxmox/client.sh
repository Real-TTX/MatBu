#!/bin/bash
# Runs in the container of proxmox-backup-client (started by run.sh).
P=proxmox-backup-client
title(){ echo; echo "=== $*"; }
random(){ dd if=/dev/urandom of="$1" bs=1M count="$2" seek="$3" conv=notrunc 2>/dev/null; }
snapshot(){ S=$($P snapshot list --output-format json | tr '{' '\n' | grep "\"backup-id\":\"$1\"" | grep -oE '"backup-time":[0-9]+' | cut -d: -f2 | sort -n | tail -1); echo "host/$1/$(date -u -d @"$S" +%Y-%m-%dT%H:%M:%SZ)"; }
save(){ timeout 100 $P backup vm.img:/tmp/disk.raw etc.pxar:/tmp/source --backup-id test "$@" 2>&1 | grep -E "reused|uploaded|Duration|rror|change"; }

if [ "$1" = vm ]; then
  title "restore of the disk of the VM"
  T=$($P snapshot list --output-format json | tr '{' '\n' | grep '"backup-id":"100"' | grep -oE '"backup-time":[0-9]+' | cut -d: -f2 | sort -n | tail -1); S="vm/100/$(date -u -d @"$T" +%Y-%m-%dT%H:%M:%SZ)"
  [ "$($P restore "$S" drive-scsi0.img - 2>/dev/null | sha256sum | cut -c1-64)" = "$2" ] && echo "$S is identical"
  $P restore "$S" qemu-server.conf - 2>&1; exit
fi
truncate -s 250M /tmp/disk.raw; random /tmp/disk.raw 120 0
if [ "$1" = slow ]; then
  random /tmp/disk.raw 250 0
  timeout 1000 $P backup vm.img:/tmp/disk.raw --backup-id slow --rate 1500000 2>&1; exit
fi
mkdir /tmp/source; cp -r /usr/share/doc /tmp/source/; ln -s doc /tmp/source/link; for i in $(seq 300); do echo "$i" > "/tmp/source/Datei $i"; done

title "first backup"; save
title "one block and one file changed"; random /tmp/disk.raw 1 100; echo new > /tmp/source/new.txt; sleep 1; save
title "nothing changed"; sleep 1; save
title "restore"; S=$(snapshot test); echo "$S"
timeout 100 $P restore "$S" vm.img /tmp/back.raw 2>&1 | tail -2; cmp /tmp/disk.raw /tmp/back.raw && echo "image is identical"; rm -f /tmp/back.raw
timeout 100 $P restore "$S" etc.pxar /tmp/back 2>&1 | tail -2; diff -r --no-dereference /tmp/source /tmp/back && echo "folder is identical"; rm -rf /tmp/back
$P catalog dump "$S" 2>&1 | grep -c Datei
title "containers with metadata mode: data and metadata apart, the last version is read during the backup"
for i in 1 2; do sleep 1; timeout 100 $P backup root.pxar:/tmp/source --backup-id meta --change-detection-mode=metadata 2>&1 | grep -E "reused|uploaded|Duration|rror|Change"; done
timeout 100 $P restore "$(snapshot meta)" root.pxar /tmp/back 2>&1 | tail -2; diff -r --no-dereference /tmp/source /tmp/back && echo "folder is identical"; rm -rf /tmp/back
title "lists"; $P list 2>&1; $P snapshot list "host/test" 2>&1; $P snapshot files "$S" 2>&1; $P status 2>&1
title "notes and protection"
$P snapshot notes update "$S" "Notiz aus Proxmox" && $P snapshot notes show "$S"; $P snapshot protected update "$S" true && $P snapshot protected show "$S"; $P snapshot protected update "$S" false
title "forget and prune"; $P snapshot forget "$S" 2>&1; $P prune host/test --keep-last 1 2>&1; $P snapshot list host/test 2>&1 | grep -c host/test
title "log of the job"; printf 'INFO: starting\nINFO: done\n' > /tmp/log; $P snapshot upload-log "$S" /tmp/log 2>&1
title "wrong password"; date +%T; PBS_PASSWORD=falsch timeout 30 $P snapshot list 2>&1; date +%T
title "user and password instead of a token"; PBS_REPOSITORY='root@pam@mbpve-server:8007:store1' timeout 30 $P snapshot list 2>&1 | tail -1
title "encrypted"; $P key create /tmp/key --kdf none 2>&1; sleep 1; timeout 60 $P backup vm.img:/tmp/disk.raw --backup-id secret --keyfile /tmp/key --crypt-mode encrypt 2>&1 | tail -2
title "clock two hours ahead"; timeout 60 $P backup vm.img:/tmp/disk.raw --backup-id clock --backup-time $(($(date +%s) + 7200)) 2>&1 | tail -1
title "benchmark"; timeout 100 $P benchmark 2>&1 | grep -E "TLS|rror"
