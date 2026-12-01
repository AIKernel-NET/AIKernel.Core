using AIKernel.Hosting;
using ConfiguredInference;
using Microsoft.Extensions.Configuration;

return await InferenceSettings.RunAsync(args, async file =>
{
    var configuration = new ConfigurationBuilder().AddJsonFile(file).Build();
    var settings = InferenceSettings.Read(configuration);
    using var catalog = DenseModelCatalog.Open(settings.ToModelConfiguration(Path.GetDirectoryName(file)!));
    var session = catalog.GetSession(settings.ModelId);
    var reply = await session.GenerateAsync(settings.SystemPrompt, settings.Prompt, settings.MaxNewTokens);
    if (string.IsNullOrWhiteSpace(reply.Text))
    {
        throw new InvalidOperationException("The local model returned an empty reply.");
    }

    settings.PrintDiagnostics(catalog, session);
    Console.WriteLine(reply.Text);
});
