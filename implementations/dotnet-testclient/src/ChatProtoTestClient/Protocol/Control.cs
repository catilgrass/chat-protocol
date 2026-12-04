using System.Text.Json.Nodes;
using ChatProto.Json;

namespace ChatProto.Protocol;

/// <summary>Storage semantics of a control operation (SPEC/05-control.md §5.3).</summary>
public sealed record ControlOp(string Name, bool Stored, bool Ephemeral, bool Mandatory)
{
    public string Flags => (Stored ? "stored" : "not-stored") + ", " + (Ephemeral ? "ephemeral" : "durable");
}

/// <summary>Control operations: standard ops, their storage semantics, and body validation.</summary>
public static class Control
{
    public static readonly Dictionary<string, ControlOp> StandardOps = new(StringComparer.Ordinal)
    {
        ["recall"] = new("recall", Stored: true, Ephemeral: false, Mandatory: true),
        ["edit"] = new("edit", Stored: true, Ephemeral: false, Mandatory: false),
        ["read"] = new("read", Stored: false, Ephemeral: false, Mandatory: true),
        ["typing"] = new("typing", Stored: false, Ephemeral: true, Mandatory: false),
        ["delivered"] = new("delivered", Stored: false, Ephemeral: false, Mandatory: false)
    };

    public static bool IsStandardOp(string op) => StandardOps.ContainsKey(op);

    /// <summary>An op is "known" if it is standard; custom ops use the namespace/op form.</summary>
    public static bool IsKnownOp(string op) => IsStandardOp(op);

    public static bool IsEphemeralOp(string op) => StandardOps.TryGetValue(op, out var spec) && spec.Ephemeral;

    public static bool IsStoredOp(string op) => StandardOps.TryGetValue(op, out var spec) && spec.Stored;

    public static ControlOp? Lookup(string op) => StandardOps.GetValueOrDefault(op);

    public static void ValidateBody(string op, JsonObject body, List<ValidationError> errors)
    {
        switch (op)
        {
            case "recall":
                if (Js.Str(body, "target") is not { Length: > 0 })
                    errors.Add(new ValidationError("body.target", "recall requires a non-empty 'target' message id"));
                break;

            case "edit":
                if (Js.Str(body, "target") is not { Length: > 0 })
                    errors.Add(new ValidationError("body.target", "edit requires a non-empty 'target' message id"));
                if (Js.Str(body, "type") is not { Length: > 0 })
                    errors.Add(new ValidationError("body.type", "edit requires a 'type'"));
                if (Js.Get(body, "body") is not JsonObject)
                    errors.Add(new ValidationError("body.body", "edit requires a 'body' object"));
                break;

            case "read":
            case "delivered":
                if (Js.Long(body, "up_to_seq") is null)
                    errors.Add(new ValidationError("body.up_to_seq", $"{op} requires an integer 'up_to_seq'"));
                break;

            case "typing":
                var state = Js.Str(body, "state");
                if (state is not ("start" or "stop"))
                    errors.Add(new ValidationError("body.state", "typing requires state \"start\" or \"stop\""));
                break;
        }
    }

    public static JsonObject Recall(string conv, string from, string target) =>
        Envelope.Build(conv, from, Content.Control, Content.Control,
            Js.Obj(("op", Js.V("recall")), ("target", Js.V(target))));

    public static JsonObject Edit(string conv, string from, string target, string type, JsonObject body) =>
        Envelope.Build(conv, from, Content.Control, Content.Control,
            Js.Obj(("op", Js.V("edit")), ("target", Js.V(target)), ("type", Js.V(type)), ("body", body)));

    public static JsonObject Read(string conv, string from, long upToSeq) =>
        Envelope.Build(conv, from, Content.Control, Content.Control,
            Js.Obj(("op", Js.V("read")), ("up_to_seq", Js.V(upToSeq))),
            ephemeral: false);

    public static JsonObject Typing(string conv, string from, bool start) =>
        Envelope.Build(conv, from, Content.Control, Content.Control,
            Js.Obj(("op", Js.V("typing")), ("state", Js.V(start ? "start" : "stop"))),
            ephemeral: true);

    public static JsonObject Delivered(string conv, string from, long upToSeq) =>
        Envelope.Build(conv, from, Content.Control, Content.Control,
            Js.Obj(("op", Js.V("delivered")), ("up_to_seq", Js.V(upToSeq))));

    /// <summary>Custom / administrative op, e.g. acme/mute (§5.8 — the protocol carries intent only).</summary>
    public static JsonObject Custom(string conv, string from, string op, JsonObject body) =>
        Envelope.Build(conv, from, Content.Control, Content.Control, body.DeepClone().AsObject() is { } b
            ? MergeOp(b, op)
            : Js.Obj(("op", Js.V(op))));

    private static JsonObject MergeOp(JsonObject body, string op)
    {
        var result = new JsonObject { ["op"] = op };
        foreach (var kv in body)
            if (kv.Key != "op") result[kv.Key] = kv.Value?.DeepClone();
        return result;
    }
}
