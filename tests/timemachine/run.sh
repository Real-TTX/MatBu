#!/bin/bash
# The Time Machine server of MatBu with the real Samba and Avahi, in a throwaway container with the packages of the image (needs Docker).
#   tests/timemachine/run.sh
set -euo pipefail
cd "$(dirname "$0")/../.."
# Works on a copy, so that no file of root stays behind in the checkout.
docker run --rm -v "$PWD:/source:ro" -e MATBU_TEST_SAMBA=1 mcr.microsoft.com/dotnet/sdk:10.0 bash -euo pipefail -c '
  apt-get update -qq && apt-get install -y -qq --no-install-recommends samba samba-vfs-modules smbclient avahi-daemon >/dev/null
  mkdir /work && tar -C /source --exclude=bin --exclude=obj --exclude=.git -cf - . | tar -C /work -xf -
  cd /work && dotnet test tests/MatBu.Tests/MatBu.Tests.csproj -c Release --filter "FullyQualifiedName~SambaServerTests|FullyQualifiedName~TimeMachineAnnouncerTests" --logger "console;verbosity=normal" --blame-hang-timeout 5m'
