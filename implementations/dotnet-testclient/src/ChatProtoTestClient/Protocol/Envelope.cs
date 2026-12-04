using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChatProto.Json;

namespace ChatProto.Protocol;

public sealed record ValidationError(string Field, string Message)
{
    public override string ToString() => $"{Field}: {Message}";
}

/// <summary>
/// Message envelope (kind = "message") validation and construction, per
/// SPEC/03-message-model.md §3.2 and SPEC/04-content-types.md §4.4.
/// </summary>
public static partial class Envelope
{
    public static readonly string[] RequiredFields = ["v", "kind", "conv", "id", "from", "ts", "type", "root", "body"];

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex TypeHashPattern();

    [GeneratedRegex("^[A-Za-z0-9._~-]+/[A-Za-z0-9._~-]+$")]
    private static partial Regex NamespacedOpPattern();

    /// <summary>
    /// Validates an envelope.
    /// </summary>
    /// <param name="msg">Envelope to validate.</param>
    /// <param name="serverToClient">
    /// True when the frame came from a server: then <c>seq</c> may be present, and a missing
    /// <c>seq</c> is only legal for ephemeral messages.
    /// </param>
    public static List<ValidationError> Validate(JsonObject msg, bool serverToClient)
    {
        var errors = new List<ValidationError>();

        void Add(string field, string message) => errors.Add(new ValidationError(field, message));

        if (msg is null)
        {
            Add("envelope", "message is not a JSON object");
            return errors;
        }

        foreach (var field in RequiredFields)
        {
            switch (field)
            {
                case "kind":
                    if (Js.Str(msg, "kind") != "message") Add("kind", "must be \"message\"");
                    break;
                case "v":
                    if (Js.Long(msg, "v") is not { } version) Add("v", "required integer");
                    else if (version != 1) Add("v", $"unsupported protocol version {version} (this client implements 1)");
                    break;
                case "conv":
                    if (Js.Str(msg, "conv") is not { Length: > 0 }) Add("conv", "required non-empty string");
                    break;
                case "id":
                    if (Js.Str(msg, "id") is not { Length: > 0 }) Add("id", "required non-empty string");
                    break;
                case "from":
                    if (Js.Str(msg, "from") is not { Length: > 0 }) Add("from", "required non-empty string");
                    break;
                case "ts":
                    if (Js.Long(msg, "ts") is null) Add("ts", "required integer (unix milliseconds)");
                    break;
                case "type":
                    if (Js.Str(msg, "type") is not { Length: > 0 }) Add("type", "required non-empty string");
                    break;
                case "root":
                    if (Js.Str(msg, "root") is not { } root) Add("root", "required string");
                    else if (!Content.IsRoot(root)) Add("root", $"must be one of {string.Join(", ", Content.Roots)}");
                    break;
                case "body":
                    if (Js.Get(msg, "body") is not JsonObject) Add("body", "required JSON object");
                    break;
            }
        }

        var type = Js.Str(msg, "type");
        var rootName = Js.Str(msg, "root");
        var bodyNode = Js.Get(msg, "body");

        if (type is null || rootName is null || bodyNode is not JsonObject)
            return errors; // structural errors already recorded

        // --- type / root consistency -------------------------------------------------
        if (Content.IsRoot(type))
        {
            if (rootName != type)
                Add("root", $"root type '{type}' must declare root == type, got '{rootName}'");
        }
        else
        {
            if (!Content.IsContentRoot(rootName))
                Add("root", $"derived/extension type '{type}' must degrade to a content root, got '{rootName}'");

            if (Content.StandardDerived.TryGetValue(type, out var expectedRoot) && expectedRoot != rootName)
                Add("root", $"standard derived type '{type}' must declare root '{expectedRoot}', got '{rootName}'");

            // A derived/extension body MUST be a superset of the root schema (§4.4 rule 2).
            if (Content.IsContentRoot(rootName) && !Content.ValidateBody(rootName, bodyNode, out var bodyError))
                Add("body", $"not a valid '{rootName}' body (derived types must be root-schema supersets): {bodyError}");

            if (TypeHash.IsExtensionName(type))
            {
                var hash = Js.Str(msg, "type_hash");
                if (hash is null) Add("type_hash", $"extension type '{type}' MUST carry type_hash");
                else if (!TypeHashPattern().IsMatch(hash)) Add("type_hash", "must be 64 lowercase hex characters");
            }
            else
            {
                // Standard derived types carry type_hash = null.
                if (Js.Get(msg, "type_hash") is JsonValue && Js.Str(msg, "type_hash") is not null)
                    Add("type_hash", "standard derived types must use type_hash = null");
            }
        }

        if (Content.IsRoot(type) && !Content.ValidateBody(type, bodyNode, out var rootBodyError))
            Add("body", $"not a valid '{type}' body: {rootBodyError}");

        // --- control operation shape -------------------------------------------------
        if (type == Content.Control && bodyNode is JsonObject controlBody)
        {
            var op = Js.Str(controlBody, "op");
            if (op is not null && !Control.IsKnownOp(op) && !NamespacedOpPattern().IsMatch(op))
                Add("body.op", $"'{op}' is neither a standard op nor 'namespace/op'");
            if (op is not null && Control.IsStandardOp(op))
                Control.ValidateBody(op, controlBody, errors);
        }

        // --- seq / ordering ----------------------------------------------------------
        var seqNode = msg["seq"];
        var hasSeq = seqNode is not null;
        if (!serverToClient && hasSeq)
            Add("seq", "client-to-server messages MUST omit seq (or set it to null)");

        if (serverToClient)
        {
            // §3.4 requires seq for everything the server persists. For control messages the
            // op's storage semantics (§5.3) decide; otherwise the ephemeral flag does.
            var ephemeral = Js.Bool(msg, "ephemeral") ?? false;
            var persisted = !ephemeral;
            if (type == Content.Control && bodyNode is JsonObject seqBody &&
                Js.Str(seqBody, "op") is { } ctlOp && Control.IsStandardOp(ctlOp))
            {
                persisted = Control.IsStoredOp(ctlOp);
            }

            if (!hasSeq && persisted)
                Add("seq", "persisted messages MUST carry a server-assigned seq");
        }

        var ephemeralField = msg["ephemeral"];
        if (ephemeralField is not null && ephemeralField.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            Add("ephemeral", "must be a boolean");

        var mentions = Js.Get(msg, "mentions");
        if (mentions is not null && mentions is not JsonArray)
            Add("mentions", "must be an array of actor ids");

        var enc = Js.Get(msg, "enc");
        if (enc is not null && enc is not JsonObject)
            Add("enc", "must be an object or null");

        return errors;
    }

    /// <summary>Builds an outgoing message envelope with the fields a client is required to set.</summary>
    public static JsonObject Build(
        string conv,
        string from,
        string type,
        string root,
        JsonObject body,
        string? id = null,
        long? ts = null,
        string? replyTo = null,
        IEnumerable<string>? mentions = null,
        bool ephemeral = false,
        string? typeHash = null,
        string? fromDevice = null,
        JsonObject? enc = null)
    {
        var msg = new JsonObject
        {
            ["v"] = 1,
            ["kind"] = "message",
            ["conv"] = conv,
            ["id"] = id ?? Ids.NewUlid(),
            ["from"] = from
        };

        if (fromDevice is not null) msg["from_device"] = fromDevice;

        msg["ts"] = ts ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (!ephemeral) msg["seq"] = null; // explicit null: clients must not assign seq
        else msg["seq"] = null;

        msg["type"] = type;
        msg["root"] = root;
        msg["type_hash"] = typeHash;
        msg["body"] = body;

        if (replyTo is not null) msg["reply_to"] = replyTo;
        if (mentions is not null)
        {
            var arr = new JsonArray();
            foreach (var m in mentions) arr.Add(m);
            msg["mentions"] = arr;
        }

        msg["ephemeral"] = ephemeral;
        msg["enc"] = enc;

        return msg;
    }

    /// <summary>Convenience: text root message.</summary>
    public static JsonObject Text(string conv, string from, string text, string? lang = null, string? replyTo = null, bool ephemeral = false) =>
        Build(conv, from, Content.Text, Content.Text,
            Js.Obj(("text", Js.V(text)), ("lang", Js.V(lang))),
            replyTo: replyTo, ephemeral: ephemeral);
}
