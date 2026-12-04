using System.Text.Json;
using System.Text.Json.Nodes;
using ChatProto.Json;
using ChatProto.Server;

namespace ChatProto.ServerHost;

/// <summary>
/// Durable, atomic JSON snapshot of the in-memory <see cref="MessageStore"/>. A snapshot is
/// written by the host on an interval and again on shutdown; on startup it is loaded back and
/// handed to <see cref="MessageStore.Restore"/>. Ephemeral messages are never persisted.
/// </summary>
public sealed class SnapshotStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false };
    private readonly object _writeGate = new();

    public SnapshotStore(string path) => Path = System.IO.Path.GetFullPath(path);

    public string Path { get; }

    public IReadOnlyList<ConversationState> Load()
    {
        if (!File.Exists(Path)) return [];

        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path)) is not JsonObject root) return [];
            if (root["conversations"] is not JsonArray conversations) return [];

            var result = new List<ConversationState>();
            foreach (var node in conversations)
            {
                if (node is not JsonObject c) continue;
                var conv = Js.Str(c, "conv");
                if (string.IsNullOrEmpty(conv)) continue;

                var state = new ConversationState { Conv = conv };
                state.NextSeq = Js.Long(c, "next_seq") ?? 1;

                if (Js.ChildArr(c, "actors") is { } actors)
                    foreach (var actor in actors)
                        if (actor?.GetValue<string>() is { Length: > 0 } a)
                            state.Actors.Add(a);

                if (c["read_positions"] is JsonObject positions)
                    foreach (var (actor, position) in positions)
                        if (position is not null)
                            state.ReadPositions[actor] = position.GetValue<long>();

                if (c["messages"] is JsonArray messages)
                {
                    foreach (var node2 in messages)
                    {
                        if (node2 is not JsonObject m) continue;
                        if (m["envelope"] is not JsonObject envelope) continue;

                        var stored = new StoredMessage { Envelope = envelope.DeepClone().AsObject() };
                        stored.Seq = Js.Long(m, "seq");
                        stored.Recalled = m["recalled"]?.GetValue<bool>() ?? false;
                        stored.RecalledAt = Js.Long(m, "recalled_at") ?? 0;
                        stored.EditedAt = Js.Long(m, "edited_at");

                        if (stored.Seq is null) continue; // never persist ephemeral
                        state.Messages.Add(stored);
                        if (Js.Str(stored.Envelope, "id") is { Length: > 0 } id)
                            state.ById[id] = stored;
                    }
                }

                result.Add(state);
            }

            return result;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[store] failed to read {Path}: {ex.Message}");
            return [];
        }
    }

    public void Save(IEnumerable<ConversationState> conversations)
    {
        var list = new JsonArray();
        foreach (var state in conversations)
        {
            var messages = new JsonArray();
            // Lock the same object the server uses per conversation, so a snapshot never sees a
            // half-updated message list.
            lock (state)
            {
                foreach (var message in state.Messages)
                {
                    if (message.Seq is null) continue;
                    messages.Add(new JsonObject
                    {
                        ["seq"] = message.Seq,
                        ["recalled"] = message.Recalled,
                        ["recalled_at"] = message.RecalledAt,
                        ["edited_at"] = message.EditedAt,
                        ["envelope"] = message.Envelope.DeepClone()
                    });
                }
            }

            var actors = new JsonArray();
            foreach (var actor in state.Actors) actors.Add(actor);

            var positions = new JsonObject();
            foreach (var (actor, position) in state.ReadPositions) positions[actor] = position;

            list.Add(new JsonObject
            {
                ["conv"] = state.Conv,
                ["next_seq"] = state.NextSeq,
                ["actors"] = actors,
                ["read_positions"] = positions,
                ["messages"] = messages
            });
        }

        var root = new JsonObject
        {
            ["v"] = 1,
            ["saved_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["conversations"] = list
        };

        lock (_writeGate)
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, root.ToJsonString(WriteOptions));
            File.Move(temporary, Path, overwrite: true);
        }
    }
}
