#!/bin/bash
#
# Connect the reference test client to a local ChatProtocol backend.
#
#   ./run.sh start-client-example
#   ./run.sh start-client-example ws://127.0.0.1:7481/chat
#
# Environment overrides:
#   CHATPROTO_ENDPOINT  endpoint (default tcp://127.0.0.1:7480)
#   CHATPROTO_CONV      conversation id (default general)
#   CHATPROTO_ACTOR     claimed actor when auth is off (default u_example)
#
# Auth defaults to "none" so it runs even on platforms without ML-DSA support.
set -e

root="$(cd "$(dirname "$0")/../../.." && pwd)"
cd "$root"

endpoint="${1:-${CHATPROTO_ENDPOINT:-tcp://127.0.0.1:7480}}"
if [ $# -gt 0 ]; then shift; fi

conv="${CHATPROTO_CONV:-general}"
actor="${CHATPROTO_ACTOR:-u_example}"

exec dotnet run \
    --project implementations/dotnet-testclient/src/ChatProtoTestClient/ChatProtoTestClient.csproj \
    -c Release -- \
    connect "$endpoint" -c "$conv" --auth none --actor "$actor" \
    "$@"
