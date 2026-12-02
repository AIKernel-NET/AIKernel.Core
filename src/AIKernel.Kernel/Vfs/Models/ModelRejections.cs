namespace AIKernel.Vfs.Models;

/// <summary>Retains the first detailed admission error when a library has no usable candidate.</summary>
internal sealed class ModelRejections(Action<string, string>? notify)
{
    internal const string Reason = "AIKernel.RejectionCode";
    internal const string Digest = "AIKernel.WeightsSha256";
    private Exception? firstDetailed;

    internal static InvalidDataException Reject(string code, string message)
    {
        var error = new InvalidDataException(message);
        error.Data[Reason] = code;
        return error;
    }

    internal static NotSupportedException UnknownGguf(string digest)
    {
        var error = new NotSupportedException("GGUF has no verified Qwen3 acceptance or digest-bound metadata supplement.");
        error.Data[Reason] = "unregistered_gguf_digest";
        error.Data[Digest] = digest;
        return error;
    }

    internal void Record(string path, Exception error)
    {
        notify?.Invoke(path, error.Message);
        if (error.Data.Contains(Reason)) firstDetailed ??= error;
    }

    internal InvalidDataException NoSupportedModel()
    {
        var error = new InvalidDataException("No supported model was found in the local library.", firstDetailed);
        if (firstDetailed is not null)
        {
            error.Data[Reason] = firstDetailed.Data[Reason];
            if (firstDetailed.Data.Contains(Digest)) error.Data[Digest] = firstDetailed.Data[Digest];
        }
        return error;
    }
}
