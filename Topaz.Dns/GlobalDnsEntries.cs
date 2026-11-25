using System.Text.Json;
using Topaz.Shared;

namespace Topaz.Dns;

public record GlobalDnsEntries
{
    public IDictionary<string, IDictionary<string, List<DnsEntry>>> Services { get; init; } =
        new Dictionary<string, IDictionary<string, List<DnsEntry>>>();

    private static ITopazLogger? _logger;
    private static readonly object FileLock = new();

    public static ITopazLogger ConfigureLogger(ITopazLogger logger) => _logger = logger;

    public static void AddEntry(string serviceName, Guid subscriptionIdentifier, string? resourceGroupIdentifier,
        string instanceName)
    {
        lock (FileLock)
        {
            _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(AddEntry), "Adding entry for `{0}`, `{1}`, `{2}`...",
                serviceName, resourceGroupIdentifier!, instanceName);

            var existingEntry = GetEntry(serviceName, instanceName);
            if (existingEntry != null)
            {
                throw new InvalidOperationException(
                    $"Service {serviceName} entry with key {instanceName} already exists ({existingEntry.Value.subscription}:{existingEntry.Value.resourceGroup})");
            }

            var entries = GetDnsEntriesFromFile();

        if (entries == null) throw new InvalidOperationException();
        if (entries.Services.TryGetValue(serviceName, out var value))
        {
            if (value.TryGetValue(GetHierarchyValue(subscriptionIdentifier, resourceGroupIdentifier),
                    out var instances))
            {
                instances.Add(new DnsEntry
                {
                    Name = instanceName
                });
            }
            else
            {
                value[GetHierarchyValue(subscriptionIdentifier, resourceGroupIdentifier)] =
                [
                    new DnsEntry
                    {
                        Name = instanceName
                    }
                ];
            }
        }
        else
        {
            entries.Services[serviceName] = new Dictionary<string, List<DnsEntry>>
            {
                {
                    GetHierarchyValue(subscriptionIdentifier, resourceGroupIdentifier), [
                        new DnsEntry
                        {
                            Name = instanceName
                        }
                    ]
                }
            };
        }

            AtomicWrite(JsonSerializer.Serialize(entries, GlobalSettings.JsonOptionsCli));
        }
    }

    private static GlobalDnsEntries? GetDnsEntriesFromFile()
    {
        lock (FileLock)
        {
            if (!File.Exists(GlobalSettings.GlobalDnsEntriesFilePath))
            {
                var emulatorDir = Path.GetDirectoryName(GlobalSettings.GlobalDnsEntriesFilePath);
                if (!string.IsNullOrEmpty(emulatorDir) && !Directory.Exists(emulatorDir))
                    Directory.CreateDirectory(emulatorDir);

                AtomicWrite(JsonSerializer.Serialize(new GlobalDnsEntries()));
            }

            var file = File.ReadAllText(GlobalSettings.GlobalDnsEntriesFilePath);
            if (string.IsNullOrWhiteSpace(file))
            {
                _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(GetDnsEntriesFromFile), "DNS file didn't exist and was created by the DNS itself.");
                AtomicWrite(JsonSerializer.Serialize(new GlobalDnsEntries()));
                return new GlobalDnsEntries();
            }

            try
            {
                return JsonSerializer.Deserialize<GlobalDnsEntries>(file, GlobalSettings.JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger?.LogError(nameof(GlobalDnsEntries), nameof(GetDnsEntriesFromFile), "Failed to deserialize DNS entries file. Reason: `{0}`, Content: `{1}`", ex.Message, file);
                throw;
            }
        }
    }
    
    /// <summary>
    /// Writes content to a unique temporary file in the global DNS entries directory,
    /// then moves it to the configured path, overwriting any existing file.
    /// </summary>
    /// <param name="content">The serialized DNS entries to write.</param>
    /// <remarks>
    /// Creates the destination directory if needed. Callers must hold <see cref="FileLock"/>
    /// to synchronize access within this process. File system errors propagate to the caller;
    /// a failed write or move may leave the temporary file behind.
    /// </remarks>
    private static void AtomicWrite(string content)
    {
        var directory = Path.GetDirectoryName(GlobalSettings.GlobalDnsEntriesFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{GlobalSettings.GlobalDnsEntriesFilePath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, content);
        File.Move(tempPath, GlobalSettings.GlobalDnsEntriesFilePath, overwrite: true);
    }

    private static string GetHierarchyValue(Guid subscriptionIdentifier, string? resourceGroupIdentifier)
    {
        return string.IsNullOrWhiteSpace(resourceGroupIdentifier)
            ? subscriptionIdentifier.ToString()
            : $"{subscriptionIdentifier}:{resourceGroupIdentifier}";
    }

    public static (Guid subscription, string? resourceGroup, string canonicalName)? GetEntry(string serviceName, string instanceName)
    {
        _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(GetEntry), "Loading service `{0}` with key `{1}`...",
            serviceName, instanceName);
        var entries = GetDnsEntriesFromFile();

        if (entries == null) throw new InvalidOperationException();
        if (!entries.Services.TryGetValue(serviceName, out var globalServiceEntries))
        {
            _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(GetEntry), $"Service `{serviceName}` does not exist.");
            return null;
        }

        var matchingGroup = globalServiceEntries
            .SingleOrDefault(serviceEntries =>
                serviceEntries.Value.SingleOrDefault(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase)) != null);
        if (string.IsNullOrWhiteSpace(matchingGroup.Key))
        {
            _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(GetEntry),
                $"Service `{serviceName}` entry with key {instanceName} not found.");
            return null;
        }

        var canonicalName = matchingGroup.Value
            .Single(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase)).Name;

        var segments = matchingGroup.Key.Split(":");
        return (Guid.Parse(segments[0]), segments.Length > 1 ? segments[1] : null, canonicalName);
    }

    public static void DeleteEntry(string serviceName, Guid subscriptionIdentifier, string? resourceGroupIdentifier,
        string? instanceName, bool softDelete = false)
    {
        lock (FileLock)
        {
            var entries = GetDnsEntriesFromFile();
            if (entries == null) throw new InvalidOperationException();
            if (!entries.Services.TryGetValue(serviceName, out var globalServiceEntries)) return;

        var entryKey = GetHierarchyValue(subscriptionIdentifier, resourceGroupIdentifier);
        if (!softDelete)
        {
            globalServiceEntries.Remove(entryKey);
        }
        else
        {
            var serviceEntries = globalServiceEntries.Single(entry => entry.Key == entryKey);
            var entry = serviceEntries.Value.SingleOrDefault(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase));

            if (entry == null)
            {
                throw new InvalidOperationException($"Service entry with key {entryKey} does not exist");
            }

            entry.SoftDeleted = true;
        }

        if (string.IsNullOrWhiteSpace(instanceName) && string.IsNullOrWhiteSpace(resourceGroupIdentifier))
        {
            // If both the name of an instance and a resource group are null,
            // it means a subscription was removed. Cascade delete all the resources
            // which may have entries related to the subscription
            var keysToRemove = entries.Services
                .Where(s => s.Value.Keys.Any(k => k.Contains(subscriptionIdentifier.ToString())))
                .Select(s => s.Key)
                .ToList();
            foreach (var key in keysToRemove)
                entries.Services.Remove(key);
        }

        if (string.IsNullOrWhiteSpace(instanceName) && !string.IsNullOrWhiteSpace(resourceGroupIdentifier))
        {
            // If only instance name is null then we need to remove global entries
            // for resources inside that resource group only
            entries.Services.Remove(GetHierarchyValue(subscriptionIdentifier, resourceGroupIdentifier));
        }

            var newEntries = JsonSerializer.Serialize(entries, GlobalSettings.JsonOptionsCli);
            AtomicWrite(newEntries);
        }
    }

    public static bool IsSoftDeleted(string serviceName, string instanceName)
    {
        _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(IsSoftDeleted), $"Checking if {instanceName} is soft deleted...");

        var entries = GetDnsEntriesFromFile();

        if (entries == null) throw new InvalidOperationException();
        if (!entries.Services.TryGetValue(serviceName, out var globalServiceEntries)) return false;

        _logger?.LogDebug(nameof(GlobalDnsEntries), nameof(IsSoftDeleted),
            $"Loading entries: {JsonSerializer.Serialize(globalServiceEntries, GlobalSettings.JsonOptionsCli)}");

        var matchingGroup = globalServiceEntries
            .SingleOrDefault(serviceEntries =>
                serviceEntries.Value.SingleOrDefault(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase)) != null);
        if (string.IsNullOrWhiteSpace(matchingGroup.Key)) return false;

        var existingEntry = matchingGroup.Value
            .SingleOrDefault(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase));

        return existingEntry is { SoftDeleted: true };
    }

    public static void RecoverEntry(string serviceName, string instanceName)
    {
        lock (FileLock)
        {
            var entries = GetDnsEntriesFromFile();

        if (entries == null) throw new InvalidOperationException();
        if (!entries.Services.TryGetValue(serviceName, out var globalServiceEntries)) return;

        var existingEntry = globalServiceEntries
            .SingleOrDefault(serviceEntries =>
                serviceEntries.Value.SingleOrDefault(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase)) != null).Value
            .SingleOrDefault(entry => entry.Name.Equals(instanceName, StringComparison.OrdinalIgnoreCase));

        if (existingEntry == null) return;

        existingEntry.SoftDeleted = false;

            AtomicWrite(JsonSerializer.Serialize(entries, GlobalSettings.JsonOptionsCli));
        }
    }
}

public class DnsEntry
{
    public required string Name { get; init; }
    public bool SoftDeleted { get; set; }
}