#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Security.Cryptography;
using DotnetConfigServer.Common;
using DotnetConfigServer.Exceptions;
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;
using DotnetConfigServer.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DotnetConfigServer.Tests;

/// <summary>
/// Contains unit tests for <see cref="EncryptionService"/> covering encryption,
/// decryption, key validation, key generation, and key rotation scenarios.
/// </summary>
public sealed class EncryptionServiceTests
{
    /// <summary>
    /// Mock repository for testing encryption key persistence.
    /// </summary>
    private readonly Mock<IEncryptionKeyRepository> _keyRepositoryMock;

    /// <summary>
    /// Mock logger for verifying service behavior.
    /// </summary>
    private readonly Mock<ILogger<EncryptionService>> _loggerMock;

    /// <summary>
    /// System under test - the encryption service being validated.
    /// </summary>
    private readonly EncryptionService _sut;

    /// <summary>
    /// Initializes the mocks and the <see cref="EncryptionService"/> instance used in the tests.
    /// </summary>
    public EncryptionServiceTests()
    {
        _keyRepositoryMock = new Mock<IEncryptionKeyRepository>();
        _loggerMock = new Mock<ILogger<EncryptionService>>();
        _sut = new EncryptionService(_keyRepositoryMock.Object, _loggerMock.Object);
    }

    /// <summary>
    /// Creates a valid encryption key for testing purposes.
    /// </summary>
    /// <returns>A configured <see cref="EncryptionKey"/> with valid cryptographic properties.</returns>
    private static EncryptionKey CreateValidKey() => new()
    {
        KeyId = Guid.NewGuid().ToString(),
        Name = "test-key",
        Algorithm = EncryptionAlgorithm.AES256,
        EncryptedKey = new byte[32],
        Salt = RandomNumberGenerator.GetBytes(AppConstants.Encryption.AesSaltSize),
        IsActive = true,
        IsPrimary = true,
        ExpiresAt = DateTime.UtcNow.AddYears(1),
        CreatedBy = "system"
    };

    /// <summary>
    /// Tests that encryption followed by decryption returns the original plain text.
    /// Verifies the basic symmetric encryption/decryption round‑trip functionality.
    /// </summary>
    [Fact]
    public void Encrypt_ThenDecrypt_ReturnsOriginalPlainText()
    {
        _loggerMock.Object.LogInformation("Running Encrypt_ThenDecrypt_ReturnsOriginalPlainText with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        var plainText = "Server=myserver;Database=mydb;User Id=sa;Password=secret;";

        var cipherText = _sut.Encrypt(plainText, key);
        var decrypted = _sut.Decrypt(cipherText, key);

        decrypted.Should().Be(plainText);
    }

    /// <summary>
    /// Tests that encrypting the same plain text multiple times produces different cipher texts.
    /// Verifies that the encryption uses a random initialization vector (IV) for each operation.
    /// </summary>
    [Fact]
    public void Encrypt_SamePlainText_ProducesDistinctCipherTextDueToRandomIv()
    {
        _loggerMock.Object.LogInformation("Starting Encrypt_SamePlainText_ProducesDistinctCipherTextDueToRandomIv with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        const string plainText = "static-value";

        var cipher1 = _sut.Encrypt(plainText, key);
        var cipher2 = _sut.Encrypt(plainText, key);

        cipher1.Should().NotBe(cipher2);
    }

    /// <summary>
    /// Tests that the base64 payload portion of the encryption output (after the
    /// "v&lt;version&gt;:&lt;keyId&gt;:" header) is valid Base64 encoded data.
    /// Verifies that the cipher text can be safely transmitted as a string.
    /// </summary>
    [Fact]
    public void Encrypt_PayloadIsValidBase64()
    {
        _loggerMock.Object.LogInformation("Starting Encrypt_PayloadIsValidBase64 with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();

        var cipherText = _sut.Encrypt("hello", key);
        var payload = cipherText.Split(':', 3)[2];

        var act = () => Convert.FromBase64String(payload);
        act.Should().NotThrow();
    }

    /// <summary>
    /// Tests that new ciphertext carries the current ciphertext format version tag
    /// and the identifier of the key that produced it.
    /// </summary>
    [Fact]
    public void Encrypt_NewCipherText_CarriesCurrentVersionTagAndKeyId()
    {
        _loggerMock.Object.LogInformation("Starting Encrypt_NewCipherText_CarriesCurrentVersionTagAndKeyId with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();

        var cipherText = _sut.Encrypt("hello", key);

        cipherText.Should().StartWith($"v{AppConstants.Encryption.CurrentCiphertextVersion}:{key.KeyId}:");
    }

    /// <summary>
    /// Tests that ciphertext produced before the version-tag prefix was introduced
    /// (a bare Base64 payload with no "v&lt;n&gt;:" header) still decrypts successfully.
    /// </summary>
    [Fact]
    public void Decrypt_LegacyUnversionedCipherText_StillSucceeds()
    {
        _loggerMock.Object.LogInformation("Starting Decrypt_LegacyUnversionedCipherText_StillSucceeds with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        var plainText = "legacy-secret-value";

        var versionedCipherText = _sut.Encrypt(plainText, key);
        var legacyCipherText = versionedCipherText.Split(':', 3)[2];

        var decrypted = _sut.Decrypt(legacyCipherText, key);

        decrypted.Should().Be(plainText);
    }

    /// <summary>
    /// Tests that ciphertext tagged with a version this build does not recognize
    /// is rejected outright with a clear <see cref="EncryptionException"/> instead of
    /// being fed through the AES pipeline and possibly yielding silent garbage.
    /// </summary>
    [Fact]
    public void Decrypt_UnknownVersionTag_ThrowsEncryptionExceptionMentioningVersion()
    {
        _loggerMock.Object.LogInformation("Starting Decrypt_UnknownVersionTag_ThrowsEncryptionExceptionMentioningVersion with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        var versionedCipherText = _sut.Encrypt("hello", key);
        var payload = versionedCipherText.Split(':', 3)[2];
        var futureVersionCipherText = $"v99:{key.KeyId}:{payload}";

        var act = () => _sut.Decrypt(futureVersionCipherText, key);

        act.Should().Throw<EncryptionException>()
           .WithMessage("*v99*");
    }

    /// <summary>
    /// Tests that validating an inactive key throws <see cref="EncryptionException"/>
    /// and that the exception message contains the key identifier.
    /// </summary>
    [Fact]
    public void ValidateKey_InactiveKey_ThrowsEncryptionExceptionMentioningKeyId()
    {
        _loggerMock.Object.LogInformation("Validating inactive key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        key.IsActive = false;

        var act = () => _sut.ValidateKey(key);

        act.Should().Throw<EncryptionException>()
           .WithMessage($"*{key.KeyId}*");
    }

    /// <summary>
    /// Tests that validating an expired key throws <see cref="EncryptionException"/>.
    /// </summary>
    [Fact]
    public void ValidateKey_ExpiredKey_ThrowsEncryptionException()
    {
        _loggerMock.Object.LogInformation("Validating expired key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        key.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);

        var act = () => _sut.ValidateKey(key);

        act.Should().Throw<EncryptionException>();
    }

    /// <summary>
    /// Tests that <see cref="EncryptionService.GenerateNewKey"/> returns a key with all required cryptographic material populated.
    /// </summary>
    [Fact]
    public void GenerateNewKey_ReturnsKeyWithPopulatedCryptographicMaterial()
    {
        _loggerMock.Object.LogInformation("Generating new key with name {KeyName}", "service-key");
        var key = _sut.GenerateNewKey("service-key");

        key.Name.Should().Be("service-key");
        key.Algorithm.Should().Be(EncryptionAlgorithm.AES256);
        key.Salt.Should().NotBeEmpty();
        key.EncryptedKey.Should().NotBeEmpty();
        key.KeyId.Should().NotBeNullOrWhiteSpace();
        key.ExpiresAt.Should().BeAfter(DateTime.UtcNow);
        key.CreatedBy.Should().Be("system");
    }

    /// <summary>
    /// Tests that attempting to encrypt asynchronously when no primary key exists for the given configuration
    /// throws a <see cref="ConfigurationException"/> indicating the missing primary key.
    /// </summary>
    /// <returns>A task representing the asynchronous assertion.</returns>
    [Fact]
    public async Task EncryptAsync_WhenNoPrimaryKeyExistsForConfiguration_ThrowsConfigurationException()
    {
        var configId = Guid.NewGuid();
        _loggerMock.Object.LogInformation("Encrypting for configuration {ConfigId} with no primary key", configId);
        _keyRepositoryMock
            .Setup(r => r.GetPrimaryKeyByConfigurationAsync(configId))
            .ReturnsAsync((EncryptionKey?)null);

        var act = () => _sut.EncryptAsync("secret-value", configId);

        await act.Should().ThrowAsync<ConfigurationException>()
                 .WithMessage("*primary encryption key*");
    }

    /// <summary>
    /// Tests that rotating a key that cannot be found results in a <see cref="ConfigurationNotFoundException"/>
    /// with a message containing the missing key identifier.
    /// </summary>
    /// <returns>A task representing the asynchronous assertion.</returns>
    [Fact]
    public async Task RotateKeyAsync_WhenKeyNotFound_ThrowsConfigurationNotFoundException()
    {
        const string keyId = "ghost-key-id";
        _loggerMock.Object.LogInformation("Rotating key {KeyId} that does not exist", keyId);
        _keyRepositoryMock
            .Setup(r => r.GetByKeyIdAsync(keyId))
            .ReturnsAsync((EncryptionKey?)null);

        var act = () => _sut.RotateKeyAsync(keyId, "admin");

        await act.Should().ThrowAsync<ConfigurationNotFoundException>()
                 .WithMessage($"*{keyId}*");
    }

    /// <summary>
    /// Tests that rotating an existing primary key marks it as non‑primary, records rotation metadata,
    /// and persists the changes via the repository.
    /// </summary>
    /// <returns>A task representing the asynchronous operation.</returns>
    [Fact]
    public async Task RotateKeyAsync_WhenKeyExists_MarksItRotatedAndPersistsChange()
    {
        var key = CreateValidKey();
        key.KeyId = "active-key";
        key.IsPrimary = true;
        _loggerMock.Object.LogInformation("Rotating existing key {KeyId}", key.KeyId);

        _keyRepositoryMock.Setup(r => r.GetByKeyIdAsync("active-key")).ReturnsAsync(key);
        _keyRepositoryMock.Setup(r => r.UpdateAsync(key)).Returns(Task.CompletedTask);

        var before = DateTime.UtcNow;
        await _sut.RotateKeyAsync("active-key", "ops-user");

        key.IsPrimary.Should().BeFalse();
        key.RotatedBy.Should().Be("ops-user");
        key.RotatedAt.Should().NotBeNull();
        key.RotatedAt!.Value.Should().BeOnOrAfter(before);

        _keyRepositoryMock.Verify(r => r.UpdateAsync(key), Times.Once);
    }

    /// <summary>
    /// Tests that decrypting with a different key than the one used for encryption fails.
    /// Verifies that encryption keys are not interchangeable and wrong keys produce decryption errors.
    /// </summary>
    [Fact]
    public void Decrypt_WithWrongKey_ThrowsEncryptionException()
    {
        var key1 = CreateValidKey();
        var key2 = CreateValidKey();
        _loggerMock.Object.LogInformation("Decrypting with key {KeyId} that differs from encryption key {EncryptionKeyId}", key2.KeyId, key1.KeyId);

        var plainText = "secret-password";
        var cipherText = _sut.Encrypt(plainText, key1);

        var act = () => _sut.Decrypt(cipherText, key2);

        act.Should().Throw<EncryptionException>();
    }

    /// <summary>
    /// Tests that encrypting an empty string throws an exception.
    /// Verifies that the service properly validates input and rejects empty values.
    /// </summary>
    [Fact]
    public void Encrypt_EmptyString_ThrowsArgumentException()
    {
        _loggerMock.Object.LogInformation("Encrypting empty string with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        var act = () => _sut.Encrypt(string.Empty, key);

        act.Should().Throw<ArgumentException>();
    }

    /// <summary>
    /// Tests that encrypting a null string throws an exception.
    /// Verifies that the service properly validates input and rejects null values.
    /// </summary>
    [Fact]
    public void Encrypt_NullString_ThrowsArgumentNullException()
    {
        _loggerMock.Object.LogInformation("Encrypting null string with key {KeyId}", CreateValidKey().KeyId);
        var key = CreateValidKey();
        var act = () => _sut.Encrypt(null!, key);

        act.Should().Throw<ArgumentNullException>();
    }

    /// <summary>
    /// Tests that encrypting and decrypting unicode characters preserves the original text.
    /// Verifies that the encryption handles international characters, emojis, and special symbols correctly.
    /// </summary>
    [Fact]
    public void EncryptDecrypt_UnicodeCharacters_ReturnsOriginalText()
    {
        var key = CreateValidKey();
        var unicodeText = "Hello 世界 🌍 Привет مرحبا こんにちは";

        var cipherText = _sut.Encrypt(unicodeText, key);
        var decrypted = _sut.Decrypt(cipherText, key);

        decrypted.Should().Be(unicodeText);
    }

    /// <summary>
    /// Tests that encrypting and decrypting whitespace-only strings fails.
    /// Verifies that the service rejects whitespace-only values which are considered invalid.
    /// </summary>
    [Fact]
    public void Encrypt_WhitespaceString_ThrowsArgumentException()
    {
        var key = CreateValidKey();
        var act = () => _sut.Encrypt("   ", key);

        act.Should().Throw<ArgumentException>();
    }

    /// <summary>
    /// Tests that decrypting a truncated or corrupted ciphertext throws an <see cref="EncryptionException"/>.
    /// Verifies that the service properly handles malformed ciphertext instead of returning garbage.
    /// </summary>
    [Fact]
    public void Decrypt_CorruptedOrTruncatedCipherText_ThrowsEncryptionException()
    {
        var key = CreateValidKey();
        var plainText = "secret-value-to-encrypt";
        var cipherText = _sut.Encrypt(plainText, key);

        // Truncate the ciphertext (remove last 10 chars from base64 payload)
        var truncatedCipherText = cipherText[..^10];

        var act = () => _sut.Decrypt(truncatedCipherText, key);

        act.Should().Throw<EncryptionException>();
    }

    /// <summary>
    /// Tests that decrypting a ciphertext with an invalid base64 payload throws an <see cref="EncryptionException"/>.
    /// Verifies that the service properly handles non-base64 data in the payload.
    /// </summary>
    [Fact]
    public void Decrypt_InvalidBase64Payload_ThrowsEncryptionException()
    {
        var key = CreateValidKey();
        var invalidCipherText = $"v{AppConstants.Encryption.CurrentCiphertextVersion}:{key.KeyId}:not-valid-base64!!!";

        var act = () => _sut.Decrypt(invalidCipherText, key);

        act.Should().Throw<EncryptionException>();
    }

    /// <summary>
    /// Tests that data encrypted with an old key version remains decryptable after key rotation.
    /// Verifies the key rotation flow: old key is marked as rotated but stays active,
    /// and <see cref="DecryptAsync"/> falls back to all active keys including the rotated one.
    /// </summary>
    [Fact]
    public async Task DecryptAsync_AfterKeyRotation_OldCipherTextStillDecryptsViaFallback()
    {
        var configId = Guid.NewGuid();
        var oldKey = CreateValidKey();
        oldKey.KeyId = "old-key-id";
        oldKey.IsPrimary = true;

        var newKey = CreateValidKey();
        newKey.KeyId = "new-key-id";
        newKey.IsPrimary = true;

        // Setup: old key exists and is primary initially
        _keyRepositoryMock
            .Setup(r => r.GetPrimaryKeyByConfigurationAsync(configId))
            .ReturnsAsync(oldKey);

        // Encrypt with old key
        var plainText = "configuration-secret-value";
        var cipherText = _sut.Encrypt(plainText, oldKey);

        // Simulate key rotation: old key is no longer primary, new key is primary
        oldKey.IsPrimary = false; // MarkAsRotated sets this
        oldKey.RotatedBy = "admin";
        oldKey.RotatedAt = DateTime.UtcNow;

        _keyRepositoryMock
            .Setup(r => r.GetPrimaryKeyByConfigurationAsync(configId))
            .ReturnsAsync(newKey);

        // Both keys are active (old key not deactivated yet)
        _keyRepositoryMock
            .Setup(r => r.GetActiveKeysByConfigurationAsync(configId))
            .ReturnsAsync(new List<EncryptionKey> { oldKey, newKey });

        // DecryptAsync should try new key first (primary), fail, then fall back to old key and succeed
        var decrypted = await _sut.DecryptAsync(cipherText, configId);

        decrypted.Should().Be(plainText);
    }

    /// <summary>
    /// Tests that <see cref="DecryptAsync"/> correctly uses the embedded key ID from the ciphertext
    /// when it matches an active key in the repository, even if that key is no longer primary.
    /// </summary>
    [Fact]
    public async Task DecryptAsync_WithEmbeddedKeyId_UsesTaggedKeyDirectly()
    {
        var configId = Guid.NewGuid();
        var taggedKey = CreateValidKey();
        taggedKey.KeyId = "tagged-key-id";
        taggedKey.IsPrimary = false; // Not primary, but active
        taggedKey.IsActive = true;

        var primaryKey = CreateValidKey();
        primaryKey.KeyId = "primary-key-id";
        primaryKey.IsPrimary = true;

        // Encrypt with tagged key (produces ciphertext with embedded key ID)
        var plainText = "tagged-secret";
        var cipherText = _sut.Encrypt(plainText, taggedKey);

        // Repository returns tagged key when queried by KeyId
        _keyRepositoryMock
            .Setup(r => r.GetByKeyIdAsync("tagged-key-id"))
            .ReturnsAsync(taggedKey);

        // Primary key is different
        _keyRepositoryMock
            .Setup(r => r.GetPrimaryKeyByConfigurationAsync(configId))
            .ReturnsAsync(primaryKey);

        // DecryptAsync should use the embedded key ID directly
        var decrypted = await _sut.DecryptAsync(cipherText, configId);

        decrypted.Should().Be(plainText);
        _keyRepositoryMock.Verify(r => r.GetByKeyIdAsync("tagged-key-id"), Times.Once);
    }
}
