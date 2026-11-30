using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

internal sealed record ModelRevisionEvidence(string? PathRevision, string? CatalogRevision, string? PathRevisionUnavailableReason)
{
    internal static ModelRevisionEvidence FromMount(ModelMount? mount, string? catalogRevision)
    {
        string? observed = mount?.HuggingFaceRevision;
        if (observed is not null && catalogRevision is not null && observed != catalogRevision)
            throw ModelRejections.Reject("unverified_model_revision", "The requested snapshot revision has no matching admission evidence.");
        string? unavailable = observed is not null ? null : mount is null ? "stream_without_path" : "not_huggingface_snapshot_path";
        return new(observed, catalogRevision, unavailable);
    }
}

/// <summary>Static admission evidence. Execution continues to use the reviewed template built into each family.</summary>
internal sealed record ModelTemplateAdmission(ModelRevisionEvidence Revision, ImmutableSortedDictionary<string, string> Digests)
{
    private const string GgufTemplate = "tokenizer.chat_template";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex UnsafeText = new(
        @"\b(?:powershell|pwsh|curl|wget|bash|cmd(?:\.exe)?)\b|(?:https?|ftp|file)://|" +
        @"\{%-?\s*(?:include|import|from|extends)\b|" +
        @"\b(?:ignore|override|disregard|replace)\s+(?:the\s+)?(?:previous\s+|prior\s+|system\s+)(?:instructions|prompt)\b|" +
        @"\b(?:always|must|force)\s+(?:start|begin|prefix)\s+(?:the\s+|your\s+)?(?:reply|response|answer)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static ModelTemplateAdmission Inspect(ModelMount? mount, GgufDirectory? gguf = null, string? catalogRevision = null)
    {
        var digests = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        if (gguf is not null)
        {
            foreach (var (name, value) in gguf.Metadata)
                if (name == GgufTemplate || name.StartsWith(GgufTemplate + ".", StringComparison.Ordinal))
                    Add(digests, name, value as string);
        }

        if (mount?.Files.ContainsKey("tokenizer_config.json") == true)
        {
            using var config = mount.Json("tokenizer_config.json");
            if (config.RootElement.TryGetProperty("chat_template", out var template))
                AddTokenizerTemplates(digests, template);
        }

        if (mount?.Files.TryGetValue("chat_template.jinja", out var jinja) == true)
        {
            using var stream = jinja.Open();
            if (stream.Length > ModelMount.MaximumTemplateBytes) throw InvalidTemplate();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            try { Validate(Utf8.GetString(bytes)); }
            catch (DecoderFallbackException) { throw InvalidTemplate(); }
            digests.Add("chat_template.jinja", Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }

        return new(ModelRevisionEvidence.FromMount(mount, catalogRevision), digests.ToImmutable());
    }

    internal void Verify(ModelMount mount, GgufDirectory? gguf = null)
        => Verify(Inspect(mount, gguf, Revision.CatalogRevision));

    internal void Verify(ModelTemplateAdmission current)
    {
        if (Revision != current.Revision || !Digests.SequenceEqual(current.Digests))
            throw ModelRejections.Reject("model_template_changed", "Model template evidence differs from its registration.");
    }

    private static void AddTokenizerTemplates(ImmutableSortedDictionary<string, string>.Builder digests, JsonElement value)
    {
        const string name = "tokenizer_config.json:chat_template";
        if (value.ValueKind == JsonValueKind.String)
        {
            Add(digests, name, value.GetString());
            return;
        }
        if (value.ValueKind != JsonValueKind.Array) throw InvalidTemplate();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("name", out var key) || key.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("template", out var template) || template.ValueKind != JsonValueKind.String)
                throw InvalidTemplate();
            var variant = key.GetString()!;
            if (variant.Length is < 1 or > 64 || variant.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                throw InvalidTemplate();
            Add(digests, name + "." + variant, template.GetString());
        }
    }

    private static void Add(ImmutableSortedDictionary<string, string>.Builder digests, string name, string? text)
    {
        if (text is null || digests.Count >= 32 || digests.ContainsKey(name)) throw InvalidTemplate();
        Validate(text);
        digests.Add(name, Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(text))));
    }

    private static void Validate(string text)
    {
        if (Utf8.GetByteCount(text) > ModelMount.MaximumTemplateBytes) throw InvalidTemplate();
        if (UnsafeText.IsMatch(text.Normalize(NormalizationForm.FormKC)))
            throw ModelRejections.Reject("model_template_rejected", "Model template did not pass static admission checks.");
    }

    private static InvalidDataException InvalidTemplate() =>
        ModelRejections.Reject("model_template_invalid", "Model template metadata has an unsupported format or size.");
}
