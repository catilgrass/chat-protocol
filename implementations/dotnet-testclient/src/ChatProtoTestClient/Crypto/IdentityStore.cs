using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Crypto;

/// <summary>
/// Loads or creates an identity + device from a small JSON file so repeated runs (and multiple
/// clients in one test) keep stable actors — the server binds <c>from</c> to the authenticated
/// actor, so a throwaway key per run would break multi-client scenarios.
/// </summary>
public static class IdentityStore
{
    public sealed record Material(Identity Identity, Device Device, string Path, bool Created);

    public static Material LoadOrCreate(string path, string deviceName = "chatproto-test-client")
    {
        if (File.Exists(path))
        {
            var existing = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                           ?? throw new InvalidDataException($"{path} is not a JSON object");

            var identity = Identity.FromSeeds(
                Convert.FromHexString(Js.Str(existing, "identity_ed25519_seed") ?? ""),
                Convert.FromHexString(Js.Str(existing, "identity_mldsa65_seed") ?? ""));

            var deviceId = Js.Str(existing, "device") ?? "d_0000";
            var deviceSigner = HybridSigner.FromSeeds(
                Convert.FromHexString(Js.Str(existing, "device_ed25519_seed") ?? ""),
                Convert.FromHexString(Js.Str(existing, "device_mldsa65_seed") ?? ""));

            return new Material(identity, new Device(deviceId, deviceSigner), path, Created: false);
        }

        var created = Identity.Create();
        var device = Device.Create();
        Save(path, created, device, deviceName);
        return new Material(created, device, path, Created: true);
    }

    public static void Save(string path, Identity identity, Device device, string deviceName)
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var document = new JsonObject
        {
            ["identity_ed25519_seed"] = Convert.ToHexStringLower(identity.Keys.Ed25519Seed),
            ["identity_mldsa65_seed"] = Convert.ToHexStringLower(identity.Keys.MlDsaSeed),
            ["device"] = device.DeviceId,
            ["device_name"] = deviceName,
            ["device_ed25519_seed"] = Convert.ToHexStringLower(device.Keys.Ed25519Seed),
            ["device_mldsa65_seed"] = Convert.ToHexStringLower(device.Keys.MlDsaSeed)
        };

        File.WriteAllText(path, Js.Pretty(document));
    }

    /// <summary>A copy of the material whose seeds are stable but whose derived identity is disposable.</summary>
    public static Material Fresh(string deviceName = "chatproto-test-client")
    {
        var identity = Identity.Create();
        var device = Device.Create();
        return new Material(identity, device, "", Created: true);
    }
}
