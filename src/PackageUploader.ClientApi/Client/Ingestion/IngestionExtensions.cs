// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PackageUploader.ClientApi.Client.Ingestion.Config;
using Polly;
using Polly.Contrib.WaitAndRetry;
using Polly.Extensions.Http;
using Polly.Timeout;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Mime;

namespace PackageUploader.ClientApi.Client.Ingestion;

internal static class IngestionExtensions
{
    public static IServiceCollection AddIngestionService(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<IngestionConfig>, IngestionConfigValidator>();
        services.AddOptions<IngestionConfig>().BindConfiguration(nameof(IngestionConfig));
        services.AddSingleton<IngestionSdkVersion>();
        services.AddScoped<IngestionAuthenticationDelegatingHandler>();
        services.AddHttpClient<IIngestionHttpClient, IngestionHttpClient>((serviceProvider, httpClient) =>
            {
                httpClient.DefaultRequestHeaders.Add("Accept", MediaTypeNames.Application.Json);

                var ingestionConfig = serviceProvider.GetRequiredService<IOptions<IngestionConfig>>().Value;
                httpClient.BaseAddress = new Uri(ingestionConfig.BaseAddress);
            })
            .AddHttpMessageHandler<IngestionAuthenticationDelegatingHandler>()
            .AddPolicyHandler((serviceProvider, _) =>
            {
                var ingestionConfig = serviceProvider.GetRequiredService<IOptions<IngestionConfig>>().Value;
                var logger = serviceProvider.GetRequiredService<ILogger<IngestionHttpClient>>();
                var delay = Backoff.DecorrelatedJitterBackoffV2(TimeSpan.FromMilliseconds(ingestionConfig.MedianFirstRetryDelayMs), ingestionConfig.RetryCount);
                // Partner Center ingestion can return transient 404s (e.g. eventual consistency right after a
                // resource is created/updated). Retry them with bounded backoff; persistent 404s still surface
                // to the caller once retries are exhausted. POSTs create resources, so a 404 that follows a
                // server-side success must not resend them (duplicate package/asset/submission).
                return HttpPolicyExtensions.HandleTransientHttpError()
                    .OrResult(response => response.StatusCode is HttpStatusCode.NotFound && response.RequestMessage?.Method != HttpMethod.Post)
                    .Or<TimeoutRejectedException>()
                    .WaitAndRetryAsync(delay, (result, timeSpan, retryAttempt, _) =>
                    {
                        if (result.Result is { StatusCode: HttpStatusCode.NotFound } response)
                        {
                            LogNotFoundRetry(logger, response, timeSpan, retryAttempt, ingestionConfig.RetryCount);
                        }
                    });
            })
            .AddPolicyHandler((serviceProvider, _) =>
            {
                var ingestionConfig = serviceProvider.GetRequiredService<IOptions<IngestionConfig>>().Value;
                return Policy.TimeoutAsync<HttpResponseMessage>(TimeSpan.FromMilliseconds(ingestionConfig.HttpTimeoutMs));
            });

        return services;
    }

    private static void LogNotFoundRetry(ILogger logger, HttpResponseMessage response, TimeSpan delay, int retryAttempt, int retryCount)
    {
        var serverRequestId = response.Headers.TryGetValues("Request-ID", out var values) ? values.FirstOrDefault() : null;
        logger.LogWarning("Ingestion call {Method} {RequestUri} returned 404 Not Found [ServerRequestId: {ServerRequestId}]. Possibly transient; retrying in {RetryTimeSpan:N1}s. Attempt {RetryAttempt}/{RetryCount}",
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri, serverRequestId ?? string.Empty, delay.TotalSeconds, retryAttempt, retryCount);
    }
}