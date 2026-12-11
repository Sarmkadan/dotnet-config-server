#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotnetConfigServer.Common;
using DotnetConfigServer.Exceptions;
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;
using DotnetConfigServer.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using System.Text.Json;
using Xunit;

namespace DotnetConfigServer.Tests;

/// <summary>
/// Contains unit tests for the <see cref="ConfigurationSnapshotService"/> class.
/// </summary>
public sealed class ConfigurationSnapshotServiceTests
{
    private readonly Mock<IConfigurationRepository> _configRepositoryMock;
    private readonly Mock<IConfigurationKeyRepository> _keyRepositoryMock;
    private readonly Mock<IConfigurationSnapshotRepository> _snapshotRepositoryMock;
    private readonly Mock<ILogger<ConfigurationSnapshotService>> _loggerMock;
    private readonly ConfigurationSnapshotService _sut;

    /// <summary>
    /// Initializes the mock dependencies and creates an instance of <see cref="ConfigurationSnapshotService"/>
    /// to be used in the tests.
    /// </summary>
    public ConfigurationSnapshotServiceTests()
    {
        _configRepositoryMock = new Mock<IConfigurationRepository>();
        _keyRepositoryMock = new Mock<IConfigurationKeyRepository>();
        _snapshotRepositoryMock = new Mock<IConfigurationSnapshotRepository>();
        _loggerMock = new Mock<ILogger<ConfigurationSnapshotService>>();

        _sut = new ConfigurationSnapshotService(
            _configRepositoryMock.Object,
            _keyRepositoryMock.Object,
            _snapshotRepositoryMock.Object,
            _loggerMock.Object);
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.CreateSnapshotAsync"/> captures the
    /// configuration's keys into the snapshot and records the user and reason.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task CreateSnapshotAsync_ValidConfiguration_CapturesCurrentKeySet()
    {
        var configurationId = Guid.NewGuid();
        SetupConfiguration(configurationId);
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey>
            {
                CreateKey(configurationId, "Db:Host", "localhost"),
                CreateKey(configurationId, "Db:Port", "1433")
            });
        SetupSnapshotPersistence();

        var snapshot = await _sut.CreateSnapshotAsync(configurationId, "admin", "before release");

        snapshot.ConfigurationId.Should().Be(configurationId);
        snapshot.CreatedBy.Should().Be("admin");
        snapshot.Reason.Should().Be("before release");
        GetKeyNames(snapshot).Should().BeEquivalentTo(new[] { "Db:Host", "Db:Port" });
        _snapshotRepositoryMock.Verify(r => r.AddAsync(snapshot), Times.Once);
        _snapshotRepositoryMock.Verify(r => r.SaveChangesAsync(), Times.Once);
    }

    /// <summary>
    /// Verifies that a snapshot of a configuration without any keys is still created, with an empty key list.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task CreateSnapshotAsync_ConfigurationWithoutKeys_CreatesSnapshotWithEmptyKeyList()
    {
        var configurationId = Guid.NewGuid();
        SetupConfiguration(configurationId);
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey>());
        SetupSnapshotPersistence();

        var snapshot = await _sut.CreateSnapshotAsync(configurationId, "admin");

        GetKeyNames(snapshot).Should().BeEmpty();
        snapshot.Reason.Should().BeNull();
    }

    /// <summary>
    /// Verifies that encrypted key values are stored in the snapshot exactly as persisted (ciphertext),
    /// and that the plaintext is never written into the snapshot.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task CreateSnapshotAsync_EncryptedKey_StoresCiphertextWithoutDecrypting()
    {
        var configurationId = Guid.NewGuid();
        SetupConfiguration(configurationId);
        const string ciphertext = "ZW5jcnlwdGVkLXBheWxvYWQ=";
        var encryptedKey = CreateKey(configurationId, "Db:Password", ciphertext);
        encryptedKey.IsEncrypted = true;
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey> { encryptedKey });
        SetupSnapshotPersistence();

        var snapshot = await _sut.CreateSnapshotAsync(configurationId, "admin");

        var storedKey = ParseKeys(snapshot).Single();
        storedKey.GetProperty("Value").GetString().Should().Be(ciphertext);
        storedKey.GetProperty("IsEncrypted").GetBoolean().Should().BeTrue();
        snapshot.KeysState.Should().NotContain("plain-secret");
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.CreateSnapshotAsync"/> throws a
    /// <see cref="ConfigurationNotFoundException"/> when the configuration does not exist, and that no snapshot is stored.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task CreateSnapshotAsync_ConfigurationNotFound_ThrowsConfigurationNotFoundException()
    {
        var configurationId = Guid.NewGuid();
        _configRepositoryMock
            .Setup(r => r.GetByIdAsync(configurationId))
            .ReturnsAsync((Configuration?)null);

        var act = () => _sut.CreateSnapshotAsync(configurationId, "admin");

        await act.Should().ThrowAsync<ConfigurationNotFoundException>();
        _snapshotRepositoryMock.Verify(r => r.AddAsync(It.IsAny<ConfigurationSnapshot>()), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.CreateSnapshotAsync"/> rejects an empty configuration ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task CreateSnapshotAsync_EmptyConfigurationId_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _sut.CreateSnapshotAsync(Guid.Empty, "admin");

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        _snapshotRepositoryMock.Verify(r => r.AddAsync(It.IsAny<ConfigurationSnapshot>()), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.CreateSnapshotAsync"/> rejects an empty user ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task CreateSnapshotAsync_EmptyUserId_ThrowsArgumentException()
    {
        var act = () => _sut.CreateSnapshotAsync(Guid.NewGuid(), string.Empty);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.GetConfigurationSnapshotsAsync"/> returns the
    /// snapshots from the repository and rejects an empty configuration ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetConfigurationSnapshotsAsync_ReturnsRepositorySnapshots()
    {
        var configurationId = Guid.NewGuid();
        var snapshots = new List<ConfigurationSnapshot> { new() { ConfigurationId = configurationId } };
        _snapshotRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(snapshots);

        var result = await _sut.GetConfigurationSnapshotsAsync(configurationId);

        result.Should().BeSameAs(snapshots);
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.GetConfigurationSnapshotsAsync"/> rejects an empty configuration ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetConfigurationSnapshotsAsync_EmptyConfigurationId_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _sut.GetConfigurationSnapshotsAsync(Guid.Empty);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.GetSnapshotAsync"/> rejects an empty snapshot ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetSnapshotAsync_EmptySnapshotId_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _sut.GetSnapshotAsync(Guid.Empty);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Verifies that restoring a snapshot recreates its keys on the configuration, deactivates the keys
    /// that were current before the restore, and keeps the key metadata captured in the snapshot.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task RestoreFromSnapshotAsync_ValidSnapshot_RecreatesSnapshotKeys()
    {
        var configurationId = Guid.NewGuid();
        SetupConfiguration(configurationId);
        var originalKey = CreateKey(configurationId, "Db:Host", "localhost");
        originalKey.ValueType = ConfigurationValueType.Integer;
        originalKey.ValidationRegex = "^[a-z.]+$";
        originalKey.IsRequired = true;
        originalKey.IsSensitive = true;
        originalKey.MinLength = 1;
        originalKey.MaxLength = 64;
        originalKey.AllowedValues = "localhost,db.internal";
        originalKey.DefaultValue = "localhost";
        originalKey.Description = "Database host";
        originalKey.ValidateAsUrl = true;
        originalKey.ValidateAsJson = true;
        originalKey.MinValue = 1m;
        originalKey.MaxValue = 10m;
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey> { originalKey });
        var snapshot = await CaptureSnapshotAsync(configurationId);

        var currentKey = CreateKey(configurationId, "Db:Host", "changed-host");
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey> { currentKey });
        _snapshotRepositoryMock.Setup(r => r.GetByIdAsync(snapshot.Id)).ReturnsAsync(snapshot);
        var addedKeys = CaptureAddedKeys();

        await _sut.RestoreFromSnapshotAsync(snapshot.Id, "restorer", "rollback");

        currentKey.IsActive.Should().BeFalse();
        addedKeys.Should().ContainSingle();
        var restored = addedKeys.Single();
        restored.Key.Should().Be("Db:Host");
        restored.Value.Should().Be("localhost");
        restored.ConfigurationId.Should().Be(configurationId);
        restored.CreatedBy.Should().Be("restorer");
        restored.IsActive.Should().BeTrue();
        restored.ValueType.Should().Be(ConfigurationValueType.Integer);
        restored.ValidationRegex.Should().Be("^[a-z.]+$");
        restored.IsRequired.Should().BeTrue();
        restored.IsSensitive.Should().BeTrue();
        restored.MinLength.Should().Be(1);
        restored.MaxLength.Should().Be(64);
        restored.AllowedValues.Should().Be("localhost,db.internal");
        restored.DefaultValue.Should().Be("localhost");
        restored.Description.Should().Be("Database host");
        restored.ValidateAsUrl.Should().BeTrue();
        restored.ValidateAsJson.Should().BeTrue();
        restored.MinValue.Should().Be(1m);
        restored.MaxValue.Should().Be(10m);
    }

    /// <summary>
    /// Verifies that restoring a snapshot keeps encrypted values as stored ciphertext
    /// and does not mark them as decrypted.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task RestoreFromSnapshotAsync_EncryptedKey_RestoresCiphertextAsIs()
    {
        var configurationId = Guid.NewGuid();
        SetupConfiguration(configurationId);
        const string ciphertext = "ZW5jcnlwdGVkLXBheWxvYWQ=";
        var encryptedKey = CreateKey(configurationId, "Db:Password", ciphertext);
        encryptedKey.IsEncrypted = true;
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey> { encryptedKey });
        var snapshot = await CaptureSnapshotAsync(configurationId);
        _snapshotRepositoryMock.Setup(r => r.GetByIdAsync(snapshot.Id)).ReturnsAsync(snapshot);
        var addedKeys = CaptureAddedKeys();

        await _sut.RestoreFromSnapshotAsync(snapshot.Id, "restorer", "rollback");

        var restored = addedKeys.Single();
        restored.Value.Should().Be(ciphertext);
        restored.IsEncrypted.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that restoring a snapshot whose configuration no longer exists recreates the configuration
    /// with the snapshot's ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task RestoreFromSnapshotAsync_ConfigurationMissing_RecreatesConfigurationWithSnapshotId()
    {
        var configurationId = Guid.NewGuid();
        SetupConfiguration(configurationId);
        _keyRepositoryMock
            .Setup(r => r.GetByConfigurationAsync(configurationId))
            .ReturnsAsync(new List<ConfigurationKey>());
        var snapshot = await CaptureSnapshotAsync(configurationId);
        _snapshotRepositoryMock.Setup(r => r.GetByIdAsync(snapshot.Id)).ReturnsAsync(snapshot);
        _configRepositoryMock.Setup(r => r.GetByIdAsync(configurationId)).ReturnsAsync((Configuration?)null);
        Configuration? addedConfig = null;
        _configRepositoryMock
            .Setup(r => r.AddAsync(It.IsAny<Configuration>()))
            .Callback<Configuration>(c => addedConfig = c)
            .Returns(Task.CompletedTask);

        await _sut.RestoreFromSnapshotAsync(snapshot.Id, "restorer", "rollback");

        addedConfig.Should().NotBeNull();
        addedConfig!.Id.Should().Be(configurationId);
        addedConfig.Name.Should().Be("Orders API");
        _configRepositoryMock.Verify(r => r.UpdateAsync(It.IsAny<Configuration>()), Times.Never);
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.RestoreFromSnapshotAsync"/> throws a
    /// <see cref="ConfigurationSnapshotNotFoundException"/> when the snapshot does not exist.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task RestoreFromSnapshotAsync_SnapshotNotFound_ThrowsConfigurationSnapshotNotFoundException()
    {
        var snapshotId = Guid.NewGuid();
        _snapshotRepositoryMock.Setup(r => r.GetByIdAsync(snapshotId)).ReturnsAsync((ConfigurationSnapshot?)null);

        var act = () => _sut.RestoreFromSnapshotAsync(snapshotId, "restorer", "rollback");

        await act.Should().ThrowAsync<ConfigurationSnapshotNotFoundException>();
    }

    /// <summary>
    /// Verifies that <see cref="ConfigurationSnapshotService.RestoreFromSnapshotAsync"/> rejects an empty snapshot ID.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task RestoreFromSnapshotAsync_EmptySnapshotId_ThrowsArgumentOutOfRangeException()
    {
        var act = () => _sut.RestoreFromSnapshotAsync(Guid.Empty, "restorer", "rollback");

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    /// <summary>
    /// Sets up the configuration repository to return a configuration with the given ID.
    /// </summary>
    /// <param name="configurationId">The configuration ID to return.</param>
    private void SetupConfiguration(Guid configurationId)
    {
        _configRepositoryMock
            .Setup(r => r.GetByIdAsync(configurationId))
            .ReturnsAsync(new Configuration
            {
                Id = configurationId,
                Name = "Orders API",
                ApplicationId = Guid.NewGuid(),
                CreatedBy = "admin"
            });
    }

    /// <summary>
    /// Sets up the snapshot repository so that adding and saving a snapshot succeeds.
    /// </summary>
    private void SetupSnapshotPersistence()
    {
        _snapshotRepositoryMock.Setup(r => r.AddAsync(It.IsAny<ConfigurationSnapshot>())).Returns(Task.CompletedTask);
        _snapshotRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);
    }

    /// <summary>
    /// Creates a snapshot for the given configuration through the service and returns the stored snapshot.
    /// </summary>
    /// <param name="configurationId">The configuration to snapshot.</param>
    /// <returns>The snapshot passed to the snapshot repository.</returns>
    private async Task<ConfigurationSnapshot> CaptureSnapshotAsync(Guid configurationId)
    {
        ConfigurationSnapshot? captured = null;
        _snapshotRepositoryMock
            .Setup(r => r.AddAsync(It.IsAny<ConfigurationSnapshot>()))
            .Callback<ConfigurationSnapshot>(s => captured = s)
            .Returns(Task.CompletedTask);
        _snapshotRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);

        await _sut.CreateSnapshotAsync(configurationId, "admin", "baseline");

        return captured!;
    }

    /// <summary>
    /// Sets up the key repository to capture every key added through it.
    /// </summary>
    /// <returns>The list that receives the added keys.</returns>
    private List<ConfigurationKey> CaptureAddedKeys()
    {
        var addedKeys = new List<ConfigurationKey>();
        _keyRepositoryMock
            .Setup(r => r.AddAsync(It.IsAny<ConfigurationKey>()))
            .Callback<ConfigurationKey>(k => addedKeys.Add(k))
            .Returns(Task.CompletedTask);
        _keyRepositoryMock.Setup(r => r.UpdateAsync(It.IsAny<ConfigurationKey>())).Returns(Task.CompletedTask);
        _keyRepositoryMock.Setup(r => r.SaveChangesAsync()).Returns(Task.CompletedTask);
        return addedKeys;
    }

    /// <summary>
    /// Creates a string key belonging to the given configuration.
    /// </summary>
    /// <param name="configurationId">The owning configuration ID.</param>
    /// <param name="name">The key name.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>A new active <see cref="ConfigurationKey"/>.</returns>
    private static ConfigurationKey CreateKey(Guid configurationId, string name, string value) => new()
    {
        Id = Guid.NewGuid(),
        ConfigurationId = configurationId,
        VersionId = Guid.NewGuid(),
        Key = name,
        Value = value,
        CreatedBy = "admin",
        IsActive = true
    };

    /// <summary>
    /// Returns the parsed key entries stored in the snapshot's keys state.
    /// </summary>
    /// <param name="snapshot">The snapshot to read.</param>
    /// <returns>The key entries as JSON elements.</returns>
    private static List<JsonElement> ParseKeys(ConfigurationSnapshot snapshot) =>
        JsonSerializer.Deserialize<List<JsonElement>>(snapshot.KeysState)!;

    /// <summary>
    /// Returns the key names stored in the snapshot's keys state.
    /// </summary>
    /// <param name="snapshot">The snapshot to read.</param>
    /// <returns>The key names in the order they were stored.</returns>
    private static List<string?> GetKeyNames(ConfigurationSnapshot snapshot) =>
        ParseKeys(snapshot).Select(k => k.GetProperty("Key").GetString()).ToList();
}
