using AIKernel.Dtos.Execution;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AIKernel.Hosting;

/// <summary>Registers configured dense models with the Kernel text provider path.</summary>
public static class DenseModelHostingExtensions
{
    /// <summary>Binds host configuration and validates and mounts the whole catalog during Generic Host startup.</summary>
    /// <param name="builder">The builder returned by <c>AddAIKernelCore(configuration)</c>.</param>
    /// <param name="bind">Maps the application's schema and defaults to the SDK model declarations.</param>
    /// <returns>The same Core builder.</returns>
    public static AIKernelCoreBuilder WithConfiguredDenseModels(this AIKernelCoreBuilder builder,
        Func<IConfiguration, DenseModelConfiguration> bind)
        => WithConfiguredDenseModels(builder, bind, DenseModelCatalog.Open);

    internal static AIKernelCoreBuilder WithConfiguredDenseModels(this AIKernelCoreBuilder builder,
        Func<IConfiguration, DenseModelConfiguration> bind,
        Func<DenseModelConfiguration, CancellationToken, DenseModelCatalog> openCatalog)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(bind);
        if (builder.Services.Any(service => service.ServiceType == typeof(DenseModelCatalog)))
            throw new InvalidOperationException("A configured dense model catalog is already registered.");

        var configuration = builder.Configuration ?? throw new InvalidOperationException("AddAIKernelCore requires configuration for dense model binding.");
        var input = DenseModelAdmission.Normalize(bind(configuration));
        builder.Services.AddSingleton(services => openCatalog(input,
            services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? default));
        builder.Services.AddHostedService<ValidateDenseModelsAtStartup>();

        var model = input.Models[0];
        builder.WithModelProvider(services => new ConfiguredDenseModelProvider(model,
            () => services.GetRequiredService<DenseModelCatalog>().GetModelSession(model.ModelId)), new ModelPromptCapability
        {
            ProviderId = GetProviderId(model.ModelId),
            ModelId = model.ModelId,
            SupportedRoles = ["system", "user"],
            MaxInputTokens = model.ContextTokens - model.MaxOutputTokens,
            MaxOutputTokens = model.MaxOutputTokens
        });

        return builder;
    }

    /// <summary>Gets the Kernel provider ID associated with a configured model ID.</summary>
    public static string GetProviderId(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        return $"configured-dense:{modelId}";
    }

    private sealed class ValidateDenseModelsAtStartup(IServiceProvider services) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = services.GetRequiredService<DenseModelCatalog>();
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
