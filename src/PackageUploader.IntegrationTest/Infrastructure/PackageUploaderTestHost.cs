// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PackageUploader.Application.Extensions;
using PackageUploader.Application.Operations;
using PackageUploader.ClientApi;
using PackageUploader.ClientApi.Client.Ingestion.TokenProvider;
using PackageUploader.ClientApi.Client.Xfus.Uploader;
using System.CommandLine;

namespace PackageUploader.IntegrationTest.Infrastructure;

/// <summary>Composes the real <see cref="IPackageUploaderService"/> with the Ingestion network handler and access-token provider replaced by test doubles.</summary>
internal sealed class PackageUploaderTestHost : IDisposable
{
    private const string IngestionHttpClientName = "IIngestionHttpClient";

    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    public MockHttpMessageHandler IngestionHandler { get; }

    public IPackageUploaderService Service { get; }

    public PackageUploaderTestHost(
        Action<MockHttpMessageHandler>? configureIngestion = null,
        string ingestionBaseAddress = "https://ingestion.test.local/",
        ParseResult? parseResult = null,
        IReadOnlyDictionary<string, string?>? configuration = null,
        IXfusUploader? xfusUploader = null,
        ILoggerProvider? loggerProvider = null)
    {
        IngestionHandler = new MockHttpMessageHandler();
        configureIngestion?.Invoke(IngestionHandler);

        var builder = parseResult?.CreateHostApplicationBuilder() ?? Host.CreateEmptyApplicationBuilder(null);
        var settings = new Dictionary<string, string?>
            {
                ["IngestionConfig:BaseAddress"] = ingestionBaseAddress,
            };
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }
        builder.Configuration.AddInMemoryCollection(settings);

        var services = builder.Services;
        if (parseResult is null)
        {
            services.AddLogging(logging => logging.AddProvider(loggerProvider ?? NullLoggerProvider.Instance));
            services.AddPackageUploaderService(IngestionExtensions.AuthenticationMethod.Default);
        }

        services.RemoveAll<IAccessTokenProvider>();
        services.AddScoped<IAccessTokenProvider, FakeAccessTokenProvider>();

        if (xfusUploader is not null)
        {
            services.RemoveAll<IXfusUploader>();
            services.AddSingleton(xfusUploader);
        }

        services.AddHttpClient(IngestionHttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => IngestionHandler);

        // IPackageUploaderService and the Ingestion auth handler are scoped; resolve them from an
        // explicit scope (with scope validation on) rather than the root provider.
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _scope = _provider.CreateScope();
        Service = _scope.ServiceProvider.GetRequiredService<IPackageUploaderService>();
    }

    public Task<int> RunGetPackagesAsync(CancellationToken ct) =>
        _scope.ServiceProvider.GetRequiredService<GetPackagesOperation>().RunAsync(ct);

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
    }
}
