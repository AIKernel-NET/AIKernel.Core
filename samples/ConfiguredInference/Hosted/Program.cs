using System.Collections.Immutable;
using AIKernel.Abstractions.Kernel;
using AIKernel.Abstractions.Security;
using AIKernel.Dtos.Context;
using AIKernel.Dtos.Execution;
using AIKernel.Dtos.Kernel;
using AIKernel.Enums;
using AIKernel.Hosting;
using AIKernel.Kernel;
using ConfiguredInference;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

return await InferenceSettings.RunAsync(args, async file =>
{
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
    builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
    builder.Logging.AddFilter(level => level >= LogLevel.Warning);
    builder.Configuration.AddJsonFile(file);
    var settings = InferenceSettings.Read(builder.Configuration);
    builder.Services.AddSingleton(settings);
    builder.Services.AddSingleton<ConsoleAuthorization>();
    builder.Services.AddSingleton<IGuard>(sp => sp.GetRequiredService<ConsoleAuthorization>());
    builder.Services.AddSingleton<IPdp>(sp => sp.GetRequiredService<ConsoleAuthorization>());
    ConsoleRom.AddServices(builder.Services);

    builder.Services.AddAIKernelCore(builder.Configuration)
        .WithConfiguredDenseModels(_ => settings.ToModelConfiguration(Path.GetDirectoryName(file)!));
    builder.Services.AddAIKernelKernel();

    using var host = builder.Build();
    await host.StartAsync();
    var previousPrincipal = Thread.CurrentPrincipal;
    try
    {
        Thread.CurrentPrincipal = ConsoleAuthorization.CreatePrincipal();
        var services = host.Services;
        var cancellation = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var rom = services.GetRequiredService<ConsoleRom>();
        await rom.PrepareAsync(services, settings.SystemPrompt, cancellation);

        var kernel = services.GetRequiredService<IKernel>();
        var result = await kernel.ExecuteAsync(new KernelRequest
        {
            Input = settings.Prompt,
            RootRomId = ConsoleRom.Id,
            VfsProviderId = ConsoleRom.ProviderId,
            Credentials = rom.Credentials,
            RequestedModelId = settings.ModelId,
            Scope = new ContextAssemblyScope
            {
                Purpose = "configured-inference",
                Capabilities = [],
                Metadata = ImmutableDictionary<string, string>.Empty
            },
            PromptOptions = new PromptGenerationOptions
            {
                OverflowPolicy = PromptOverflowPolicy.FailClosed,
                IncludeSourceMetadata = false,
                IncludeContextHash = false
            },
            ExecutionOptions = new ExecutionOptions
            {
                Temperature = 0,
                TopP = 1,
                MaxOutputTokens = settings.MaxNewTokens,
                StopSequences = []
            },
            Metadata = ImmutableDictionary<string, string>.Empty
                .Add(KernelFacadeMetadataKeys.ProviderId, DenseModelHostingExtensions.GetProviderId(settings.ModelId))
        }, cancellation);

        if (result.Status != ExecutionStatus.Succeeded || string.IsNullOrWhiteSpace(result.OutputText))
        {
            throw new InvalidOperationException($"Kernel {result.Status}: {result.Error?.Code} {result.Error?.Message}");
        }

        var catalog = services.GetRequiredService<DenseModelCatalog>();
        settings.PrintDiagnostics(catalog, catalog.GetSession(settings.ModelId));
        Console.Error.WriteLine($"kernel_status={result.Status} provider={result.ProviderId}");
        Console.WriteLine(result.OutputText);
    }
    finally
    {
        Thread.CurrentPrincipal = previousPrincipal;
        await host.StopAsync();
    }
});
