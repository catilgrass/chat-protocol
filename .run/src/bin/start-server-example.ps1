#
# Start the durable ChatProtocol backend (implementations/csharp-server).
#
#   .\run.ps1 start-server-example
#   .\run.ps1 start-server-example --peer my-server --tcp-port 7480
#
# Extra arguments are forwarded to the backend. Data is persisted under
# implementations/csharp-server/data/store.json unless you pass --data yourself.
#
$root = Resolve-Path (Join-Path $PSScriptRoot '../../..')
Set-Location $root

dotnet run --project implementations/csharp-server/ChatServer/ChatServer.csproj -c Release -- `
    --data implementations/csharp-server/data/store.json `
    @args
exit $LASTEXITCODE
