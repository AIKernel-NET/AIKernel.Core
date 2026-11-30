using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AIKernel.Kernel.Inference;

/// <summary>ChatML and the Digits → ByteLevel tokenizer from the verified SmolLM2 snapshot.</summary>
internal sealed class SmolChatTokenizer(GgufByteBpe vocabulary, HashSet<int> controlIds) : IDenseChatTokenizer
{
    private readonly int start = vocabulary.SpecialToken("<|im_start|>");
    private readonly int end = vocabulary.SpecialToken("<|im_end|>");
    private static readonly Regex Pieces = new(
        @"'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public List<int> Encode(string text)
    {
        var result = new List<int>();
        foreach (var piece in SplitDigits(text))
            result.AddRange(vocabulary.Encode(piece, Pieces, unicodeScalars: true));
        return result;
    }

    private static IEnumerable<string> SplitDigits(string text)
    {
        int start = 0, index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsNumber(rune))
            {
                if (index > start) yield return text[start..index];
                yield return rune.ToString();
                start = index + rune.Utf16SequenceLength;
            }
            index += rune.Utf16SequenceLength;
        }
        if (start < text.Length) yield return text[start..];
    }

    public List<int> Prefix(string system)
    {
        var ids = new List<int> { start };
        ids.AddRange(Encode("system\n" + system));
        EndTurn(ids);
        return ids;
    }

    private void EndTurn(List<int> ids)
    {
        ids.Add(end);
        ids.AddRange(Encode("\n"));
        ids.Add(start);
    }

    public List<int> Chat(string system, string user)
    {
        var ids = Prefix(system);
        ids.AddRange(Encode("user\n" + user));
        EndTurn(ids);
        ids.AddRange(Encode("assistant\n"));
        return ids;
    }

    public bool IsStopToken(int id) => id == end;
    public string DecodeReply(List<int> tokens) => vocabulary.Decode(tokens.Where(id => !controlIds.Contains(id))).Trim();
}
