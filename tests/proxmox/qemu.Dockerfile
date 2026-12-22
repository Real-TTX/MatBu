# mbspike-qemu: the QEMU of Proxmox VE with its backup function, for run.sh
FROM debian:trixie-slim
RUN apt-get update -qq && apt-get install -y -qq ca-certificates wget socat jq >/dev/null \
 && wget -q https://enterprise.proxmox.com/debian/proxmox-archive-keyring-trixie.gpg -O /usr/share/keyrings/proxmox-archive-keyring.gpg \
 && printf "Types: deb\nURIs: http://download.proxmox.com/debian/pve\nSuites: trixie\nComponents: pve-no-subscription\nSigned-By: /usr/share/keyrings/proxmox-archive-keyring.gpg\n" > /etc/apt/sources.list.d/pve.sources \
 && apt-get update -qq && apt-get install -y -qq --no-install-recommends pve-qemu-kvm >/dev/null && qemu-system-x86_64 --version
