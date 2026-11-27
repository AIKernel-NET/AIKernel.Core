namespace AIKernel.Kernel.Inference;

internal interface IDenseChatTokenizer
{
    internal static IDenseChatTokenizer FromGguf(GgufWeights file) => new QwenTokenizer(file);
    List<int> Encode(string text);
    List<int> Prefix(string system);
    List<int> Chat(string system, string user);
    bool IsStopToken(int id);
    string DecodeReply(List<int> tokens);
}
