# mbspike-client: the official client of Proxmox, for run.sh
FROM debian:trixie-slim
RUN apt-get update -qq && apt-get install -y -qq ca-certificates wget >/dev/null \
 && wget -q https://enterprise.proxmox.com/debian/proxmox-archive-keyring-trixie.gpg -O /usr/share/keyrings/proxmox-archive-keyring.gpg \
 && printf "Types: deb\nURIs: http://download.proxmox.com/debian/pbs-client\nSuites: trixie\nComponents: main\nSigned-By: /usr/share/keyrings/proxmox-archive-keyring.gpg\n" > /etc/apt/sources.list.d/pbs-client.sources \
 && apt-get update -qq && apt-get install -y -qq proxmox-backup-client >/dev/null && proxmox-backup-client version
