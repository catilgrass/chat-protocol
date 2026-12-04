using System.Text.Json.Nodes;
using ChatProto.Json;
using ChatProto.Protocol;

namespace ChatProto.Server;

public sealed class StoredMessage
{
    public required JsonObject Envelope { get; init; }
    public long? Seq { get; set; }
    public bool Recalled { get; set; }
    public long RecalledAt { get; set; }
    public long? EditedAt { get; set; }
}

public sealed class ConversationState
{
    public required string Conv { get; init; }
    public long NextSeq { get; set; } = 1;
    public List<StoredMessage> Messages { get; } = [];
    public Dictionary<string, StoredMessage> ById { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Actors { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> ReadPositions { get; } = new(StringComparer.Ordinal);

    public long LastSeq => NextSeq - 1;
}

public sealed record AppendResult(JsonObject Ack, bool Duplicate, StoredMessage? Stored);

/// <summary>
/// In-memory message store: per-conversation monotonic <c>seq</c> allocation, idempotency by
/// message <c>id</c>, and history paging (SPEC/03 §3.3–3.4, §3.8).
/// </summary>
public sealed class MessageStore
{
    private readonly Dictionary<string, ConversationState> _conversations = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public ConversationState Get(string conv)
    {
        lock (_gate)
        {
            if (!_conversations.TryGetValue(conv, out var state))
            {
                state = new ConversationState { Conv = conv };
                _conversations[conv] = state;
            }
            return state;
        }
    }

    public ConversationState? Find(string conv)
    {
        lock (_gate) return _conversations.GetValueOrDefault(conv);
    }

    public IReadOnlyList<ConversationState> All()
    {
        lock (_gate) return _conversations.Values.ToList();
    }

    /// <summary>
    /// Replaces all in-memory state with previously persisted conversations. Used by durable
    /// hosts to restore after a restart; <paramref name="conversations"/> already carries the
    /// stored <c>seq</c> values, so no re-sequencing happens here.
    /// </summary>
    public void Restore(IEnumerable<ConversationState> conversations)
    {
        lock (_gate)
        {
            _conversations.Clear();
            foreach (var conversation in conversations)
                _conversations[conversation.Conv] = conversation;
        }
    }

    /// <summary>
    /// Stores a message. Returns the ack the sender must receive. Re-submitting the same
    /// <c>id</c> MUST NOT create a second message and MUST return the original seq (§3.3).
    /// </summary>
    public AppendResult Append(JsonObject envelope, bool persists, string conv)
    {
        var state = Get(conv);
        var id = Js.Str(envelope, "id") ?? "";
        var from = Js.Str(envelope, "from") ?? "";

        lock (state)
        {
            if (state.ById.TryGetValue(id, out var existing))
            {
                var duplicateAck = BuildAck(existing, conv);
                return new AppendResult(duplicateAck, Duplicate: true, existing);
            }

            StoredMessage stored;
            if (persists)
            {
                var seq = state.NextSeq++;
                envelope["seq"] = seq;
                stored = new StoredMessage { Envelope = envelope, Seq = seq };
                state.Messages.Add(stored);
                state.ById[id] = stored;
            }
            else
            {
                // Ephemeral / non-stored: never assigned a seq, never enters history (§3.4, §5.7).
                envelope["seq"] = null;
                stored = new StoredMessage { Envelope = envelope, Seq = null };
            }

            if (from.Length > 0) state.Actors.Add(from);

            return new AppendResult(BuildAck(stored, conv), Duplicate: false, stored);
        }
    }

    private static JsonObject BuildAck(StoredMessage stored, string conv) => new()
    {
        ["v"] = 1,
        ["kind"] = "ack",
        ["id"] = Js.Str(stored.Envelope, "id") ?? "",
        ["conv"] = conv,
        ["seq"] = stored.Seq,
        ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    };

    /// <summary>Messages with <c>seq &gt; fromSeq</c>, ascending, capped at <paramref name="limit"/>.</summary>
    public (List<JsonObject> Messages, bool HasMore) History(string conv, long fromSeq, int limit)
    {
        var state = Get(conv);
        lock (state)
        {
            var page = state.Messages
                .Where(m => m.Seq is { } s && s > fromSeq)
                .OrderBy(m => m.Seq)
                .Take(limit)
                .ToList();

            var result = page.Select(m => m.Envelope.DeepClone().AsObject()).ToList();

            var hasMore = state.Messages.Any(m => m.Seq is { } s && s > (page.LastOrDefault()?.Seq ?? fromSeq));
            return (result, hasMore);
        }
    }

    public StoredMessage? Lookup(string conv, string id)
    {
        var state = Find(conv);
        if (state is null) return null;
        lock (state) return state.ById.GetValueOrDefault(id);
    }

    public bool TryRecall(string conv, string targetId, out StoredMessage? target)
    {
        target = null;
        var state = Find(conv);
        if (state is null) return false;

        lock (state)
        {
            if (!state.ById.TryGetValue(targetId, out var message)) return false;
            if (message.Recalled) return false;
            message.Recalled = true;
            message.RecalledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            target = message;
            return true;
        }
    }

    /// <summary>Aggregate read counters (§5.6): the protocol exposes readers/participants only.</summary>
    public (int Readers, int Participants) ReadAggregate(string conv, long upToSeq)
    {
        var state = Get(conv);
        lock (state)
        {
            var participants = Math.Max(state.Actors.Count, 1);
            var readers = state.ReadPositions.Count(kv => kv.Value >= upToSeq);
            return (readers, participants);
        }
    }

    public void MarkRead(string conv, string actor, long upToSeq)
    {
        var state = Get(conv);
        lock (state)
        {
            if (state.ReadPositions.TryGetValue(actor, out var current) && current >= upToSeq) return;
            state.ReadPositions[actor] = upToSeq;
        }
    }
}
