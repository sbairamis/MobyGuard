namespace MobyGuard.Database.Dtos.RegistryDtos;

public class RegistryRepositoryDto
{
    public string Name { get; set; } = string.Empty;
    public bool CanPull { get; set; }
    public bool CanPush { get; set; }
    public bool CanDelete { get; set; }

    /// <summary>Whether the caller pinned the repository to the top of its list.</summary>
    public bool IsPinned { get; set; }

    /// <summary>Pulls of every tag and digest of the repository, including tags since deleted.</summary>
    public long PullCount { get; set; }
    public DateTime? LastPulledAt { get; set; }
}

public class RegistryRepositoryTagsDto
{
    public string Repository { get; set; } = string.Empty;

    /// <summary>Newest build first when <see cref="SortedByDate"/>, otherwise by name.</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>False for a repository with too many tags to read every build date: <see cref="Tags"/> is by name.</summary>
    public bool SortedByDate { get; set; }

    /// <summary>The build date of each tag in <see cref="Tags"/> that has a real one, in the same order.</summary>
    public List<RegistryTagDateDto> TagDates { get; set; } = [];

    /// <summary>
    /// The image each tag in <see cref="Tags"/> points to, in the same order, for the tags that could be read; empty
    /// when the tags are listed by name.
    /// </summary>
    public List<RegistryTagImageDto> TagImages { get; set; } = [];

    public bool CanPush { get; set; }
    public bool CanDelete { get; set; }

    /// <summary>Pulls of every tag and digest of the repository, including tags since deleted.</summary>
    public long PullCount { get; set; }
    public DateTime? LastPulledAt { get; set; }

    /// <summary>Pulls by tag, for the tags in <see cref="Tags"/> that have been pulled.</summary>
    public List<RegistryTagPullsDto> TagPulls { get; set; } = [];
}

public class RegistryTagDateDto
{
    public string Tag { get; set; } = string.Empty;

    /// <summary>When the image the tag points to was built, from its config.</summary>
    public DateTime CreatedAt { get; set; }
}

public class RegistryTagImageDto
{
    public string Tag { get; set; } = string.Empty;

    /// <summary>The image's digest: tags with the same one are the same image.</summary>
    public string Digest { get; set; } = string.Empty;

    /// <summary>Compressed size of the image's layers; for a multi-platform image, of its default platform.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Its platforms, such as "linux/amd64" or "linux/arm64/v8"; empty when the image does not say.</summary>
    public List<string> Platforms { get; set; } = [];
}

public class RegistryTagPullsDto
{
    public string Tag { get; set; } = string.Empty;
    public long PullCount { get; set; }
    public DateTime LastPulledAt { get; set; }
}

public class RegistryManifestDto
{
    public string Repository { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string Digest { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public int SchemaVersion { get; set; }
    public bool IsMultiArch { get; set; }
    public string SelectedPlatformDigest { get; set; } = string.Empty;
    public long TotalSizeBytes { get; set; }
    public string Architecture { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public DateTime? CreatedAt { get; set; }
    public List<string> Entrypoint { get; set; } = [];
    public List<string> Cmd { get; set; } = [];
    public List<string> Env { get; set; } = [];
    public List<string> ExposedPorts { get; set; } = [];
    public List<RegistryLayerDto> Layers { get; set; } = [];
    public List<RegistryPlatformDto> Platforms { get; set; } = [];
}

/// <summary>The tags that point to one image. Deleting the image removes every one of them.</summary>
public class RegistryManifestTagsDto
{
    public string Repository { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string Digest { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];

    /// <summary>False when some tags could not be read, so <see cref="Tags"/> may be missing some.</summary>
    public bool AllTagsChecked { get; set; } = true;
}

public class RegistryLayerDto
{
    public string Digest { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long Size { get; set; }
}

public class RegistryPlatformDto
{
    public string Digest { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Architecture { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;
    public string Variant { get; set; } = string.Empty;
    public bool IsAttestation { get; set; }
}

public class RegistryEventEnvelopeDto
{
    public List<RegistryEventItemDto> Events { get; set; } = [];
}

public class RegistryEventItemDto
{
    public string Id { get; set; } = string.Empty;
    public DateTime? Timestamp { get; set; }
    public string Action { get; set; } = string.Empty;
    public RegistryEventTargetDto? Target { get; set; }
    public RegistryEventRequestDto? Request { get; set; }
    public RegistryEventActorDto? Actor { get; set; }
}

public class RegistryEventTargetDto
{
    public string MediaType { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Digest { get; set; } = string.Empty;
    public string Repository { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}

public class RegistryEventRequestDto
{
    public string Id { get; set; } = string.Empty;
    public string Addr { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string Method { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
}

public class RegistryEventActorDto
{
    public string Name { get; set; } = string.Empty;
}

public class RegistryWebhookResultDto
{
    public int ProcessedEvents { get; set; }
}

public class RegistryGarbageCollectionStatusDto
{
    public int PendingDeletedManifestsCount { get; set; }
    public DateTime? LastDeletedAt { get; set; }
    public DateTime? LastAcknowledgedAt { get; set; }
    public string? LastAcknowledgedBy { get; set; }
    /// <summary>
    /// Garbage collection for registry:3 (CNCF Distribution v3), whose config lives in /etc/distribution.
    /// Plain GC frees everything MobyGuard deletes. --delete-untagged is deliberately absent: it also removes
    /// untagged OCI referrers (signatures, SBOMs) and, on registry:2, every multi-arch image's platform manifests.
    /// </summary>
    public string RecommendedCommand { get; set; } = GarbageCollectionCommands.Registry3;

    public List<GarbageCollectionCommandDto> Commands { get; set; } =
    [
        new() { Registry = "registry:3", Command = GarbageCollectionCommands.Registry3 },
        new() { Registry = "registry:2", Command = GarbageCollectionCommands.Registry2 }
    ];
}

public class GarbageCollectionCommandDto
{
    public string Registry { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
}

public static class GarbageCollectionCommands
{
    public const string Registry3 = "docker exec registry /bin/registry garbage-collect /etc/distribution/config.yml";
    public const string Registry2 = "docker exec registry /bin/registry garbage-collect /etc/docker/registry/config.yml";
}
