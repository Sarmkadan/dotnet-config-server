#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotnetConfigServer.Common;
using DotnetConfigServer.Events;
using DotnetConfigServer.Exceptions;
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;
using DotnetConfigServer.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using System.Net;
using Xunit;

namespace DotnetConfigServer.Tests;

/// <summary>
/// Contains unit tests for <see cref="WebhookService"/> functionality.
/// Tests cover subscription management, delivery retry logic, and signature generation.
/// </summary>
public sealed class WebhookServiceTests
{
    private readonly Mock<IWebhookSubscriptionRepository> _subscriptionRepositoryMock;
    private readonly Mock<IWebhookDeliveryRepository> _deliveryRepositoryMock;
    private readonly Mock<ILogger<WebhookService>> _loggerMock;
    private readonly Mock<HttpMessageHandler> _httpHandlerMock;
    private readonly WebhookService _sut;

        /// <summary>
    /// Initializes a new instance of the <see cref="WebhookServiceTests"/> class.
    /// Sets up mock dependencies for testing <see cref="WebhookService"/> functionality.
    /// </summary>
    public WebhookServiceTests()
    {
        _subscriptionRepositoryMock = new Mock<IWebhookSubscriptionRepository>();
        _deliveryRepositoryMock = new Mock<IWebhookDeliveryRepository>();
        _loggerMock = new Mock<ILogger<WebhookService>>();
        _httpHandlerMock = new Mock<HttpMessageHandler>();

        var httpClient = new HttpClient(_httpHandlerMock.Object);

        _sut = new WebhookService(
            _subscriptionRepositoryMock.Object,
            _deliveryRepositoryMock.Object,
            _loggerMock.Object,
            httpClient);
    }

        /// <summary>
    /// Creates a valid webhook subscription for testing purposes.
    /// </summary>
    /// <returns>A configured <see cref="WebhookSubscription"/> instance with default values.</returns>
    private static WebhookSubscription CreateValidSubscription() => new()
    {
        Name = "config-watcher",
        Url = "https://example.com/webhook",
        ConfigurationId = Guid.NewGuid(),
        CreatedBy = "admin",
        VerifySignature = false
    };

    /// <summary>
    /// Tests that creating a subscription with valid data saves it and returns the created subscription.
    /// Verifies that the subscription is persisted and contains the correct creator information.
    /// </summary>
    [Fact]
    public async Task CreateSubscriptionAsync_WithValidSubscription_SavesAndReturns()
    {
        _loggerMock.Object.LogInformation("Starting test {TestName}", nameof(CreateSubscriptionAsync_WithValidSubscription_SavesAndReturns));
        var subscription = CreateValidSubscription();
        var userId = "deploy-user";

        _subscriptionRepositoryMock.Setup(r => r.AddAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.CreateSubscriptionAsync(subscription, userId);

        result.Should().NotBeNull();
        result.CreatedBy.Should().Be(userId);
        _subscriptionRepositoryMock.Verify(r => r.AddAsync(subscription), Times.Once);
        _subscriptionRepositoryMock.Verify(r => r.SaveChangesAsync(), Times.Once);
        _loggerMock.Object.LogInformation("Finished test {TestName}", nameof(CreateSubscriptionAsync_WithValidSubscription_SavesAndReturns));
    }

    /// <summary>
    /// Tests that when creating a subscription with signature verification enabled but no secret,
    /// a secret is automatically generated.
    /// </summary>
    [Fact]
    public async Task CreateSubscriptionAsync_WithVerifySignatureAndNoSecret_GeneratesSecret()
    {
        _loggerMock.Object.LogInformation("Starting test {TestName}", nameof(CreateSubscriptionAsync_WithVerifySignatureAndNoSecret_GeneratesSecret));
        var subscription = CreateValidSubscription();
        subscription.VerifySignature = true;
        subscription.Secret = null;

        _subscriptionRepositoryMock.Setup(r => r.AddAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        await _sut.CreateSubscriptionAsync(subscription, "admin");

        subscription.Secret.Should().NotBeNullOrEmpty();
        _loggerMock.Object.LogInformation("Finished test {TestName}", nameof(CreateSubscriptionAsync_WithVerifySignatureAndNoSecret_GeneratesSecret));
    }

    /// <summary>
    /// Tests that creating a subscription with an invalid URL throws a validation exception.
    /// </summary>
    [Fact]
    public async Task CreateSubscriptionAsync_WithInvalidUrl_ThrowsValidationException()
    {
        _loggerMock.Object.LogInformation("Starting test {TestName}", nameof(CreateSubscriptionAsync_WithInvalidUrl_ThrowsValidationException));
        var subscription = CreateValidSubscription();
        subscription.Url = "not-a-valid-url";

        var act = () => _sut.CreateSubscriptionAsync(subscription, "admin");

        await act.Should().ThrowAsync<ValidationException>();
        _loggerMock.Object.LogInformation("Finished test {TestName}", nameof(CreateSubscriptionAsync_WithInvalidUrl_ThrowsValidationException));
    }

    /// <summary>
    /// Tests that retrieving an existing subscription by ID returns the subscription.
    /// </summary>
    [Fact]
    public async Task GetSubscriptionAsync_ExistingId_ReturnsSubscription()
    {
        var id = Guid.NewGuid();
        var subscription = CreateValidSubscription();
        subscription.Id = id;

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(subscription);

        var result = await _sut.GetSubscriptionAsync(id);

        result.Should().NotBeNull();
        result!.Id.Should().Be(id);
    }

    /// <summary>
    /// Tests that retrieving a non-existent subscription by ID returns null.
    /// </summary>
    [Fact]
    public async Task GetSubscriptionAsync_NonExistentId_ReturnsNull()
    {
        var id = Guid.NewGuid();
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync((WebhookSubscription?)null);

        var result = await _sut.GetSubscriptionAsync(id);

        result.Should().BeNull();
    }

    /// <summary>
    /// Tests that updating a non-existent subscription throws a configuration not found exception.
    /// </summary>
    [Fact]
    public async Task UpdateSubscriptionAsync_WithNonExistentId_ThrowsConfigurationNotFoundException()
    {
        var id = Guid.NewGuid();
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync((WebhookSubscription?)null);

        var act = () => _sut.UpdateSubscriptionAsync(id, CreateValidSubscription(), "admin");

        await act.Should().ThrowAsync<ConfigurationNotFoundException>();
    }

    /// <summary>
    /// Tests that updating an existing subscription with valid data updates the appropriate fields.
    /// Verifies that name, URL, and updatedBy fields are correctly updated.
    /// </summary>
    [Fact]
    public async Task UpdateSubscriptionAsync_WithValidData_UpdatesFields()
    {
        var id = Guid.NewGuid();
        var existing = CreateValidSubscription();
        existing.Id = id;
        var updated = new WebhookSubscription
        {
            Name = "new-name",
            Url = "https://newhost.example.com/hook",
            Description = "Updated description"
        };

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(existing);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.UpdateSubscriptionAsync(id, updated, "editor");

        result.Name.Should().Be("new-name");
        result.Url.Should().Be("https://newhost.example.com/hook");
        result.UpdatedBy.Should().Be("editor");
    }

    /// <summary>
    /// Tests that updating a subscription replaces its trigger event filter, so NotifyAsync honours the new events.
    /// </summary>
    [Fact]
    public async Task UpdateSubscriptionAsync_WithTriggerEvents_ReplacesTriggerEvents()
    {
        var id = Guid.NewGuid();
        var existing = CreateValidSubscription();
        existing.Id = id;
        existing.TriggerEvents = new List<string> { "ConfigurationCreated" };
        var updated = CreateValidSubscription();
        updated.TriggerEvents = new List<string> { "ConfigurationUpdated", "VersionCreated" };

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(existing);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.UpdateSubscriptionAsync(id, updated, "editor");

        result.TriggerEvents.Should().BeEquivalentTo(new[] { "ConfigurationUpdated", "VersionCreated" });
    }

    /// <summary>
    /// Tests that enabling signature verification on a subscription without a secret generates one during the update.
    /// </summary>
    [Fact]
    public async Task UpdateSubscriptionAsync_EnablingVerifySignatureWithoutSecret_GeneratesSecret()
    {
        var id = Guid.NewGuid();
        var existing = CreateValidSubscription();
        existing.Id = id;
        existing.VerifySignature = false;
        existing.Secret = null;
        var updated = CreateValidSubscription();
        updated.VerifySignature = true;
        updated.Secret = null;

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(existing);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.UpdateSubscriptionAsync(id, updated, "editor");

        result.VerifySignature.Should().BeTrue();
        result.Secret.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Tests that an update with a null secret keeps the secret already stored on the subscription.
    /// </summary>
    [Fact]
    public async Task UpdateSubscriptionAsync_WithNullSecret_KeepsExistingSecret()
    {
        var id = Guid.NewGuid();
        var existing = CreateValidSubscription();
        existing.Id = id;
        existing.VerifySignature = true;
        existing.Secret = "existing-secret";
        var updated = CreateValidSubscription();
        updated.VerifySignature = true;
        updated.Secret = null;

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(existing);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.UpdateSubscriptionAsync(id, updated, "editor");

        result.Secret.Should().Be("existing-secret");
    }

    /// <summary>
    /// Tests that deleting a non-existent subscription throws a configuration not found exception.
    /// </summary>
    [Fact]
    public async Task DeleteSubscriptionAsync_WithNonExistentId_ThrowsConfigurationNotFoundException()
    {
        var id = Guid.NewGuid();
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync((WebhookSubscription?)null);

        var act = () => _sut.DeleteSubscriptionAsync(id, "admin");

        await act.Should().ThrowAsync<ConfigurationNotFoundException>();
    }

    /// <summary>
    /// Tests that deleting a valid subscription sets IsActive to false.
    /// Verifies that the subscription is updated in the repository.
    /// </summary>
    [Fact]
    public async Task DeleteSubscriptionAsync_WithValidId_SetsIsActiveFalse()
    {
        var id = Guid.NewGuid();
        var subscription = CreateValidSubscription();
        subscription.Id = id;

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(subscription);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        await _sut.DeleteSubscriptionAsync(id, "admin");

        subscription.IsActive.Should().BeFalse();
        _subscriptionRepositoryMock.Verify(r => r.UpdateAsync(subscription), Times.Once);
    }

    /// <summary>
    /// Tests that activating a non-existent subscription throws a configuration not found exception.
    /// </summary>
    [Fact]
    public async Task ActivateAsync_WithNonExistentId_ThrowsConfigurationNotFoundException()
    {
        var id = Guid.NewGuid();
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync((WebhookSubscription?)null);

        var act = () => _sut.ActivateAsync(id, "admin");

        await act.Should().ThrowAsync<ConfigurationNotFoundException>();
    }

    /// <summary>
    /// Tests that activating a deactivated subscription sets IsActive to true and status to Active.
    /// </summary>
    [Fact]
    public async Task ActivateAsync_WithDeactivatedSubscription_SetsIsActiveTrue()
    {
        var id = Guid.NewGuid();
        var subscription = CreateValidSubscription();
        subscription.Id = id;
        subscription.IsActive = false;
        subscription.Status = WebhookStatus.Failed;

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(subscription);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.ActivateAsync(id, "admin");

        result.IsActive.Should().BeTrue();
        result.Status.Should().Be(WebhookStatus.Active);
    }

    /// <summary>
    /// Tests that deactivating an active subscription sets IsActive to false and status to Failed.
    /// </summary>
    [Fact]
    public async Task DeactivateAsync_WithActiveSubscription_SetsIsActiveFalse()
    {
        var id = Guid.NewGuid();
        var subscription = CreateValidSubscription();
        subscription.Id = id;
        subscription.IsActive = true;

        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(subscription);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var result = await _sut.DeactivateAsync(id, "admin");

        result.IsActive.Should().BeFalse();
        result.Status.Should().Be(WebhookStatus.Failed);
    }

    /// <summary>
    /// Tests that retrieving deliveries for a subscription returns all deliveries associated with that subscription.
    /// </summary>
    [Fact]
    public async Task GetDeliveriesAsync_ReturnsDeliveriesForSubscription()
    {
        var subscriptionId = Guid.NewGuid();
        var deliveries = new List<WebhookDelivery>
        {
            new() { WebhookSubscriptionId = subscriptionId, Payload = "{}", Status = WebhookDeliveryStatus.Success },
            new() { WebhookSubscriptionId = subscriptionId, Payload = "{}", Status = WebhookDeliveryStatus.Failed }
        };

        _deliveryRepositoryMock.Setup(r => r.GetBySubscriptionAsync(subscriptionId)).ReturnsAsync(deliveries);

        var result = await _sut.GetDeliveriesAsync(subscriptionId);

        result.Should().HaveCount(2);
    }

    /// <summary>
    /// Tests that retrying failed deliveries skips delivery when the subscription is not active.
    /// </summary>
    [Fact]
    public async Task RetryFailedDeliveriesAsync_SubscriptionNotActive_SkipsDelivery()
    {
        var delivery = new WebhookDelivery
        {
            WebhookSubscriptionId = Guid.NewGuid(),
            Payload = "{}",
            AttemptNumber = 1,
            Status = WebhookDeliveryStatus.Failed
        };

        _deliveryRepositoryMock.Setup(r => r.GetFailedDeliveriesAsync()).ReturnsAsync(new List<WebhookDelivery> { delivery });
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(delivery.WebhookSubscriptionId))
            .ReturnsAsync((WebhookSubscription?)null);
        _deliveryRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var count = await _sut.RetryFailedDeliveriesAsync();

        count.Should().Be(0);
    }

    /// <summary>
    /// Tests that retrying failed deliveries skips delivery when the attempt count exceeds max retries.
    /// </summary>
    [Fact]
    public async Task RetryFailedDeliveriesAsync_DeliveryExceedsMaxRetries_IsSkipped()
    {
        var subscriptionId = Guid.NewGuid();
        var delivery = new WebhookDelivery
        {
            WebhookSubscriptionId = subscriptionId,
            Payload = "{}",
            AttemptNumber = 10,
            Status = WebhookDeliveryStatus.Failed
        };
        var subscription = CreateValidSubscription();
        subscription.Id = subscriptionId;
        subscription.IsActive = true;

        _deliveryRepositoryMock.Setup(r => r.GetFailedDeliveriesAsync()).ReturnsAsync(new List<WebhookDelivery> { delivery });
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(subscriptionId)).ReturnsAsync(subscription);
        _deliveryRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var count = await _sut.RetryFailedDeliveriesAsync(maxRetries: 5);

        count.Should().Be(0);
    }

    /// <summary>
    /// Tests that a delivery whose first attempt threw an <see cref="HttpRequestException"/> is sent again on the next
    /// retry pass once its backoff has elapsed, and that the successful second attempt is recorded.
    /// </summary>
    [Fact]
    public async Task RetryFailedDeliveriesAsync_ThrownHttpRequestException_IsRetriedOnNextPass()
    {
        var subscription = SetupActiveSubscription();
        SetupWriteOperations();
        SetupHttpHandler(ThrowRequestError(), RespondWith(HttpStatusCode.OK));

        var delivery = await _sut.DeliverAsync(subscription.Id, "{}", Guid.NewGuid());
        delivery.Status.Should().Be(WebhookDeliveryStatus.Retry);

        MakeRetryDue(delivery);
        _deliveryRepositoryMock.Setup(r => r.GetFailedDeliveriesAsync()).ReturnsAsync(new List<WebhookDelivery> { delivery });

        var count = await _sut.RetryFailedDeliveriesAsync();

        count.Should().Be(1);
        delivery.Status.Should().Be(WebhookDeliveryStatus.Success);
        _httpHandlerMock.Protected().Verify("SendAsync", Times.Exactly(2), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    /// <summary>
    /// Tests that each failed attempt increments <see cref="WebhookDelivery.AttemptNumber"/> exactly once,
    /// going 1 to 2 to 3 across the initial delivery and two retry passes.
    /// </summary>
    [Fact]
    public async Task RetryFailedDeliveriesAsync_RepeatedFailures_IncrementAttemptNumberOncePerAttempt()
    {
        var subscription = SetupActiveSubscription();
        SetupWriteOperations();
        SetupHttpHandler(ThrowRequestError(), ThrowRequestError(), ThrowRequestError());

        var delivery = await _sut.DeliverAsync(subscription.Id, "{}", Guid.NewGuid());
        delivery.AttemptNumber.Should().Be(1);
        _deliveryRepositoryMock.Setup(r => r.GetFailedDeliveriesAsync()).ReturnsAsync(new List<WebhookDelivery> { delivery });

        MakeRetryDue(delivery);
        (await _sut.RetryFailedDeliveriesAsync()).Should().Be(0);
        delivery.AttemptNumber.Should().Be(2);

        MakeRetryDue(delivery);
        (await _sut.RetryFailedDeliveriesAsync()).Should().Be(0);
        delivery.AttemptNumber.Should().Be(3);
        delivery.Status.Should().Be(WebhookDeliveryStatus.Retry);
    }

    /// <summary>
    /// Tests that a single retry whose transport throws advances <see cref="WebhookDelivery.AttemptNumber"/> by one,
    /// not two, and leaves the delivery scheduled for another attempt.
    /// </summary>
    [Fact]
    public async Task RetryWebhookDeliveryAsync_ThrownHttpRequestException_IncrementsAttemptNumberOnce()
    {
        var subscription = SetupActiveSubscription();
        SetupWriteOperations();
        SetupHttpHandler(ThrowRequestError(), ThrowRequestError());

        var delivery = await _sut.DeliverAsync(subscription.Id, "{}", Guid.NewGuid());
        _deliveryRepositoryMock.Setup(r => r.GetByIdAsync(delivery.Id)).ReturnsAsync(delivery);

        var succeeded = await _sut.RetryWebhookDeliveryAsync(delivery.Id);

        succeeded.Should().BeFalse();
        delivery.AttemptNumber.Should().Be(2);
        delivery.Status.Should().Be(WebhookDeliveryStatus.Retry);
    }

    /// <summary>
    /// Tests that a failed delivery whose <c>NextRetryAt</c> is still in the future is not sent on a retry pass.
    /// </summary>
    [Fact]
    public async Task RetryFailedDeliveriesAsync_NextRetryAtInFuture_SkipsDelivery()
    {
        var subscription = SetupActiveSubscription();
        SetupHttpHandler(RespondWith(HttpStatusCode.OK));
        var delivery = new WebhookDelivery
        {
            WebhookSubscriptionId = subscription.Id,
            Payload = "{}",
            AttemptNumber = 1,
            Status = WebhookDeliveryStatus.Retry,
            NextRetryAt = DateTime.UtcNow.AddHours(1)
        };
        _deliveryRepositoryMock.Setup(r => r.GetFailedDeliveriesAsync()).ReturnsAsync(new List<WebhookDelivery> { delivery });
        _deliveryRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        var count = await _sut.RetryFailedDeliveriesAsync();

        count.Should().Be(0);
        delivery.AttemptNumber.Should().Be(1);
        _httpHandlerMock.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    /// <summary>
    /// Creates an active subscription and registers it with the subscription repository mock.
    /// </summary>
    /// <returns>The registered subscription, with a non-empty <see cref="WebhookSubscription.Id"/>.</returns>
    private WebhookSubscription SetupActiveSubscription()
    {
        var subscription = CreateValidSubscription();
        subscription.Id = Guid.NewGuid();
        subscription.IsActive = true;
        _subscriptionRepositoryMock.Setup(r => r.GetByIdAsync(subscription.Id)).ReturnsAsync(subscription);
        return subscription;
    }

    /// <summary>
    /// Configures the delivery and subscription repository mocks to accept writes without error.
    /// </summary>
    private void SetupWriteOperations()
    {
        _deliveryRepositoryMock.Setup(r => r.AddAsync(It.IsAny<WebhookDelivery>())).Returns(Task.CompletedTask);
        _deliveryRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookDelivery>())).Returns(Task.CompletedTask);
        _deliveryRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);
    }

    /// <summary>
    /// Queues the outcomes returned by the mocked HTTP handler, one per outgoing request, in call order.
    /// </summary>
    /// <param name="responses">Outcome factories; each call to the handler consumes the next one.</param>
    private void SetupHttpHandler(params Func<Task<HttpResponseMessage>>[] responses)
    {
        var queue = new Queue<Func<Task<HttpResponseMessage>>>(responses);
        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns(() => queue.Dequeue()());
    }

    /// <summary>
    /// Creates an outcome that returns an HTTP response with the given status code.
    /// </summary>
    private static Func<Task<HttpResponseMessage>> RespondWith(HttpStatusCode statusCode) =>
        () => Task.FromResult(new HttpResponseMessage(statusCode) { Content = new StringContent("{}") });

    /// <summary>
    /// Creates an outcome that fails the request with an <see cref="HttpRequestException"/>, as a DNS or connection error does.
    /// </summary>
    private static Func<Task<HttpResponseMessage>> ThrowRequestError() =>
        () => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection reset by peer"));

    /// <summary>
    /// Moves a delivery's <c>NextRetryAt</c> into the past, simulating the backoff delay having elapsed.
    /// </summary>
    private static void MakeRetryDue(WebhookDelivery delivery) =>
        delivery.NextRetryAt = DateTime.UtcNow.AddMinutes(-1);

    /// <summary>
    /// Tests that generating a signature without a secret throws a configuration exception.
    /// </summary>
    [Fact]
    public void WebhookSubscription_GenerateSignature_WithNoSecret_ThrowsConfigurationException()
    {
        var subscription = CreateValidSubscription();
        subscription.Secret = null;

        var act = () => subscription.GenerateSignature("payload");

        act.Should().Throw<ConfigurationException>();
    }

    /// <summary>
    /// Tests that generating a signature with a secret returns a valid hexadecimal string.
    /// </summary>
    [Fact]
    public void WebhookSubscription_GenerateSignature_WithSecret_ReturnsHexString()
    {
        var subscription = CreateValidSubscription();
        subscription.Secret = "my-secret";

        var signature = subscription.GenerateSignature("test-payload");

        signature.Should().NotBeNullOrEmpty();
        signature.Should().MatchRegex("^[0-9A-F]+$");
    }

    /// <summary>
    /// Tests that incrementing the retry count to the maximum value deactivates the subscription.
    /// Verifies that RetryCount reaches the limit, IsActive becomes false, and Status becomes Failed.
    /// </summary>
    [Fact]
    public void WebhookSubscription_IncrementRetryCount_ReachingMaxRetries_DeactivatesSubscription()
    {
        var subscription = CreateValidSubscription();
        subscription.MaxRetries = 3;

        subscription.IncrementRetryCount(503);
        subscription.IncrementRetryCount(503);
        subscription.IncrementRetryCount(503);

        subscription.RetryCount.Should().Be(3);
        subscription.IsActive.Should().BeFalse();
        subscription.Status.Should().Be(WebhookStatus.Failed);
    }

    /// <summary>
    /// Tests that resetting the retry count clears the counter and restores the subscription to active state.
    /// Verifies that RetryCount is reset to 0, Status becomes Active, and LastDeliveryStatusCode is set.
    /// </summary>
    [Fact]
    public void WebhookSubscription_ResetRetryCount_ClearsCounterAndRestoresActive()
    {
        var subscription = CreateValidSubscription();
        subscription.RetryCount = 5;
        subscription.Status = WebhookStatus.Failed;

        subscription.ResetRetryCount(200);

        subscription.RetryCount.Should().Be(0);
        subscription.Status.Should().Be(WebhookStatus.Active);
        subscription.LastDeliveryStatusCode.Should().Be(200);
    }

    /// <summary>
    /// Tests that two separate <see cref="WebhookService"/> instances notifying concurrently about the same event
    /// send only one HTTP request, because the in-flight guard is shared across instances.
    /// </summary>
    [Fact]
    public async Task NotifyAsync_ConcurrentCallsOnSeparateInstances_SendsOnlyOneRequest()
    {
        var subscription = CreateValidSubscription();
        _subscriptionRepositoryMock.Setup(r => r.GetActiveWebhooksAsync())
            .ReturnsAsync(new List<WebhookSubscription> { subscription });
        _deliveryRepositoryMock.Setup(r => r.GetByEventAndSubscriptionAsync(It.IsAny<Guid>(), It.IsAny<Guid>()))
            .ReturnsAsync((WebhookDelivery?)null);
        _deliveryRepositoryMock.Setup(r => r.AddAsync(It.IsAny<WebhookDelivery>())).Returns(Task.CompletedTask);
        _deliveryRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookDelivery>())).Returns(Task.CompletedTask);
        _deliveryRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);
        _subscriptionRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<WebhookSubscription>())).Returns(Task.CompletedTask);

        var handler = new BlockingHandler();
        var first = new WebhookService(
            _subscriptionRepositoryMock.Object,
            _deliveryRepositoryMock.Object,
            _loggerMock.Object,
            new HttpClient(handler));
        var second = new WebhookService(
            _subscriptionRepositoryMock.Object,
            _deliveryRepositoryMock.Object,
            _loggerMock.Object,
            new HttpClient(handler));

        var domainEvent = new ConfigurationVersionCreatedEvent
        {
            ConfigurationId = Guid.NewGuid(),
            VersionId = Guid.NewGuid(),
            VersionNumber = "1.0.0"
        };

        var firstCall = first.NotifyAsync("ConfigurationVersionCreated", domainEvent);
        await handler.Entered.WaitAsync(TimeSpan.FromSeconds(5));

        await second.NotifyAsync("ConfigurationVersionCreated", domainEvent).WaitAsync(TimeSpan.FromSeconds(5));

        handler.Release();
        await firstCall.WaitAsync(TimeSpan.FromSeconds(5));

        handler.RequestCount.Should().Be(1);
    }

    /// <summary>
    /// Fake transport that counts requests and holds each one open until <see cref="Release"/> is called.
    /// </summary>
    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;

        /// <summary>Completes when the first request reaches the transport.</summary>
        public Task Entered => _entered.Task;

        /// <summary>Number of requests that reached the transport.</summary>
        public int RequestCount => Volatile.Read(ref _requestCount);

        /// <summary>Allows all held requests to complete with HTTP 200.</summary>
        public void Release() => _release.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }
    }
}
