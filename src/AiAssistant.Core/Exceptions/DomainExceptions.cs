namespace AiAssistant.Core.Exceptions;

public abstract class AiAssistantDomainException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public sealed class StorageAuthenticationException(string message, Exception? innerException = null)
    : AiAssistantDomainException(message, innerException);

public sealed class StorageIntegrityException(string message, Exception? innerException = null)
    : AiAssistantDomainException(message, innerException);

public sealed class StorageCapacityException(string message, Exception? innerException = null)
    : AiAssistantDomainException(message, innerException);

public sealed class SchemaMigrationException(string message, Exception? innerException = null)
    : AiAssistantDomainException(message, innerException);

/// <summary>
/// The encrypted database predates the 0.2.0 storage baseline. It is never migrated in place;
/// the caller must back it up with 0.1.13 and move the data directory away.
/// </summary>
public sealed class LegacyStorageException(string message, Exception? innerException = null)
    : AiAssistantDomainException(message, innerException);

public sealed class PlatformPermissionException(string message, Exception? innerException = null)
    : AiAssistantDomainException(message, innerException);
