using System.Security.Cryptography;
using System.Text;

namespace Back2Earth.Backend;

/// <summary>
/// Lines this server wrote, by id, and their MP3 once synthesized (LRU). A line is
/// only spoken (and paid for) when the game actually asks for its audio, and only once.
/// </summary>
public sealed class AudioStore(int size, IVoiceSynthesizer voice, string modelId)
{
    private sealed class Item(string voiceId, string text)
    {
        public string VoiceId { get; } = voiceId;
        public string Text { get; } = text;
        public byte[]? Mp3;
        public readonly SemaphoreSlim Synth = new(1, 1);
        public LinkedListNode<string>? Node;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Item> _items = [];
    private readonly LinkedList<string> _order = new(); // oldest first

    /// <summary>Same id scheme as the Python server: sha256("voice|model|text"), 20 hex chars.</summary>
    public string LineId(string voiceId, string text)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{voiceId}|{modelId}|{text}"));
        return Convert.ToHexStringLower(digest)[..20];
    }

    public string Register(string voiceId, string text)
    {
        var key = LineId(voiceId, text);
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var item))
            {
                _order.Remove(item.Node!);
                _order.AddLast(item.Node!);
                return key;
            }
            item = new Item(voiceId, text);
            item.Node = _order.AddLast(key);
            _items[key] = item;
            while (_items.Count > size)
            {
                var oldest = _order.First!.Value;
                _order.RemoveFirst();
                _items.Remove(oldest);
            }
        }
        return key;
    }

    /// <summary>MP3 bytes, synthesized on first request; null for an unknown id. Throws if synthesis fails.</summary>
    public async Task<byte[]?> GetMp3Async(string key, CancellationToken ct = default)
    {
        Item? item;
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out item))
                return null;
            if (item.Mp3 is not null)
                return item.Mp3;
        }
        await item.Synth.WaitAsync(ct); // one synthesis per line even if requested twice at once
        try
        {
            item.Mp3 ??= await voice.SynthesizeAsync(item.Text, item.VoiceId, ct);
            return item.Mp3;
        }
        finally
        {
            item.Synth.Release();
        }
    }
}
