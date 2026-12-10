#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Text.Json;
using DotnetConfigServer.Common;
using DotnetConfigServer.Exceptions;
using DotnetConfigServer.Models;
using DotnetConfigServer.Repositories;

namespace DotnetConfigServer.Services;

/// <summary>
/// Executes rollbacks and stores rollback metadata in the audit log.
/// </summary>
public sealed class RollbackService : IRollbackService
{
    private const string RollbackEntityType = "Rollback";
    private const string MaskedValue = "***";

    private readonly IVersioningService _versioningService;
    private readonly IAuditLogRepository _auditLogRepository;
    private readonly ILogger<RollbackService> _logger;
    private readonly IConfigurationKeyRepository _keyRepository;
    private readonly IEncryptionService _encryptionService;

    /// <summary>
    /// Initializes a new instance of <see cref="RollbackService"/>.
    /// </summary>
    public RollbackService(
        IVersioningService versioningService,
        IAuditLogRepository auditLogRepository,
        ILogger<RollbackService> logger,
        IConfigurationKeyRepository keyRepository,
        IEncryptionService encryptionService)
    {
        _versioningService = versioningService;
        _auditLogRepository = auditLogRepository;
        _logger = logger;
        _keyRepository = keyRepository;
        _encryptionService = encryptionService;
    }

    /// <inheritdoc />
    public async Task<RollbackResult> ExecuteRollbackAsync(Guid configurationId, Guid targetVersionId, string reason, string userId)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        ArgumentException.ThrowIfNullOrEmpty(userId);

        _logger.LogInformation("Executing rollback for configuration {ConfigurationId} to version {TargetVersionId} by {UserId}", configurationId, targetVersionId, userId);
        var targetVersion = await _versioningService.GetVersionAsync(targetVersionId);
        if (targetVersion is null || targetVersion.ConfigurationId != configurationId)
            throw new ConfigurationNotFoundException(targetVersionId.ToString());

        var newVersion = await _versioningService.RollbackAsync(configurationId, targetVersionId, userId);
        var publishedVersion = await _versioningService.PublishVersionAsync(newVersion.Id, userId);
        var performedAt = DateTime.UtcNow;

        var auditEntry = AuditLog.CreateEntry(
            configurationId,
            RollbackEntityType,
            publishedVersion.Id.ToString(),
            $"Rollback to {targetVersion.VersionNumber}",
            userId,
            null,
            reason,
            JsonSerializer.Serialize(new RollbackAuditMetadata
            {
                RestoredFromVersionId = targetVersion.Id,
                Reason = reason,
                PerformedBy = userId,
                PerformedAt = performedAt,
                KeysRestored = publishedVersion.KeyCount
            }));
        auditEntry.ActionType = AuditActionType.ConfigurationUpdated;
        auditEntry.Timestamp = performedAt;

        await _auditLogRepository.AddAsync(auditEntry);
        await _auditLogRepository.SaveChangesAsync();

        _logger.LogInformation(
            "Rollback executed for configuration {ConfigurationId} to version {TargetVersionId} by {UserId}",
            configurationId,
            targetVersionId,
            userId);

        return new RollbackResult
        {
            ConfigurationId = configurationId,
            NewVersion = publishedVersion.GetSummary(),
            RestoredFromVersion = targetVersion.GetSummary(),
            Reason = reason,
            PerformedBy = userId,
            PerformedAt = performedAt,
            KeysRestored = publishedVersion.KeyCount
        };
    }

    /// <inheritdoc />
    public async Task<List<RollbackRecord>> GetRollbackHistoryAsync(Guid configurationId)
    {
        _logger.LogInformation("GetRollbackHistoryAsync called with {ConfigurationId}", configurationId);

        var logs = await _auditLogRepository.GetByConfigurationAsync(configurationId);

        var records = logs
            .Where(log => string.Equals(log.EntityType, RollbackEntityType, StringComparison.OrdinalIgnoreCase))
            .Select(MapRecord)
            .OrderByDescending(record => record.PerformedAt)
            .ToList();

        _logger.LogInformation(
            "Retrieved {RecordCount} rollback records for configuration {ConfigurationId}",
            records.Count,
            configurationId);

        return records;
    }

    /// <inheritdoc />
    public async Task<RollbackPreview> PreviewRollbackAsync(Guid configurationId, Guid targetVersionId, string userId)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);

        _logger.LogInformation(
            "PreviewRollbackAsync called with {ConfigurationId}, {TargetVersionId}, {UserId}",
            configurationId,
            targetVersionId,
            userId);

        var targetVersion = await _versioningService.GetVersionAsync(targetVersionId);
        if (targetVersion is null || targetVersion.ConfigurationId != configurationId)
            throw new ConfigurationNotFoundException(targetVersionId.ToString());

        var activeVersion = await _versioningService.GetActiveVersionAsync(configurationId);
        if (activeVersion is null)
            throw new ConfigurationNotFoundException("No active version found for configuration");

        var targetKeys = await _keyRepository.GetByVersionAsync(targetVersionId);
        var activeKeys = await _keyRepository.GetByVersionAsync(activeVersion.Id);

        var targetByKey = IndexByKey(targetKeys);
        var activeByKey = IndexByKey(activeKeys);

        var changes = new List<DiffEntry>();

        // Find keys that would be added (present in target but not in active) or modified
        foreach (var targetKey in targetKeys)
        {
            if (!activeByKey.TryGetValue(targetKey.Key, out var activeKey))
            {
                changes.Add(new DiffEntry
                {
                    Key = targetKey.Key,
                    ChangeType = ChangeType.Added,
                    OldValue = null,
                    NewValue = DisplayValue(targetKey),
                    CreatedAt = DateTime.UtcNow
                });
            }
            else if (!await ValuesEqualAsync(activeKey, targetKey, configurationId))
            {
                changes.Add(new DiffEntry
                {
                    Key = targetKey.Key,
                    ChangeType = ChangeType.Modified,
                    OldValue = DisplayValue(activeKey),
                    NewValue = DisplayValue(targetKey),
                    CreatedAt = DateTime.UtcNow
                });
            }
        }

        // Find keys that would be deleted (present in active but not in target)
        foreach (var activeKey in activeKeys)
        {
            if (!targetByKey.ContainsKey(activeKey.Key))
            {
                changes.Add(new DiffEntry
                {
                    Key = activeKey.Key,
                    ChangeType = ChangeType.Deleted,
                    OldValue = DisplayValue(activeKey),
                    NewValue = null,
                    CreatedAt = DateTime.UtcNow
                });
            }
        }

        var preview = new RollbackPreview
        {
            ConfigurationId = configurationId,
            CurrentVersion = activeVersion.GetSummary(),
            TargetVersion = targetVersion.GetSummary(),
            Changes = changes,
            AddedCount = changes.Count(c => c.ChangeType == ChangeType.Added),
            ModifiedCount = changes.Count(c => c.ChangeType == ChangeType.Modified),
            DeletedCount = changes.Count(c => c.ChangeType == ChangeType.Deleted),
            IsRollbackSafe = true
        };

        // Check for safety - if any required key would be deleted, mark as unsafe
        var requiredKeysToDelete = activeKeys
            .Where(k => k.IsRequired && !targetByKey.ContainsKey(k.Key))
            .ToList();

        if (requiredKeysToDelete.Any())
        {
            preview.IsRollbackSafe = false;
            preview.WarningMessages = requiredKeysToDelete
                .Select(k => $"Required key '{k.Key}' would be deleted by this rollback")
                .ToList();

            _logger.LogWarning(
                "Rollback preview for configuration {ConfigurationId} marked unsafe because {RequiredKeyCount} required key(s) would be deleted",
                configurationId,
                requiredKeysToDelete.Count);
        }

        _logger.LogInformation(
            "Rollback preview generated for configuration {ConfigurationId} to version {TargetVersionId} by {UserId}. Changes: {TotalChanges}",
            configurationId,
            targetVersionId,
            userId,
            preview.TotalChanges);

        return preview;
    }

    private static Dictionary<string, ConfigurationKey> IndexByKey(IEnumerable<ConfigurationKey> keys)
    {
        var index = new Dictionary<string, ConfigurationKey>(StringComparer.Ordinal);
        foreach (var key in keys)
            index.TryAdd(key.Key, key);

        return index;
    }

    private static string DisplayValue(ConfigurationKey key) => key.IsEncrypted ? MaskedValue : key.Value;

    /// <summary>
    /// Compares two values of the same key by plaintext. Encrypted values are randomised per encryption,
    /// so ciphertexts are only compared after decryption. A value that cannot be decrypted is reported as changed.
    /// </summary>
    private async Task<bool> ValuesEqualAsync(ConfigurationKey activeKey, ConfigurationKey targetKey, Guid configurationId)
    {
        if (string.Equals(activeKey.Value, targetKey.Value, StringComparison.Ordinal))
            return true;

        if (!activeKey.IsEncrypted && !targetKey.IsEncrypted)
            return false;

        try
        {
            var activePlainText = activeKey.IsEncrypted
                ? await _encryptionService.DecryptAsync(activeKey.Value, configurationId)
                : activeKey.Value;
            var targetPlainText = targetKey.IsEncrypted
                ? await _encryptionService.DecryptAsync(targetKey.Value, configurationId)
                : targetKey.Value;

            return string.Equals(activePlainText, targetPlainText, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ConfigurationException or ArgumentException)
        {
            _logger.LogWarning(
                ex,
                "Could not decrypt a value of key {Key} for configuration {ConfigurationId}; reporting it as modified",
                targetKey.Key,
                configurationId);
            return false;
        }
    }

    private RollbackRecord MapRecord(AuditLog auditLog)
    {
        var metadata = TryReadMetadata(auditLog);

        return new RollbackRecord
        {
            Id = auditLog.Id,
            ConfigurationId = auditLog.ConfigurationId,
            NewVersionId = Guid.TryParse(auditLog.EntityId, out var newVersionId) ? newVersionId : Guid.Empty,
            RestoredFromVersionId = metadata?.RestoredFromVersionId ?? Guid.Empty,
            Reason = metadata?.Reason ?? auditLog.Details ?? string.Empty,
            PerformedBy = metadata?.PerformedBy ?? auditLog.UserId,
            PerformedAt = metadata?.PerformedAt ?? auditLog.Timestamp
        };
    }

    private RollbackAuditMetadata? TryReadMetadata(AuditLog auditLog)
    {
        if (string.IsNullOrWhiteSpace(auditLog.NewValues))
            return null;

        try
        {
            return JsonSerializer.Deserialize<RollbackAuditMetadata>(auditLog.NewValues);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Audit log {AuditLogId} has malformed rollback metadata; falling back to audit fields", auditLog.Id);
            return null;
        }
    }

    private sealed class RollbackAuditMetadata
    {
        public Guid RestoredFromVersionId { get; set; }

        public string Reason { get; set; } = string.Empty;

        public string PerformedBy { get; set; } = string.Empty;

        public DateTime PerformedAt { get; set; }

        public int KeysRestored { get; set; }
    }
}
