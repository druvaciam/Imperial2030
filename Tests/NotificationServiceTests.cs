using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

public class NotificationServiceTests
{
    private static readonly TimeSpan[] ZeroDelays = { TimeSpan.Zero, TimeSpan.Zero };

    private sealed class SequenceHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses;
        private readonly TaskCompletionSource<int>? _done;
        private readonly int _expectedRequests;

        public int RequestCount { get; private set; }
        public List<string?> RequestBodies { get; } = new();
        public List<string?> FunctionKeys { get; } = new();
        public List<Uri?> RequestUris { get; } = new();

        public SequenceHttpMessageHandler(
            TaskCompletionSource<int>? done,
            int expectedRequests,
            params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
        {
            _done = done;
            _expectedRequests = expectedRequests;
            _responses = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responses);
        }

        public SequenceHttpMessageHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
            : this(null, 0, responses)
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestUris.Add(request.RequestUri);
            RequestBodies.Add(request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null);
            FunctionKeys.Add(request.Headers.TryGetValues("x-functions-key", out var values) ? string.Join(",", values) : null);

            HttpResponseMessage response;
            try
            {
                response = _responses.Count == 0
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    : _responses.Dequeue()(request);
            }
            finally
            {
                if (_done != null && RequestCount >= _expectedRequests)
                {
                    _done.TrySetResult(RequestCount);
                }
            }

            return response;
        }
    }

    private static IConfiguration BuildConfig(string url = "https://example.azurewebsites.net", string? key = "secret-key")
    {
        var values = new Dictionary<string, string?>
        {
            ["AzureFunctionNotificationUrl"] = url,
            ["AzureFunctionNotificationKey"] = key
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public async Task SendPasswordResetEmailAsync_RetriesOnServiceUnavailable_AndSucceeds()
    {
        var handler = new SequenceHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("The service is unavailable.") },
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("The service is unavailable.") },
            _ => new HttpResponseMessage(HttpStatusCode.OK));

        using var httpClient = new HttpClient(handler);
        var scopeFactory = new Mock<IServiceScopeFactory>().Object;
        var service = new NotificationService(httpClient, BuildConfig(), NullLogger<NotificationService>.Instance, scopeFactory, ZeroDelays);

        await service.SendPasswordResetEmailAsync("user@example.com", "Alice", "https://imperial2030.cc/reset");

        Assert.Equal(3, handler.RequestCount);
        Assert.All(handler.FunctionKeys, k => Assert.Equal("secret-key", k));
        Assert.All(handler.RequestBodies, b => Assert.Contains("user@example.com", b));
    }

    [Fact]
    public async Task SendPasswordResetEmailAsync_RetriesOnHttpRequestException_AndSucceeds()
    {
        var handler = new SequenceHttpMessageHandler(
            _ => throw new HttpRequestException("Transient network error"),
            _ => new HttpResponseMessage(HttpStatusCode.OK));

        using var httpClient = new HttpClient(handler);
        var scopeFactory = new Mock<IServiceScopeFactory>().Object;
        var service = new NotificationService(httpClient, BuildConfig(), NullLogger<NotificationService>.Instance, scopeFactory, ZeroDelays);

        await service.SendPasswordResetEmailAsync("user@example.com", "Alice", "https://imperial2030.cc/reset");

        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task SendPasswordResetEmailAsync_DoesNotRetryOnUnauthorized()
    {
        var handler = new SequenceHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            _ => new HttpResponseMessage(HttpStatusCode.OK));

        using var httpClient = new HttpClient(handler);
        var scopeFactory = new Mock<IServiceScopeFactory>().Object;
        var service = new NotificationService(httpClient, BuildConfig(), NullLogger<NotificationService>.Instance, scopeFactory, ZeroDelays);

        await service.SendPasswordResetEmailAsync("user@example.com", "Alice", "https://imperial2030.cc/reset");

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task NotifyGameStartedAsync_RetriesOnServiceUnavailable_AndPostsGameStartedPayload()
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new SequenceHttpMessageHandler(
            done,
            expectedRequests: 2,
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("The service is unavailable.") },
            _ => new HttpResponseMessage(HttpStatusCode.OK));

        var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"NotifyGameStarted_{Guid.NewGuid()}")
            .Options;

        var game = new Game { Id = Guid.NewGuid(), Name = "ColdStartTest" };
        using (var seedCtx = new ApplicationDbContext(dbOptions))
        {
            seedCtx.Games.Add(game);
            await seedCtx.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddScoped(_ => new ApplicationDbContext(dbOptions));
        using var provider = services.BuildServiceProvider();

        using var httpClient = new HttpClient(handler);
        var service = new NotificationService(
            httpClient,
            BuildConfig(),
            NullLogger<NotificationService>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(),
            ZeroDelays);

        await service.NotifyGameStartedAsync(game);

        var completed = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(done.Task, completed);
        Assert.Equal(2, handler.RequestCount);
        Assert.All(handler.RequestUris, uri => Assert.EndsWith("/api/GameStarted", uri?.AbsoluteUri));
        Assert.All(handler.RequestBodies, b => Assert.Contains("ColdStartTest", b));
    }
}
