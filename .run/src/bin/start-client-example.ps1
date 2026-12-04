#
# Connect the reference test client to a local ChatProtocol backend.
#
#   .\run.ps1 start-client-example
#   .\run.ps1 start-client-example ws://127.0.0.1:7481/chat
#
# Environment overrides:
#   CHATPROTO_ENDPOINT  endpoint (default tcp://127.0.0.1:7480)
#   CHATPROTO_CONV      conversation id (default general)
#   CHATPROTO_ACTOR     claimed actor when auth is off (default u_example)
#
# Auth defaults to "none" so it runs even on platforms without ML-DSA support.
#
$root = Resolve-Path (Join-Path $PSScriptRoot '../../..')
Set-Location $root

$endpoint = if ($args.Count -ge 1) { $args[0] } elseif ($env:CHATPROTO_ENDPOINT) { $env:CHATPROTO_ENDPOINT } else { 'tcp://127.0.0.1:7480' }
$rest = if ($args.Count -ge 1) { $args[1..($args.Count - 1)] } else { @() }
$conv = if ($env:CHATPROTO_CONV) { $env:CHATPROTO_CONV } else { 'general' }
$actor = if ($env:CHATPROTO_ACTOR) { $env:CHATPROTO_ACTOR } else { 'u_example' }

dotnet run --project implementations/dotnet-testclient/src/ChatProtoTestClient/ChatProtoTestClient.csproj -c Release -- `
    connect $endpoint -c $conv --auth none --actor $actor `
    @rest
exit $LASTEXITCODE
