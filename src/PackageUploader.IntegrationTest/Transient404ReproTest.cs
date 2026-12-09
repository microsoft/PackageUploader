// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PackageUploader.ClientApi.Client.Ingestion.Exceptions;
using PackageUploader.ClientApi.Client.Ingestion.Models;
using PackageUploader.ClientApi.Client.Xfus.Models;
using PackageUploader.ClientApi.Client.Xfus.Uploader;
using PackageUploader.ClientApi.Models;
using PackageUploader.IntegrationTest.Fixtures;
using PackageUploader.IntegrationTest.Infrastructure;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace PackageUploader.IntegrationTest;

/// <summary>
/// Reproduces partner reports (issue #107) of intermittent empty-body <c>404 Not Found</c> responses from
/// Partner Center ingestion that are transient or follow an operation that actually succeeded.
/// <para>
/// <c>Transient404_*</c> tests assert the desired behavior (the operation succeeds after one transient 404)
/// and failed before the Ingestion retry policy handled 404s. <c>Persistent404_*</c> tests guard that a 404
/// that never clears still fails after a bounded number of retries (404 is never treated as success).
/// </para>
/// Run with: <c>dotnet test --project src/PackageUploader.IntegrationTest -- --filter "TestCategory=Transient404Repro"</c>
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory(ReproCategory)]
public sealed class Transient404ReproTest : IntegrationTestBase
{
    public const string ReproCategory = "Transient404Repro";

    private const string ProductId = "test-product";
    private const string PackageId = "test-package";
    private const string AssetId = "test-asset";
    private const string SubmissionId = "test-submission";

    private const string ProductPath = $"/products/{ProductId}";
    private const string PackagePath = $"/products/{ProductId}/packages/{PackageId}";
    private const string CommitPath = $"/packages/{PackageId}/packageAssets/{AssetId}/commit";
    private const string SubmissionPath = $"/products/{ProductId}/submissions/{SubmissionId}";

    private const string ProcessedPackageJson = $$"""{"id":"{{PackageId}}","state":"Processed"}""";
    private const string CommittedAssetJson = $$"""{"id":"{{AssetId}}","packageId":"{{PackageId}}","isCommitted":true}""";
    private const string PublishedSubmissionJson =
        $$$"""{"id":"{{{SubmissionId}}}","state":"Published","pendingUpdateInfo":{"status":"Completed"}}""";

    private const int IngestionRetryCount = 2;
    private const int ExpectedAttemptsForPersistent404 = IngestionRetryCount + 1;

    // 404 retries reuse the Ingestion Polly backoff settings; keep them fast and bounded for the tests.
    private static readonly Dictionary<string, string?> FastRetryConfiguration = new()
    {
        ["IngestionConfig:MedianFirstRetryDelayMs"] = "1",
        ["IngestionConfig:RetryCount"] = "2",
    };

    public TestContext TestContext { get; set; } = null!;

    // Failure point 4: product lookup intermittently 404s, then succeeds when re-run.
    [TestMethod]
    public async Task Transient404_ProductLookup_SucceedsAfterRetry()
    {
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Get, ProductPath, 1, ProductJson));

        var product = await host.Service.GetProductByProductIdAsync(ProductId, TestContext.CancellationToken);

        Assert.AreEqual(ProductId, product.ProductId);
        Assert.AreEqual(2, CountRequests(host, HttpMethod.Get, ProductPath));
    }

    [TestMethod]
    public async Task Persistent404_ProductLookup_StillFails()
    {
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Get, ProductPath, int.MaxValue, ProductJson));

        var exception = await Assert.ThrowsExactlyAsync<ProductNotFoundException>(() =>
            host.Service.GetProductByProductIdAsync(ProductId, TestContext.CancellationToken));

        Assert.AreEqual(HttpStatusCode.NotFound, (exception.InnerException as HttpRequestException)?.StatusCode);
        Assert.AreEqual(ExpectedAttemptsForPersistent404, CountRequests(host, HttpMethod.Get, ProductPath));
    }

    // Failure point 1 (Pearl Abyss): GET packages/{id} while waiting for processing returns 404.
    [TestMethod]
    public async Task Transient404_GetPackageWhileProcessing_SucceedsAfterRetry()
    {
        using var packageFile = SyntheticPackageFile.Create();
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Get, PackagePath, 1, ProcessedPackageJson));

        var package = await UploadAsync(host, packageFile.Path, gameAssets: null);

        Assert.AreEqual(GamePackageState.Processed, package.State);
        Assert.AreEqual(2, CountRequests(host, HttpMethod.Get, PackagePath));
    }

    [TestMethod]
    public async Task Persistent404_GetPackageWhileProcessing_StillFails()
    {
        using var packageFile = SyntheticPackageFile.Create();
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Get, PackagePath, int.MaxValue, ProcessedPackageJson));

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            UploadAsync(host, packageFile.Path, gameAssets: null));

        Assert.AreEqual(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.AreEqual(ExpectedAttemptsForPersistent404, CountRequests(host, HttpMethod.Get, PackagePath));
    }

    // Failure point 2 (Activision): PUT packageAssets/{id}/commit returns 404 after the XFUS upload completed.
    [TestMethod]
    public async Task Transient404_CommitPackageAsset_SucceedsAfterRetry()
    {
        using var packageFile = SyntheticPackageFile.Create();
        using var assetFile = SyntheticPackageFile.Create(1024, ".xml");
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Put, CommitPath, 1, CommittedAssetJson));

        var package = await UploadAsync(host, packageFile.Path, new GameAssets { SubValFilePath = assetFile.Path });

        Assert.AreEqual(GamePackageState.Processed, package.State);
        Assert.AreEqual(2, CountRequests(host, HttpMethod.Put, CommitPath));
    }

    [TestMethod]
    public async Task Persistent404_CommitPackageAsset_StillFails()
    {
        using var packageFile = SyntheticPackageFile.Create();
        using var assetFile = SyntheticPackageFile.Create(1024, ".xml");
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Put, CommitPath, int.MaxValue, CommittedAssetJson));

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            UploadAsync(host, packageFile.Path, new GameAssets { SubValFilePath = assetFile.Path }));

        Assert.AreEqual(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.AreEqual(ExpectedAttemptsForPersistent404, CountRequests(host, HttpMethod.Put, CommitPath));
    }

    // Failure point 3 (Crimson Desert): submission POST returns 201, then the status GET returns 404.
    [TestMethod]
    public async Task Transient404_PublishSubmissionStatus_SucceedsAfterRetry()
    {
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Get, SubmissionPath, 1, PublishedSubmissionJson));

        var submission = await PublishAsync(host);

        Assert.AreEqual(GameSubmissionState.Published, submission.GameSubmissionState);
        Assert.AreEqual(1, CountRequests(host, HttpMethod.Post, $"/products/{ProductId}/submissions"));
        Assert.AreEqual(2, CountRequests(host, HttpMethod.Get, SubmissionPath));
    }

    [TestMethod]
    public async Task Persistent404_PublishSubmissionStatus_StillFails()
    {
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Get, SubmissionPath, int.MaxValue, PublishedSubmissionJson));

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => PublishAsync(host));

        Assert.AreEqual(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.AreEqual(1, CountRequests(host, HttpMethod.Post, $"/products/{ProductId}/submissions"));
        Assert.AreEqual(ExpectedAttemptsForPersistent404, CountRequests(host, HttpMethod.Get, SubmissionPath));
    }

    // POSTs create resources; a 404 that follows a server-side success must not resend them (no duplicates).
    [TestMethod]
    public async Task NotFound_CreateSubmissionPost_IsNotRetried()
    {
        using var host = CreateReproHost(mock => mock.WhenNotFoundThenJson(HttpMethod.Post, $"/products/{ProductId}/submissions", 1,
            $$$"""{"id":"{{{SubmissionId}}}","state":"InProgress"}""", HttpStatusCode.Created));

        var exception = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => PublishAsync(host));

        Assert.AreEqual(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.AreEqual(1, CountRequests(host, HttpMethod.Post, $"/products/{ProductId}/submissions"));
    }

    [TestMethod]
    public async Task Transient404_Retry_LogsWarningWithServerRequestId()
    {
        const string serverRequestId = "server-request-id-404";
        var logs = new CapturingLoggerProvider();
        var calls = 0;
        using var host = CreateReproHost(mock => mock.When(HttpMethod.Get, SubmissionPath, _ =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(PublishedSubmissionJson, System.Text.Encoding.UTF8, "application/json"),
                    };
                }
                var notFound = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) };
                notFound.Headers.Add("Request-ID", serverRequestId);
                return notFound;
            }), logs);

        await PublishAsync(host);

        var warning = logs.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("404 Not Found"));
        StringAssert.Contains(warning.Message, serverRequestId);
        StringAssert.Contains(warning.Message, SubmissionPath);
        StringAssert.Contains(warning.Message, $"Attempt 1/{IngestionRetryCount}");
    }

    private const string ProductJson = $$"""{"id":"{{ProductId}}"}""";

    private static PackageUploaderTestHost CreateReproHost(Action<MockHttpMessageHandler> configureFailure, ILoggerProvider? loggerProvider = null) =>
        new(mock =>
            {
                // The scripted failure is registered first so it wins over the default responder for the same route.
                configureFailure(mock);
                RegisterDefaultResponders(mock);
            },
            configuration: FastRetryConfiguration,
            xfusUploader: new NoOpXfusUploader(),
            loggerProvider: loggerProvider);

    // The mock matches the first responder whose path is contained in the request, so more specific routes come first.
    private static void RegisterDefaultResponders(MockHttpMessageHandler mock) => mock
        .WhenJson(HttpMethod.Put, CommitPath, CommittedAssetJson)
        .WhenJson(HttpMethod.Post, $"/packages/{PackageId}/packageAssets",
            $$"""{"id":"{{AssetId}}","packageId":"{{PackageId}}","isCommitted":false}""")
        .WhenJson(HttpMethod.Put, PackagePath, $$"""{"id":"{{PackageId}}","state":"InProcessing"}""")
        .WhenJson(HttpMethod.Get, PackagePath, ProcessedPackageJson)
        .WhenJson(HttpMethod.Post, $"/products/{ProductId}/packages",
            $$"""{"id":"{{PackageId}}","state":"PendingUpload","fileName":"package.xvc"}""")
        .WhenJson(HttpMethod.Get, SubmissionPath, PublishedSubmissionJson)
        .WhenJson(HttpMethod.Post, $"/products/{ProductId}/submissions",
            $$$"""{"id":"{{{SubmissionId}}}","state":"InProgress","substate":"Submitted","pendingUpdateInfo":{"status":"Completed"}}""",
            HttpStatusCode.Created)
        .WhenJson(HttpMethod.Get, "/branches/getByModule",
            """{"value":[{"friendlyName":"Main","currentDraftInstanceId":"branch-draft"}]}""")
        .WhenJson(HttpMethod.Get, "/packageConfigurations/getByInstanceID(instanceID=branch-draft)",
            """{"value":[{"id":"package-configuration","marketGroupPackages":[{"marketGroupId":"default","name":"default","packageIds":[]}]}]}""")
        .WhenJson(HttpMethod.Get, ProductPath, ProductJson);

    private async Task<GamePackage> UploadAsync(PackageUploaderTestHost host, string packageFilePath, GameAssets? gameAssets)
    {
        var ct = TestContext.CancellationToken;
        var product = await host.Service.GetProductByProductIdAsync(ProductId, ct);
        var branch = await host.Service.GetPackageBranchByFriendlyNameAsync(product, "Main", ct);
        var configuration = await host.Service.GetPackageConfigurationAsync(product, branch, ct);
        var marketGroupPackage = configuration.MarketGroupPackages.Single();

        return await host.Service.UploadGamePackageAsync(product, branch, marketGroupPackage, packageFilePath, gameAssets!,
            minutesToWaitForProcessing: 0, deltaUpload: false, isXvc: false, ct);
    }

    private async Task<GameSubmission> PublishAsync(PackageUploaderTestHost host)
    {
        var ct = TestContext.CancellationToken;
        var product = await host.Service.GetProductByProductIdAsync(ProductId, ct);
        var branch = await host.Service.GetPackageBranchByFriendlyNameAsync(product, "Main", ct);

        return await host.Service.PublishPackagesToSandboxAsync(product, branch, "TEST.0", minutesToWaitForPublishing: 0, ct);
    }

    private static int CountRequests(PackageUploaderTestHost host, HttpMethod method, string pathEndsWith) =>
        host.IngestionHandler.ReceivedRequests.Count(request =>
            request.Method == method &&
            request.Uri.AbsolutePath.EndsWith(pathEndsWith, StringComparison.OrdinalIgnoreCase));

    private sealed class NoOpXfusUploader : IXfusUploader
    {
        public Task UploadFileToXfusAsync(FileInfo uploadFile, XfusUploadInfo xfusUploadInfo, bool deltaUpload,
            IProgress<ulong> bytesProgress, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries;

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, formatter(state, exception)));
        public void Dispose() { }
    }
}
