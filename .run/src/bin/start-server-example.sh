#!/bin/bash
#
# Start the durable ChatProtocol backend (implementations/csharp-server).
#
#   ./run.sh start-server-example
#   ./run.sh start-server-example --peer my-server --tcp-port 7480
#
# Extra arguments are forwarded to the backend. Data is persisted under
# implementations/csharp-server/data/store.json unless you pass --data yourself.
set -e

root="$(cd "$(dirname "$0")/../../.." && pwd)"
cd "$root"

exec dotnet run \
    --project implementations/csharp-server/ChatServer/ChatServer.csproj \
    -c Release -- \
    --data implementations/csharp-server/data/store.json \
    "$@"
